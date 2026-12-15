using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Fonts;
using SentenceStudio.Services.Plans;
using SentenceStudio.Services.Progress;
using SentenceStudio.Services.Timer;
using SentenceStudio.Shared.Services;
using SentenceStudio.Features.Activities.Language;
using Shiny;
using Shiny.Maui.Controls;
using Shiny.Maui.Controls.Toast;
using static SentenceStudio.Features.Activities.Vocab.VocabText;
using System.Text.RegularExpressions;

namespace SentenceStudio.Features.Activities.Vocab;

/// <summary>
/// The vocabulary quiz (the original's /vocab-quiz): rounds of ten turns over a batch of words, multiple choice and
/// typed answers chosen per word by its progress, deferred scoring with "I was correct", "Use in a sentence" graded by
/// AI, sample-sentence hints, photo and audio prompts, Learning Details, resume of an unfinished run, and the round
/// summary. Selection, scoring, rotation and the saved-run format are the shared Core policies.
/// </summary>
[ShellMap<VocabQuizPage>("VocabQuiz")]
public partial class VocabQuizViewModel(
    INavigator navigator,
    IDialogs dialogs,
    IToaster toaster,
    IConfettiService confetti,
    ILogger<VocabQuizViewModel> logger,
    LearningResourceRepository resourceRepo,
    VocabQuizLaunchValidator launchValidator,
    VocabularyProgressService progressService,
    TeacherService teacher,
    ElevenLabsSpeechService speechService,
    IAudioPlayerFactory audioPlayerFactory,
    StreamHistoryRepository streamHistoryRepo,
    SpeechVoicePreferences voicePrefs,
    IConnectivityService connectivity,
    IFileSystemService fileSystem,
    VocabularyQuizPreferences quizPrefs,
    IPreferencesService preferences,
    ProgressCacheService cacheService,
    IProgressService planProgressService,
    IActivityTimerService activityTimer,
    UserProfileRepository userProfileRepo,
    IActivitySessionService sessionService,
    VocabularyLearningContextRepository learningContexts,
    IPlanDateContext planDateContext,
    ExampleSentenceRepository exampleSentenceRepo
) : ObservableObject, IPageLifecycleAware, IQueryAttributable, IDisposable
{
    // ---- route (the original's query names) ----
    [ShellProperty(required: false)] public string? resourceIds { get; set; }
    [ShellProperty(required: false)] public string? skillId { get; set; }
    [ShellProperty(required: false)] public string? planItemId { get; set; }
    [ShellProperty(required: false)] public bool DueOnly { get; set; }
    [ShellProperty(required: false)] public string? FocusVocabularyIds { get; set; }

    /// <summary>String routes ("VocabQuiz?resourceIds=...") carry the original's query names; they don't reach [ShellProperty] on their own.</summary>
    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        this.resourceIds = QueryArgs.Text(query, nameof(this.resourceIds)) ?? this.resourceIds;
        this.skillId = QueryArgs.Text(query, nameof(this.skillId)) ?? this.skillId;
        this.planItemId = QueryArgs.Text(query, nameof(this.planItemId)) ?? this.planItemId;
        this.DueOnly = QueryArgs.Bool(query, nameof(this.DueOnly)) ?? this.DueOnly;
        this.FocusVocabularyIds = QueryArgs.Text(query, nameof(this.FocusVocabularyIds)) ?? this.FocusVocabularyIds;
    }


    const int BatchSize = VocabQuizSourcePolicy.BatchSize;
    const int ActiveWordCount = 10;
    const int TurnsPerRound = 10;

    // ---- state (as the original's fields) ----
    bool started;
    bool isBusy;
    bool showAnswer;
    bool choicesRevealed;
    bool isCorrect;
    bool showSessionSummary;
    bool requireCorrectTyping;
    bool isPlayingAudio;
    bool showMnemonicImage;
    bool promptUsesNativeLanguage;
    bool showTextPrompt = true;
    bool showAudioPromptControl = true;
    bool showPhotoPromptControl;
    bool showMnemonicTextHint;
    bool audioPromptAvailable = true;
    bool audioAnswerModeAvailable = true;
    bool showInfoPanel;
    bool showResumePrompt;
    bool resumeRejected;
    bool showTextWithPhoto;
    bool isSavingTextToggle;
    bool sentenceHintExpanded;
    bool isMarkingKnown;
    ActivityTimerLease? activityTimerLease;
    CancellationTokenSource? activityTimerStartCts;
    bool activityTimerStartInFlight;
    CancellationTokenSource? autoAdvanceCts;
    CancellationTokenSource? sentenceHintLoadCts;
    long sentenceHintLoadVersion;
    string userGuess = "";
    string userMode = "MultipleChoice";
    string promptTitle = "";
    string questionText = "";
    string correctAnswer = "";
    string feedbackMessage = "";
    bool disposeStarted;

    List<VocabularyQuizItem> batchPool = new();
    List<VocabularyQuizItem> vocabItems = new();
    List<VocabularyQuizItem> sessionItems = new();
    List<VocabularyQuizItem> roundWordOrder = new();
    IReadOnlyDictionary<string, IReadOnlyList<VocabQuizSentenceHint>> sentenceHintsByWordId =
        new Dictionary<string, IReadOnlyList<VocabQuizSentenceHint>>(StringComparer.Ordinal);
    IReadOnlyList<string> focusVocabularyIds = Array.Empty<string>();
    bool usingFocusVocabularyIds;
    LearningMode learningMode;
    // #190: the full vocabulary scope is the distractor pool, so multiple choice keeps four options.
    List<VocabularyWord> distractorScope = new();
    VocabularyQuizItem? currentItem;
    ActivitySession? resumableSession;
    string? activeSessionId;
    string launchContextKey = string.Empty;
    bool sessionMarkedComplete;
    // True once this page scored an answer in the current run (rule 6 of the activity-session format).
    bool scoredAnswerThisRun;
    bool activityTimerStarted;
    string launchError = string.Empty;
    string activeUserId = string.Empty;
    string[] validatedResourceIds = [];
    string? validatedSkillId;
    IReadOnlyDictionary<string, LearningResource> validatedResources =
        new Dictionary<string, LearningResource>(StringComparer.Ordinal);

    int currentTurnInRound;
    // F1: rotating-window cursor for need-weighted sampling without replacement (plan path).
    int roundCursor;
    int roundsCompleted;
    int wordsMastered;
    int totalTurns;
    int correctCount;
    string nativeLanguage = "English";
    string targetLanguage = "Korean";
    string? targetCefrLevel;
    bool isSentenceShortcutMode;
    bool isSentenceShortcutSubmitting;
    int sentenceShortcutSuccessCount;
    readonly List<SentenceShortcutResult> sentenceShortcutResults = new();

    readonly Random random = new();
    readonly Stopwatch responseTimer = new();
    VocabularyAttempt? pendingAttempt;
    IDispatcher? dispatcher;

    sealed record SentenceShortcutResult(
        string Sentence,
        bool UsageCorrect,
        string UsageExplanation,
        double Accuracy,
        double Fluency,
        string AccuracyExplanation,
        string FluencyExplanation,
        string RecommendedSentence,
        string GrammarNotes)
    {
        /// <summary>The grading call failed, so the sentence has no grade.</summary>
        public bool GradeUnavailable { get; init; }
    }

    // ---- bindable input ----
    [ObservableProperty] public partial string UserInput { get; set; } = "";
    [ObservableProperty] public partial string SentenceShortcutInput { get; set; } = "";

    partial void OnUserInputChanged(string value) => this.OnPropertyChanged(nameof(this.CanSubmitText));
    partial void OnSentenceShortcutInputChanged(string value) => this.OnPropertyChanged(nameof(this.CanSubmitSentence));

    // ---- what the page shows ----
    public IReadOnlyList<QuizChoiceItem> ChoiceOptions { get; private set; } = [];
    public IReadOnlyList<QuizSummaryRow> SummaryRows { get; private set; } = [];
    public IReadOnlyList<SentenceResultRow> SentenceResults { get; private set; } = [];
    public IReadOnlyList<string> SentenceHints => this.CurrentSentenceHints.Select(x => x.TargetSentence).ToList();

    public bool IsBusy => this.isBusy;
    public bool HasLaunchError => !string.IsNullOrEmpty(this.launchError);
    public string LaunchError => this.launchError;
    public bool ShowResumePrompt => !this.HasLaunchError && this.showResumePrompt;
    public bool ResumeRejected => this.resumeRejected;
    public bool CanResume => !this.resumeRejected;
    public bool ShowSessionSummary => !this.HasLaunchError && !this.showResumePrompt && this.showSessionSummary;
    public bool ShowQuiz => !this.HasLaunchError && !this.showResumePrompt && !this.showSessionSummary && !this.isBusy && this.currentItem != null;
    public bool ShowQuestion => this.ShowQuiz && !this.isSentenceShortcutMode;
    public bool ShowSentenceShortcut => this.ShowQuiz && this.isSentenceShortcutMode;
    public bool ShowEmpty => !this.HasLaunchError && !this.showResumePrompt && !this.showSessionSummary && !this.isBusy && this.currentItem == null && this.started;
    public bool ShowFooter => this.currentItem != null && !this.showSessionSummary && !this.isSentenceShortcutMode && this.ShowQuiz;
    public bool TimerActive => this.activityTimerStarted;

    public int CorrectCount => this.correctCount;
    public int TotalTurns => this.totalTurns;
    public int WordsMastered => this.wordsMastered;
    public int RoundsCompleted => this.roundsCompleted;
    public string ProgressText => $"{this.currentTurnInRound + 1} / {this.roundWordOrder.Count}";
    public string CorrectCountText => LocalizationManager.Strings.VocabQuiz_CorrectCountFormat(this.correctCount);

    public string PromptHeading => this.ComputePromptHeading();
    public bool ShowAudioButton => this.audioPromptAvailable;
    public bool CanPlayAudio => !this.isPlayingAudio;
    public string AudioIcon => this.isPlayingAudio ? MaterialSymbolsFont.Volume_up : MaterialSymbolsFont.Volume_up;
    public bool ShowPhotoToggle => this.showPhotoPromptControl;
    public string PhotoToggleIcon => this.showMnemonicImage ? MaterialSymbolsFont.Visibility_off : MaterialSymbolsFont.Image;
    public bool ShowPhoto => this.showMnemonicImage && this.HasPromptImage;
    public string? PhotoUri => this.currentItem?.Word?.MnemonicImageUri;
    public bool ShowMnemonicText => this.showMnemonicTextHint && !string.IsNullOrWhiteSpace(this.currentItem?.Word?.MnemonicText);
    public string MnemonicText => $"{LocalizationManager.Strings.NativeVocabQuiz_Mnemonic}: {this.currentItem?.Word?.MnemonicText}";
    public bool ShowSentenceHintButton => this.ShouldShowSentenceHintButton;
    public string SentenceHintIcon => this.sentenceHintExpanded ? MaterialSymbolsFont.Chat : MaterialSymbolsFont.Format_quote;
    public bool ShowSentenceHints => this.sentenceHintExpanded && this.CurrentSentenceHints.Count > 0;
    public bool ShowCorrectAnswer => this.showAnswer;
    public string CorrectAnswer => this.correctAnswer;
    public bool HasFeedback => !string.IsNullOrEmpty(this.feedbackMessage);
    public string FeedbackMessage => this.feedbackMessage;
    public bool FeedbackIsCorrect => this.isCorrect;
    public bool IsMultipleChoice => this.userMode == "MultipleChoice";
    public bool IsTextMode => !this.IsMultipleChoice;
    public bool ChoicesHidden => quizPrefs.HideChoicesUntilRevealed && !this.choicesRevealed && !this.showAnswer;
    public bool InputReadOnly => this.showAnswer && !this.requireCorrectTyping;
    public string TextPlaceholder => this.requireCorrectTyping ? LocalizationManager.Strings.VocabQuiz_TypeCorrect : LocalizationManager.Strings.VocabQuiz_TypeAnswer;
    public bool ShowSubmitText => !this.showAnswer || this.requireCorrectTyping;
    public bool CanSubmitText => !string.IsNullOrWhiteSpace(this.UserInput);
    public bool ShowNext => this.showAnswer && !this.requireCorrectTyping;
    public bool ShowOverride => this.showAnswer && this.requireCorrectTyping;

    // Use in a sentence
    public string SentenceTargetWord => this.currentItem?.Word?.TargetLanguageTerm ?? "";
    public string SentenceInstruction => LocalizationManager.Strings.VocabQuiz_WriteOneSentenceFormat(this.currentItem?.Word?.TargetLanguageTerm ?? "");
    public string SentencePlaceholder => LocalizationManager.Strings.VocabQuiz_SentencePlaceholderFormat(this.currentItem?.Word?.TargetLanguageTerm ?? "the word");
    public bool IsSentenceSubmitting => this.isSentenceShortcutSubmitting;
    public bool CanEditSentence => !this.isSentenceShortcutSubmitting;
    public bool CanSubmitSentence => !this.isSentenceShortcutSubmitting && !string.IsNullOrWhiteSpace(this.SentenceShortcutInput);
    public bool ShowSentenceContinue => this.sentenceShortcutResults.Count > 0 && !this.NoSentenceCouldBeGraded;
    public bool ShowSentenceCancel => !this.ShowSentenceContinue;
    public string SentenceSubmitText => (this.NoSentenceCouldBeGraded ? LocalizationManager.Strings.Common_Retry : LocalizationManager.Strings.VocabQuiz_GradeSentences);
    public bool HasSentenceResults => this.sentenceShortcutResults.Count > 0;
    public bool SentenceResultsPositive => this.sentenceShortcutSuccessCount > 0;
    public string SentenceResultsSummary => this.currentItem == null ? "" : LocalizationManager.Strings.NativeVocabQuiz_SentenceResultsFormat(this.sentenceShortcutSuccessCount, this.sentenceShortcutResults.Count, this.currentItem.Word.TargetLanguageTerm);

    // Learning Details
    public bool IsInfoPanelOpen
    {
        get => this.showInfoPanel;
        set
        {
            if (this.showInfoPanel == value)
                return;
            this.showInfoPanel = value;
            this.OnPropertyChanged();
        }
    }
    public string InfoStatusText => L(StatusKey(VocabularyKnownRule.Status(this.currentItem?.Progress, this.learningMode)));
    public PillType InfoStatusType => VocabularyKnownRule.Status(this.currentItem?.Progress, this.learningMode) switch
    {
        LearningStatus.Known => PillType.Success,
        LearningStatus.Learning => PillType.Warning,
        _ => PillType.None
    };
    public IReadOnlyList<InfoStat> InfoStats => this.BuildInfoStats();
    public IReadOnlyList<InfoStat> InfoSchedule => this.BuildInfoSchedule();
    public IReadOnlyList<InfoStat> InfoContext => this.BuildInfoContext();

    // Fullscreen photo (FullscreenDialogLifecycle keeps open/close single-flight, as in the original)
    readonly FullscreenDialogLifecycle fullscreenLifecycle = new();
    public bool IsImageFullscreen
    {
        get => this.fullscreenLifecycle.IsOpen;
        set
        {
            if (value)
                this.OpenImageFullscreen();
            else
                _ = this.CloseImageFullscreenAsync();
        }
    }

    // ---- lifecycle ----
    public async void OnAppearing()
    {
        this.dispatcher ??= Dispatcher.GetForCurrentThread();
        if (this.started)
            return;
        this.started = true;
        try
        {
            await this.InitializeAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Vocab quiz failed to start");
            toaster.Error(LocalizationManager.Strings.ErrorLoadingVocabulary);
        }
        this.StateHasChanged();
    }

    public void OnDisappearing() { }

    void StateHasChanged()
    {
        if (this.dispatcher is { IsDispatchRequired: true } d)
        {
            d.Dispatch(this.StateHasChanged);
            return;
        }
        this.RefreshChoices();
        this.OnPropertyChanged(string.Empty);
        this.MoreCommand.NotifyCanExecuteChanged();
    }

    async Task InitializeAsync()
    {
        logger.LogInformation("VocabQuiz initialized — planItemId={PlanItemId}", this.planItemId ?? "(none)");

        var userProfile = await userProfileRepo.GetAsync();
        if (userProfile is null || !this.IsPreferenceUser(userProfile.Id))
        {
            this.RefuseLaunch(1);
            return;
        }

        var routeValidation = await launchValidator.ValidateRouteAsync(userProfile.Id, this.ParseResourceIds(), this.skillId);
        if (!routeValidation.IsValid || !this.IsPreferenceUser(userProfile.Id))
        {
            this.RefuseLaunch(routeValidation.RejectedCount);
            return;
        }

        this.activeUserId = routeValidation.UserId;
        this.validatedResourceIds = routeValidation.Resources.Select(resource => resource.Id).ToArray();
        this.validatedSkillId = routeValidation.Skill?.Id;
        this.validatedResources = routeValidation.Resources.ToDictionary(resource => resource.Id, StringComparer.Ordinal);

        this.nativeLanguage = userProfile.NativeLanguage ?? "English";
        this.targetLanguage = userProfile.TargetLanguage ?? "Korean";
        this.targetCefrLevel = userProfile.TargetCEFRLevel;
        this.showTextWithPhoto = userProfile.VocabQuizShowTextWithPhoto;

        this.focusVocabularyIds = FocusVocabularySelection.ParseFocusVocabularyIds(this.FocusVocabularyIds);
        List<VocabularyWord>? prevalidatedPlanWords = null;
        if (!string.IsNullOrWhiteSpace(this.planItemId))
        {
            prevalidatedPlanWords = await this.LoadVocabularyWordsForCurrentLaunchAsync(this.activeUserId);
            if (!string.IsNullOrEmpty(this.launchError) || prevalidatedPlanWords.Count == 0 || !this.IsPreferenceUser(this.activeUserId))
            {
                this.RefuseLaunch(1);
                return;
            }

            var planResourceId = this.validatedResourceIds.Length == 1 ? this.validatedResourceIds[0] : null;
            var validatedPlanItem = await planProgressService.ValidatePlanItemAsync(
                this.activeUserId,
                this.planItemId,
                PlanActivityType.VocabularyReview,
                planResourceId,
                this.validatedSkillId,
                prevalidatedPlanWords.Select(word => word.Id).ToArray());
            if (validatedPlanItem is null || !this.IsPreferenceUser(this.activeUserId))
            {
                this.RefuseLaunch(1);
                return;
            }
        }

        this.launchContextKey = VocabQuizSessionSnapshot.BuildLaunchContextKey(
            this.planItemId, this.focusVocabularyIds, this.validatedResourceIds, this.DueOnly, this.validatedSkillId);

        var session = await sessionService.GetResumableAsync(this.activeUserId, "VocabularyReview", this.launchContextKey);
        if (!this.IsPreferenceUser(this.activeUserId))
        {
            this.RefuseLaunch(1);
            return;
        }
        if (session != null)
        {
            this.resumableSession = session;
            var snapshot = this.TryReadSavedState(session.StateJson)?.Snapshot;
            if (snapshot is null)
            {
                this.showResumePrompt = true;
                this.RejectResume(1);
                return;
            }

            var reachableWords = prevalidatedPlanWords ?? await this.LoadVocabularyWordsForCurrentLaunchAsync(this.activeUserId);
            if (!string.IsNullOrEmpty(this.launchError))
                return;

            var rejectedReferenceCount = VocabQuizLaunchValidator.CountRejectedSnapshotReferences(
                snapshot, this.planItemId, this.focusVocabularyIds, this.validatedResourceIds, this.DueOnly,
                this.validatedSkillId, reachableWords.Select(word => word.Id));

            this.showResumePrompt = true;
            if (rejectedReferenceCount > 0)
                this.RejectResume(rejectedReferenceCount);
            return;
        }

        await this.LoadVocabulary();
    }

    async Task LoadVocabulary()
    {
        await this.CloseImageFullscreenAsync();
        this.ResetSentenceHintFeature(VocabQuizSentenceHintTransition.Restart, cancelPendingLoad: true, clearCache: true);
        this.isBusy = true;
        this.StateHasChanged();
        this.sessionMarkedComplete = false;
        this.scoredAnswerThisRun = false;
        try
        {
            var currentUserId = this.GetActiveUserId();
            if (string.IsNullOrWhiteSpace(currentUserId))
            {
                this.RefuseLaunch(1);
                return;
            }

            var allWords = await this.LoadVocabularyWordsForCurrentLaunchAsync(currentUserId);
            if (!allWords.Any())
            {
                if (string.IsNullOrEmpty(this.launchError))
                    toaster.Warning(LocalizationManager.Strings.VocabQuiz_NoVocab);
                return;
            }

            if (!this.IsPreferenceUser(currentUserId))
            {
                this.RefuseLaunch(1);
                return;
            }
            this.distractorScope = allWords;
            var wordIds = allWords.Select(w => w.Id).ToList();
            var progressDict = await progressService.GetProgressForWordsAsync(wordIds, currentUserId);
            if (!this.IsPreferenceUser(currentUserId))
            {
                this.RefuseLaunch(1);
                return;
            }

            this.learningMode = await progressService.GetLearningModeAsync(currentUserId);
            var mode = this.learningMode;
            var quizCandidates = allWords.Select(word =>
            {
                var progress = progressDict.TryGetValue(word.Id, out var existing)
                    ? existing
                    : new VocabularyProgress
                    {
                        VocabularyWordId = word.Id, UserId = currentUserId, MasteryScore = 0.0f,
                        TotalAttempts = 0, CorrectAttempts = 0
                    };
                return new VocabularyQuizItem { Word = word, Progress = progress, LearningMode = mode };
            }).ToList();

            // Known words are never scheduled: a focus-plan set drops the words that are Known now, unless that
            // would leave nothing. The legacy non-focus path shares selection with native.
            if (this.usingFocusVocabularyIds && quizCandidates.Any(item => !item.IsKnown))
                quizCandidates = quizCandidates.Where(item => !item.IsKnown).ToList();
            var nonFocusSelection = this.usingFocusVocabularyIds
                ? null
                : VocabQuizSourcePolicy.SelectNonFocusBatch(currentUserId, this.DueOnly, quizCandidates, DateTime.UtcNow);

            this.batchPool = this.usingFocusVocabularyIds
                ? quizCandidates.Take(BatchSize).ToList()
                : nonFocusSelection!.Batch.ToList();

            foreach (var item in this.batchPool)
            {
                item.IsDueOnlySession = this.DueOnly;
                item.RequiresFullSessionDemonstration = this.usingFocusVocabularyIds;
                if (item.RequiresFullSessionDemonstration)
                    item.CaptureKnownWordShortcutBaseline();
            }

            if (!this.batchPool.Any())
            {
                toaster.Info(LocalizationManager.Strings.VocabQuiz_AllVocabularyMastered);
                return;
            }

            if (!await this.EnsureActivityTimerStartedAsync(this.batchPool.Select(item => item.Word.Id).ToArray()))
                return;

            await this.LoadSentenceHintsForBatchAsync(currentUserId, this.targetCefrLevel, this.batchPool);
            if (!this.IsPreferenceUser(currentUserId))
            {
                this.RefuseLaunch(1);
                return;
            }
            this.isBusy = false;
            await this.SetupNewRound();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load vocabulary");
            toaster.Error(LocalizationManager.Strings.ErrorLoadingVocabulary);
        }
        finally
        {
            this.isBusy = false;
            this.StateHasChanged();
        }
    }

    async Task<List<VocabularyWord>> LoadVocabularyWordsForCurrentLaunchAsync(string expectedUserId)
    {
        if (!this.IsPreferenceUser(expectedUserId))
        {
            this.RefuseLaunch(1);
            return [];
        }

        this.focusVocabularyIds = FocusVocabularySelection.ParseFocusVocabularyIds(this.FocusVocabularyIds);
        this.usingFocusVocabularyIds = this.focusVocabularyIds.Count > 0;
        var allWords = new List<VocabularyWord>();

        if (this.usingFocusVocabularyIds)
        {
            var userVocabulary = await resourceRepo.GetAllVocabularyWordsWithResourcesAsync(expectedUserId);
            if (!this.IsPreferenceUser(expectedUserId))
            {
                this.RefuseLaunch(1);
                return [];
            }
            allWords.AddRange(FocusVocabularySelection.SelectFocusWords(userVocabulary, this.focusVocabularyIds));

            var requestedFocusCount = this.focusVocabularyIds.Distinct(StringComparer.Ordinal).Count();
            var resolvedFocusCount = allWords.Select(word => word.Id).Distinct(StringComparer.Ordinal).Count();
            if (resolvedFocusCount != requestedFocusCount)
            {
                this.RefuseLaunch(requestedFocusCount - resolvedFocusCount);
                return [];
            }
        }
        else
        {
            logger.LogWarning("Activity {ActivityName} launched without FocusVocabularyIds (planItemId={PlanItemId}); falling back to legacy selection", "VocabQuiz", this.planItemId);
            var ids = this.DueOnly ? Array.Empty<string>() : this.validatedResourceIds;
            if (ids.Length > 0)
            {
                var resourceWords = ids
                    .Select(id => this.validatedResources.GetValueOrDefault(id))
                    .Where(resource => resource?.Vocabulary?.Any() == true)
                    .SelectMany(resource => resource!.Vocabulary);
                allWords.AddRange(resourceWords);
            }
            else
            {
                var words = await resourceRepo.GetAllVocabularyWordsWithResourcesAsync(expectedUserId);
                if (!this.IsPreferenceUser(expectedUserId))
                {
                    this.RefuseLaunch(1);
                    return [];
                }
                allWords.AddRange(words);
            }
        }

        if (!this.IsPreferenceUser(expectedUserId))
        {
            this.RefuseLaunch(1);
            return [];
        }

        return allWords
            .Where(FocusVocabularySelection.IsUsableVocabularyWord)
            .GroupBy(w => w.Id, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
    }

    // ---- resume ----
    [RelayCommand]
    async Task ResumePreviousSession()
    {
        await this.CloseImageFullscreenAsync();
        this.ResetSentenceHintFeature(VocabQuizSentenceHintTransition.Resume, cancelPendingLoad: true, clearCache: true);

        if (this.resumableSession == null)
        {
            this.showResumePrompt = false;
            await this.LoadVocabulary();
            return;
        }

        try
        {
            await this.ResumeCoreAsync(this.resumableSession);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to validate vocabulary quiz resume state.");
            this.RejectResume(1);
        }
        this.StateHasChanged();
    }

    async Task ResumeCoreAsync(ActivitySession resumable)
    {
        var saved = this.TryReadSavedState(resumable.StateJson);
        if (saved is null)
        {
            this.RejectResume(1);
            return;
        }
        var snapshot = saved.Snapshot;
        var currentUserId = this.GetActiveUserId();
        if (string.IsNullOrWhiteSpace(currentUserId))
        {
            this.RejectResume(1);
            return;
        }

        var allWords = await this.LoadVocabularyWordsForCurrentLaunchAsync(currentUserId);
        if (!allWords.Any())
        {
            this.RejectResume(1);
            return;
        }

        var rejectedReferenceCount = VocabQuizLaunchValidator.CountRejectedSnapshotReferences(
            snapshot, this.planItemId, this.focusVocabularyIds, this.validatedResourceIds, this.DueOnly,
            this.validatedSkillId, allWords.Select(word => word.Id));
        if (rejectedReferenceCount > 0 || !this.IsPreferenceUser(currentUserId))
        {
            this.RejectResume(Math.Max(rejectedReferenceCount, 1));
            return;
        }

        this.distractorScope = allWords;
        var progressDict = await progressService.GetProgressForWordsAsync(allWords.Select(w => w.Id).ToList(), currentUserId);
        if (!this.IsPreferenceUser(currentUserId))
        {
            this.RejectResume(1);
            return;
        }

        this.learningMode = await progressService.GetLearningModeAsync(currentUserId);
        var mode = this.learningMode;
        var itemsById = allWords.ToDictionary(
            word => word.Id,
            word => new VocabularyQuizItem
            {
                Word = word,
                Progress = progressDict.TryGetValue(word.Id, out var existingProgress)
                    ? existingProgress
                    : new VocabularyProgress { VocabularyWordId = word.Id, MasteryScore = 0.0f, TotalAttempts = 0, CorrectAttempts = 0 },
                LearningMode = mode
            },
            StringComparer.Ordinal);

        var restored = snapshot.BatchPool.Where(x => itemsById.ContainsKey(x.WordId));
        foreach (var itemSnapshot in restored)
        {
            var item = itemsById[itemSnapshot.WordId];
            item.SessionCorrectCount = itemSnapshot.SessionCorrectCount;
            item.SessionMCCorrect = itemSnapshot.SessionMCCorrect;
            item.SessionTextCorrect = itemSnapshot.SessionTextCorrect;
            item.PendingRecognitionCheck = itemSnapshot.PendingRecognitionCheck;
            item.LostKnownThisSession = itemSnapshot.LostKnownThisSession;
            item.WasCorrectThisSession = itemSnapshot.WasCorrectThisSession;
            item.IsDueOnlySession = itemSnapshot.IsDueOnlySession;
            item.RequiresFullSessionDemonstration = itemSnapshot.RequiresFullSessionDemonstration;
            item.UseKnownWordShortcut = itemSnapshot.UseKnownWordShortcut;
            item.RecognitionDemonstrationsBaseline = itemSnapshot.RecognitionDemonstrationsBaseline;
            item.ProductionDemonstrationsBaseline = itemSnapshot.ProductionDemonstrationsBaseline;
        }

        List<VocabularyQuizItem> Resolve(IEnumerable<string> ids) => ids
            .Where(itemsById.ContainsKey)
            .Select(id => itemsById[id])
            .ToList();

        this.batchPool = Resolve(snapshot.BatchPool.Select(x => x.WordId));
        if (!this.batchPool.Any())
        {
            this.RejectResume(1);
            return;
        }

        if (!await this.EnsureActivityTimerStartedAsync(this.batchPool.Select(item => item.Word.Id).ToArray()))
            return;

        this.roundWordOrder = Resolve(snapshot.RoundWordOrder);
        this.vocabItems = this.roundWordOrder.Count > 0
            ? this.roundWordOrder.DistinctBy(item => item.Word.Id).ToList()
            : this.batchPool.Take(ActiveWordCount).ToList();
        this.sessionItems = Resolve(snapshot.SessionItemsWordIds);

        this.roundCursor = snapshot.RoundCursor;
        this.currentTurnInRound = snapshot.CurrentTurnInRound;
        this.roundsCompleted = snapshot.RoundsCompleted;
        this.wordsMastered = snapshot.WordsMastered;
        this.totalTurns = snapshot.TotalTurns;
        this.correctCount = snapshot.CorrectCount;
        this.promptUsesNativeLanguage = snapshot.PromptUsesNativeLanguage;
        this.userMode = string.IsNullOrWhiteSpace(snapshot.UserMode) ? "MultipleChoice" : snapshot.UserMode;
        this.activeSessionId = resumable.Id;
        this.sessionMarkedComplete = false;
        // A resumed run's answers were scored by whichever client gave them, not here.
        this.scoredAnswerThisRun = false;
        this.showResumePrompt = false;
        this.resumeRejected = false;

        if (this.roundWordOrder.Count == 0 || this.currentTurnInRound >= this.roundWordOrder.Count || this.currentTurnInRound >= TurnsPerRound)
        {
            if (!this.sessionItems.Any())
                this.sessionItems = this.vocabItems.ToList();

            this.SetSummaryVisible();
            this.currentItem = null;
            return;
        }

        this.currentTurnInRound = Math.Clamp(this.currentTurnInRound, 0, Math.Max(this.roundWordOrder.Count - 1, 0));
        await this.LoadSentenceHintsForBatchAsync(currentUserId, this.targetCefrLevel, this.batchPool);
        if (!this.IsPreferenceUser(currentUserId))
        {
            this.RejectResume(1);
            return;
        }
        if (saved.HasUnfinishedTurn && this.currentTurnInRound < this.roundWordOrder.Count)
        {
            // Another client saved this run while grading this question; that client scores it. Move past it
            // without scoring it here, as Next would.
            logger.LogInformation("Vocabulary quiz resumed a question another client was grading; moving past it without scoring it here.");
            this.currentItem = this.roundWordOrder[this.currentTurnInRound];
            await this.AdvanceFromCurrentItemAsync();
            return;
        }
        await this.LoadCurrentItem(preservePromptState: true);
    }

    [RelayCommand]
    async Task StartFreshSession()
    {
        await this.CloseImageFullscreenAsync();
        this.ResetSentenceHintFeature(VocabQuizSentenceHintTransition.Restart, cancelPendingLoad: true, clearCache: true);

        if (this.resumableSession != null)
        {
            try
            {
                var currentUserId = this.GetActiveUserId();
                if (string.IsNullOrWhiteSpace(currentUserId))
                {
                    this.RefuseLaunch(1);
                    return;
                }

                await sessionService.AbandonAsync(currentUserId, this.resumableSession.Id);
                if (!this.IsPreferenceUser(currentUserId))
                {
                    this.RefuseLaunch(1);
                    return;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to abandon the current vocabulary quiz session.");
            }
        }

        this.resumableSession = null;
        this.activeSessionId = null;
        this.sessionMarkedComplete = false;
        this.showResumePrompt = false;
        this.resumeRejected = false;
        await this.LoadVocabulary();
    }

    // ---- saved run ----
    async Task PersistSnapshotAsync()
    {
        var userId = this.GetActiveUserId();
        if (this.sessionMarkedComplete
            || this.showResumePrompt
            || this.resumeRejected
            || !this.activityTimerStarted
            || !string.IsNullOrEmpty(this.launchError)
            || string.IsNullOrWhiteSpace(userId)
            || string.IsNullOrWhiteSpace(this.launchContextKey))
            return;

        try
        {
            var snapshot = new VocabQuizSessionSnapshot
            {
                PlanItemId = this.planItemId,
                FocusVocabularyIds = this.focusVocabularyIds,
                ResourceIds = this.validatedResourceIds,
                DueOnly = this.DueOnly,
                SkillId = this.validatedSkillId,
                BatchPool = this.batchPool.Select(CreateBatchItemSnapshot).ToList(),
                RoundWordOrder = this.roundWordOrder.Select(item => item.Word.Id).ToList(),
                RoundCursor = this.roundCursor,
                CurrentTurnInRound = this.currentTurnInRound,
                RoundsCompleted = this.roundsCompleted,
                WordsMastered = this.wordsMastered,
                TotalTurns = this.totalTurns,
                CorrectCount = this.correctCount,
                SessionItemsWordIds = this.sessionItems.Select(item => item.Word.Id).ToList(),
                PromptUsesNativeLanguage = this.promptUsesNativeLanguage,
                UserMode = this.userMode
            };

            // The one saved format every client reads. This page saves only between questions, so it never holds
            // a graded, unscored answer.
            var saved = new VocabQuizSavedState
            {
                UserId = userId,
                PlanDate = planDateContext.ToUserLocal(DateTime.UtcNow),
                LaunchContextKey = this.launchContextKey,
                DisplayDirection = quizPrefs.DisplayDirection,
                TurnId = Guid.NewGuid().ToString("N"),
                Snapshot = snapshot,
                SummaryVisible = this.showSessionSummary
            };
            var session = await sessionService.SaveSnapshotAsync(userId, ActivitySessionTypes.VocabularyReview, this.launchContextKey, saved.Serialize());

            if (!this.IsPreferenceUser(userId))
            {
                this.RefuseLaunch(1);
                return;
            }
            this.activeSessionId = session?.Id;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to persist vocabulary quiz session snapshot");
        }
    }

    static VocabQuizBatchItemSnapshot CreateBatchItemSnapshot(VocabularyQuizItem item) => new()
    {
        WordId = item.Word.Id,
        SessionCorrectCount = item.SessionCorrectCount,
        SessionMCCorrect = item.SessionMCCorrect,
        SessionTextCorrect = item.SessionTextCorrect,
        PendingRecognitionCheck = item.PendingRecognitionCheck,
        LostKnownThisSession = item.LostKnownThisSession,
        WasCorrectThisSession = item.WasCorrectThisSession,
        IsDueOnlySession = item.IsDueOnlySession,
        RequiresFullSessionDemonstration = item.RequiresFullSessionDemonstration,
        UseKnownWordShortcut = item.UseKnownWordShortcut,
        RecognitionDemonstrationsBaseline = item.RecognitionDemonstrationsBaseline,
        ProductionDemonstrationsBaseline = item.ProductionDemonstrationsBaseline
    };

    enum SessionCompletion
    {
        /// <summary>Saved as complete, or there was no plan run to complete.</summary>
        Completed,
        /// <summary>Another client scored the round; the run stays in progress for it to finish.</summary>
        LeftInProgress,
        /// <summary>The profile changed; the launch was refused and the page says so.</summary>
        Refused,
        /// <summary>Saving failed; the learner was told and can try again.</summary>
        Failed,
    }

    async Task<SessionCompletion> CompleteActiveSessionAsync()
    {
        var currentUserId = this.GetActiveUserId();
        if (string.IsNullOrWhiteSpace(currentUserId))
        {
            this.RefuseLaunch(1);
            return SessionCompletion.Refused;
        }

        if (string.IsNullOrWhiteSpace(this.launchContextKey))
        {
            this.sessionMarkedComplete = true;
            return SessionCompletion.Completed;
        }

        try
        {
            if (!this.scoredAnswerThisRun && !await this.RoundWasScoredAsync(currentUserId))
            {
                logger.LogWarning("Vocabulary quiz run left in progress: no scored answer on the round's words since the run started.");
                return SessionCompletion.LeftInProgress;
            }
            if (!this.IsPreferenceUser(currentUserId))
            {
                this.RefuseLaunch(1);
                return SessionCompletion.Refused;
            }

            await sessionService.CompleteAsync(currentUserId, "VocabularyReview", this.launchContextKey);
            if (!this.IsPreferenceUser(currentUserId))
            {
                this.RefuseLaunch(1);
                return SessionCompletion.Refused;
            }
            this.activeSessionId = null;
            this.resumableSession = null;
            this.sessionMarkedComplete = true;
            return SessionCompletion.Completed;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to complete the current vocabulary quiz session.");
            toaster.Error(LocalizationManager.Strings.NativeCommon_SaveFailed);
            return SessionCompletion.Failed;
        }
    }

    /// <summary>True when a quiz answer on one of the round's words was scored since the in-progress run started (QuizRoundScoring).</summary>
    async Task<bool> RoundWasScoredAsync(string userId)
    {
        var run = await sessionService.GetResumableAsync(userId, ActivitySessionTypes.VocabularyReview, this.launchContextKey);
        if (run is null)
            return true;

        // Mastered words leave roundWordOrder mid-round; the round's full list is in sessionItems and vocabItems.
        var roundWordIds = this.roundWordOrder.Concat(this.vocabItems).Concat(this.sessionItems).Select(item => item.Word.Id);
        return await learningContexts.QuizRoundWasScoredAsync(userId, roundWordIds, run.StartedAt);
    }

    /// <summary>The run's saved state when it is valid and belongs to this learner and launch.</summary>
    VocabQuizSavedState? TryReadSavedState(string stateJson) =>
        VocabQuizSavedState.TryDeserialize(stateJson, out var state)
            && state is not null
            && string.Equals(state.UserId, this.GetActiveUserId(), StringComparison.Ordinal)
            && string.Equals(state.LaunchContextKey, this.launchContextKey, StringComparison.Ordinal)
                ? state
                : null;

    string GetActiveUserId() =>
        !string.IsNullOrWhiteSpace(this.activeUserId) && this.IsPreferenceUser(this.activeUserId) ? this.activeUserId : string.Empty;

    bool IsPreferenceUser(string? expectedUserId)
    {
        if (string.IsNullOrWhiteSpace(expectedUserId))
            return false;
        var currentUserId = preferences.Get(UserProfileRepository.ActiveProfileIdKey, string.Empty);
        return string.Equals(currentUserId, expectedUserId, StringComparison.Ordinal);
    }

    // ---- activity timer ----
    async Task<bool> EnsureActivityTimerStartedAsync(IReadOnlyCollection<string> vocabularyWordIds)
    {
        if (this.activityTimerStarted)
            return true;

        var currentUserId = this.GetActiveUserId();
        if (string.IsNullOrWhiteSpace(currentUserId))
        {
            this.RefuseLaunch(1);
            return false;
        }

        var resourceId = this.validatedResourceIds.Length == 1 ? this.validatedResourceIds[0] : null;
        var startCts = this.ResetActivityTimerStartCancellation();
        ActivityTimerLease? lease;
        bool startCanceled;
        try
        {
            lease = await activityTimer.StartValidatedSessionAsync(
                new ActivityTimerStartRequest(currentUserId, PlanActivityType.VocabularyReview, this.planItemId, resourceId, this.validatedSkillId, vocabularyWordIds),
                startCts.Token);
            startCanceled = startCts.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (startCts.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            this.CompleteActivityTimerStart(startCts);
        }

        if (startCanceled)
        {
            if (lease is not null)
                activityTimer.CancelSession(lease);
            return false;
        }

        if (lease is null || !this.IsPreferenceUser(currentUserId))
        {
            if (lease is not null)
                activityTimer.CancelSession(lease);
            this.RefuseLaunch(1);
            return false;
        }

        this.activityTimerLease = lease;
        this.activityTimerStarted = true;
        return true;
    }

    CancellationTokenSource ResetActivityTimerStartCancellation()
    {
        var previousCts = this.activityTimerStartCts;
        if (previousCts is not null)
        {
            previousCts.Cancel();
            if (!this.activityTimerStartInFlight)
                previousCts.Dispose();
        }

        var cts = new CancellationTokenSource();
        this.activityTimerStartCts = cts;
        this.activityTimerStartInFlight = true;
        return cts;
    }

    void CompleteActivityTimerStart(CancellationTokenSource completedCts)
    {
        if (ReferenceEquals(this.activityTimerStartCts, completedCts))
        {
            this.activityTimerStartInFlight = false;
            this.activityTimerStartCts = null;
        }
        completedCts.Dispose();
    }

    void CancelActivityTimerStart()
    {
        var cts = this.activityTimerStartCts;
        if (cts is null)
            return;
        try
        {
            cts.Cancel();
        }
        finally
        {
            if (!this.activityTimerStartInFlight)
            {
                cts.Dispose();
                if (ReferenceEquals(this.activityTimerStartCts, cts))
                    this.activityTimerStartCts = null;
            }
        }
    }

    void RefuseLaunch(int rejectedCount)
    {
        logger.LogWarning("Vocabulary quiz launch refused because {RejectedCount} references were unavailable.", Math.Max(rejectedCount, 1));
        this.launchError = LocalizationManager.Strings.VocabQuiz_LaunchUnavailable;
        this.showResumePrompt = false;
        this.resumeRejected = false;
        this.currentItem = null;
        this.batchPool.Clear();
        this.vocabItems.Clear();
        this.sessionItems.Clear();
        this.roundWordOrder.Clear();
        if (this.activityTimerLease is not null)
            activityTimer.CancelSession(this.activityTimerLease);
        this.activityTimerLease = null;
        this.activityTimerStarted = false;
        toaster.Warning(this.launchError);
        this.StateHasChanged();
    }

    void RejectResume(int rejectedCount)
    {
        logger.LogWarning("Vocabulary quiz resume refused because {RejectedCount} saved references were unavailable.", Math.Max(rejectedCount, 1));
        this.resumeRejected = true;
        this.showResumePrompt = true;
        this.currentItem = null;
        toaster.Warning(LocalizationManager.Strings.VocabQuiz_ResumeUnavailable);
        this.StateHasChanged();
    }

    // ---- sentence hints ----
    async Task LoadSentenceHintsForBatchAsync(string userId, string? cefrLevel, IReadOnlyCollection<VocabularyQuizItem> items)
    {
        this.CancelSentenceHintLoad();
        this.sentenceHintExpanded = false;
        this.sentenceHintsByWordId = new Dictionary<string, IReadOnlyList<VocabQuizSentenceHint>>(StringComparer.Ordinal);

        var normalizedUserId = userId.Trim();
        var wordIds = items
            .Select(item => item.Word.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (string.IsNullOrWhiteSpace(normalizedUserId) || wordIds.Length == 0)
        {
            logger.LogWarning("Skipping Vocab Quiz sentence-hint prefetch because the active user or batch is unavailable");
            return;
        }

        var requestVersion = Interlocked.Increment(ref this.sentenceHintLoadVersion);
        var cts = new CancellationTokenSource();
        this.sentenceHintLoadCts = cts;

        try
        {
            var hints = await exampleSentenceRepo.GetQuizHintsForWordsAsync(normalizedUserId, wordIds, cefrLevel, VocabQuizSentenceHintPolicy.MaxHintsPerTurn, cts.Token);
            if (!this.IsCurrentSentenceHintRequest(requestVersion, cts, normalizedUserId, wordIds))
                return;

            this.sentenceHintsByWordId = hints
                .GroupBy(hint => hint.VocabularyWordId, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => (IReadOnlyList<VocabQuizSentenceHint>)group.Take(VocabQuizSentenceHintPolicy.MaxHintsPerTurn).ToArray(),
                    StringComparer.Ordinal);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            logger.LogDebug("Vocab Quiz sentence-hint prefetch was canceled");
        }
        catch (Exception ex)
        {
            if (this.IsCurrentSentenceHintRequest(requestVersion, cts, normalizedUserId, wordIds))
                this.sentenceHintsByWordId = new Dictionary<string, IReadOnlyList<VocabQuizSentenceHint>>(StringComparer.Ordinal);
            logger.LogError(ex, "Failed to prefetch Vocab Quiz sentence hints for {WordCount} words", wordIds.Length);
        }
        finally
        {
            Interlocked.CompareExchange(ref this.sentenceHintLoadCts, null, cts);
            cts.Dispose();
        }
    }

    bool IsCurrentSentenceHintRequest(long requestVersion, CancellationTokenSource cts, string userId, IReadOnlyList<string> wordIds) =>
        requestVersion == Volatile.Read(ref this.sentenceHintLoadVersion)
        && ReferenceEquals(Volatile.Read(ref this.sentenceHintLoadCts), cts)
        && string.Equals(this.GetActiveUserId().Trim(), userId, StringComparison.Ordinal)
        && this.batchPool
            .Select(item => item.Word.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .SequenceEqual(wordIds, StringComparer.Ordinal);

    IReadOnlyList<VocabQuizSentenceHint> CurrentSentenceHints
    {
        get
        {
            if (this.currentItem?.Word == null || !this.sentenceHintsByWordId.TryGetValue(this.currentItem.Word.Id, out var prefetched))
                return Array.Empty<VocabQuizSentenceHint>();
            return VocabQuizSentenceHintPolicy.GetHintsForTurn(this.promptUsesNativeLanguage, prefetched);
        }
    }

    bool ShouldShowSentenceHintButton => VocabQuizSentenceHintPolicy.ShouldShowButton(this.promptUsesNativeLanguage, this.CurrentSentenceHints);

    [RelayCommand]
    void ToggleSentenceHintPanel()
    {
        this.sentenceHintExpanded = VocabQuizSentenceHintPolicy.GetExpandedState(this.sentenceHintExpanded, this.ShouldShowSentenceHintButton, VocabQuizSentenceHintTransition.Toggle);
        this.StateHasChanged();
    }

    void ResetSentenceHintFeature(VocabQuizSentenceHintTransition transition, bool cancelPendingLoad = false, bool clearCache = false)
    {
        this.sentenceHintExpanded = VocabQuizSentenceHintPolicy.GetExpandedState(this.sentenceHintExpanded, this.ShouldShowSentenceHintButton, transition);
        if (cancelPendingLoad)
            this.CancelSentenceHintLoad();
        if (clearCache)
            this.sentenceHintsByWordId = new Dictionary<string, IReadOnlyList<VocabQuizSentenceHint>>(StringComparer.Ordinal);
    }

    void CancelSentenceHintLoad()
    {
        Interlocked.Increment(ref this.sentenceHintLoadVersion);
        var cts = Interlocked.Exchange(ref this.sentenceHintLoadCts, null);
        if (cts == null)
            return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // it already finished
        }
    }

    // ---- learning details ----
    IReadOnlyList<InfoStat> BuildInfoStats()
    {
        var p = this.currentItem?.Progress;
        var culture = CultureInfo.CurrentUICulture;
        return
        [
            new(LocalizationManager.Strings.NativeVocabQuiz_Details_TotalAttempts, (p?.TotalAttempts ?? 0).ToString(culture)),
            new(LocalizationManager.Strings.NativeVocabQuiz_Details_CorrectAttempts, (p?.CorrectAttempts ?? 0).ToString(culture)),
            new(LocalizationManager.Strings.Accuracy, (p?.Accuracy ?? 0f).ToString("P0", culture)),
            new(LocalizationManager.Strings.NativeVocabQuiz_Details_CurrentStreak, (p?.CurrentStreak ?? 0f).ToString("F1", culture)),
            new(LocalizationManager.Strings.NativeVocabQuiz_Details_ProductionInStreak, $"{p?.ProductionInStreak ?? 0} / 2"),
            new(LocalizationManager.Strings.NativeVocabQuiz_Details_EffectiveStreak, (p?.EffectiveStreak ?? 0f).ToString("F1", culture)),
            new(LocalizationManager.Strings.NativeVocabQuiz_Details_MasteryScore, (p?.MasteryScore ?? 0f).ToString("P0", culture))
        ];
    }

    IReadOnlyList<InfoStat> BuildInfoSchedule()
    {
        var p = this.currentItem?.Progress;
        var culture = CultureInfo.CurrentUICulture;
        return
        [
            new(LocalizationManager.Strings.VocabWordEdit_NextReviewLabel, p?.NextReviewDate?.ToLocalTime().ToString("d", culture) ?? LocalizationManager.Strings.NotScheduled),
            new(LocalizationManager.Strings.NativeVocabQuiz_Details_ReviewInterval, LocalizationManager.Strings.NativeVocabQuiz_Details_DaysFormat(p?.ReviewInterval ?? 1)),
            new(LocalizationManager.Strings.NativeVocabQuiz_Details_EaseFactor, (p?.EaseFactor ?? 2.5f).ToString("F2", culture)),
            new(LocalizationManager.Strings.NativeVocabQuiz_Details_IsDueForReview, (p?.IsDueForReview == true ? LocalizationManager.Strings.Yes : LocalizationManager.Strings.No), p?.IsDueForReview == true)
        ];
    }

    IReadOnlyList<InfoStat> BuildInfoContext()
    {
        if (this.currentItem is not { } item)
            return [];
        var whyModeKey = this.WhyModeKey(item);
        var list = new List<InfoStat>
        {
            new(LocalizationManager.Strings.NativeVocabQuiz_Details_QuizMode, this.userMode == "Text" ? LocalizationManager.Strings.NativeVocabQuiz_Details_TextMode : LocalizationManager.Strings.NativeVocabQuiz_Details_MultipleChoiceMode),
            new(LocalizationManager.Strings.NativeVocabQuiz_Details_DueOnly, (this.DueOnly ? LocalizationManager.Strings.Yes : LocalizationManager.Strings.No)),
            new(LocalizationManager.Strings.NativeVocabQuiz_Details_WhyMode, L(whyModeKey))
        };
        if (whyModeKey == "NativeVocabQuiz_ModeFocusRecognition")
            list.Add(new(LocalizationManager.Strings.NativeVocabQuiz_Details_RecognitionDemonstrations, $"{Math.Clamp(item.Progress?.QuizRecognitionDemonstrations ?? 0, 0, 3)}/3"));
        return list;
    }

    /// <summary>Why this word is in its mode; the same rule and keys as the native Learning Details.</summary>
    string WhyModeKey(VocabularyQuizItem item) => item.PendingRecognitionCheck
        ? "NativeVocabQuiz_ModeRecognitionCheck"
        : this.userMode == "Text"
            ? item.RequiresFullSessionDemonstration && item.UseKnownWordShortcut
                ? "NativeVocabQuiz_ModeKnownConfirmation"
                : (item.Progress?.CurrentStreak ?? 0f) >= 3f
                    ? "NativeVocabQuiz_ModeLifetimeStreak"
                    : "NativeVocabQuiz_ModeMastery"
            : item.RequiresFullSessionDemonstration
                ? "NativeVocabQuiz_ModeFocusRecognition"
                : "NativeVocabQuiz_ModeBuildingRecognition";

    static string StatusKey(LearningStatus status) => status switch
    {
        LearningStatus.Known => "VocabWordEdit_StatusKnown",
        LearningStatus.Learning => "VocabWordEdit_StatusLearning",
        _ => "VocabWordEdit_StatusUnknown"
    };

    [RelayCommand]
    void ShowInfo()
    {
        if (this.currentItem == null)
            return;
        this.showInfoPanel = true;
        this.StateHasChanged();
    }

    // ---- leaving ----
    [RelayCommand]
    async Task GoBack()
    {
        await this.LeaveAsync();
        await navigator.GoBack();
    }

    async Task LeaveAsync()
    {
        if (this.disposeStarted)
            return;
        this.disposeStarted = true;
        // Leaving the quiz also ends any clip still being made.
        this.audioDisposed = true;
        this.audioLifetime.Cancel();
        await this.EndPromptAudioAsync();
        await this.CloseImageFullscreenAsync();
        this.CancelSentenceHintLoad();
        var autoAdvance = this.autoAdvanceCts;
        this.autoAdvanceCts = null;
        autoAdvance?.Cancel();
        try
        {
            await this.RecordPendingAttemptAsync();
            if (this.showSessionSummary)
                await this.CompleteActiveSessionAsync();
            else
                await this.PersistSnapshotAsync();
        }
        finally
        {
            this.CancelActivityTimerStart();
            activityTimer.PauseAndStopOwnedSession(this.activityTimerLease);
            this.activityTimerLease = null;
        }
    }

    public void Dispose() => _ = this.LeaveAsync();

    // ---- rounds ----
    [RelayCommand]
    async Task SetupNewRound()
    {
        this.showSessionSummary = false;

        // Remove mastered words from the batch pool
        this.batchPool.RemoveAll(i => i.ReadyToRotateOut);

        if (!this.batchPool.Any())
        {
            switch (await this.CompleteActiveSessionAsync())
            {
                case SessionCompletion.Completed:
                    toaster.Success(LocalizationManager.Strings.VocabQuiz_AllMasteredSessionComplete);
                    _ = confetti.FireAsync(ConfettiPreset.Fireworks);
                    break;
                case SessionCompletion.Failed:
                    // The summary stays, so Continue tries the save again.
                    this.SetSummaryVisible();
                    this.StateHasChanged();
                    return;
                case SessionCompletion.Refused:
                    return;
            }
            await this.GoBack();
            return;
        }

        // F1: need-weighted sampling WITHOUT replacement across rounds on the plan path (a rotating window keeps
        // overdue priority and shows every word before any repeats); the legacy path draws from the whole pool.
        // Within a round the order is always shuffled.
        if (this.usingFocusVocabularyIds)
        {
            var (window, nextCursor) = RoundSampler.NextWindow(this.batchPool, this.roundCursor, ActiveWordCount);
            this.roundCursor = nextCursor;
            this.vocabItems = window;
        }
        else
        {
            this.vocabItems = this.batchPool.OrderBy(_ => Guid.NewGuid()).Take(ActiveWordCount).ToList();
        }

        this.roundWordOrder = this.vocabItems.OrderBy(_ => Guid.NewGuid()).ToList();
        this.currentTurnInRound = 0;
        await this.LoadCurrentItem();
        await this.PersistSnapshotAsync();
        this.StateHasChanged();
    }

    async Task LoadCurrentItem(bool preservePromptState = false)
    {
        // Play is refused until the next turn (or the round summary) is in place.
        this.promptContextChanges++;
        bool turnShown;
        try
        {
            turnShown = await this.ShowCurrentItemAsync(preservePromptState);
        }
        finally
        {
            this.promptContextChanges--;
        }
        this.StateHasChanged();

        if (turnShown && quizPrefs.AutoPlayVocabAudio && this.audioPromptAvailable)
            _ = this.PlayWordAudio();
    }

    /// <summary>Shows the current turn, or the round summary when the round is complete (false).</summary>
    async Task<bool> ShowCurrentItemAsync(bool preservePromptState)
    {
        // A clip the previous turn requested or started never plays on this one or the summary.
        await this.EndPromptAudioAsync();
        await this.CloseImageFullscreenAsync();
        this.ResetSentenceHintFeature(VocabQuizSentenceHintTransition.LoadCurrentItem);

        if (this.currentTurnInRound >= this.roundWordOrder.Count || this.currentTurnInRound >= TurnsPerRound)
        {
            this.roundsCompleted++;
            this.HandleMasteredWords();
            this.sessionItems = this.vocabItems.ToList();
            this.SetSummaryVisible();
            return false;
        }

        this.currentItem = this.roundWordOrder[this.currentTurnInRound];
        this.ResetSentenceShortcutState();
        if (!preservePromptState)
            this.promptUsesNativeLanguage = this.ShouldUseNativePrompt();

        this.questionText = this.GetPromptText(this.currentItem.Word);
        this.correctAnswer = this.GetAnswerText(this.currentItem.Word);
        this.UserInput = "";
        this.userGuess = "";
        this.showAnswer = false;
        this.choicesRevealed = false;
        this.feedbackMessage = "";
        this.isCorrect = false;
        this.requireCorrectTyping = false;

        if (!preservePromptState || string.IsNullOrWhiteSpace(this.userMode))
            this.userMode = this.currentItem.ChooseInteractionMode();

        if (this.userMode == "MultipleChoice")
        {
            this.ChoiceOptions = this.GenerateChoiceOptions(this.currentItem);
            this.audioAnswerModeAvailable = await this.CanUseAudioAnswerModeAsync(this.ChoiceOptions);
        }
        else
        {
            this.ChoiceOptions = [];
            this.audioAnswerModeAvailable = false;
        }

        // #193: availability follows the prompt side (native or target), not always the target.
        this.audioPromptAvailable = await this.CanPlayAudioAsync(this.GetPromptAudioText(this.currentItem.Word), this.GetPromptAudioLanguage(this.currentItem.Word));
        this.ApplyPromptPreferences();

        this.responseTimer.Restart();
        return true;
    }

    void SetSummaryVisible()
    {
        this.showSessionSummary = true;
        this.SummaryRows = this.sessionItems.Select(item =>
        {
            // Issue 245: a word the learner marked Known is not a wrong answer.
            var (icon, key, good) = item.MarkedKnownByLearner
                ? (MaterialSymbolsFont.Verified, "Vocabulary_Known", true)
                : item.WasCorrectThisSession
                    ? (item.ReadyToRotateOut
                        ? (MaterialSymbolsFont.Check_circle, "VocabQuiz_Mastered", true)
                        : (MaterialSymbolsFont.Check, "Common_Correct", true))
                    : (MaterialSymbolsFont.Cancel, "Common_Incorrect", false);
            return new QuizSummaryRow(icon, L(key), good, item.Word.TargetLanguageTerm ?? "", item.Word.NativeLanguageTerm ?? "");
        }).ToList();

        if (this.sessionItems.Any(x => x.ReadyToRotateOut))
            _ = confetti.FireAsync(ConfettiPreset.Burst);
    }

    void HandleMasteredWords()
    {
        var mastered = this.vocabItems.Where(i => i.ReadyToRotateOut).ToList();
        foreach (var item in mastered)
        {
            this.vocabItems.Remove(item);
            this.batchPool.Remove(item);
            this.wordsMastered++;
        }
    }

    // ---- multiple choice ----
    IReadOnlyList<QuizChoiceItem> GenerateChoiceOptions(VocabularyQuizItem item)
    {
        // #190: distractors come from the full vocabulary scope, not just the active round.
        var pool = this.distractorScope.Count > 0
            ? (IEnumerable<VocabularyWord>)this.distractorScope
            : this.vocabItems.Select(v => v.Word);

        return VocabQuizSourcePolicy.CreateMultipleChoiceOptions(item.Word, pool.ToList(), this.promptUsesNativeLanguage)
            .Select((option, index) => new QuizChoiceItem(
                index,
                option.Text,
                option.Text,
                this.promptUsesNativeLanguage ? option.Word.Language ?? this.targetLanguage : this.nativeLanguage)
            {
                SelectCommand = this.SelectChoiceCommand,
                PlayCommand = this.PlayChoiceAudioCommand
            })
            .ToList();
    }

    /// <summary>Applies the turn's state to each option button (the original's per-option classes).</summary>
    void RefreshChoices()
    {
        var hidden = this.ChoicesHidden;
        var audio = this.ShowAudioChoiceControls;
        foreach (var option in this.ChoiceOptions)
        {
            option.ShowAudio = audio;
            option.DisplayText = audio ? LocalizationManager.Strings.VocabQuiz_OptionLabelFormat(option.Letter) : option.Text;
            option.PlayLabel = LocalizationManager.Strings.NativeVocabQuiz_PlayChoiceFormat(option.Letter);
            option.IsEnabled = !this.showAnswer && !hidden;
            option.CanPlay = !this.isPlayingAudio && !hidden;
            option.Blur = hidden ? 0.15 : 1;
            option.State = this.showAnswer
                ? string.Equals(option.Text, this.correctAnswer, StringComparison.OrdinalIgnoreCase)
                    ? ChoiceState.Correct
                    : string.Equals(option.Text, this.userGuess, StringComparison.OrdinalIgnoreCase) ? ChoiceState.Wrong : ChoiceState.Normal
                : string.Equals(option.Text, this.userGuess, StringComparison.OrdinalIgnoreCase) ? ChoiceState.Selected : ChoiceState.Normal;
        }
    }

    bool ShowAudioChoiceControls => this.userMode == "MultipleChoice"
        && this.promptUsesNativeLanguage
        && quizPrefs.UseAudioPrompt
        && this.audioAnswerModeAvailable;

    /// <summary>Issue 791: Show answers (or a tap on the blurred group) reveals hidden options.</summary>
    [RelayCommand]
    void RevealChoices()
    {
        this.choicesRevealed = true;
        this.StateHasChanged();
    }

    [RelayCommand]
    async Task SelectChoice(QuizChoiceItem option)
    {
        if (this.showAnswer || this.ChoicesHidden)
            return;
        this.userGuess = option.Text;
        await this.CheckAnswer();
    }

    /// <summary>Keyboard 1-4: the multiple-choice option at that position.</summary>
    [RelayCommand]
    Task PickChoice(string number)
    {
        if (!this.ShowQuestion || !this.IsMultipleChoice || !int.TryParse(number, out var n) || n < 1 || n > this.ChoiceOptions.Count)
            return Task.CompletedTask;
        return this.SelectChoice(this.ChoiceOptions[n - 1]);
    }

    /// <summary>
    /// Keyboard Enter: continue after a round summary, go to the next word once answered, show hidden choices, or
    /// submit a typed answer.
    /// </summary>
    [RelayCommand]
    Task Advance()
    {
        if (this.ShowSessionSummary)
            return this.SetupNewRound();
        if (!this.ShowQuestion)
            return Task.CompletedTask;
        if (this.ShowNext)
            return this.NextItem();
        if (this.IsMultipleChoice && this.ChoicesHidden)
        {
            this.RevealChoices();
            return Task.CompletedTask;
        }
        return this.IsTextMode ? this.SubmitText() : Task.CompletedTask;
    }

    [RelayCommand]
    async Task SubmitText()
    {
        if (!this.CanSubmitText)
            return;
        if (this.requireCorrectTyping)
            await this.NextItem();
        else
            await this.CheckAnswer();
    }

    async Task CheckAnswer()
    {
        if (this.currentItem == null)
            return;
        this.responseTimer.Stop();

        var answer = this.userMode == "MultipleChoice" ? this.userGuess : this.UserInput;
        if (string.IsNullOrWhiteSpace(answer))
            return;

        // The source and native heads share the same isolated Text/MC verdict.
        var matchResult = VocabQuizSourcePolicy.EvaluateAnswer(this.userMode, answer, this.correctAnswer);
        this.isCorrect = matchResult.IsCorrect;
        var fuzzyCompleteForm = this.userMode == "Text" ? matchResult.CompleteForm : null;
        this.showAnswer = true;
        this.sentenceHintExpanded = VocabQuizSentenceHintPolicy.GetExpandedState(this.sentenceHintExpanded, this.ShouldShowSentenceHintButton, VocabQuizSentenceHintTransition.AnswerFeedback);

        // Session counters are cumulative and never reset on wrong answers (spec 1.2.3).
        if (this.isCorrect)
        {
            this.currentItem.SessionCorrectCount++;
            if (this.userMode == "MultipleChoice")
            {
                this.currentItem.SessionMCCorrect++;
                // Correct MC clears the gentle demotion flag (spec 1.2.1)
                this.currentItem.PendingRecognitionCheck = false;
            }
            else
            {
                this.currentItem.SessionTextCorrect++;
            }
            this.currentItem.WasCorrectThisSession = true;
        }
        else if (this.userMode == "Text")
        {
            // Wrong text answer: gentle demotion, multiple choice next time (spec 1.2.1)
            this.currentItem.PendingRecognitionCheck = true;
        }

        this.feedbackMessage = this.isCorrect && fuzzyCompleteForm != null
            ? LocalizationManager.Strings.NativeVocabQuiz_FuzzyFeedbackFormat(fuzzyCompleteForm)
            : this.isCorrect
                ? LocalizationManager.Strings.NativeVocabQuiz_CorrectFeedback
                : LocalizationManager.Strings.NativeVocabQuiz_IncorrectFeedbackFormat(this.correctAnswer);

        this.showMnemonicTextHint = this.showAnswer && this.isCorrect && quizPrefs.ShowMnemonicImage
            && !string.IsNullOrWhiteSpace(this.currentItem.Word.MnemonicText);

        if (this.HasPromptImage && quizPrefs.ShowMnemonicImage)
        {
            this.showPhotoPromptControl = true;
            this.showMnemonicImage = quizPrefs.UsePhotoPrompt || this.isCorrect;
        }

        // Recording is deferred so the learner can override before it is saved.
        var attemptUserId = this.GetActiveUserId();
        if (string.IsNullOrWhiteSpace(attemptUserId))
        {
            this.RefuseLaunch(1);
            return;
        }

        this.pendingAttempt = new VocabularyAttempt
        {
            VocabularyWordId = this.currentItem.Word.Id,
            UserId = attemptUserId,
            Activity = "VocabularyQuiz",
            InputMode = this.userMode,
            WasCorrect = this.isCorrect,
            DifficultyWeight = VocabularyMasteryCalculator.QuizAttemptWeight(this.userMode),
            ContextType = "Isolated",
            UserInput = answer,
            ExpectedAnswer = this.correctAnswer,
            ResponseTimeMs = (int)this.responseTimer.ElapsedMilliseconds
        };

        this.totalTurns++;
        if (this.isCorrect)
            this.correctCount++;

        if (!this.isCorrect && this.userMode == "Text")
        {
            this.requireCorrectTyping = true;
            this.UserInput = "";
        }

        this.StateHasChanged();

        // Auto-advance after showing the answer (not when the learner must retype it)
        if (!this.requireCorrectTyping)
            this.ScheduleAutoAdvance();
    }

    void ScheduleAutoAdvance()
    {
        this.autoAdvanceCts?.Cancel();
        this.autoAdvanceCts = new CancellationTokenSource();
        _ = this.AutoAdvanceAsync(this.autoAdvanceCts.Token);
    }

    async Task AutoAdvanceAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(quizPrefs.AutoAdvanceDuration, token);
            if (!token.IsCancellationRequested)
                await this.NextItem();
        }
        catch (TaskCanceledException)
        {
            // Next, override or leaving cancelled it
        }
    }

    [RelayCommand]
    async Task NextItem()
    {
        this.ResetSentenceHintFeature(VocabQuizSentenceHintTransition.LoadCurrentItem);
        this.autoAdvanceCts?.Cancel();
        await this.CloseImageFullscreenAsync();
        await this.RecordPendingAttemptAsync();
        await this.AdvanceFromCurrentItemAsync();
    }

    /// <summary>Moves from the answered current item to the next one or the round summary.</summary>
    async Task AdvanceFromCurrentItemAsync(bool countMastered = true)
    {
        // Immediate rotation (spec 1.3): a word mastered mid-round leaves the round
        if (this.currentItem != null && this.currentItem.ReadyToRotateOut)
        {
            this.roundWordOrder.Remove(this.currentItem);
            this.batchPool.Remove(this.currentItem);
            if (countMastered)
                this.wordsMastered++;

            if (this.roundWordOrder.Count == 0 || this.currentTurnInRound >= this.roundWordOrder.Count)
            {
                this.roundsCompleted++;
                this.sessionItems = this.vocabItems.ToList();
                this.requireCorrectTyping = false;
                this.showMnemonicImage = false;
                this.showInfoPanel = false;
                // The summary is set first, so a Play tap handled while the clip is being stopped is refused.
                this.SetSummaryVisible();
                await this.EndPromptAudioAsync();
                await this.PersistSnapshotAsync();
                this.StateHasChanged();
                return;
            }
            // the next word slides into the current index
        }
        else
        {
            this.currentTurnInRound++;
        }

        this.requireCorrectTyping = false;
        this.showMnemonicImage = false;
        this.showInfoPanel = false;
        await this.LoadCurrentItem();
        await this.PersistSnapshotAsync();
        this.StateHasChanged();
    }

    /// <summary>Saves the deferred attempt: once per question, as answered or after "I was correct".</summary>
    async Task RecordPendingAttemptAsync()
    {
        if (this.pendingAttempt == null)
            return;
        var attempt = this.pendingAttempt;
        this.pendingAttempt = null;

        var currentUserId = this.GetActiveUserId();
        if (string.IsNullOrWhiteSpace(currentUserId) || !string.Equals(attempt.UserId, currentUserId, StringComparison.Ordinal))
        {
            this.RefuseLaunch(1);
            return;
        }

        try
        {
            // IsKnown before recording, to detect its loss (spec 4.3.1)
            var wasKnownBefore = this.currentItem?.IsKnown ?? false;

            var updatedProgress = await progressService.RecordAttemptAsync(attempt);
            this.scoredAnswerThisRun = true;
            if (!this.IsPreferenceUser(attempt.UserId))
            {
                this.RefuseLaunch(1);
                return;
            }
            if (this.currentItem != null)
            {
                this.currentItem.Progress = updatedProgress;

                if (wasKnownBefore && !this.currentItem.IsKnown)
                    this.currentItem.LostKnownThisSession = true;

                // Re-qualifying as Known after a loss gets the shorter 14-day interval (spec 4.3.1)
                if (this.currentItem.LostKnownThisSession && this.currentItem.IsKnown)
                {
                    updatedProgress.ReviewInterval = 14;
                    updatedProgress.NextReviewDate = DateTime.UtcNow.AddDays(14);
                    await progressService.UpdateProgressAsync(updatedProgress);
                }
            }

            cacheService.InvalidateVocabSummary();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to record attempt");
        }
    }

    [RelayCommand]
    async Task OverrideAsCorrect()
    {
        if (this.currentItem is null)
            return;
        this.autoAdvanceCts?.Cancel();
        this.isCorrect = true;
        this.requireCorrectTyping = false;
        this.feedbackMessage = LocalizationManager.Strings.VocabQuiz_MarkedCorrect;

        // The shared session-state change (clears PendingRecognitionCheck for both modes).
        this.currentItem.ApplyOverrideAsCorrect(this.userMode);

        if (this.pendingAttempt != null)
            this.pendingAttempt.WasCorrect = true;
        await this.RecordPendingAttemptAsync();

        this.correctCount++;
        this.StateHasChanged();
        this.ScheduleAutoAdvance();
    }

    // ---- More menu ----
    bool CanOpenMore() => this.currentItem != null && !this.isSentenceShortcutMode && !this.showAnswer && !this.requireCorrectTyping
        && !this.showSessionSummary && !this.showResumePrompt && string.IsNullOrEmpty(this.launchError);

    [RelayCommand(CanExecute = nameof(CanOpenMore))]
    async Task More()
    {
        if (!this.CanOpenMore())
            return;

        var useInSentence = "Use in a sentence"; // hard-coded in the original too
        var textToggle = this.showTextWithPhoto ? LocalizationManager.Strings.VocabQuiz_HideText : LocalizationManager.Strings.VocabQuiz_ShowText;
        var markKnown = LocalizationManager.Strings.Vocabulary_MarkKnown;
        var options = new List<string> { useInSentence };
        if (this.IsTextToggleEligible && !this.isSavingTextToggle)
            options.Add(textToggle);
        // docs/known-words-plan.md: Mark Known for the word on screen, in Learner-led only.
        if (this.learningMode == LearningMode.LearnerLed && this.currentItem?.Word != null)
            options.Add(markKnown);

        var choice = await dialogs.ActionSheet(LocalizationManager.Strings.Activity_VocabQuiz, LocalizationManager.Strings.Common_Cancel, null, options.ToArray());
        if (choice == useInSentence)
            await this.OpenSentenceShortcut();
        else if (choice == textToggle)
            await this.ToggleShowTextWithPhotoAsync();
        else if (choice == markKnown)
            await this.MarkCurrentWordKnownAsync();
    }

    /// <summary>
    /// Mark Known: the word is marked through the one owner-scoped save, leaves the session without counting as
    /// mastered in it, and the next question shows. A refused or failed mark leaves the question as it was.
    /// </summary>
    async Task MarkCurrentWordKnownAsync()
    {
        if (this.isMarkingKnown || this.showAnswer || this.requireCorrectTyping || this.isSentenceShortcutMode || this.currentItem?.Word is not { } word)
            return;
        var userId = this.GetActiveUserId();
        if (string.IsNullOrEmpty(userId))
            return;
        this.isMarkingKnown = true;
        try
        {
            var marked = await progressService.SetLearnerMarkAsync([word.Id], VocabularyLearnerAction.MarkKnown, userId);
            if (marked.Changed == 0)
            {
                toaster.Warning(L(marked.RefusalKey ?? "Vocabulary_MarkRefusedNotYours"));
                return;
            }
            var item = this.currentItem;
            if (item?.Word?.Id != word.Id)
                return;
            item.Progress = await progressService.GetProgressAsync(word.Id, userId) ?? item.Progress;
            cacheService.InvalidateVocabSummary();
            this.ResetSentenceHintFeature(VocabQuizSentenceHintTransition.LoadCurrentItem);
            this.autoAdvanceCts?.Cancel();
            this.pendingAttempt = null;
            // A marked word is not one mastered in this session.
            await this.AdvanceFromCurrentItemAsync(countMastered: false);
            toaster.Success(LocalizationManager.Strings.VocabQuiz_MarkKnownDone);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Vocab Quiz Mark Known failed for {WordId}", word.Id);
            toaster.Error(LocalizationManager.Strings.NativeVocabulary_MarkFailed);
        }
        finally
        {
            this.isMarkingKnown = false;
        }
    }

    async Task ToggleShowTextWithPhotoAsync()
    {
        if (this.isSavingTextToggle)
            return;
        this.isSavingTextToggle = true;

        var previousValue = this.showTextWithPhoto;
        this.showTextWithPhoto = !this.showTextWithPhoto;
        this.StateHasChanged();

        try
        {
            var userId = this.GetActiveUserId();
            var saved = !string.IsNullOrWhiteSpace(userId)
                && await userProfileRepo.SaveVocabQuizShowTextWithPhotoAsync(userId, this.showTextWithPhoto)
                && this.IsPreferenceUser(userId);
            if (!saved)
            {
                logger.LogWarning("ToggleShowTextWithPhoto: save failed — reverting");
                this.showTextWithPhoto = previousValue;
                toaster.Error(LocalizationManager.Strings.VocabQuiz_TextToggleSaveFailed);
            }
        }
        finally
        {
            this.isSavingTextToggle = false;
            this.StateHasChanged();
        }
    }

    // ---- use in a sentence ----
    sealed record GradedSentence(SentenceShortcutResult Result, bool Failed);
    bool aiNotConfigured;

    void ResetSentenceShortcutState()
    {
        this.isSentenceShortcutMode = false;
        this.isSentenceShortcutSubmitting = false;
        this.SentenceShortcutInput = "";
        this.sentenceShortcutSuccessCount = 0;
        this.sentenceShortcutResults.Clear();
        this.SentenceResults = [];
    }

    async Task OpenSentenceShortcut()
    {
        if (this.currentItem?.Word == null)
            return;

        this.ResetSentenceHintFeature(VocabQuizSentenceHintTransition.SentenceShortcut);
        this.autoAdvanceCts?.Cancel();
        this.pendingAttempt = null;
        this.ResetSentenceShortcutState();
        this.isSentenceShortcutMode = true;

        // B70: no prompt audio while the learner writes.
        await this.EndPromptAudioAsync();
        this.StateHasChanged();
    }

    [RelayCommand]
    void CancelSentenceShortcut()
    {
        if (this.isSentenceShortcutSubmitting)
            return;
        this.isSentenceShortcutMode = false;
        this.SentenceShortcutInput = "";
        this.sentenceShortcutSuccessCount = 0;
        this.sentenceShortcutResults.Clear();
        this.SentenceResults = [];
        this.StateHasChanged();
    }

    [RelayCommand]
    async Task ContinueAfterSentenceShortcut()
    {
        // Issue 438: a card with nothing graded has no Continue; refuse a call that still arrives.
        if (this.isSentenceShortcutSubmitting || this.NoSentenceCouldBeGraded)
            return;
        this.ResetSentenceShortcutState();
        await this.NextItem();
    }

    bool NoSentenceCouldBeGraded => this.sentenceShortcutResults.Count > 0 && this.sentenceShortcutResults.All(result => result.GradeUnavailable);

    [RelayCommand]
    async Task SubmitSentenceShortcut()
    {
        if (this.currentItem?.Word == null || this.isSentenceShortcutSubmitting)
            return;
        var item = this.currentItem;

        var sentenceEntries = SplitSentenceEntries(this.SentenceShortcutInput);
        if (sentenceEntries.Count == 0)
        {
            toaster.Warning(LocalizationManager.Strings.VocabQuiz_WriteSentenceFirst);
            return;
        }

        this.isSentenceShortcutSubmitting = true;
        this.sentenceShortcutResults.Clear();
        this.sentenceShortcutSuccessCount = 0;
        this.SentenceResults = [];
        this.StateHasChanged();

        try
        {
            var userId = this.GetActiveUserId();
            if (string.IsNullOrWhiteSpace(userId))
            {
                this.RefuseLaunch(1);
                return;
            }

            var responseTimeMs = this.responseTimer.IsRunning ? (int)this.responseTimer.ElapsedMilliseconds : 0;
            var graded = new List<GradedSentence>(sentenceEntries.Count);
            foreach (var sentenceText in sentenceEntries)
                graded.Add(await this.GradeSentenceAsync(sentenceText, item.Word));

            var gradedResults = graded.Select(x => x.Result).ToList();
            var gradingFailureCount = graded.Count(x => x.Failed);
            var creditedResults = gradedResults.Where(result => result.UsageCorrect).ToList();
            this.sentenceShortcutSuccessCount = creditedResults.Count;

            foreach (var result in creditedResults)
            {
                item.Progress = await progressService.RecordAttemptAsync(new VocabularyAttempt
                {
                    VocabularyWordId = item.Word.Id,
                    UserId = userId,
                    Activity = "VocabularyQuiz",
                    InputMode = InputMode.Text.ToString(),
                    WasCorrect = result.UsageCorrect,
                    DifficultyWeight = 2.5f,
                    ContextType = "Sentence",
                    UserInput = result.Sentence,
                    ExpectedAnswer = item.Word.TargetLanguageTerm,
                    ResponseTimeMs = responseTimeMs
                });
                this.scoredAnswerThisRun = true;
                item.SessionCorrectCount++;
                item.SessionTextCorrect++;
            }

            this.sentenceShortcutResults.Clear();
            this.sentenceShortcutResults.AddRange(gradedResults);
            this.SentenceResults = gradedResults.Select(ToRow).ToList();

            if (this.sentenceShortcutSuccessCount > 0)
                item.WasCorrectThisSession = true;

            // An ungraded sentence is not a turn; one whose target word was unconfirmed was graded and is (#437).
            this.totalTurns += gradedResults.Count(result => !result.GradeUnavailable);
            this.correctCount += this.sentenceShortcutSuccessCount;
            cacheService.InvalidateVocabSummary();
            // Issue 649: a submission with nothing graded keeps the learner's text, so Retry sends it again.
            if (!this.NoSentenceCouldBeGraded)
                this.SentenceShortcutInput = string.Empty;

            if (this.aiNotConfigured)
            {
                this.aiNotConfigured = false;
                toaster.AiNotConfigured(navigator);
            }
            else
            {
                this.ToastSentenceResults(item, gradingFailureCount);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to grade sentence shortcut for word {Word}", item.Word.TargetLanguageTerm);
            toaster.Error(LocalizationManager.Strings.VocabQuiz_SentenceGradeFailedNoChange);
        }
        finally
        {
            this.isSentenceShortcutSubmitting = false;
            this.StateHasChanged();
        }
    }

    void ToastSentenceResults(VocabularyQuizItem item, int gradingFailureCount)
    {
        var counted = LocalizationManager.Strings.NativeVocabQuiz_SentenceResultsFormat(this.sentenceShortcutSuccessCount, this.sentenceShortcutResults.Count, item.Word.TargetLanguageTerm);
        if (this.sentenceShortcutSuccessCount == this.sentenceShortcutResults.Count)
            toaster.Success(counted);
        else if (this.sentenceShortcutSuccessCount > 0)
            toaster.Info(gradingFailureCount > 0 ? $"{counted} {LocalizationManager.Strings.VocabQuiz_SomeSentencesUngraded}" : counted);
        else if (gradingFailureCount == this.sentenceShortcutResults.Count)
            toaster.Warning(LocalizationManager.Strings.VocabQuiz_SentencesGradeUnavailable);
        else
            toaster.Warning(LocalizationManager.Strings.VocabQuiz_SentenceTryAnotherFormat(item.Word.TargetLanguageTerm));
    }

    async Task<GradedSentence> GradeSentenceAsync(string sentenceText, VocabularyWord word)
    {
        try
        {
            var grade = await teacher.GradeTargetWordSentence(sentenceText, word, this.targetLanguage, this.nativeLanguage);
            var targetAnalysis = VocabQuizSentenceUsagePolicy.GetTargetWordAnalysis(grade, word);
            if (targetAnalysis == null)
            {
                return new GradedSentence(new SentenceShortcutResult(
                    sentenceText,
                    false,
                    LocalizationManager.Strings.NativeVocabQuiz_SentenceTargetUnconfirmedFormat(word.TargetLanguageTerm),
                    grade?.Accuracy ?? 0,
                    grade?.Fluency ?? 0,
                    grade?.AccuracyExplanation ?? string.Empty,
                    grade?.FluencyExplanation ?? string.Empty,
                    grade?.GrammarNotes?.RecommendedTranslation ?? string.Empty,
                    grade?.GrammarNotes?.Explanation ?? string.Empty), true);
            }

            var usageCorrect = targetAnalysis.UsageCorrect;
            var usageExplanation = string.IsNullOrWhiteSpace(targetAnalysis.UsageExplanation)
                ? usageCorrect
                    ? LocalizationManager.Strings.NativeVocabQuiz_SentenceMeaningfulFormat(word.TargetLanguageTerm)
                    : LocalizationManager.Strings.NativeVocabQuiz_SentenceUnclearFormat(word.TargetLanguageTerm)
                : targetAnalysis.UsageExplanation;

            return new GradedSentence(new SentenceShortcutResult(
                sentenceText,
                usageCorrect,
                usageExplanation,
                grade?.Accuracy ?? 0,
                grade?.Fluency ?? 0,
                grade?.AccuracyExplanation ?? string.Empty,
                grade?.FluencyExplanation ?? string.Empty,
                grade?.GrammarNotes?.RecommendedTranslation ?? string.Empty,
                grade?.GrammarNotes?.Explanation ?? string.Empty), false);
        }
        catch (Exception sentenceEx)
        {
            logger.LogWarning(sentenceEx, "Failed to grade a sentence for word {Word}", word.TargetLanguageTerm);
            if (sentenceEx is AiNotConfiguredException)
                this.aiNotConfigured = true;
            return new GradedSentence(new SentenceShortcutResult(sentenceText, false, LocalizationManager.Strings.NativeVocabQuiz_SentenceGradeUnavailable, 0, 0, string.Empty, string.Empty, string.Empty, string.Empty)
            {
                GradeUnavailable = true
            }, true);
        }
    }

    static SentenceResultRow ToRow(SentenceShortcutResult r) => new(
        r.Sentence,
        r.GradeUnavailable,
        r.UsageCorrect,
        r.UsageCorrect ? LocalizationManager.Strings.VocabQuiz_CountsTowardMastery : LocalizationManager.Strings.VocabQuiz_NeedsAnotherTry,
        $"{LocalizationManager.Strings.Common_Accuracy}: {(int)r.Accuracy}% · {LocalizationManager.Strings.Writing_Fluency}: {(int)r.Fluency}%",
        r.UsageExplanation,
        r.RecommendedSentence,
        r.AccuracyExplanation,
        r.FluencyExplanation,
        r.GrammarNotes);

    static List<string> SplitSentenceEntries(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return new List<string>();

        return Regex
            .Split(input.Trim(), @"(?:\r?\n)+|(?<=[.!?。！？])")
            .Select(part => part.Trim())
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    readonly UiAudioPlayerSession nativeAudio = new();
    readonly CancellationTokenSource audioLifetime = new();
    // The current prompt or choice playback. Cancelled when the prompt context changes (Use in a sentence, the
    // next turn, Back), so its clip never plays out of context.
    CancellationTokenSource? promptPlayback;
    // Above zero while LoadCurrentItem moves to the next turn or the summary: Play is refused.
    int promptContextChanges;
    bool audioDisposed;
    UiSpeechClipCache? clipCache;
    UiSpeechClipCache ClipCache => this.clipCache ??= new UiSpeechClipCache(streamHistoryRepo, fileSystem, logger);

    // ---- audio ----
    [RelayCommand]
    async Task PlayWordAudio()
    {
        if (this.currentItem?.Word == null)
            return;
        // #193: play the prompt side, so a native-language prompt never speaks the answer.
        await this.PlayAudioTextAsync(this.GetPromptAudioText(this.currentItem.Word), this.GetPromptAudioLanguage(this.currentItem.Word));
    }

    [RelayCommand]
    Task PlayChoiceAudio(QuizChoiceItem option) => this.ChoicesHidden ? Task.CompletedTask : this.PlayAudioTextAsync(option.AudioText, option.AudioLanguage);

    async Task PlayAudioTextAsync(string text, string language)
    {
        // An autoplay queued before "Use in a sentence" opened must not start there (B70), and no prompt plays
        // while the turn is changing or on the round summary.
        if (this.audioDisposed || this.isPlayingAudio || this.isSentenceShortcutMode || this.promptContextChanges > 0
            || this.showSessionSummary || string.IsNullOrWhiteSpace(text))
            return;
        this.isPlayingAudio = true;
        this.StateHasChanged();
        var playback = CancellationTokenSource.CreateLinkedTokenSource(this.audioLifetime.Token);
        this.promptPlayback = playback;

        try
        {
            var voiceId = voicePrefs.GetVoiceForLanguage(language);
            // An engine that returns audio goes through the owner's clip cache (synthesized once, then played from
            // AudioCache); synthesis runs for the page's lifetime, so a clip still being made when the prompt
            // changes is finished and cached, and only its playback is dropped. The device's own voice speaks
            // directly.
            var status = await UiSpeechPlayback.PlayAsync(
                this.ClipCache, speechService, audioPlayerFactory, this.nativeAudio,
                text, voiceId, 0.85f, connectivity.IsInternetAvailable, "word",
                this.audioLifetime.Token, playback.Token);
            if (this.audioDisposed || playback.IsCancellationRequested)
                return;
            switch (status)
            {
                case UiSpeechClipStatus.Offline:
                    this.EnableTextFallback();
                    toaster.Warning(LocalizationManager.Strings.OfflineAudioUnavailable);
                    break;
                case UiSpeechClipStatus.Failed:
                    logger.LogWarning("Quiz audio could not be synthesized; showing the text instead.");
                    this.EnableTextFallback();
                    break;
            }
        }
        catch (Exception) when (this.audioDisposed || playback.IsCancellationRequested)
        {
            // A deliberate stop, or a request the prompt context has already left: the current turn keeps its
            // audio prompt and answer mode.
        }
        catch (Exception ex)
        {
            this.StopNativeAudioSafely();
            this.EnableTextFallback();
            // The phrase is learner content; only the failure type is logged.
            logger.LogError("Quiz audio could not be played: {Failure}.", ex.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(this.promptPlayback, playback))
            {
                this.promptPlayback = null;
                this.isPlayingAudio = false;
            }
            playback.Dispose();
            this.StateHasChanged();
        }
    }

    /// <summary>
    /// Ends the prompt or choice audio because the prompt context changed (Use in a sentence, the next turn or the
    /// round summary, Back). A clip still being made is cached but not played; one playing is stopped.
    /// </summary>
    async Task EndPromptAudioAsync()
    {
        this.CancelPromptPlayback();
        try
        {
            await UiSpeechPlayback.StopAsync(speechService, this.nativeAudio);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not stop quiz audio; continuing");
        }
    }

    void CancelPromptPlayback()
    {
        var playback = this.promptPlayback;
        if (playback is null)
            return;
        this.promptPlayback = null;
        this.isPlayingAudio = false;
        try
        {
            playback.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // It already finished.
        }
    }

    void StopNativeAudioSafely()
    {
        try
        {
            this.nativeAudio.Stop();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not stop native quiz audio; continuing to save pending progress");
        }
    }

    async Task<bool> CanUseAudioAnswerModeAsync(IEnumerable<QuizChoiceItem> options)
    {
        if (!this.promptUsesNativeLanguage || !quizPrefs.UseAudioPrompt)
            return false;

        foreach (var option in options)
        {
            if (!await this.CanPlayAudioAsync(option.AudioText, option.AudioLanguage))
                return false;
        }
        return true;
    }

    Task<bool> CanPlayAudioAsync(string text, string language) =>
        UiSpeechPlayback.CanPlayAsync(
            speechService, streamHistoryRepo, fileSystem, connectivity.IsInternetAvailable,
            text, voicePrefs.GetVoiceForLanguage(language));

    void EnableTextFallback()
    {
        this.audioPromptAvailable = false;
        this.audioAnswerModeAvailable = false;
        this.ApplyPromptPreferences();
        this.StateHasChanged();
    }

    // ---- prompt ----
    void ApplyPromptPreferences()
    {
        this.showTextPrompt = quizPrefs.UseTextPrompt || (quizPrefs.UseAudioPrompt && !this.audioPromptAvailable);
        this.showAudioPromptControl = quizPrefs.UseAudioPrompt && this.audioPromptAvailable;
        this.showPhotoPromptControl = this.HasPromptImage && quizPrefs.UsePhotoPrompt;
        this.showMnemonicTextHint = false;

        if (!this.showTextPrompt && !this.showAudioPromptControl && !this.showPhotoPromptControl)
            this.showTextPrompt = true;

        this.showMnemonicImage = this.HasPromptImage && quizPrefs.UsePhotoPrompt;
        this.promptTitle = this.showTextPrompt
            ? this.questionText
            : this.showPhotoPromptControl && this.showAudioPromptControl
                ? LocalizationManager.Strings.VocabQuiz_ListenLookAnswer
                : this.showPhotoPromptControl
                    ? LocalizationManager.Strings.VocabQuiz_LookAndAnswer
                    : LocalizationManager.Strings.VocabQuiz_ListenAndAnswer;
    }

    bool HasPromptImage => !string.IsNullOrWhiteSpace(this.currentItem?.Word?.MnemonicImageUri);

    /// <summary>Show/Hide Text applies ONLY to native-language photo prompts; target-language text always shows.</summary>
    bool IsTextToggleEligible => this.HasPromptImage && this.showPhotoPromptControl && this.promptUsesNativeLanguage;

    // The photo-hide policy takes precedence over promptTitle, which holds questionText whenever UseTextPrompt is on.
    string ComputePromptHeading() => VocabQuizPhotoTextPolicy.GetPromptHeadingKind(
            textPromptActive: this.showTextPrompt,
            hasImage: this.HasPromptImage,
            photoPromptActive: this.showPhotoPromptControl,
            imageVisible: this.showMnemonicImage,
            promptIsNativeLanguage: this.promptUsesNativeLanguage,
            showTextOverride: this.showTextWithPhoto,
            isAnswerFeedbackVisible: this.showAnswer,
            audioPromptActive: this.showAudioPromptControl) switch
        {
            VocabQuizPromptHeadingKind.QuestionText => this.questionText,
            VocabQuizPromptHeadingKind.LookAndAnswerInstruction => LocalizationManager.Strings.VocabQuiz_LookAndAnswer,
            VocabQuizPromptHeadingKind.ListenLookAndAnswerInstruction => LocalizationManager.Strings.VocabQuiz_ListenLookAnswer,
            _ => this.promptTitle
        };

    // #193 anti-cheat: prompt audio follows the prompt direction.
    string GetPromptAudioText(VocabularyWord word) => this.promptUsesNativeLanguage ? word.NativeLanguageTerm ?? "" : word.TargetLanguageTerm ?? "";

    string GetPromptAudioLanguage(VocabularyWord word) => this.promptUsesNativeLanguage ? this.nativeLanguage : word.Language ?? this.targetLanguage;

    bool ShouldUseNativePrompt() => quizPrefs.DisplayDirection switch
    {
        "NativeToTarget" => true,
        "Mixed" => this.random.Next(2) == 0,
        _ => false
    };

    string GetPromptText(VocabularyWord word) => this.promptUsesNativeLanguage ? word.NativeLanguageTerm ?? "" : word.TargetLanguageTerm ?? "";

    string GetAnswerText(VocabularyWord word) => this.promptUsesNativeLanguage ? word.TargetLanguageTerm ?? "" : word.NativeLanguageTerm ?? "";

    string[] ParseResourceIds()
    {
        if (string.IsNullOrEmpty(this.resourceIds))
            return Array.Empty<string>();
        return this.resourceIds
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    // ---- photo ----
    [RelayCommand]
    void ToggleMnemonicImage()
    {
        this.showMnemonicImage = !this.showMnemonicImage;
        this.StateHasChanged();
    }

    void OpenImageFullscreen()
    {
        if (this.fullscreenLifecycle.IsOpen || !this.HasPromptImage)
            return;
        this.ResetSentenceHintFeature(VocabQuizSentenceHintTransition.OpenFullscreen);
        if (this.fullscreenLifecycle.Open())
            this.StateHasChanged();
    }

    async Task CloseImageFullscreenAsync()
    {
        if (!this.fullscreenLifecycle.IsOpen)
            return;
        await this.fullscreenLifecycle.CloseAsync(() => Task.CompletedTask);
        this.StateHasChanged();
    }
}
