using Microsoft.Extensions.Logging;
using Shiny.Audio;

namespace SentenceStudio.Services;

/// <summary>
/// The original played clips through the browser's audio element (JS interop). The port draws every head with
/// Platform.Maui.Skia, so the same calls go to Shiny.Audio's <see cref="IAudioPlayer"/>, which every head registers
/// (the Web head included). Each call returns once playback has started; <see cref="StopAsync"/> ends it.
/// </summary>
public static class BrowserAudioPlayback
{
    public static Task<IAudioPlayback> PlayAsync(
        IAudioPlayer player,
        byte[] audioData,
        CancellationToken cancellationToken = default,
        ILogger? logger = null) =>
        PlayCoreAsync(player, audioData, null, null, logger, cancellationToken);

    /// <summary>
    /// Plays at <paramref name="playbackRate"/> times normal speed. Shiny.Audio plays at the clip's own speed, so a
    /// rate other than 1 is refused, as the browser refused a rate it could not apply: ask the speech engine for the
    /// speed instead (<see cref="ElevenLabsSpeechService.TextToSpeechAsync"/>'s speed).
    /// </summary>
    public static Task<IAudioPlayback> PlayAtRateAsync(
        IAudioPlayer player,
        byte[] audioData,
        double playbackRate,
        CancellationToken cancellationToken = default,
        ILogger? logger = null) =>
        PlayCoreAsync(player, audioData, null, playbackRate, logger, cancellationToken);

    /// <summary>Plays and calls <paramref name="ended"/> when the clip finishes or is stopped.</summary>
    public static Task<IAudioPlayback> PlayAndTrackAsync(
        IAudioPlayer player,
        byte[] audioData,
        Action ended,
        CancellationToken cancellationToken = default,
        ILogger? logger = null) =>
        PlayCoreAsync(player, audioData, ended, null, logger, cancellationToken);

    /// <summary>Stops whatever the player is playing.</summary>
    public static async Task StopAsync(IAudioPlayer player, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(player);
        try
        {
            await player.StopAsync();
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Failed to stop audio playback");
        }
    }

    static async Task<IAudioPlayback> PlayCoreAsync(
        IAudioPlayer player,
        byte[] audioData,
        Action? ended,
        double? playbackRate,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(audioData);
        if (audioData.Length == 0)
            throw new InvalidOperationException("No audio was returned for playback.");
        if (playbackRate is { } requested && (!double.IsFinite(requested) || requested <= 0))
            throw new ArgumentOutOfRangeException(nameof(playbackRate));
        if (playbackRate is { } rate && Math.Abs(rate - 1d) > 0.001)
            throw new InvalidOperationException("The player could not apply the playback speed.");
        cancellationToken.ThrowIfCancellationRequested();

        var stream = new MemoryStream(audioData, writable: false);
        IAudioPlayback playback;
        try
        {
            playback = await player.StartAsync(stream, cancellationToken);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }

        _ = TrackAsync(playback, stream, ended, logger);
        if (cancellationToken.IsCancellationRequested)
        {
            await playback.StopAsync();
            cancellationToken.ThrowIfCancellationRequested();
        }
        return playback;
    }

    static async Task TrackAsync(IAudioPlayback playback, Stream stream, Action? ended, ILogger? logger)
    {
        try
        {
            await playback.Completion;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Audio playback ended with an error");
        }
        finally
        {
            await stream.DisposeAsync();
            ended?.Invoke();
        }
    }
}
