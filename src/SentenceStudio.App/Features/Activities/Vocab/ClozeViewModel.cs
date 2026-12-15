using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Services.Progress;
using SentenceStudio.Services.Timer;
using SentenceStudio.Shared.Services;
using SentenceStudio.Features.Activities.Language;
using Shiny;
using Shiny.Maui.Controls.Toast;
using static SentenceStudio.Features.Activities.Vocab.VocabText;

namespace SentenceStudio.Features.Activities.Vocab;

/// <summary>
/// The original's /cloze: AI sentences with one vocabulary word blanked; type the missing word or pick it from the
/// choices. Each answer is saved as a UserActivity and a vocabulary attempt for the active learner.
/// </summary>
[ShellMap<ClozePage>("Cloze")]
public partial class ClozeViewModel(
    INavigator navigator,
    IToaster toaster,
    ILogger<ClozeViewModel> logger,
    ClozureService clozureService,
    UserActivityRepository activityRepo,
    VocabularyProgressService progressService,
    IPreferencesService preferences,
    ProgressCacheService cacheService,
    IActivityTimerService activityTimer
) : ObservableObject, IPageLifecycleAware, IQueryAttributable, IDisposable
{
    [ShellProperty(required: false)] public string? resourceId { get; set; }
    [ShellProperty(required: false)] public string? skillId { get; set; }
    [ShellProperty(required: false)] public string? planItemId { get; set; }
    [ShellProperty(required: false)] public bool DueOnly { get; set; }
    [ShellProperty(required: false)] public string? FocusVocabularyIds { get; set; }

    /// <summary>String routes ("Cloze?resourceId=...") carry the original's query names; they don't reach [ShellProperty] on their own.</summary>
    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        this.resourceId = QueryArgs.Text(query, nameof(this.resourceId)) ?? this.resourceId;
        this.skillId = QueryArgs.Text(query, nameof(this.skillId)) ?? this.skillId;
        this.planItemId = QueryArgs.Text(query, nameof(this.planItemId)) ?? this.planItemId;
        this.DueOnly = QueryArgs.Bool(query, nameof(this.DueOnly)) ?? this.DueOnly;
        this.FocusVocabularyIds = QueryArgs.Text(query, nameof(this.FocusVocabularyIds)) ?? this.FocusVocabularyIds;
    }


    ActivityTimerLease? activityTimerLease;
    bool started;
    // The learner the session was loaded for; answers are recorded only for this owner while it is still active.
    string owner = string.Empty;
    string? loadErrorKey;
    string? correctWordAnswer;
    string? selectedOption;
    List<Challenge> sentences = new();
    /// <summary>Each sentence in <see cref="sentences"/> with its answer blanked, by index.</summary>
    List<string> blankedSentences = new();

    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool ShowSessionSummary { get; set; }
    [ObservableProperty] public partial bool ShowFeedback { get; set; }
    [ObservableProperty] public partial bool LastWasCorrect { get; set; }
    [ObservableProperty] public partial bool HasBeenGraded { get; set; }
    [ObservableProperty] public partial string UserInput { get; set; } = "";
    [ObservableProperty] public partial string DisplaySentence { get; set; } = "";
    [ObservableProperty] public partial string TranslationHint { get; set; } = "";
    [ObservableProperty] public partial string FeedbackMessage { get; set; } = "";
    [ObservableProperty] public partial string InputMode { get; set; } = "Text";
    [ObservableProperty] public partial int SessionCorrectCount { get; set; }
    [ObservableProperty] public partial int SessionTotalCount { get; set; }
    [ObservableProperty] public partial IReadOnlyList<QuizChoiceItem> GuessOptions { get; set; } = [];

    public bool HasSentences => this.sentences.Any();
    public bool ShowSentence => !this.ShowSessionSummary && !this.IsBusy && this.HasSentences;
    public bool ShowEmpty => !this.ShowSessionSummary && !this.IsBusy && !this.HasSentences && this.started;
    public bool ShowInputBar => this.ShowSentence;
    public bool HasTranslationHint => !string.IsNullOrEmpty(this.TranslationHint);
    public string EmptyText => L(this.loadErrorKey ?? "Cloze_NoSentences");
    public bool IsTextMode => this.InputMode == "Text";
    public bool ShowChoices => this.InputMode == "MultipleChoice" && this.GuessOptions.Count > 0;
    public string ModeToggleText => this.InputMode == "Text" ? LocalizationManager.Strings.Cloze_Choices : LocalizationManager.Strings.Cloze_Type;
    public bool CanSubmit => !this.HasBeenGraded;
    public int IncorrectCount => this.SessionTotalCount - this.SessionCorrectCount;
    public string AccuracyText => $"{(this.SessionTotalCount > 0 ? (int)((float)this.SessionCorrectCount / this.SessionTotalCount * 100) : 0)}%";
    public string CounterText => $"{this.GetCurrentIndex() + 1} / {this.sentences.Count}";
    public bool CanGoPrevious => this.GetCurrentIndex() > 0;
    public bool TimerActive => this.activityTimerLease != null;

    public async void OnAppearing()
    {
        if (this.started)
            return;
        this.started = true;
        logger.LogInformation("Cloze initialized — planItemId={PlanItemId}", this.planItemId ?? "(none)");
        this.activityTimerLease = activityTimer.StartSession("Cloze", this.planItemId, this.resourceId, this.skillId);
        await this.LoadSentences();
    }

    public void OnDisappearing() { }

    void Refresh() => this.OnPropertyChanged(string.Empty);

    async Task LoadSentences()
    {
        this.loadErrorKey = null;
        this.sentences = new();
        this.blankedSentences = new();
        this.owner = preferences.Get(UserProfileRepository.ActiveProfileIdKey, string.Empty);
        if (string.IsNullOrWhiteSpace(this.owner))
        {
            logger.LogWarning("Activity {ActivityName} opened without an active profile; nothing is loaded.", "Cloze");
            this.loadErrorKey = "Vocabulary_NoActiveProfile";
            toaster.Error(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
            this.Refresh();
            return;
        }

        this.IsBusy = true;
        this.Refresh();
        try
        {
            var focusVocabularyIds = FocusVocabularySelection.ParseFocusVocabularyIds(this.FocusVocabularyIds);
            if (focusVocabularyIds.Count == 0)
                logger.LogWarning("Activity {ActivityName} launched without FocusVocabularyIds (planItemId={PlanItemId}); falling back to legacy selection", "Cloze", this.planItemId);

            var id = this.DueOnly ? "" : (this.resourceId ?? "");
            var result = await clozureService.GetSentences(id, 8, this.skillId ?? "", this.DueOnly, focusVocabularyIds);

            // The conjugated form is blanked, else the dictionary form. A sentence where neither can be blanked is
            // never shown: it would show the answer.
            var usable = (result ?? new List<Challenge>())
                .Select(challenge => (Challenge: challenge, Text: ClozureAnswerHelper.TryBlankSentence(challenge.SentenceText, challenge.VocabularyWordAsUsed, challenge.VocabularyWord)))
                .Where(x => x.Text is not null)
                .ToList();
            if (usable.Any())
            {
                this.sentences = usable.Select(x => x.Challenge).ToList();
                this.blankedSentences = usable.Select(x => x.Text!).ToList();
                this.sentences[0].IsCurrent = true;
                this.SetCurrentChallenge(0);
            }
            else
            {
                toaster.Warning(LocalizationManager.Strings.Cloze_NoSentences);
            }
        }
        catch (Exception ex) when (ex is AiNotConfiguredException || ex.InnerException is AiNotConfiguredException)
        {
            logger.LogWarning("Cloze sentences need AI, which is not configured");
            this.loadErrorKey = "NativeCloze_GenerationFailed";
            toaster.AiNotConfigured(navigator);
        }
        catch (ClozeGenerationException ex)
        {
            logger.LogError(ex, "Cloze sentences could not be generated");
            this.loadErrorKey = "NativeCloze_GenerationFailed";
            toaster.Error(LocalizationManager.Strings.NativeCloze_GenerationFailed);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error loading cloze sentences");
            this.loadErrorKey = "NativeActivity_LoadFailed";
            toaster.Error(LocalizationManager.Strings.NativeActivity_LoadFailed);
        }
        finally
        {
            this.IsBusy = false;
            this.Refresh();
        }
    }

    void SetCurrentChallenge(int index)
    {
        var challenge = this.sentences[index];
        this.DisplaySentence = this.blankedSentences[index];
        this.TranslationHint = challenge.RecommendedTranslation ?? "";
        this.correctWordAnswer = challenge.VocabularyWordAsUsed;
        this.GuessOptions = (challenge.VocabularyWordGuesses ?? "")
            .Split(",")
            .Select(x => x.Trim())
            .Where(x => !string.IsNullOrEmpty(x))
            .Distinct()
            .OrderBy(_ => Random.Shared.Next())
            .Select((x, i) => new QuizChoiceItem(i, x, x, "") { DisplayText = x, SelectCommand = this.OptionTappedCommand })
            .ToList();
        this.UserInput = "";
        this.selectedOption = null;
        this.HasBeenGraded = false;
        this.ShowFeedback = false;
        this.FeedbackMessage = "";
        this.RefreshOptions();
    }

    void RefreshOptions()
    {
        foreach (var option in this.GuessOptions)
        {
            option.IsEnabled = !this.HasBeenGraded;
            option.State = this.HasBeenGraded
                ? option.Text == this.correctWordAnswer
                    ? ChoiceState.Correct
                    : option.Text == this.selectedOption ? ChoiceState.Wrong : ChoiceState.Normal
                : option.Text == this.selectedOption ? ChoiceState.Selected : ChoiceState.Normal;
        }
    }

    async Task GradeAnswer()
    {
        var current = this.sentences.FirstOrDefault(s => s.IsCurrent);
        if (current == null)
            return;

        var answer = this.InputMode == "MultipleChoice" ? this.selectedOption : this.UserInput;
        if (string.IsNullOrWhiteSpace(answer))
            return;

        var answerOwner = this.owner;
        if (!this.OwnerStillActive())
        {
            logger.LogWarning("Cloze answer refused: the active profile changed or is absent.");
            toaster.Error(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
            return;
        }

        // Lenient equality for typed answers so Korean particle mismatches (밥 vs 밥을) don't penalize a learner
        // who clearly knows the word; multiple choice stays strict since the options are explicit.
        var isCorrect = this.InputMode == "MultipleChoice"
            ? string.Equals(answer.Trim(), current.VocabularyWordAsUsed?.Trim(), StringComparison.OrdinalIgnoreCase)
            : ClozureAnswerHelper.AreAnswersEquivalent(answer, current.VocabularyWordAsUsed);
        this.HasBeenGraded = true;
        this.LastWasCorrect = isCorrect;
        this.ShowFeedback = true;
        this.FeedbackMessage = isCorrect ? LocalizationManager.Strings.Cloze_CorrectExclamation : LocalizationManager.Strings.Cloze_AnswerWasFormat(current.VocabularyWordAsUsed);

        this.SessionTotalCount++;
        if (isCorrect)
        {
            this.SessionCorrectCount++;
            // Show the complete sentence on a correct answer
            this.DisplaySentence = current.SentenceText ?? "";
        }
        this.RefreshOptions();
        this.Refresh();

        var saveFailed = !await this.RecordAsync(current, answer, isCorrect, answerOwner);
        if (saveFailed)
            toaster.Error(LocalizationManager.Strings.NativeCommon_SaveFailed);

        if (isCorrect)
        {
            await Task.Delay(1200);
            this.NextSentence();
        }
    }

    /// <summary>Saves the UserActivity row (UTC, the owner's) and the word's attempt; false when anything failed.</summary>
    async Task<bool> RecordAsync(Challenge current, string answer, bool isCorrect, string answerOwner)
    {
        var saved = true;
        try
        {
            var activity = new UserActivity
            {
                Activity = SentenceStudio.Shared.Models.Activity.Clozure.ToString(),
                Input = answer,
                Accuracy = isCorrect ? 100 : 0,
                UserProfileId = answerOwner,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            current.UserActivity = activity;
            if (await activityRepo.SaveAsync(activity) < 0)
            {
                logger.LogError("Cloze could not save its UserActivity row.");
                saved = false;
            }

            var vocabWord = current.Vocabulary?.Any() == true && this.OwnerStillActive()
                ? current.Vocabulary.FirstOrDefault(v => string.Equals(v.TargetLanguageTerm, current.VocabularyWord, StringComparison.OrdinalIgnoreCase))
                    ?? current.Vocabulary.FirstOrDefault(v => string.Equals(v.TargetLanguageTerm, current.VocabularyWordAsUsed, StringComparison.OrdinalIgnoreCase))
                    ?? (current.Vocabulary.Count == 1 ? current.Vocabulary.First() : null)
                : null;

            if (vocabWord != null)
            {
                await progressService.RecordAttemptAsync(new VocabularyAttempt
                {
                    VocabularyWordId = vocabWord.Id,
                    UserId = answerOwner,
                    Activity = "Clozure",
                    InputMode = this.InputMode,
                    WasCorrect = isCorrect,
                    DifficultyWeight = 1.2f,
                    ContextType = "Sentence",
                    UserInput = answer,
                    ExpectedAnswer = current.VocabularyWordAsUsed
                });
                cacheService.InvalidateVocabSummary();
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error recording cloze activity");
            saved = false;
        }
        return saved;
    }

    bool OwnerStillActive() =>
        !string.IsNullOrWhiteSpace(this.owner)
        && string.Equals(this.owner, preferences.Get(UserProfileRepository.ActiveProfileIdKey, string.Empty), StringComparison.Ordinal);

    [RelayCommand]
    async Task OptionTapped(QuizChoiceItem option)
    {
        if (this.HasBeenGraded)
            return;
        this.selectedOption = option.Text;
        this.RefreshOptions();
        await this.GradeAnswer();
    }

    [RelayCommand]
    Task Submit() => this.HasBeenGraded ? Task.CompletedTask : this.GradeAnswer();

    /// <summary>Keyboard 1-4: the multiple-choice option at that position.</summary>
    [RelayCommand]
    Task PickChoice(string number)
    {
        if (!this.ShowChoices || !int.TryParse(number, out var n) || n < 1 || n > this.GuessOptions.Count)
            return Task.CompletedTask;
        return this.OptionTapped(this.GuessOptions[n - 1]);
    }

    /// <summary>Keyboard Enter: continue after the summary, grade, or go to the next sentence once graded.</summary>
    [RelayCommand]
    Task Advance()
    {
        if (this.ShowSessionSummary)
            return this.ContinueAfterSummary();
        if (!this.ShowSentence)
            return Task.CompletedTask;
        if (!this.HasBeenGraded)
            return this.GradeAnswer();
        this.NextSentence();
        return Task.CompletedTask;
    }

    void JumpTo(int index)
    {
        if (index < 0 || index >= this.sentences.Count)
            return;
        foreach (var s in this.sentences)
            s.IsCurrent = false;
        this.sentences[index].IsCurrent = true;
        this.SetCurrentChallenge(index);
        this.Refresh();
    }

    [RelayCommand]
    void NextSentence()
    {
        var idx = this.GetCurrentIndex();
        if (idx >= this.sentences.Count - 1)
        {
            this.ShowSessionSummary = true;
            this.Refresh();
            return;
        }
        this.JumpTo(idx + 1);
    }

    [RelayCommand]
    void PreviousSentence()
    {
        var idx = this.GetCurrentIndex();
        if (idx > 0)
            this.JumpTo(idx - 1);
    }

    int GetCurrentIndex()
    {
        var current = this.sentences.FirstOrDefault(s => s.IsCurrent);
        return current != null ? this.sentences.IndexOf(current) : -1;
    }

    [RelayCommand]
    async Task ContinueAfterSummary()
    {
        this.ShowSessionSummary = false;
        this.SessionCorrectCount = 0;
        this.SessionTotalCount = 0;
        await this.LoadSentences();
    }

    [RelayCommand]
    void ToggleMode()
    {
        this.InputMode = this.InputMode == "Text" ? "MultipleChoice" : "Text";
        this.Refresh();
    }

    [RelayCommand]
    async Task GoBack()
    {
        this.StopTimer();
        await navigator.GoBack();
    }

    void StopTimer()
    {
        activityTimer.PauseAndStopOwnedSession(this.activityTimerLease);
        this.activityTimerLease = null;
    }

    public void Dispose() => this.StopTimer();
}
