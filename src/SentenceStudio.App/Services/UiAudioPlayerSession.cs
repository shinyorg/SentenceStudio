using SentenceStudio.Abstractions;

namespace SentenceStudio.Services;

/// <summary>Keeps the source stream alive for as long as its native player is in use.</summary>
public sealed class UiAudioPlayerSession : IDisposable
{
    IUiAudioPlayer? player;
    Stream? stream;

    public IUiAudioPlayer? Player => this.player;

    public IUiAudioPlayer CreatePlayer(IAudioPlayerFactory factory, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(stream);

        try
        {
            this.Stop();
            if (!factory.CanPlayLocally)
                throw new PlatformNotSupportedException("This host cannot play audio locally.");

            this.player = factory.CreatePlayer(stream)
                ?? throw new InvalidOperationException("A native audio player is unavailable.");
            this.stream = stream;
            return this.player;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public void Stop()
    {
        var current = this.player;
        var source = this.stream;
        this.player = null;
        this.stream = null;

        try
        {
            current?.Stop();
        }
        finally
        {
            try
            {
                current?.Dispose();
            }
            finally
            {
                source?.Dispose();
            }
        }
    }

    public void Dispose() => this.Stop();
}
