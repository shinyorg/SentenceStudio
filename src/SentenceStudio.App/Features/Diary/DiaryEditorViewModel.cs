using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Fonts;
using SentenceStudio.Settings;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Diary;

/// <summary>The original DiaryEditor page (/diary/today): today's entry, a writing prompt, stars and autosave.</summary>
[ShellMap<DiaryEditorPage>("DiaryEditor")]
public partial class DiaryEditorViewModel(
    DiaryEntryRepository diaryRepo,
    DiaryService diaryAi,
    UserProfileRepository userProfileRepo,
    IPreferencesService preferences,
    ISettingsService settings,
    INavigator navigator,
    IToaster toaster,
    ILogger<DiaryEditorViewModel> logger
) : ObservableObject, IPageLifecycleAware, IDisposable
{
    const int MinFontSize = 12;
    const int MaxFontSize = 32;
    const int DefaultFontSize = 16;
    const string FontSizePrefKey = "diary_editor_font_size";
    const string PromptCollapsedPrefKey = "diary_prompt_collapsed";

    // Angry Birds-style star thresholds (goal = 200 words): 50 = 1, 101 = 2, 151 = 3
    const int Star1Threshold = 50;
    const int Star2Threshold = 101;
    const int Star3Threshold = 151;

    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial string Content { get; set; } = "";
    [ObservableProperty] public partial string? PromptText { get; set; }
    [ObservableProperty] public partial string? PromptHint { get; set; }
    [ObservableProperty] public partial bool HasPrompt { get; set; }
    [ObservableProperty] public partial bool HasPromptHint { get; set; }
    [ObservableProperty] public partial string WordCountText { get; set; } = "";
    [ObservableProperty] public partial Color? Star1Color { get; set; }
    [ObservableProperty] public partial Color? Star2Color { get; set; }
    [ObservableProperty] public partial Color? Star3Color { get; set; }
    [ObservableProperty] public partial string SaveStatusText { get; set; } = "";
    [ObservableProperty] public partial bool IsSaved { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PromptChevron), nameof(IsPromptExpanded), nameof(ShowCollapsedPrompt))]
    public partial bool IsPromptCollapsed { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FontSizeText))]
    [NotifyCanExecuteChangedFor(nameof(IncreaseFontSizeCommand), nameof(DecreaseFontSizeCommand))]
    public partial int EditorFontSize { get; set; } = DefaultFontSize;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshPromptCommand))]
    public partial bool IsLoadingPrompt { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool IsSaving { get; set; }

    public string PromptChevron => this.IsPromptCollapsed ? MaterialSymbolsFont.Chevron_right : MaterialSymbolsFont.Expand_more;
    public bool IsPromptExpanded => !this.IsPromptCollapsed;
    public bool ShowCollapsedPrompt => this.IsPromptCollapsed && this.HasPrompt;
    public string FontSizeText => $"{this.EditorFontSize}px";
    public string StarGlyph => MaterialSymbolsFont.Star;

    DiaryEntry entry = new() { WordGoal = 200 };
    string targetLanguage = "Korean";
    string nativeLanguage = "English";
    string lastSavedContent = "";
    bool loaded;
    bool applying;
    CancellationTokenSource? autosave;

    public async void OnAppearing()
    {
        if (this.loaded)
            return;

        this.EditorFontSize = Math.Clamp(preferences.Get(FontSizePrefKey, DefaultFontSize), MinFontSize, MaxFontSize);
        this.IsPromptCollapsed = preferences.Get(PromptCollapsedPrefKey, false);

        try
        {
            var profile = await userProfileRepo.GetAsync();
            this.targetLanguage = profile?.TargetLanguage ?? "Korean";
            this.nativeLanguage = profile?.NativeLanguage ?? "English";

            var today = DiaryEntryRepository.NormalizeEntryDate(DateTime.UtcNow);
            var existing = await diaryRepo.GetByDateAsync(today, this.targetLanguage);
            this.entry = existing ?? new DiaryEntry
            {
                EntryDate = today,
                Language = this.targetLanguage,
                WordGoal = 200,
                Content = string.Empty
            };
            this.lastSavedContent = this.entry.Content ?? "";
            this.ApplyEntry();
            this.loaded = true;
            this.State = "Content";

            if (existing is null)
                await this.RefreshPrompt();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to open today's diary entry");
            this.State = "Content";
        }
    }

    public async void OnDisappearing()
    {
        // the original saved on Back and on dispose
        this.autosave?.Cancel();
        try
        {
            await this.SaveNow(silent: true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The diary's last save on leaving the editor failed.");
        }
    }

    public void Dispose()
    {
        this.autosave?.Cancel();
        this.autosave?.Dispose();
    }

    void ApplyEntry()
    {
        this.applying = true;
        this.Content = this.entry.Content ?? "";
        this.applying = false;
        this.PromptText = this.entry.PromptText;
        this.PromptHint = this.entry.PromptHint;
        this.HasPrompt = !String.IsNullOrWhiteSpace(this.entry.PromptText);
        this.HasPromptHint = !String.IsNullOrWhiteSpace(this.entry.PromptHint);
        this.OnPropertyChanged(nameof(this.ShowCollapsedPrompt));
        this.UpdateWordCount();
    }

    partial void OnContentChanged(string value)
    {
        if (this.applying)
            return;

        this.entry.Content = value ?? "";
        this.UpdateWordCount();
        this.SaveStatusText = "";
        this.IsSaved = false;
        this.ScheduleAutosave();
    }

    async void ScheduleAutosave()
    {
        this.autosave?.Cancel();
        var cts = new CancellationTokenSource();
        this.autosave = cts;
        try
        {
            await Task.Delay(5000, cts.Token);
            await this.SaveNow(silent: true);
        }
        catch (OperationCanceledException)
        {
            // typed again before the timer ran out
        }
    }

    void UpdateWordCount()
    {
        var count = DiaryEntryRepository.CountWords(this.entry.Content);
        this.WordCountText = LocalizationManager.Strings.Diary_StarsFormat(count);
        var stars = count switch
        {
            >= Star3Threshold => 3,
            >= Star2Threshold => 2,
            >= Star1Threshold => 1,
            _ => 0
        };
        this.Star1Color = StarColor(stars >= 1);
        this.Star2Color = StarColor(stars >= 2);
        this.Star3Color = StarColor(stars >= 3);
    }

    static Color StarColor(bool on)
    {
        var key = on ? "Warning" : "Border";
        return Microsoft.Maui.Controls.Application.Current?.Resources.TryGetValue(key, out var value) == true && value is Color c ? c : Colors.Gray;
    }

    bool CanSave() => !this.IsSaving;

    [RelayCommand(CanExecute = nameof(CanSave))]
    Task Save() => this.SaveNow(silent: false);

    async Task SaveNow(bool silent)
    {
        if (!this.loaded)
            return;

        if ((this.entry.Content ?? "") == this.lastSavedContent && !String.IsNullOrEmpty(this.entry.Id))
        {
            if (!silent)
                this.MarkSaved();
            return;
        }
        // nothing typed into a new entry yet: nothing to keep
        if (String.IsNullOrEmpty(this.entry.Id) && String.IsNullOrWhiteSpace(this.entry.Content) && silent)
            return;

        this.IsSaving = true;
        this.SaveStatusText = LocalizationManager.Strings.Diary_Saving;
        try
        {
            this.entry = await diaryRepo.UpsertAsync(this.entry);
            this.lastSavedContent = this.entry.Content ?? "";
            this.MarkSaved();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save diary entry");
            this.SaveStatusText = "";
            await toaster.DangerAsync(LocalizationManager.Strings.Diary_SaveFailed);
        }
        this.IsSaving = false;
    }

    void MarkSaved()
    {
        this.SaveStatusText = LocalizationManager.Strings.Diary_Saved;
        this.IsSaved = true;
    }

    bool CanRefreshPrompt() => !this.IsLoadingPrompt;

    [RelayCommand(CanExecute = nameof(CanRefreshPrompt))]
    async Task RefreshPrompt()
    {
        await settings.EnsureLoaded();
        if (!settings.Current.HasAi)
        {
            await this.ShowAiNotConfigured();
            return;
        }

        this.IsLoadingPrompt = true;
        try
        {
            var result = await diaryAi.GeneratePromptAsync(this.targetLanguage, this.nativeLanguage);
            if (result is null)
            {
                await toaster.WarningAsync(LocalizationManager.Strings.Diary_PromptFailed);
            }
            else
            {
                this.entry.PromptText = result.Prompt;
                this.entry.PromptHint = result.Hint;
                if (!String.IsNullOrEmpty(this.entry.Id))
                {
                    this.entry = await diaryRepo.UpsertAsync(this.entry);
                    this.lastSavedContent = this.entry.Content ?? "";
                }
                this.ApplyEntry();
            }
        }
        catch (AiNotConfiguredException)
        {
            await this.ShowAiNotConfigured();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to generate diary prompt");
            await toaster.DangerAsync(LocalizationManager.Strings.Diary_PromptFailed);
        }
        this.IsLoadingPrompt = false;
    }

    async Task ShowAiNotConfigured()
    {
        var result = await toaster.SnackbarAsync(new AiNotConfiguredException().Message, LocalizationManager.Strings.Nav_Settings);
        if (result == SnackbarResult.ActionInvoked)
            await navigator.NavigateTo("//Settings");
    }

    [RelayCommand]
    void TogglePrompt()
    {
        this.IsPromptCollapsed = !this.IsPromptCollapsed;
        preferences.Set(PromptCollapsedPrefKey, this.IsPromptCollapsed);
    }

    bool CanIncrease() => this.EditorFontSize < MaxFontSize;
    bool CanDecrease() => this.EditorFontSize > MinFontSize;

    [RelayCommand(CanExecute = nameof(CanIncrease))]
    void IncreaseFontSize()
    {
        this.EditorFontSize = Math.Min(MaxFontSize, this.EditorFontSize + 2);
        preferences.Set(FontSizePrefKey, this.EditorFontSize);
    }

    [RelayCommand(CanExecute = nameof(CanDecrease))]
    void DecreaseFontSize()
    {
        this.EditorFontSize = Math.Max(MinFontSize, this.EditorFontSize - 2);
        preferences.Set(FontSizePrefKey, this.EditorFontSize);
    }
}
