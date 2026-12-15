using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Services.Progress;
using SentenceStudio.Settings;
using Shiny;
using Shiny.Maui.Controls;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Activities.Language;

/// <summary>One clue the learner wrote for a word, and its grade once graded.</summary>
public partial class WordAssociationClue : ObservableObject
{
    public string Text { get; init; } = "";
    [ObservableProperty] public partial bool Graded { get; set; }
    [ObservableProperty] public partial bool Related { get; set; }
    [ObservableProperty] public partial bool IsCloze { get; set; }
    [ObservableProperty] public partial string? Explanation { get; set; }
    [ObservableProperty] public partial string? CorrectedText { get; set; }

    public bool IsPending => !this.Graded;
    public bool IsRelatedGrade => this.Graded && this.Related;
    public bool IsUnrelatedGrade => this.Graded && !this.Related;
    public bool ShowDouble => this.Graded && this.Related && this.IsCloze;
    public bool HasExplanation => this.Graded && !String.IsNullOrEmpty(this.Explanation);
    public bool HasCorrection => this.Graded && !String.IsNullOrEmpty(this.CorrectedText) && this.CorrectedText != this.Text;
    public string CorrectionText => LocalizationManager.Strings.WordAssoc_CorrectedFormat(this.CorrectedText);

    partial void OnGradedChanged(bool value) => this.Refresh();
    partial void OnRelatedChanged(bool value) => this.Refresh();
    partial void OnIsClozeChanged(bool value) => this.Refresh();
    partial void OnExplanationChanged(string? value) => this.Refresh();
    partial void OnCorrectedTextChanged(string? value) => this.Refresh();

    void Refresh()
    {
        this.OnPropertyChanged(nameof(this.IsPending));
        this.OnPropertyChanged(nameof(this.IsRelatedGrade));
        this.OnPropertyChanged(nameof(this.IsUnrelatedGrade));
        this.OnPropertyChanged(nameof(this.ShowDouble));
        this.OnPropertyChanged(nameof(this.HasExplanation));
        this.OnPropertyChanged(nameof(this.HasCorrection));
        this.OnPropertyChanged(nameof(this.CorrectionText));
    }
}

/// <summary>
/// The original Word Association page: for each word of a round, the learner writes related clues (words or
/// sentences), the AI grades them (1 point per related clue, 2 for a related sentence), and the round ends with a
/// score and a weekly / all-time high score check.
/// </summary>
[ShellMap<WordAssociationPage>("WordAssociation")]
public partial class WordAssociationViewModel(
    WordAssociationService wordAssociationService,
    UserActivityRepository activityRepo,
    VocabularyProgressService progressService,
    ProgressCacheService cacheService,
    ISettingsService settings,
    IPreferencesService preferences,
    IConfettiService confetti,
    INavigator navigator,
    IToaster toaster,
    ILogger<WordAssociationViewModel> logger
) : ObservableObject, IPageLifecycleAware, IQueryAttributable
{

    [ShellProperty(required: false)] public string? ResourceId { get; set; }
    [ShellProperty(required: false)] public string? ResourceIds { get; set; }
    [ShellProperty(required: false)] public string? SkillId { get; set; }

    /// <summary>Loading, NoAi, Empty, Content or Summary.</summary>
    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial IList<VocabularyWord> Words { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentWord), nameof(WordCounter), nameof(WordPosition), nameof(CanGoPrevious), nameof(IsLastWord), nameof(IsNotLastWord))]
    public partial int CurrentWordIndex { get; set; }

    [ObservableProperty] public partial ObservableCollection<WordAssociationClue> CurrentClues { get; set; } = [];
    [ObservableProperty] public partial string UserInput { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoPrevious), nameof(CanMoveOn), nameof(ShowHint))]
    public partial bool IsGrading { get; set; }

    [ObservableProperty] public partial bool HasPending { get; set; }
    [ObservableProperty] public partial bool HasGraded { get; set; }
    [ObservableProperty] public partial string WordScoreText { get; set; } = "";

    // round summary
    [ObservableProperty] public partial int TotalScore { get; set; }
    [ObservableProperty] public partial int TotalRelated { get; set; }
    [ObservableProperty] public partial int TotalNotRelated { get; set; }
    [ObservableProperty] public partial bool IsAllTimeHigh { get; set; }
    [ObservableProperty] public partial bool IsWeeklyHigh { get; set; }

    public VocabularyWord? CurrentWord => this.CurrentWordIndex < this.Words.Count ? this.Words[this.CurrentWordIndex] : null;
    public string WordCounter => LocalizationManager.Strings.WordAssoc_WordFormat(this.CurrentWordIndex + 1, this.Words.Count);
    public string WordPosition => $"{this.CurrentWordIndex + 1} / {this.Words.Count}";
    public bool CanGoPrevious => this.CurrentWordIndex > 0 && !this.IsGrading;
    public bool CanMoveOn => !this.IsGrading && !this.HasPending;
    public bool IsLastWord => this.CurrentWordIndex >= this.Words.Count - 1;
    public bool IsNotLastWord => !this.IsLastWord;
    public bool ShowHint => this.CurrentClues.Count == 0 && !this.IsGrading;

    readonly Dictionary<int, ObservableCollection<WordAssociationClue>> allClues = [];

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        this.ResourceId = QueryArgs.Text(query, nameof(this.ResourceId)) ?? this.ResourceId;
        this.ResourceIds = QueryArgs.Text(query, nameof(this.ResourceIds)) ?? this.ResourceIds;
        this.SkillId = QueryArgs.Text(query, nameof(this.SkillId)) ?? this.SkillId;
    }
    string owner = "";
    bool started;

    public async void OnAppearing()
    {
        if (this.started)
            return;
        this.started = true;
        await this.LoadWords();
    }

    public void OnDisappearing() { }

    async Task LoadWords()
    {
        this.State = "Loading";
        try
        {
            await settings.EnsureLoaded();
            if (!settings.Current.HasAi)
            {
                this.State = "NoAi";
                return;
            }

            this.owner = preferences.Get("active_profile_id", String.Empty);
            if (String.IsNullOrWhiteSpace(this.owner))
            {
                this.Words = [];
                _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
                this.State = "Empty";
                return;
            }

            var resourceIds = this.ResourceIds ?? this.ResourceId ?? "";
            var words = await wordAssociationService.GetRoundWordsAsync(this.owner, resourceIds, 5);
            this.allClues.Clear();
            for (var i = 0; i < words.Count; i++)
                this.allClues[i] = [];

            this.Words = words;
            if (words.Count == 0)
            {
                _ = toaster.WarningAsync(LocalizationManager.Strings.WordAssoc_NoResourceVocab);
                this.State = "Empty";
                return;
            }

            this.CurrentWordIndex = 0;
            this.ShowWord();
            this.State = "Content";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error loading vocabulary words");
            _ = toaster.DangerAsync(LocalizationManager.Strings.WordAssoc_LoadFailed);
            this.State = "Empty";
        }
    }

    void ShowWord()
    {
        if (!this.allClues.TryGetValue(this.CurrentWordIndex, out var clues))
        {
            clues = [];
            this.allClues[this.CurrentWordIndex] = clues;
        }
        this.CurrentClues = clues;
        this.RefreshClueState();
    }

    void RefreshClueState()
    {
        var graded = this.CurrentClues.Where(x => x.Graded).ToList();
        this.HasPending = this.CurrentClues.Any(x => !x.Graded);
        this.HasGraded = graded.Count > 0;
        var score = graded.Sum(x => x.Related ? (x.IsCloze ? 2 : 1) : 0);
        var max = graded.Sum(x => x.IsCloze ? 2 : 1);
        this.WordScoreText = LocalizationManager.Strings.WordAssoc_WordScoreFormat(score, max);
        this.OnPropertyChanged(nameof(this.CanMoveOn));
        this.OnPropertyChanged(nameof(this.ShowHint));
    }

    [RelayCommand]
    void AddClue()
    {
        if (String.IsNullOrWhiteSpace(this.UserInput) || this.IsGrading)
            return;

        this.CurrentClues.Add(new WordAssociationClue { Text = this.UserInput.Trim() });
        this.UserInput = "";
        this.RefreshClueState();
    }

    [RelayCommand]
    void RemoveClue(WordAssociationClue clue)
    {
        this.CurrentClues.Remove(clue);
        this.RefreshClueState();
    }

    [RelayCommand]
    async Task GradeCurrentWord()
    {
        if (this.IsGrading)
            return;
        var clues = this.CurrentClues.Where(x => !x.Graded).ToList();
        var word = this.CurrentWord;
        if (clues.Count == 0 || word is null)
            return;

        var userId = this.owner;
        if (!this.OwnerStillActive())
        {
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
            return;
        }

        this.IsGrading = true;
        try
        {
            var nativeLanguage = preferences.Get("native_language", "English");
            var targetLanguage = preferences.Get("target_language", "Korean");
            var clueTexts = clues.Select(x => x.Text).ToList();

            WordAssociationGradeResponse result;
            try
            {
                result = await wordAssociationService.GradeCluesAsync(word, clueTexts, nativeLanguage, targetLanguage);
            }
            catch (AiNotConfiguredException)
            {
                this.State = "NoAi";
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error grading clues");
                _ = toaster.DangerAsync(LocalizationManager.Strings.WordAssoc_GradeFailed);
                return;
            }

            if (!this.OwnerStillActive())
                return;

            // no verdicts is a failed grade, not a wrong answer: the clues stay pending
            var entries = result?.Entries ?? [];
            if (entries.Count == 0)
            {
                _ = toaster.DangerAsync(LocalizationManager.Strings.WordAssoc_GradeFailed);
                return;
            }

            var count = Math.Min(clues.Count, entries.Count);
            for (var i = 0; i < count; i++)
            {
                clues[i].Related = entries[i].Related;
                clues[i].IsCloze = entries[i].IsCloze;
                clues[i].Explanation = entries[i].Explanation;
                clues[i].CorrectedText = entries[i].CorrectedText;
                clues[i].Graded = true;
            }
            this.RefreshClueState();
            await this.RecordGrade(userId, word, this.CurrentClues, clueTexts);
        }
        finally
        {
            this.IsGrading = false;
            this.RefreshClueState();
        }
    }

    /// <summary>One vocabulary attempt (correct when at least half the graded clues are related) and an activity row.</summary>
    async Task RecordGrade(string userId, VocabularyWord word, IList<WordAssociationClue> clues, List<string> clueTexts)
    {
        var graded = clues.Where(x => x.Graded).ToList();
        var related = graded.Count(x => x.Related);
        var wasCorrect = graded.Count > 0 && (float)related / graded.Count >= 0.5f;
        var saveFailed = false;

        try
        {
            await progressService.RecordAttemptAsync(new VocabularyAttempt
            {
                VocabularyWordId = word.Id,
                UserId = userId,
                Activity = "WordAssociation",
                InputMode = "Text",
                WasCorrect = wasCorrect,
                DifficultyWeight = 1.0f,
                ContextType = "Association"
            });
            cacheService.InvalidateVocabSummary();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Word Association could not record a vocabulary attempt.");
            saveFailed = true;
        }

        if (this.OwnerStillActive())
        {
            var saved = await activityRepo.SaveAsync(new UserActivity
            {
                Activity = "WordAssociation",
                Input = String.Join("; ", clueTexts),
                Accuracy = graded.Count > 0 ? (double)related / graded.Count * 100 : 0,
                UserProfileId = userId,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            if (saved < 0)
                saveFailed = true;
        }

        if (saveFailed)
            _ = toaster.DangerAsync(LocalizationManager.Strings.NativeCommon_SaveFailed);
    }

    [RelayCommand]
    void NextWord()
    {
        if (this.CurrentWordIndex >= this.Words.Count - 1)
            return;
        this.CurrentWordIndex++;
        this.UserInput = "";
        this.ShowWord();
    }

    [RelayCommand]
    void PreviousWord()
    {
        if (this.CurrentWordIndex <= 0)
            return;
        this.CurrentWordIndex--;
        this.UserInput = "";
        this.ShowWord();
    }

    [RelayCommand]
    async Task FinishRound()
    {
        if (this.CurrentClues.Any(x => !x.Graded))
            await this.GradeCurrentWord();

        var graded = this.allClues.Values.SelectMany(x => x).Where(x => x.Graded).ToList();
        this.TotalRelated = graded.Count(x => x.Related);
        this.TotalNotRelated = graded.Count - this.TotalRelated;
        this.TotalScore = graded.Where(x => x.Related).Sum(x => x.IsCloze ? 2 : 1);

        var userId = this.owner;
        if (!this.OwnerStillActive())
        {
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
            return;
        }

        // the high score is checked before saving, against the earlier rounds
        var highScore = await wordAssociationService.CheckHighScoreAsync(userId, this.TotalScore);
        this.IsAllTimeHigh = highScore == "alltime";
        this.IsWeeklyHigh = highScore == "weekly";

        if (!await wordAssociationService.SaveRoundScoreAsync(userId, this.TotalScore, graded.Count, this.Words.Select(x => x.Id).ToList()))
            _ = toaster.DangerAsync(LocalizationManager.Strings.NativeCommon_SaveFailed);

        this.State = "Summary";
        if (this.IsAllTimeHigh || this.IsWeeklyHigh)
            _ = confetti.FireAsync(ConfettiPreset.Fireworks);
    }

    [RelayCommand]
    async Task PlayAgain()
    {
        this.IsAllTimeHigh = false;
        this.IsWeeklyHigh = false;
        this.TotalScore = 0;
        this.TotalRelated = 0;
        this.TotalNotRelated = 0;
        this.UserInput = "";
        await this.LoadWords();
    }

    [RelayCommand]
    Task GoBack() => navigator.GoBack();

    bool OwnerStillActive()
        => !String.IsNullOrWhiteSpace(this.owner) && this.owner == preferences.Get("active_profile_id", String.Empty);
}
