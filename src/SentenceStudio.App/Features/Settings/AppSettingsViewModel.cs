using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.AI;
using SentenceStudio.Settings;
using SentenceStudio.Speech;
using Shiny;
using Shiny.Speech;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Settings;

public record DisplayLanguage(string Code, string Name)
{
    public override string ToString() => this.Name;
}

public record VoiceChoice(VoiceInfo? Voice, string Name)
{
    public override string ToString() => this.Name;
}

/// <summary>
/// The app's own settings: AI and speech keys and engines, language and theme; and the original Settings page's
/// appearance, voice and quiz preferences, learning mode, data management and about (AppSettingsViewModel.Preferences.cs).
/// </summary>
[ShellMap<AppSettingsPage>("Settings", registerRoute: false)]
public partial class AppSettingsViewModel(
    ISettingsService settings,
    IEnumerable<SpeechEngineOption> engines,
    ITextToSpeechService tts,
    IChatClient chat,
    IToaster toaster,
    SentenceStudio.Services.ThemeService themeService,
    SpeechVoicePreferences voicePrefs,
    VocabularyQuizPreferences quizPrefs,
    SentenceStudio.Services.Speech.IVoiceDiscoveryService voiceDiscovery,
    ITranscriptSentenceHarvestService harvestService,
    UserProfileRepository profileRepo,
    SentenceStudio.Services.Progress.ProgressCacheService progressCache,
    SentenceStudio.Abstractions.IPreferencesService preferences,
    INavigator navigator,
    Microsoft.Extensions.Logging.ILogger<AppSettingsViewModel> logger
) : ObservableObject, IPageLifecycleAware
{
    /// <summary>The original Settings page's sections (appearance, voice &amp; quiz, learning mode, data, about).</summary>
    public AppPreferencesSection Prefs => this.prefs ??= new(
        settings, toaster, themeService, voicePrefs, quizPrefs, voiceDiscovery, harvestService,
        profileRepo, progressCache, preferences, navigator, logger, theme => this.Theme = theme);
    AppPreferencesSection? prefs;

    public IReadOnlyList<SpeechEngineOption> SttEngines { get; } = engines.Where(x => x.Direction == SpeechDirection.SpeechToText).ToList();
    public IReadOnlyList<SpeechEngineOption> TtsEngines { get; } = engines.Where(x => x.Direction == SpeechDirection.TextToSpeech).ToList();
    public IReadOnlyList<DisplayLanguage> DisplayLanguages { get; } = [new("en", "English"), new("ko", "한국어")];
    public IReadOnlyList<string> Themes { get; } = ["System", "Light", "Dark"];
    public ObservableCollection<VoiceChoice> Voices { get; } = [];

    [ObservableProperty] public partial string? OpenAiApiKey { get; set; }
    [ObservableProperty] public partial string? OpenAiEndpoint { get; set; }
    [ObservableProperty] public partial string FastModel { get; set; } = "";
    [ObservableProperty] public partial string ReasoningModel { get; set; } = "";
    [ObservableProperty] public partial string? AzureSpeechKey { get; set; }
    [ObservableProperty] public partial string? AzureSpeechRegion { get; set; }
    [ObservableProperty] public partial string? ElevenLabsApiKey { get; set; }
    [ObservableProperty] public partial string? TypecastApiKey { get; set; }
    [ObservableProperty] public partial string SpeechRate { get; set; } = "1.0";
    [ObservableProperty] public partial string Theme { get; set; } = "System";
    [ObservableProperty] public partial string AiStatus { get; set; } = "";
    [ObservableProperty] public partial string VoiceStatus { get; set; } = "";
    [ObservableProperty] public partial bool HasVoices { get; set; }
    [ObservableProperty] public partial VoiceChoice? SelectedVoice { get; set; }
    [ObservableProperty] public partial DisplayLanguage? SelectedDisplayLanguage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesAzure), nameof(UsesElevenLabs), nameof(UsesOpenAiSpeech))]
    public partial SpeechEngineOption? SelectedStt { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesAzure), nameof(UsesElevenLabs), nameof(UsesTypecast), nameof(UsesOpenAiSpeech))]
    public partial SpeechEngineOption? SelectedTts { get; set; }

    public bool UsesAzure => this.Uses(SpeechEngine.Azure);
    public bool UsesElevenLabs => this.Uses(SpeechEngine.ElevenLabs);
    public bool UsesTypecast => this.SelectedTts?.Engine == SpeechEngine.Typecast;
    public bool UsesOpenAiSpeech => this.Uses(SpeechEngine.OpenAI);
    bool Uses(SpeechEngine engine) => this.SelectedStt?.Engine == engine || this.SelectedTts?.Engine == engine;

    string? voiceId;

    public async void OnAppearing()
    {
        await settings.EnsureLoaded();
        var s = settings.Current;
        this.OpenAiApiKey = s.OpenAiApiKey;
        this.OpenAiEndpoint = s.OpenAiEndpoint;
        this.FastModel = s.FastModel;
        this.ReasoningModel = s.ReasoningModel;
        this.AzureSpeechKey = s.AzureSpeechKey;
        this.AzureSpeechRegion = s.AzureSpeechRegion;
        this.ElevenLabsApiKey = s.ElevenLabsApiKey;
        this.TypecastApiKey = s.TypecastApiKey;
        this.SpeechRate = s.SpeechRate.ToString("0.0#", CultureInfo.InvariantCulture);
        this.Theme = s.Theme;
        this.SelectedStt = this.SttEngines.FirstOrDefault(x => x.Engine == s.SpeechToText) ?? this.SttEngines.FirstOrDefault();
        this.SelectedTts = this.TtsEngines.FirstOrDefault(x => x.Engine == s.TextToSpeech) ?? this.TtsEngines.FirstOrDefault();
        this.SelectedDisplayLanguage = this.DisplayLanguages.FirstOrDefault(x => x.Code == s.DisplayLanguage) ?? this.DisplayLanguages[0];
        this.voiceId = s.TextToSpeech switch
        {
            SpeechEngine.ElevenLabs => s.ElevenLabsVoiceId,
            SpeechEngine.OpenAI => s.OpenAiVoice,
            SpeechEngine.Typecast => s.TypecastVoiceId,
            _ => s.NativeVoiceId
        };
        await this.LoadVoices();
        await this.Prefs.LoadAppPreferences();
    }

    public void OnDisappearing() { }

    async Task LoadVoices()
    {
        this.Voices.Clear();
        this.HasVoices = false;
        try
        {
            // voices come from the engine currently in effect, so save the engine choice first to see another's
            var voices = await tts.GetVoicesAsync();
            this.Voices.Add(new VoiceChoice(null, "Default"));
            var ordered = voices.OrderBy(x => x.Culture.Name).ThenBy(x => x.Name);
            foreach (var v in ordered)
                this.Voices.Add(new VoiceChoice(v, $"{v.Name} ({v.Culture.Name})"));

            this.SelectedVoice = this.Voices.FirstOrDefault(x => x.Voice?.Id == this.voiceId) ?? this.Voices[0];
            this.HasVoices = this.Voices.Count > 1;
        }
        catch (Exception ex)
        {
            this.VoiceStatus = ex.Message;
        }
    }

    AppSettings Build()
    {
        var s = settings.Current;
        var rate = double.TryParse(this.SpeechRate, NumberStyles.Float, CultureInfo.InvariantCulture, out var r) ? Math.Clamp(r, 0.25, 4.0) : 1.0;
        var updated = new AppSettings
        {
            OpenAiApiKey = Trim(this.OpenAiApiKey),
            OpenAiEndpoint = Trim(this.OpenAiEndpoint),
            FastModel = Trim(this.FastModel) ?? s.FastModel,
            ReasoningModel = Trim(this.ReasoningModel) ?? s.ReasoningModel,
            SpeechToText = this.SelectedStt?.Engine ?? s.SpeechToText,
            TextToSpeech = this.SelectedTts?.Engine ?? s.TextToSpeech,
            AzureSpeechKey = Trim(this.AzureSpeechKey),
            AzureSpeechRegion = Trim(this.AzureSpeechRegion),
            ElevenLabsApiKey = Trim(this.ElevenLabsApiKey),
            ElevenLabsVoiceId = s.ElevenLabsVoiceId,
            OpenAiVoice = s.OpenAiVoice,
            TypecastApiKey = Trim(this.TypecastApiKey),
            TypecastVoiceId = s.TypecastVoiceId,
            NativeVoiceId = s.NativeVoiceId,
            SpeechRate = rate,
            DisplayLanguage = this.SelectedDisplayLanguage?.Code,
            Theme = this.Theme,
            ShowQuizHints = s.ShowQuizHints
        };

        // the voice belongs to the engine it was picked from; only keep it if the engine didn't change
        var voice = this.SelectedVoice?.Voice?.Id;
        if (updated.TextToSpeech == s.TextToSpeech)
        {
            switch (updated.TextToSpeech)
            {
                case SpeechEngine.ElevenLabs: updated.ElevenLabsVoiceId = voice; break;
                case SpeechEngine.OpenAI: updated.OpenAiVoice = voice; break;
                case SpeechEngine.Typecast: updated.TypecastVoiceId = voice; break;
                default: updated.NativeVoiceId = voice; break;
            }
        }
        return updated;
    }

    static string? Trim(string? value) => String.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [RelayCommand]
    async Task Save()
    {
        var engineChanged = this.SelectedTts?.Engine != settings.Current.TextToSpeech;
        var updated = this.Build();
        await settings.Save(updated);

        var culture = new CultureInfo(updated.DisplayLanguage ?? "en");
        LocalizationManager.Instance.SetCulture(culture);
        AppTheme.Apply(updated.Theme);

        if (engineChanged)
            await this.LoadVoices();

        await toaster.ShowAsync(LocalizationManager.Strings.Settings_PreferencesSaved);
    }

    [RelayCommand]
    async Task TestVoice()
    {
        try
        {
            await settings.Save(this.Build());
            this.VoiceStatus = "Speaking…";
            var options = new Shiny.Speech.TextToSpeechOptions { Voice = this.SelectedVoice?.Voice };
            await tts.SpeakAsync("안녕하세요. Sentence Studio.", options);
            this.VoiceStatus = "OK";
        }
        catch (Exception ex)
        {
            this.VoiceStatus = ex.Message;
        }
    }

    [RelayCommand]
    async Task TestAi()
    {
        try
        {
            await settings.Save(this.Build());
            this.AiStatus = "Asking…";
            var response = await chat.GetResponseAsync("Reply with the single word: ready");
            this.AiStatus = response.Text.Trim();
        }
        catch (Exception ex)
        {
            this.AiStatus = ex.Message;
        }
    }
}
