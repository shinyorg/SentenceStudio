using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Shared.Services;
using SentenceStudio.Services.Progress;
using SentenceStudio.Services.Timer;
using SentenceStudio.Settings;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Activities.Language;

/// <summary>
/// The original Translation page: AI-made sentences in the native language to translate into the target language,
/// typed or built from word blocks, graded for accuracy and fluency, with an intro card and a session summary.
/// </summary>
[ShellMap<TranslationPage>("Translation")]
public partial class TranslationViewModel(
    TranslationService translationService,
    TeacherService teacherService,
    UserActivityRepository activityRepo,
    VocabularyProgressService progressService,
    SkillProfileRepository skillProfileRepo,
    LearningResourceRepository resourceRepo,
    ProgressCacheService cacheService,
    ISettingsService settings,
    IActivityTimerService activityTimer,
    IPreferencesService preferences,
    INavigator navigator,
    IToaster toaster,
    ILogger<TranslationViewModel> logger
) : ObservableObject, IPageLifecycleAware, IQueryAttributable, IDisposable
{

    [ShellProperty(required: false)] public string? ResourceId { get; set; }
    [ShellProperty(required: false)] public string? SkillId { get; set; }
    [ShellProperty(required: false)] public string? PlanItemId { get; set; }
    [ShellProperty(required: false)] public string? FocusVocabularyIds { get; set; }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        this.ResourceId = QueryArgs.Text(query, nameof(this.ResourceId)) ?? this.ResourceId;
        this.SkillId = QueryArgs.Text(query, nameof(this.SkillId)) ?? this.SkillId;
        this.PlanItemId = QueryArgs.Text(query, nameof(this.PlanItemId)) ?? this.PlanItemId;
        this.FocusVocabularyIds = QueryArgs.Text(query, nameof(this.FocusVocabularyIds)) ?? this.FocusVocabularyIds;
    }

    /// <summary>Loading, AiNotConfigured, Intro, Content, Summary or Empty.</summary>
    [ObservableProperty] public partial string State { get; set; } = "Loading";

    // intro
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIntroResource))]
    public partial string IntroResourceTitle { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIntroVocabulary))]
    public partial IList<VocabularyWord> IntroVocabulary { get; set; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIntroGrammar))]
    public partial IList<string> IntroGrammarBullets { get; set; } = [];
    public bool HasIntroResource => !String.IsNullOrWhiteSpace(this.IntroResourceTitle);
    public bool HasIntroVocabulary => this.IntroVocabulary.Count > 0;
    public bool HasIntroGrammar => this.IntroGrammarBullets.Count > 0;

    // content
    [ObservableProperty] public partial string CurrentSentence { get; set; } = "";
    [ObservableProperty] public partial string UserInput { get; set; } = "";
    [ObservableProperty] public partial string InputPlaceholder { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBlocks), nameof(ModeButtonText))]
    public partial string InputMode { get; set; } = "Text";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBlocks))]
    public partial IList<string> VocabBlocks { get; set; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFeedback))]
    public partial GradedItem? Feedback { get; set; }
    public bool HasFeedback => this.Feedback != null;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PreviousSentenceCommand), nameof(NextSentenceCommand), nameof(ContinueAfterSummaryCommand))]
    public partial bool IsGrading { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Counter))]
    [NotifyCanExecuteChangedFor(nameof(PreviousSentenceCommand))]
    public partial int CurrentIndex { get; set; }

    public bool ShowBlocks => this.InputMode == "MultipleChoice" && this.VocabBlocks.Count > 0;
    public string ModeButtonText => this.InputMode == "Text" ? LocalizationManager.Strings.Translation_Blocks : LocalizationManager.Strings.Translation_Type;
    public string Counter => $"{this.CurrentIndex + 1} / {this.sentences.Count}";

    // summary
    [ObservableProperty] public partial int SessionGradedCount { get; set; }
    [ObservableProperty] public partial string AvgAccuracyText { get; set; } = "0%";
    [ObservableProperty] public partial string AvgFluencyText { get; set; } = "0%";

    List<Challenge> sentences = [];
    List<VocabularyWord>? currentVocabulary;
    IReadOnlyList<string> focusIds = [];
    HashSet<string> ownedWordIds = new(StringComparer.Ordinal);
    ActivityTimerLease? timerLease;
    string owner = "";
    long generation;
    bool leaving;
    bool started;
    double accuracySum;
    double fluencySum;

    public async void OnAppearing()
    {
        if (this.started)
            return;
        this.started = true;

        this.timerLease = activityTimer.StartSession("Translation", this.PlanItemId, this.ResourceId, this.SkillId);
        await this.LoadSentences();
    }

    public void OnDisappearing() { }

    async Task LoadSentences()
    {
        await settings.EnsureLoaded();
        if (!settings.Current.HasAi)
        {
            this.State = "AiNotConfigured";
            return;
        }

        this.owner = preferences.Get("active_profile_id", String.Empty);
        if (String.IsNullOrWhiteSpace(this.owner))
        {
            this.sentences = [];
            this.State = "Empty";
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
            return;
        }

        this.State = "Loading";
        try
        {
            var resourceId = this.ResourceId ?? "";
            var skillId = this.SkillId ?? "";
            this.focusIds = FocusVocabularySelection.ParseFocusVocabularyIds(this.FocusVocabularyIds);
            if (this.focusIds.Count == 0)
                logger.LogWarning("Translation launched without FocusVocabularyIds (planItemId={PlanItemId}); falling back to legacy selection", this.PlanItemId);

            var result = await translationService.GetTranslationSentences(resourceId, 5, skillId, this.focusIds);
            if (result?.Any() == true)
            {
                this.sentences = result;
                var ownerVocabulary = await resourceRepo.GetAllVocabularyWordsWithResourcesAsync(this.owner);
                this.ownedWordIds = ownerVocabulary.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
                await this.BuildIntro(resourceId, skillId, ownerVocabulary);
                this.CurrentIndex = 0;
                this.SetCurrentSentence();
                var showIntro = this.HasIntroVocabulary || this.HasIntroGrammar || this.HasIntroResource;
                this.State = showIntro ? "Intro" : "Content";
            }
            else
            {
                this.State = "Empty";
                _ = toaster.WarningAsync(LocalizationManager.Strings.Translation_NoSentencesReturned);
            }
        }
        catch (AiNotConfiguredException)
        {
            this.State = "AiNotConfigured";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error loading sentences");
            this.State = "Empty";
            _ = toaster.DangerAsync(LocalizationManager.Strings.NativeActivity_LoadFailed);
        }
    }

    async Task BuildIntro(string resourceId, string skillId, List<VocabularyWord> ownerVocabulary)
    {
        this.IntroResourceTitle = "";
        this.IntroVocabulary = [];
        this.IntroGrammarBullets = [];
        try
        {
            if (!String.IsNullOrEmpty(resourceId))
            {
                var resource = await resourceRepo.GetResourceAsync(resourceId, this.owner);
                this.IntroResourceTitle = resource?.Title ?? "";
            }

            var focusWords = this.focusIds.Count > 0
                ? FocusVocabularySelection.SelectFocusWords(ownerVocabulary, this.focusIds)
                : [];

            if (!String.IsNullOrEmpty(skillId))
            {
                var profile = await skillProfileRepo.GetSkillProfileAsync(skillId, this.owner);
                this.IntroGrammarBullets = ParseGrammarBullets(profile?.Description);
            }

            this.IntroVocabulary = FocusVocabularySelection.BuildRequiredFirstPromptVocabulary(
                focusWords,
                this.sentences.SelectMany(x => x.Vocabulary ?? Enumerable.Empty<VocabularyWord>()),
                maxVocabularyWords: 12
            ).ToList();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to build translation intro context");
        }
    }

    static List<string> ParseGrammarBullets(string? description)
    {
        if (String.IsNullOrWhiteSpace(description))
            return [];

        // stop at example/heading sections so example sentences are not dumped into the intro
        var lines = description
            .Split('\n')
            .Select(x => x.Trim().TrimStart('-', '*', '•', ' ', '\t'))
            .Where(x => !String.IsNullOrWhiteSpace(x))
            .TakeWhile(x => !x.StartsWith("###")
                && !x.StartsWith("Examples", StringComparison.OrdinalIgnoreCase)
                && !x.StartsWith("Example:", StringComparison.OrdinalIgnoreCase))
            .Take(8)
            .ToList();
        return lines;
    }

    [RelayCommand]
    void StartFromIntro() => this.State = "Content";

    void SetCurrentSentence()
    {
        if (this.CurrentIndex < 0 || this.CurrentIndex >= this.sentences.Count)
            return;

        var challenge = this.sentences[this.CurrentIndex];
        this.CurrentSentence = challenge.RecommendedTranslation ?? "";
        this.currentVocabulary = challenge.Vocabulary;
        this.UserInput = "";
        this.Feedback = null;
        this.InputMode = "Text";
        this.InputPlaceholder = LocalizationManager.Strings.Translation_TranslateToFormat(this.TargetLanguage());
        // the sentence's own words, never the plan's focus words
        this.VocabBlocks = TranslationSentenceBlocks.Build(challenge.SentenceText, (challenge.Vocabulary ?? []).Select(x => x.TargetLanguageTerm));
        this.OnPropertyChanged(nameof(this.Counter));
    }

    string TargetLanguage() => preferences.Get("target_language", "Korean");

    [RelayCommand]
    async Task Grade()
    {
        // one grade at a time
        if (this.IsGrading || String.IsNullOrWhiteSpace(this.UserInput))
            return;
        if (this.CurrentIndex < 0 || this.CurrentIndex >= this.sentences.Count)
            return;

        var gradeOwner = this.owner;
        if (!this.OwnerStillActive())
        {
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
            return;
        }

        // the grade belongs to the sentence and text that were submitted
        var submitted = this.UserInput;
        var prompt = this.CurrentSentence;
        var challenge = this.sentences[this.CurrentIndex];
        var vocabulary = (this.currentVocabulary ?? []).Where(x => this.ownedWordIds.Contains(x.Id)).ToList();
        var gen = this.generation;
        this.IsGrading = true;
        this.Feedback = null;

        try
        {
            GradeResponse feedback;
            try
            {
                feedback = await teacherService.GradeTranslation(submitted, prompt, challenge.SentenceText ?? "");
            }
            catch (AiNotConfiguredException)
            {
                this.State = "AiNotConfigured";
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error grading translation");
                if (!this.IsSuperseded(gen, gradeOwner))
                    _ = toaster.DangerAsync(LocalizationManager.Strings.Translation_GradeFailed);
                return;
            }

            if (this.IsSuperseded(gen, gradeOwner))
                return;

            var recommended = !String.IsNullOrWhiteSpace(feedback.RecommendedTranslation)
                ? feedback.RecommendedTranslation
                : feedback.GrammarNotes?.RecommendedTranslation ?? "";
            this.Feedback = GradedItem.From(submitted, feedback, recommended);
            this.AddToSession(feedback);

            var saveFailed = false;
            var saved = await activityRepo.SaveAsync(new UserActivity
            {
                Activity = Activity.Translation.ToString(),
                Input = submitted,
                Accuracy = feedback.Accuracy,
                Fluency = feedback.Fluency,
                UserProfileId = gradeOwner,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            if (saved < 0)
                saveFailed = true;

            if (vocabulary.Count > 0 && this.OwnerStillActive())
            {
                try
                {
                    var results = await progressService.ExtractAndScoreVocabularyAsync(
                        feedback.VocabularyAnalysis, vocabulary, gradeOwner, activity: "Translation", difficultyWeight: 1.5f);
                    if (results.Any())
                        cacheService.InvalidateVocabSummary();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Translation could not score vocabulary for a grade.");
                    saveFailed = true;
                }
            }

            if (saveFailed)
                _ = toaster.DangerAsync(LocalizationManager.Strings.Translation_SaveFailed);
            else
                _ = toaster.SuccessAsync(LocalizationManager.Strings.Translation_GradedAccuracyFormat((int)feedback.Accuracy));
        }
        finally
        {
            this.IsGrading = false;
        }
    }

    void AddToSession(GradeResponse feedback)
    {
        this.SessionGradedCount++;
        this.accuracySum += feedback.Accuracy;
        this.fluencySum += feedback.Fluency;
        this.AvgAccuracyText = $"{(int)(this.accuracySum / this.SessionGradedCount)}%";
        this.AvgFluencyText = $"{(int)(this.fluencySum / this.SessionGradedCount)}%";
    }

    bool OwnerStillActive()
        => !String.IsNullOrWhiteSpace(this.owner) && this.owner == preferences.Get("active_profile_id", String.Empty);

    bool IsSuperseded(long gen, string gradeOwner)
        => this.leaving || gen != this.generation || gradeOwner != this.owner || !this.OwnerStillActive();

    bool NotGrading() => !this.IsGrading;
    bool CanGoPrevious() => !this.IsGrading && this.CurrentIndex > 0;

    [RelayCommand(CanExecute = nameof(NotGrading))]
    void NextSentence()
    {
        if (this.CurrentIndex < this.sentences.Count - 1)
        {
            this.CurrentIndex++;
            this.SetCurrentSentence();
        }
        else
        {
            this.State = "Summary";
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoPrevious))]
    void PreviousSentence()
    {
        this.CurrentIndex--;
        this.SetCurrentSentence();
    }

    [RelayCommand(CanExecute = nameof(NotGrading))]
    async Task ContinueAfterSummary()
    {
        this.generation++;
        this.SessionGradedCount = 0;
        this.accuracySum = 0;
        this.fluencySum = 0;
        this.AvgAccuracyText = "0%";
        this.AvgFluencyText = "0%";
        this.CurrentIndex = 0;
        this.sentences.Clear();
        await this.LoadSentences();
    }

    [RelayCommand]
    void UseVocabBlock(object? block)
    {
        var word = block?.ToString();
        if (String.IsNullOrEmpty(word))
            return;
        this.UserInput = String.IsNullOrEmpty(this.UserInput) ? word : $"{this.UserInput} {word}";
    }

    [RelayCommand]
    void ToggleInputMode() => this.InputMode = this.InputMode == "Text" ? "MultipleChoice" : "Text";

    [RelayCommand]
    async Task GoBack()
    {
        this.Leave();
        await navigator.GoBack();
    }

    void Leave()
    {
        this.leaving = true;
        this.generation++;
        activityTimer.PauseAndStopOwnedSession(this.timerLease);
        this.timerLease = null;
    }

    public void Dispose() => this.Leave();
}
