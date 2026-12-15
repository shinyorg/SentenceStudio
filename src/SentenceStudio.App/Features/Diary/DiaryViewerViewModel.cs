using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Settings;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Diary;

/// <summary>The original DiaryViewer page (/diary/{Id}): one entry and its AI feedback.</summary>
[ShellMap<DiaryViewerPage>("DiaryViewer")]
public partial class DiaryViewerViewModel(
    DiaryEntryRepository diaryRepo,
    DiaryService diaryAi,
    ISettingsService settings,
    INavigator navigator,
    IToaster toaster,
    ILogger<DiaryViewerViewModel> logger
) : ObservableObject, IPageLifecycleAware, IQueryAttributable
{

    /// <summary>The entry id (the original's route parameter {Id}).</summary>
    [ShellProperty(required: false)]
    public string Id { get; set; } = "";

    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial string Title { get; set; } = LocalizationManager.Strings.Activity_Diary;
    [ObservableProperty] public partial string? PromptText { get; set; }
    [ObservableProperty] public partial string? PromptHint { get; set; }
    [ObservableProperty] public partial bool HasPrompt { get; set; }
    [ObservableProperty] public partial bool HasPromptHint { get; set; }
    [ObservableProperty] public partial string Date { get; set; } = "";
    [ObservableProperty] public partial string WordCount { get; set; } = "";
    [ObservableProperty] public partial string Content { get; set; } = "";
    [ObservableProperty] public partial bool HasFeedback { get; set; }
    [ObservableProperty] public partial string? Recommended { get; set; }
    [ObservableProperty] public partial string? Notes { get; set; }
    [ObservableProperty] public partial string? Strengths { get; set; }
    [ObservableProperty] public partial bool HasRecommended { get; set; }
    [ObservableProperty] public partial bool HasNotes { get; set; }
    [ObservableProperty] public partial bool HasStrengths { get; set; }
    [ObservableProperty] public partial bool ShowFeedbackHint { get; set; }
    [ObservableProperty] public partial bool AiMissing { get; set; }
    [ObservableProperty] public partial string FeedbackButtonText { get; set; } = LocalizationManager.Strings.Diary_GetFeedback;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadFeedbackCommand))]
    public partial bool IsLoadingFeedback { get; set; }

    DiaryEntry? entry;

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        var id = query
            .Where(x => String.Equals(x.Key, "id", StringComparison.OrdinalIgnoreCase) || String.Equals(x.Key, "entryId", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Value?.ToString())
            .FirstOrDefault(x => !String.IsNullOrWhiteSpace(x));
        if (id != null)
            this.Id = Uri.UnescapeDataString(id);
    }

    public async void OnAppearing()
    {
        if (this.entry is not null && this.entry.Id == this.Id)
            return;

        this.State = "Loading";
        try
        {
            this.entry = String.IsNullOrWhiteSpace(this.Id) ? null : await diaryRepo.GetByIdAsync(this.Id);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error loading diary entry {Id}", this.Id);
        }
        this.Apply();
        this.State = this.entry is null ? "NotFound" : "Content";
    }

    public void OnDisappearing() { }

    void Apply()
    {
        var e = this.entry;
        if (e is null)
        {
            this.Title = LocalizationManager.Strings.Activity_Diary;
            return;
        }
        this.Date = e.EntryDate.ToString("ddd, MMM d, yyyy", System.Globalization.CultureInfo.CurrentCulture);
        this.Title = this.Date;
        this.PromptText = e.PromptText;
        this.PromptHint = e.PromptHint;
        this.HasPrompt = !String.IsNullOrWhiteSpace(e.PromptText);
        this.HasPromptHint = !String.IsNullOrWhiteSpace(e.PromptHint);
        this.WordCount = LocalizationManager.Strings.Diary_WordCountFormat(e.WordCount);
        this.Content = e.Content ?? "";
        this.HasFeedback = e.HasFeedback;
        this.Recommended = e.FeedbackRecommended;
        this.Notes = e.FeedbackNotes;
        this.Strengths = e.FeedbackStrengths;
        this.HasRecommended = e.HasFeedback && !String.IsNullOrWhiteSpace(e.FeedbackRecommended);
        this.HasNotes = e.HasFeedback && !String.IsNullOrWhiteSpace(e.FeedbackNotes);
        this.HasStrengths = e.HasFeedback && !String.IsNullOrWhiteSpace(e.FeedbackStrengths);
        this.FeedbackButtonText = e.HasFeedback ? LocalizationManager.Strings.Diary_Regenerate : LocalizationManager.Strings.Diary_GetFeedback;
        this.ShowFeedbackHint = !e.HasFeedback && !this.IsLoadingFeedback && !this.AiMissing;
    }

    bool CanLoadFeedback() => !this.IsLoadingFeedback;

    [RelayCommand(CanExecute = nameof(CanLoadFeedback))]
    async Task LoadFeedback()
    {
        var e = this.entry;
        if (e is null || String.IsNullOrWhiteSpace(e.Content))
            return;

        await settings.EnsureLoaded();
        this.AiMissing = !settings.Current.HasAi;
        if (this.AiMissing)
        {
            this.Apply();
            return;
        }

        this.IsLoadingFeedback = true;
        this.FeedbackButtonText = LocalizationManager.Strings.Diary_Analyzing;
        this.ShowFeedbackHint = false;
        try
        {
            var result = await diaryAi.GetFeedbackAsync(e.Content, e.PromptText, e.Language);
            if (result is null)
            {
                await toaster.WarningAsync(LocalizationManager.Strings.Diary_FeedbackFailed);
            }
            else
            {
                var saved = await diaryRepo.SaveFeedbackAsync(e.Id, result.Recommended, result.Notes, result.Strengths);
                if (saved is null)
                {
                    logger.LogWarning("Diary feedback was not saved for entry {Id}", e.Id);
                    await toaster.DangerAsync(LocalizationManager.Strings.Diary_FeedbackFailed);
                }
                else
                {
                    this.entry = saved;
                }
            }
        }
        catch (AiNotConfiguredException)
        {
            this.AiMissing = true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Diary feedback failed");
            await toaster.DangerAsync(LocalizationManager.Strings.Diary_FeedbackFailed);
        }
        this.IsLoadingFeedback = false;
        this.Apply();
    }

    [RelayCommand]
    Task Back() => navigator.GoBack();
}
