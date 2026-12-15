using Shiny;
using System.Diagnostics;
using Shiny.Audio;

namespace SentenceStudio.Abstractions;

/// <summary>
/// <see cref="IAudioPlayerFactory"/> over Shiny.Audio's <see cref="IAudioPlayer"/>. Shiny.Audio plays a stream start to
/// end with no position or seek, so this player keeps the position with a stopwatch and seeks (and resumes after a
/// pause) by restarting from the byte offset that matches the time - fine for the constant-bitrate MP3 the speech
/// engines return. A head with a seekable native player can register its own factory instead.
/// </summary>
[Singleton(Type = typeof(IAudioPlayerFactory), TryAdd = true)]
public class ShinyAudioPlayerFactory(IAudioPlayer player) : IAudioPlayerFactory
{
    public bool CanPlayLocally => true;

    public IUiAudioPlayer? CreatePlayer(Stream audioStream)
    {
        using var ms = new MemoryStream();
        audioStream.CopyTo(ms);
        return ms.Length == 0 ? null : new ShinyUiAudioPlayer(player, ms.ToArray());
    }
}

/// <summary>One clip for <see cref="ShinyAudioPlayerFactory"/>.</summary>
public sealed class ShinyUiAudioPlayer : IUiAudioPlayer
{
    /// <summary>The bitrate the cloud engines use for MP3, for the duration and seek estimates.</summary>
    const double BytesPerSecond = 128_000 / 8d;

    readonly IAudioPlayer player;
    readonly byte[] audio;
    readonly Stopwatch clock = new();
    IAudioPlayback? playback;
    double startOffset;
    int generation;
    bool disposed;

    public ShinyUiAudioPlayer(IAudioPlayer player, byte[] audio)
    {
        this.player = player;
        this.audio = audio;
        this.Duration = audio.Length / BytesPerSecond;
    }

    public event EventHandler? PlaybackEnded;

    public bool IsPlaying => this.playback?.IsPlaying ?? false;
    public double Duration { get; }
    public double CurrentPosition => Math.Min(this.Duration, this.startOffset + this.clock.Elapsed.TotalSeconds);

    public void Play()
    {
        if (this.disposed || this.IsPlaying)
            return;
        if (this.startOffset >= this.Duration)
            this.startOffset = 0;
        _ = this.StartAt(this.startOffset);
    }

    public void Pause()
    {
        var position = this.CurrentPosition;
        this.Halt();
        this.startOffset = position;
    }

    public void Stop()
    {
        this.Halt();
        this.startOffset = 0;
    }

    public void Seek(double seconds)
    {
        var target = Math.Clamp(seconds, 0, this.Duration);
        var wasPlaying = this.IsPlaying;
        this.Halt();
        this.startOffset = target;
        if (wasPlaying)
            _ = this.StartAt(target);
    }

    async Task StartAt(double seconds)
    {
        var mine = ++this.generation;
        var offset = (int)Math.Clamp(seconds * BytesPerSecond, 0, this.audio.Length);
        var stream = new MemoryStream(this.audio, offset, this.audio.Length - offset, writable: false);
        this.startOffset = seconds;
        this.clock.Restart();
        var started = await this.player.StartAsync(stream);
        this.playback = started;
        try
        {
            await started.Completion;
        }
        catch
        {
            // a platform error ends the clip like the end of the audio does
        }

        // a newer Seek/Play/Stop replaced this clip: it reports nothing
        if (mine == this.generation)
        {
            this.clock.Reset();
            this.startOffset = this.Duration;
            this.playback = null;
            this.PlaybackEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    void Halt()
    {
        this.generation++;
        this.clock.Reset();
        var current = this.playback;
        this.playback = null;
        if (current != null)
            _ = current.StopAsync();
    }

    public void Dispose()
    {
        this.disposed = true;
        this.Halt();
    }
}
