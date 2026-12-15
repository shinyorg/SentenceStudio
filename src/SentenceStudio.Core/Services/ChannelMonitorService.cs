using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Data;
using SentenceStudio.Shared.Models;
using Shiny.DocumentDb;
using YoutubeExplode;
using YoutubeExplode.Channels;

namespace SentenceStudio.Services;

/// <summary>
/// CRUD + channel discovery for MonitoredChannels.
/// Uses YoutubeExplode to resolve handles and list channel videos.
/// </summary>
[Singleton(AsSelf = true)]
public class ChannelMonitorService
{
    private readonly IDocumentStore _store;
    private readonly ILogger<ChannelMonitorService> _logger;
    private readonly YoutubeClient _youtube = new();

    public ChannelMonitorService(
        IDocumentStore store,
        ILogger<ChannelMonitorService> logger)
    {
        _store = store;
        _logger = logger;
    }

    // ────────────────────────── CRUD ──────────────────────────

    public async Task<List<MonitoredChannel>> GetAllAsync(string userProfileId)
    {
        return (await _store.Query<MonitoredChannel>()
                .Where(c => c.UserProfileId == userProfileId)
                .ToListAsync())
            .OrderByDescending(c => c.CreatedAt)
            .ToList();
    }

    public async Task<MonitoredChannel?> GetByIdAsync(string id)
    {
        return await _store.Get<MonitoredChannel>(id);
    }

    /// <summary>
    /// Add a channel. Returns (channel, metadataResolved, errorMessage).
    /// The channel is always saved even if metadata resolution fails,
    /// so the user can retry later.
    /// </summary>
    public async Task<(MonitoredChannel Channel, bool MetadataResolved, string? Error)> AddAsync(MonitoredChannel channel)
    {
        bool resolved = false;
        string? error = null;

        // Resolve channel metadata from YouTube if we have a URL
        if (!string.IsNullOrWhiteSpace(channel.ChannelUrl))
        {
            (resolved, error) = await ResolveChannelMetadataAsync(channel);
        }

        channel.CreatedAt = DateTime.UtcNow;
        channel.UpdatedAt = DateTime.UtcNow;

        await _store.Insert(channel);

        _logger.LogInformation("Added monitored channel {Name} ({Handle}), metadata resolved: {Resolved}",
            channel.ChannelName, channel.ChannelHandle, resolved);
        return (channel, resolved, error);
    }

    public async Task UpdateAsync(MonitoredChannel channel)
    {
        channel.UpdatedAt = DateTime.UtcNow;

        await _store.Save(channel, channel.Id);
    }

    public async Task DeleteAsync(string id)
    {
        if (await _store.Remove<MonitoredChannel>(id))
            _logger.LogInformation("Deleted monitored channel {Id}", id);
    }

    // ────────────────────── Channel Discovery ──────────────────────

    /// <summary>
    /// Resolve a channel URL/handle into full metadata via YoutubeExplode.
    /// Returns (success, errorMessage) so callers can surface failures.
    /// </summary>
    public async Task<(bool Success, string? Error)> ResolveChannelMetadataAsync(MonitoredChannel channel,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var url = channel.ChannelUrl!.Trim();
            Channel ytChannel;

            if (url.Contains("/@") || url.StartsWith("@"))
            {
                // Handle-based URL — extract bare handle (no @ or /)
                var handle = url.Contains("/@")
                    ? url.Substring(url.IndexOf("/@") + 2)  // skip the "/@"
                    : url.TrimStart('@');
                // Strip any trailing path segments (e.g. /@handle/videos)
                var slashIdx = handle.IndexOf('/');
                if (slashIdx > 0) handle = handle[..slashIdx];
                ytChannel = await _youtube.Channels.GetByHandleAsync(handle, cancellationToken);
            }
            else if (url.Contains("/channel/"))
            {
                var channelId = ChannelId.Parse(url);
                ytChannel = await _youtube.Channels.GetAsync(channelId, cancellationToken);
            }
            else
            {
                // Try as a slug or custom URL
                ytChannel = await _youtube.Channels.GetBySlugAsync(url.Split('/').Last(), cancellationToken);
            }

            channel.ChannelName = ytChannel.Title;
            channel.YouTubeChannelId = ytChannel.Id.Value;
            channel.ChannelUrl = ytChannel.Url;

            _logger.LogInformation("Resolved channel: {Name} ({Id})", ytChannel.Title, ytChannel.Id);
            return (true, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller left: not a resolution failure.
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve channel metadata for {Url}", channel.ChannelUrl);
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Lists recent video IDs from a channel. Returns (videoId, title, url) tuples.
    /// </summary>
    public async Task<List<(string VideoId, string Title, string Url)>> GetRecentVideosAsync(
        MonitoredChannel channel,
        int maxResults = 20,
        CancellationToken cancellationToken = default)
    {
        var results = new List<(string, string, string)>();

        try
        {
            var channelId = new ChannelId(channel.YouTubeChannelId
                ?? throw new InvalidOperationException("Channel has no YouTube ID"));

            // Skip Shorts (≤60s duration) — they're unsupported (no transcripts)
            var uploads = _youtube.Channels.GetUploadsAsync(channelId, cancellationToken)
                .Where(video => !(video.Duration.HasValue && video.Duration.Value.TotalSeconds <= 60));
            await foreach (var video in uploads)
            {
                results.Add((video.Id.Value, video.Title, video.Url));

                if (results.Count >= maxResults)
                    break;

                // Small delay to avoid hammering YouTube
                await Task.Delay(200, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller left: no partial list.
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list videos for channel {Name}", channel.ChannelName);
        }

        return results;
    }

    /// <summary>
    /// Returns channels that are active and due for a check.
    /// </summary>
    public async Task<List<MonitoredChannel>> GetChannelsDueForCheckAsync()
    {
        var now = DateTime.UtcNow;

        return (await _store.Query<MonitoredChannel>()
                .Where(c => c.IsActive)
                .ToListAsync())
            .Where(c => c.LastCheckedAt == null ||
                        c.LastCheckedAt.Value.AddHours(c.CheckIntervalHours) <= now)
            .ToList();
    }

    /// <summary>
    /// Marks a channel as just checked.
    /// </summary>
    public async Task MarkCheckedAsync(string channelId)
    {
        var channel = await _store.Get<MonitoredChannel>(channelId);
        if (channel != null)
        {
            channel.LastCheckedAt = DateTime.UtcNow;
            channel.UpdatedAt = DateTime.UtcNow;
            await _store.Update(channel);
        }
    }

    /// <summary>
    /// Returns the import status for a video, or null if it hasn't been imported.
    /// </summary>
    public async Task<VideoImportStatus?> GetVideoImportStatusAsync(string videoId, string userProfileId)
    {
        var import = (await _store.Query<VideoImport>()
                .Where(vi => vi.VideoId == videoId && vi.UserProfileId == userProfileId)
                .ToListAsync())
            .OrderByDescending(vi => vi.CreatedAt)
            .FirstOrDefault();
        return import?.Status;
    }

    /// <summary>
    /// Checks if a video has already been successfully imported for this user.
    /// Only counts Completed imports — not Failed or in-progress.
    /// </summary>
    public async Task<bool> IsVideoAlreadyImportedAsync(string videoId, string userProfileId)
    {
        var status = await GetVideoImportStatusAsync(videoId, userProfileId);
        return status == VideoImportStatus.Completed;
    }
}
