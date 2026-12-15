using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SentenceStudio.Settings;
using Shiny.Speech;

namespace SentenceStudio.Speech;

/// <summary>The app's <see cref="ITextToSpeechService"/>: forwards to the engine picked in Settings.</summary>
public class RoutedTextToSpeech : ITextToSpeechService
{
    readonly IServiceProvider services;
    readonly ISettingsService settings;
    ITextToSpeechService? current;

    public RoutedTextToSpeech(IServiceProvider services, ISettingsService settings, SpeechKeys keys)
    {
        this.services = services;
        this.settings = settings;
        settings.Changed += (_, s) =>
        {
            keys.Apply(s);
            this.Select(s.TextToSpeech);
        };
        keys.Apply(settings.Current);
    }

    public SpeechEngine Engine { get; private set; } = SpeechEngine.Native;

    ITextToSpeechService Current
    {
        get
        {
            if (this.current == null)
                this.Select(this.settings.Current.TextToSpeech);
            return this.current ?? throw new InvalidOperationException("No text to speech engine is available on this device. Pick one in Settings.");
        }
    }

    // a head with no native engine (Linux has no OS voices) falls back to the first engine it registered
    ITextToSpeechService? FirstAvailable(out SpeechEngine engine)
    {
        var direction = typeof(ITextToSpeechService) == typeof(ISpeechToTextService) ? SpeechDirection.SpeechToText : SpeechDirection.TextToSpeech;
        var first = this.services.GetServices<SpeechEngineOption>().FirstOrDefault(x => x.Direction == direction);
        engine = first?.Engine ?? SpeechEngine.Native;
        return first == null ? null : this.services.GetKeyedService<ITextToSpeechService>(first.Engine);
    }

    void Select(SpeechEngine engine)
    {
        var next = this.services.GetKeyedService<ITextToSpeechService>(engine)
                   ?? this.services.GetKeyedService<ITextToSpeechService>(SpeechEngine.Native)
                   ?? this.FirstAvailable(out engine);
        if (ReferenceEquals(next, this.current))
            return;

        if (this.current != null)
        {
            this.current.AudioLevelChanged -= this.OnLevel;
            if (this.current.IsSpeaking)
                _ = this.current.StopAsync();
        }
        this.current = next;
        this.Engine = next == null ? SpeechEngine.Native : engine;
        if (next != null)
            next.AudioLevelChanged += this.OnLevel;
    }

    void OnLevel(object? sender, double e) => this.AudioLevelChanged?.Invoke(this, e);

    /// <summary>Applies the Settings voice and rate unless the caller chose its own.</summary>
    TextToSpeechOptions? WithDefaults(TextToSpeechOptions? options)
    {
        if (options != null)
            return options;
        return new TextToSpeechOptions { SpeechRate = (float)this.settings.Current.SpeechRate };
    }

    public bool IsSupported => this.current?.IsSupported ?? this.services.GetKeyedService<ITextToSpeechService>(this.settings.Current.TextToSpeech) != null;
    public bool IsSpeaking => this.current?.IsSpeaking ?? false;
    public bool CanSynthesizeToStream => this.Current.CanSynthesizeToStream;
    public bool IsPlayerAnalysisSupported => this.Current.IsPlayerAnalysisSupported;

    public Task<IReadOnlyList<VoiceInfo>> GetVoicesAsync(CultureInfo? culture = null, CancellationToken cancellationToken = default)
        => this.Current.GetVoicesAsync(culture, cancellationToken);

    public Task SpeakAsync(string text, TextToSpeechOptions? options = null, CancellationToken cancellationToken = default)
        => this.Current.SpeakAsync(text, this.WithDefaults(options), cancellationToken);

    public Task StopAsync() => this.current?.StopAsync() ?? Task.CompletedTask;

    public Task<Stream> SynthesizeToStreamAsync(string text, TextToSpeechOptions? options = null, CancellationToken cancellationToken = default)
        => this.Current.SynthesizeToStreamAsync(text, this.WithDefaults(options), cancellationToken);

    public event EventHandler<double>? AudioLevelChanged;
}
