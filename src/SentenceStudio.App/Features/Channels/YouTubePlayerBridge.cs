using System.Globalization;
using Microsoft.Maui.Platform.Skia;

namespace SentenceStudio.Features.Channels;

/// <summary>What the player reports on a poll.</summary>
public readonly record struct VideoPlayerState(bool IsReady, double Position, bool IsPlaying, double Rate, string? Error)
{
    public static readonly VideoPlayerState Loading = new(false, 0, false, 1, null);
}

/// <summary>The video player as the view model drives it: script calls into the page's YouTube player.</summary>
public interface IVideoPlayerControl
{
    /// <summary>The host shows a real web view that runs script (false on the heads that show a placeholder).</summary>
    bool CanControl { get; }

    Task<VideoPlayerState> GetStateAsync();
    Task PlayAsync();
    Task PauseAsync();
    Task SeekAsync(double seconds);
    Task SetRateAsync(double rate);
}

/// <summary>
/// The official YouTube player (IFrame Player API, <c>enablejsapi</c>) in a <see cref="WebView"/>: the page loads
/// YouTubePlayer.html for the video and talks to it with <see cref="WebView.EvaluateJavaScriptAsync"/>.
/// No stream URLs: YouTube's own player plays the video.
/// </summary>
public sealed class YouTubePlayerBridge(WebView webView) : IVideoPlayerControl
{
    // An https origin for the page: YouTube's embed needs a referrer, which a file:// or about: page doesn't send.
    const string PageOrigin = "https://sentencestudio.local/";

    static string? template;

    /// <summary>The player page for a video, as HTML with an https base URL.</summary>
    public static HtmlWebViewSource CreateSource(string videoId)
    {
        template ??= ReadTemplate();
        var safeId = new string(videoId.Where(c => Char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
        return new HtmlWebViewSource { Html = template.Replace("__VIDEO_ID__", safeId), BaseUrl = PageOrigin };
    }

    static string ReadTemplate()
    {
        using var stream = typeof(YouTubePlayerBridge).Assembly.GetManifestResourceStream("SentenceStudio.YouTubePlayer.html")
            ?? throw new InvalidOperationException("YouTubePlayer.html is not embedded");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public bool CanControl => webView.Handler?.PlatformView is SkiaNativeViewHost { Native: ISkiaWebView };

    public async Task<VideoPlayerState> GetStateAsync()
    {
        var raw = await this.Eval("typeof ssState === 'function' ? ssState() : 'loading'");
        return Parse(raw);
    }

    /// <summary>Reads ssState()'s "time|state|rate" / "error:code" / "loading" text.</summary>
    public static VideoPlayerState Parse(string? raw)
    {
        var text = raw?.Trim().Trim('"') ?? "";
        if (text.StartsWith("error:", StringComparison.Ordinal))
            return VideoPlayerState.Loading with { Error = text[6..] };

        var parts = text.Split('|');
        if (parts.Length < 3)
            return VideoPlayerState.Loading;

        double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var position);
        double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var rate);
        // 1 playing, 3 buffering (still "playing" for the line display)
        var playing = parts[1] == "1" || parts[1] == "3";
        return new VideoPlayerState(true, position, playing, rate <= 0 ? 1 : rate, null);
    }

    public Task PlayAsync() => this.Eval("ssPlay()");

    public Task PauseAsync() => this.Eval("ssPause()");

    public Task SeekAsync(double seconds) => this.Eval($"ssSeek({Math.Max(0, seconds).ToString("0.00", CultureInfo.InvariantCulture)})");

    public Task SetRateAsync(double rate) => this.Eval($"ssRate({rate.ToString("0.00", CultureInfo.InvariantCulture)})");

    async Task<string?> Eval(string script)
    {
        if (!this.CanControl)
            return null;
        try
        {
            return await webView.EvaluateJavaScriptAsync(script);
        }
        catch (Exception)
        {
            // a page still loading (or gone) answers nothing; the next poll asks again
            return null;
        }
    }
}
