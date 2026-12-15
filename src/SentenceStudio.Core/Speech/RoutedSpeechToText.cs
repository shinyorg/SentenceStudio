using Microsoft.Extensions.DependencyInjection;
using SentenceStudio.Settings;
using Shiny;
using Shiny.Speech;

namespace SentenceStudio.Speech;

/// <summary>The app's <see cref="ISpeechToTextService"/>: forwards to the engine picked in Settings.</summary>
public class RoutedSpeechToText : ISpeechToTextService
{
    readonly IServiceProvider services;
    readonly ISettingsService settings;
    ISpeechToTextService? current;

    public RoutedSpeechToText(IServiceProvider services, ISettingsService settings, SpeechKeys keys)
    {
        this.services = services;
        this.settings = settings;
        settings.Changed += (_, s) =>
        {
            keys.Apply(s);
            this.Select(s.SpeechToText);
        };
        keys.Apply(settings.Current);
    }

    public SpeechEngine Engine { get; private set; } = SpeechEngine.Native;

    ISpeechToTextService Current
    {
        get
        {
            if (this.current == null)
                this.Select(this.settings.Current.SpeechToText);
            return this.current ?? throw new InvalidOperationException("No speech to text engine is available on this device. Pick one in Settings.");
        }
    }

    // a head with no native engine (Linux has no OS voices) falls back to the first engine it registered
    ISpeechToTextService? FirstAvailable(out SpeechEngine engine)
    {
        var direction = typeof(ISpeechToTextService) == typeof(ISpeechToTextService) ? SpeechDirection.SpeechToText : SpeechDirection.TextToSpeech;
        var first = this.services.GetServices<SpeechEngineOption>().FirstOrDefault(x => x.Direction == direction);
        engine = first?.Engine ?? SpeechEngine.Native;
        return first == null ? null : this.services.GetKeyedService<ISpeechToTextService>(first.Engine);
    }

    void Select(SpeechEngine engine)
    {
        var next = this.services.GetKeyedService<ISpeechToTextService>(engine)
                   ?? this.services.GetKeyedService<ISpeechToTextService>(SpeechEngine.Native)
                   ?? this.FirstAvailable(out engine);
        if (ReferenceEquals(next, this.current))
            return;

        if (this.current != null)
        {
            this.current.ResultReceived -= this.OnResult;
            this.current.KeywordHeard -= this.OnKeyword;
            this.current.Error -= this.OnError;
            this.current.InputLevelChanged -= this.OnLevel;
            if (this.current.IsListening)
                _ = this.current.Stop();
        }
        this.current = next;
        this.Engine = next == null ? SpeechEngine.Native : engine;
        if (next != null)
        {
            next.ResultReceived += this.OnResult;
            next.KeywordHeard += this.OnKeyword;
            next.Error += this.OnError;
            next.InputLevelChanged += this.OnLevel;
        }
    }

    void OnResult(object? sender, SpeechRecognitionResult e) => this.ResultReceived?.Invoke(this, e);
    void OnKeyword(object? sender, string e) => this.KeywordHeard?.Invoke(this, e);
    void OnError(object? sender, SpeechRecognitionError e) => this.Error?.Invoke(this, e);
    void OnLevel(object? sender, double e) => this.InputLevelChanged?.Invoke(this, e);

    public bool IsSupported => this.current?.IsSupported ?? this.services.GetKeyedService<ISpeechToTextService>(this.settings.Current.SpeechToText) != null;
    public bool IsListening => this.current?.IsListening ?? false;
    public bool IsInputAnalysisSupported => this.Current.IsInputAnalysisSupported;
    public Task<AccessState> RequestAccess() => this.Current.RequestAccess();
    public Task Start(SpeechRecognitionOptions? options = null) => this.Current.Start(options);
    public Task Stop() => this.current?.Stop() ?? Task.CompletedTask;

    public event EventHandler<SpeechRecognitionResult>? ResultReceived;
    public event EventHandler<string>? KeywordHeard;
    public event EventHandler<SpeechRecognitionError>? Error;
    public event EventHandler<double>? InputLevelChanged;
}
