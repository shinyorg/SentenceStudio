using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Contracts.Theme;
using SentenceStudio.Features.Feedback;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Settings;

/// <summary>A theme swatch: the theme's name and its primary, accent and surface colours in the current mode.</summary>
public partial class ThemeSwatch(ThemeDescriptor descriptor) : ObservableObject
{
    public ThemeDescriptor Descriptor { get; } = descriptor;
    public string Id => this.Descriptor.Id;
    public string Name => LocalizationManager.Instance.GetString(this.Descriptor.LocalizationKey);

    [ObservableProperty] public partial Color Primary { get; set; } = Colors.Gray;
    [ObservableProperty] public partial Color Accent { get; set; } = Colors.Gray;
    [ObservableProperty] public partial Color Surface { get; set; } = Colors.White;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StrokeThickness))]
    public partial bool IsSelected { get; set; }

    public double StrokeThickness => this.IsSelected ? 3 : 1;

    public void ShowMode(bool dark)
    {
        var palette = this.Descriptor.PaletteFor(dark ? ThemeMode.Dark : ThemeMode.Light);
        this.Primary = Color.FromArgb(palette.Primary.Hex);
        this.Accent = Color.FromArgb(palette.Accent.Hex);
        this.Surface = Color.FromArgb(palette.Surface.Hex);
    }
}

/// <summary>A voice for the voice &amp; quiz language.</summary>
public record LanguageVoice(string Id, string Name)
{
    public override string ToString() => this.Name;
}

/// <summary>
/// The original Settings page's sections, merged into the app settings page as its <c>Prefs</c>: appearance
/// (ThemeService), voice &amp; quiz preferences, learning mode, data management and about. Like the original, every
/// control stores its value as it changes; Save Preferences writes them all again and confirms.
/// </summary>
/// <remarks>
/// A separate object rather than a second partial file of <see cref="AppSettingsViewModel"/>: Shiny Shell's source
/// generator emits a view model's route once per partial declaration, which fails the build with duplicates.
/// </remarks>
public partial class AppPreferencesSection(
    SentenceStudio.Settings.ISettingsService settings,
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
    ILogger logger,
    Action<string> themeChanged
) : ObservableObject
{
    public static IReadOnlyList<string> VoiceLanguages { get; } = ["Korean", "English", "French", "German", "Spanish"];
    static readonly string[] QuizDirections = ["TargetToNative", "NativeToTarget", "Mixed"];
    static readonly ThemeMode[] Modes = [ThemeMode.Light, ThemeMode.Dark, ThemeMode.System];

    bool loadingPreferences;

    public ObservableCollection<ThemeSwatch> ThemeSwatches { get; } = [];
    public ObservableCollection<LanguageVoice> LanguageVoices { get; } = [];

    // ---- appearance ----
    [ObservableProperty] public partial int ThemeModeIndex { get; set; } = 1;
    [ObservableProperty] public partial double FontScale { get; set; } = AppearanceSelection.DefaultFontScale;
    [ObservableProperty] public partial string TextSizeLabel { get; set; } = "";

    // ---- voice & quiz ----
    [ObservableProperty] public partial string? VoiceLanguage { get; set; } = "Korean";
    [ObservableProperty] public partial LanguageVoice? LanguageVoice { get; set; }
    [ObservableProperty] public partial bool IsLoadingLanguageVoices { get; set; }
    [ObservableProperty] public partial int QuizDirectionIndex { get; set; }
    [ObservableProperty] public partial bool QuizAutoplay { get; set; }
    [ObservableProperty] public partial bool QuizShowMnemonic { get; set; }
    [ObservableProperty] public partial bool QuizHideChoices { get; set; }
    [ObservableProperty] public partial bool QuizUseTextPrompt { get; set; } = true;
    [ObservableProperty] public partial bool QuizUseAudioPrompt { get; set; } = true;
    [ObservableProperty] public partial bool QuizUsePhotoPrompt { get; set; }
    [ObservableProperty] public partial double QuizAutoAdvanceSeconds { get; set; } = 3.0;
    [ObservableProperty] public partial string AutoAdvanceLabel { get; set; } = "";

    // ---- learning mode ----
    [ObservableProperty] public partial object? LearningModeValue { get; set; } = LearningMode.LearnerLed;
    public LearningMode LearnerLed => LearningMode.LearnerLed;
    public LearningMode PracticeLed => LearningMode.PracticeLed;

    // ---- data management ----
    [ObservableProperty] public partial bool IsHarvesting { get; set; }
    [ObservableProperty] public partial string HarvestProgressText { get; set; } = "";

    // ---- about ----
    public string VersionText => LocalizationManager.Strings.Settings_VersionLabelFormat(AppInfoText.Version);

    string ActiveUserId => preferences.Get(UserProfileRepository.ActiveProfileIdKey, string.Empty) ?? string.Empty;

    public async Task LoadAppPreferences()
    {
        this.loadingPreferences = true;
        try
        {
            await themeService.EnsureLoadedAsync();
            // the app applies AppSettings.Theme, so that (not the theme service's own default) says which mode is showing
            await settings.EnsureLoaded();
            this.ThemeModeIndex = settings.Current.Theme switch
            {
                "Light" => 0,
                "Dark" => 1,
                _ => 2
            };
            this.FontScale = themeService.FontScale;
            this.UpdateTextSizeLabel();
            this.BuildSwatches();

            this.QuizDirectionIndex = Math.Max(0, Array.IndexOf(QuizDirections, quizPrefs.DisplayDirection));
            this.QuizAutoplay = quizPrefs.AutoPlayVocabAudio;
            this.QuizShowMnemonic = quizPrefs.ShowMnemonicImage;
            this.QuizHideChoices = quizPrefs.HideChoicesUntilRevealed;
            this.QuizUseTextPrompt = quizPrefs.UseTextPrompt;
            this.QuizUseAudioPrompt = quizPrefs.UseAudioPrompt;
            this.QuizUsePhotoPrompt = quizPrefs.UsePhotoPrompt;
            this.QuizAutoAdvanceSeconds = quizPrefs.AutoAdvanceDuration / 1000.0;
            this.UpdateAutoAdvanceLabel();

            var profile = await profileRepo.GetAsync();
            this.LearningModeValue = profile?.LearningMode ?? LearningMode.LearnerLed;

            this.VoiceLanguage = "Korean";
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Loading the app preferences failed");
        }
        finally
        {
            this.loadingPreferences = false;
        }
        await this.LoadLanguageVoicesAsync();
    }

    // ---- appearance ----

    void BuildSwatches()
    {
        var dark = this.IsDarkNow();
        if (this.ThemeSwatches.Count == 0)
        {
            foreach (var descriptor in ThemeCatalog.All)
                this.ThemeSwatches.Add(new ThemeSwatch(descriptor));
        }
        foreach (var swatch in this.ThemeSwatches)
        {
            swatch.ShowMode(dark);
            swatch.IsSelected = swatch.Id == themeService.CurrentTheme;
        }
    }

    bool IsDarkNow()
    {
        var mode = Modes[Math.Clamp(this.ThemeModeIndex, 0, Modes.Length - 1)];
        var systemDark = Microsoft.Maui.Controls.Application.Current?.PlatformAppTheme == Microsoft.Maui.ApplicationModel.AppTheme.Dark;
        return mode.ResolveEffective(systemDark) == ThemeMode.Dark;
    }

    [RelayCommand]
    async Task SelectTheme(ThemeSwatch swatch)
    {
        // the theme only: mode and text size ride along
        await themeService.SetThemeAsync(swatch.Id);
        this.BuildSwatches();
    }

    partial void OnThemeModeIndexChanged(int value)
    {
        if (this.loadingPreferences)
            return;

        _ = this.ApplyModeAsync(Modes[Math.Clamp(value, 0, Modes.Length - 1)]);
    }

    async Task ApplyModeAsync(ThemeMode mode)
    {
        try
        {
            await themeService.SetModeAsync(mode);

            // the app applies AppSettings.Theme at startup, so it is kept in step
            var theme = mode switch
            {
                ThemeMode.Light => "Light",
                ThemeMode.Dark => "Dark",
                _ => "System"
            };
            themeChanged(theme);
            var current = settings.Current;
            current.Theme = theme;
            await settings.Save(current);
            AppTheme.Apply(theme);
            this.BuildSwatches();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Changing the theme mode failed");
        }
    }

    partial void OnFontScaleChanged(double value)
    {
        this.UpdateTextSizeLabel();
        if (this.loadingPreferences)
            return;

        // NaN and the infinities would throw in the setter; the slider's range keeps the rest valid
        var scale = Math.Round(value / 0.05) * 0.05;
        if (Double.IsFinite(scale) && AppearanceSelection.IsValidFontScale(scale))
            _ = themeService.SetFontScaleAsync(scale).AsTask();
    }

    void UpdateTextSizeLabel()
        => this.TextSizeLabel = LocalizationManager.Strings.Settings_TextSizeLabelFormat((int)Math.Round(this.FontScale * 100));

    // ---- voice & quiz ----

    partial void OnVoiceLanguageChanged(string? value)
    {
        if (this.loadingPreferences)
            return;

        // this language's own stored voice, not the previous language's selection
        _ = this.LoadLanguageVoicesAsync();
    }

    async Task LoadLanguageVoicesAsync()
    {
        var language = this.VoiceLanguage ?? "Korean";
        this.IsLoadingLanguageVoices = true;
        var wasLoading = this.loadingPreferences;
        this.loadingPreferences = true;
        try
        {
            var stored = voicePrefs.GetVoiceForLanguage(language) ?? "";
            var voices = await voiceDiscovery.GetVoicesForLanguageAsync(language);
            this.LanguageVoices.Clear();
            foreach (var v in voices)
                this.LanguageVoices.Add(new LanguageVoice(v.VoiceId, v.Name));

            this.LanguageVoice = this.LanguageVoices.FirstOrDefault(v => v.Id == stored) ?? this.LanguageVoices.FirstOrDefault();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The voices for {Language} could not be loaded.", language);
        }
        finally
        {
            this.loadingPreferences = wasLoading;
            this.IsLoadingLanguageVoices = false;
        }
    }

    partial void OnLanguageVoiceChanged(LanguageVoice? value)
    {
        if (!this.loadingPreferences && value is not null)
            voicePrefs.SetVoiceForLanguage(this.VoiceLanguage ?? "Korean", value.Id);
    }

    partial void OnQuizDirectionIndexChanged(int value)
    {
        if (!this.loadingPreferences)
            quizPrefs.DisplayDirection = QuizDirections[Math.Clamp(value, 0, QuizDirections.Length - 1)];
    }

    partial void OnQuizAutoplayChanged(bool value)
    {
        if (!this.loadingPreferences)
            quizPrefs.AutoPlayVocabAudio = value;
    }

    partial void OnQuizShowMnemonicChanged(bool value)
    {
        if (!this.loadingPreferences)
            quizPrefs.ShowMnemonicImage = value;
    }

    partial void OnQuizHideChoicesChanged(bool value)
    {
        if (!this.loadingPreferences)
            quizPrefs.HideChoicesUntilRevealed = value;
    }

    partial void OnQuizUseTextPromptChanged(bool value) => this.StoreModalities();
    partial void OnQuizUseAudioPromptChanged(bool value) => this.StoreModalities();
    partial void OnQuizUsePhotoPromptChanged(bool value) => this.StoreModalities();

    // a quiz needs at least one way to show its prompt: with all three off, text goes back on
    void StoreModalities()
    {
        if (this.loadingPreferences)
            return;

        if (!this.QuizUseTextPrompt && !this.QuizUseAudioPrompt && !this.QuizUsePhotoPrompt)
        {
            this.QuizUseTextPrompt = true;
            _ = toaster.InfoAsync(LocalizationManager.Strings.Settings_ModalityRequired);
            return;
        }

        quizPrefs.UseTextPrompt = this.QuizUseTextPrompt;
        quizPrefs.UseAudioPrompt = this.QuizUseAudioPrompt;
        quizPrefs.UsePhotoPrompt = this.QuizUsePhotoPrompt;
    }

    partial void OnQuizAutoAdvanceSecondsChanged(double value)
    {
        this.UpdateAutoAdvanceLabel();
        if (!this.loadingPreferences)
            quizPrefs.AutoAdvanceDuration = (int)(Math.Round(value * 2) / 2 * 1000);
    }

    void UpdateAutoAdvanceLabel()
        => this.AutoAdvanceLabel = LocalizationManager.Strings.Settings_AutoAdvanceDurationLabelFormat(Math.Round(this.QuizAutoAdvanceSeconds * 2) / 2);

    [RelayCommand]
    async Task SaveQuizPreferences()
    {
        this.StoreModalities();
        quizPrefs.DisplayDirection = QuizDirections[Math.Clamp(this.QuizDirectionIndex, 0, QuizDirections.Length - 1)];
        quizPrefs.AutoPlayVocabAudio = this.QuizAutoplay;
        quizPrefs.ShowMnemonicImage = this.QuizShowMnemonic;
        quizPrefs.HideChoicesUntilRevealed = this.QuizHideChoices;
        quizPrefs.AutoAdvanceDuration = (int)(Math.Round(this.QuizAutoAdvanceSeconds * 2) / 2 * 1000);
        if (this.LanguageVoice is not null)
            voicePrefs.SetVoiceForLanguage(this.VoiceLanguage ?? "Korean", this.LanguageVoice.Id);

        await toaster.SuccessAsync(LocalizationManager.Strings.Settings_PreferencesSaved);
    }

    // ---- learning mode ----

    partial void OnLearningModeValueChanged(object? oldValue, object? newValue)
    {
        if (this.loadingPreferences || newValue is not LearningMode mode || Equals(oldValue, newValue))
            return;

        _ = this.SaveLearningModeAsync(mode, oldValue as LearningMode? ?? LearningMode.LearnerLed);
    }

    // saves the setting only: no word or mark is rewritten
    async Task SaveLearningModeAsync(LearningMode mode, LearningMode previous)
    {
        var saved = await profileRepo.SaveLearningModeAsync(this.ActiveUserId, mode);
        if (saved)
        {
            // the dashboard's Known, Learning and Review counts follow the mode
            progressCache.InvalidateVocabSummary();
            return;
        }

        this.loadingPreferences = true;
        this.LearningModeValue = previous;
        this.loadingPreferences = false;
        await toaster.DangerAsync(LocalizationManager.Strings.LearningMode_SaveFailed);
    }

    // ---- data management ----

    [RelayCommand]
    async Task HarvestExampleSentences()
    {
        if (this.IsHarvesting)
            return;

        var loc = LocalizationManager.Strings;
        this.IsHarvesting = true;
        this.HarvestProgressText = "";
        try
        {
            var progress = new Progress<SentenceStudio.Services.TranscriptSentenceHarvestProgress>(report =>
                this.HarvestProgressText = loc.Settings_HarvestSentencesProgressFormat(report.ResourceIndex, report.TotalResources));

            var summary = await harvestService.HarvestForUserAsync(this.ActiveUserId, progress);
            await toaster.SuccessAsync(loc.Settings_HarvestSentencesSuccessFormat(
                summary.SentencesAdded,
                summary.SkippedDuplicate,
                summary.SkippedNoMatch));
        }
        catch (AiNotConfiguredException ex)
        {
            await toaster.WarningAsync(ex.Message);
        }
        catch (Exception ex)
        {
            await toaster.DangerAsync(loc.Settings_HarvestSentencesFailedFormat(ex.Message));
        }
        finally
        {
            this.IsHarvesting = false;
            this.HarvestProgressText = "";
        }
    }

    // ---- about ----

    [RelayCommand]
    Task OpenDiagnostics() => navigator.NavigateTo("Diagnostics");
}
