using Shiny;
using Microsoft.Extensions.Logging;
using Shiny.DocumentDb;

namespace SentenceStudio.Services;

/// <summary>
/// The original's channel-monitor worker (SentenceStudio.Workers/Worker.cs), moved onto the device: there is no
/// server to poll the learner's monitored YouTube channels every 30 minutes, so the app calls
/// <see cref="PollOnceAsync"/> itself (at start, on resume, from the channels page, or from a background job).
/// Each pass imports the new uploads of every channel that is due and marks stuck imports as failed.
/// </summary>
[Singleton(AsSelf = true)]
public class ChannelPollingService(
    ChannelMonitorService channels,
    VideoImportPipelineService pipeline,
    IDocumentStore store,
    ILogger<ChannelPollingService> logger)
{
    readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>How long an import may sit in a working state before it counts as stuck.</summary>
    public static TimeSpan StaleImportThreshold { get; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Checks every active channel that is due, imports its new videos one after another, then fails stuck imports.
    /// Returns how many imports were started. A pass already running makes this one return 0 at once.
    /// </summary>
    public async Task<int> PollOnceAsync(CancellationToken cancellationToken = default)
    {
        if (!await this.gate.WaitAsync(0, cancellationToken))
            return 0;

        try
        {
            var started = await this.CheckChannelsAsync(cancellationToken);
            await this.CleanupStaleImportsAsync(cancellationToken);
            return started;
        }
        finally
        {
            this.gate.Release();
        }
    }

    async Task<int> CheckChannelsAsync(CancellationToken cancellationToken)
    {
        var due = await channels.GetChannelsDueForCheckAsync();
        logger.LogInformation("Found {Count} channels due for check", due.Count);

        var started = 0;
        foreach (var channel in due.TakeWhile(_ => !cancellationToken.IsCancellationRequested))
        {
            try
            {
                logger.LogInformation("Checking channel: {Name} ({Handle})", channel.ChannelName, channel.ChannelHandle);
                var videos = await channels.GetRecentVideosAsync(channel, maxResults: 20, cancellationToken);
                var newImportCount = 0;

                foreach (var (videoId, title, url) in videos.TakeWhile(_ => !cancellationToken.IsCancellationRequested))
                {
                    var imported = await channels.IsVideoAlreadyImportedAsync(videoId, channel.UserProfileId!);
                    if (imported)
                    {
                        logger.LogDebug("Video {Title} already imported, skipping", title);
                    }
                    else
                    {
                        var import = new VideoImport
                        {
                            UserProfileId = channel.UserProfileId,
                            MonitoredChannelId = channel.Id,
                            VideoId = videoId,
                            VideoTitle = title,
                            VideoUrl = url,
                            Language = channel.Language,
                            CreatedAt = DateTime.UtcNow
                        };
                        await store.Insert(import, cancellationToken: cancellationToken);

                        logger.LogInformation("Starting import for new video: {Title}", title);
                        try
                        {
                            // One at a time on a device (the worker fanned out on a server).
                            await pipeline.RunPipelineAsync(import);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            logger.LogError(ex, "Pipeline failed for video {Title}", title);
                        }
                        newImportCount++;
                        started++;

                        // Rate limiting to avoid YouTube throttling
                        await Task.Delay(500, cancellationToken);
                    }
                }

                await channels.MarkCheckedAsync(channel.Id);
                logger.LogInformation("Channel {Name} check complete. {NewCount} new videos imported.",
                    channel.ChannelName, newImportCount);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Error checking channel {Name}", channel.ChannelName);
            }
        }
        return started;
    }

    async Task CleanupStaleImportsAsync(CancellationToken cancellationToken)
    {
        var staleThreshold = DateTime.UtcNow - StaleImportThreshold;
        var staleImports = (await store.Query<VideoImport>()
                .Where(vi => vi.Status != VideoImportStatus.Completed && vi.Status != VideoImportStatus.Failed)
                .ToListAsync(cancellationToken))
            .Where(vi => vi.CreatedAt < staleThreshold)
            .ToList();
        if (staleImports.Count == 0)
            return;

        logger.LogWarning("Found {Count} stale imports, marking as failed", staleImports.Count);
        await using var session = store.OpenSession();
        foreach (var import in staleImports)
        {
            import.Status = VideoImportStatus.Failed;
            import.ErrorMessage = "Import timed out after 30 minutes";
            session.Update(import);
        }
        await session.SaveChanges(cancellationToken);
    }
}
