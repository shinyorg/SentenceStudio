using System.Collections.ObjectModel;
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
/// The original Writing page: write sentences with words from the resource (tap a block to add it), translate what
/// you wrote, have each sentence graded, and end the session with a summary.
/// </summary>
[ShellMap<WritingPage>("Writing")]
public partial class WritingViewModel(
    TeacherService teacherService,
    TranslationService translationService,
    VocabularyLookupRepository lookupRepo,
    LearningResourceRepository resourceRepo,
    UserActivityRepository activityRepo,
    VocabularyProgressService progressService,
    ProgressCacheService cacheService,
    ISettingsService settings,
    IActivityTimerService activityTimer,
    IPreferencesService preferences,
    INavigator navigator,
    IToaster toaster,
    ILogger<WritingViewModel> logger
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

    /// <summary>Loading, AiNotConfigured, Content, Summary or Empty.</summary>
    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GradeCommand), nameof(TranslateCommand))]
    public partial string UserInput { get; set; } = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GradeCommand), nameof(ContinueAfterSummaryCommand))]
    public partial bool IsGrading { get; set; }
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TranslateCommand))]
    public partial bool IsTranslating { get; set; }
    [ObservableProperty] public partial IList<VocabularyWord> VocabBlocks { get; set; } = [];
    [ObservableProperty] public partial string SentencesWrittenText { get; set; } = "";
    [ObservableProperty] public partial bool CanEndSession { get; set; }

    public ObservableCollection<GradedItem> Sentences { get; } = [];

    // summary
    [ObservableProperty] public partial int SessionGradedCount { get; set; }
    [ObservableProperty] public partial string AvgAccuracyText { get; set; } = "0%";
    [ObservableProperty] public partial string AvgFluencyText { get; set; } = "0%";

    List<VocabularyWord> allVocabulary = [];
    bool usingFocusVocabularyIds;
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

        this.timerLease = activityTimer.StartSession("Writing", this.PlanItemId, this.ResourceId, this.SkillId);
        await this.LoadVocabulary();
    }

    public void OnDisappearing() { }

    async Task LoadVocabulary()
    {
        await settings.EnsureLoaded();
        if (!settings.Current.HasAi)
        {
            this.State = "AiNotConfigured";
            return;
        }

        this.State = "Loading";
        // a load starts a session: its first blocks do not depend on what the last session showed
        this.VocabBlocks = [];
        this.UpdateCounter();
        try
        {
            this.owner = preferences.Get("active_profile_id", String.Empty);
            if (String.IsNullOrWhiteSpace(this.owner))
            {
                this.allVocabulary = [];
                _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
                return;
            }

            var focusIds = FocusVocabularySelection.ParseFocusVocabularyIds(this.FocusVocabularyIds);
            this.usingFocusVocabularyIds = focusIds.Count > 0;
            var resourceId = this.ResourceId ?? "";

            if (this.usingFocusVocabularyIds)
            {
                var userVocabulary = await resourceRepo.GetAllVocabularyWordsWithResourcesAsync(this.owner);
                var selected = FocusVocabularySelection.SelectFocusWords(userVocabulary, focusIds);
                this.allVocabulary = WritingActivityVocabularyFilter.FilterToWordsOnly(selected);
                if (this.allVocabulary.Count > 0)
                {
                    this.ShuffleVocab();
                    return;
                }
                logger.LogWarning("Writing received FocusVocabularyIds but no Word-type vocabulary was found; falling back to legacy selection");
                this.usingFocusVocabularyIds = false;
            }

            if (String.IsNullOrEmpty(resourceId))
            {
                _ = toaster.WarningAsync(LocalizationManager.Strings.Writing_SelectResource);
                return;
            }

            var resource = await resourceRepo.GetResourceAsync(resourceId, this.owner);
            if (resource?.Vocabulary?.Any() != true)
            {
                _ = toaster.WarningAsync(LocalizationManager.Strings.Writing_NoResourceVocab);
                return;
            }

            var wordIds = resource.Vocabulary.Select(x => x.Id).ToList();
            var progress = await progressService.GetProgressForWordsAsync(wordIds, this.owner);
            var mode = await progressService.GetLearningModeAsync(this.owner);
            var usable = VocabularyKnownRule.PracticePool(
                resource.Vocabulary.Where(FocusVocabularySelection.IsUsableVocabularyWord),
                x => progress.GetValueOrDefault(x.Id),
                mode
            );
            this.allVocabulary = WritingActivityVocabularyFilter.FilterToWordsOnly(usable);
            this.ShuffleVocab();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error loading vocabulary");
            _ = toaster.DangerAsync(LocalizationManager.Strings.Writing_LoadFailed);
        }
        finally
        {
            if (this.State == "Loading")
                this.State = this.VocabBlocks.Count > 0 ? "Content" : "Empty";
        }
    }

    void ShuffleVocab()
        => this.VocabBlocks = WritingActivityVocabularyFilter.NextBlocks(this.allVocabulary, this.VocabBlocks.ToList(), this.usingFocusVocabularyIds);

    void UpdateCounter()
    {
        this.SentencesWrittenText = LocalizationManager.Strings.Writing_SentencesWrittenFormat(this.Sentences.Count);
        this.CanEndSession = this.Sentences.Count >= 3;
    }

    [RelayCommand]
    void Shuffle()
    {
        this.ShuffleVocab();
        if (!WritingActivityVocabularyFilter.CanOfferNewBlocks(this.allVocabulary))
            _ = toaster.InfoAsync(LocalizationManager.Strings.Writing_NoMoreVocab);
    }

    [RelayCommand]
    void UseVocab(object? item)
    {
        var word = (item as VocabularyWord)?.TargetLanguageTerm;
        if (word is null)
            return;
        this.UserInput = String.IsNullOrEmpty(this.UserInput) ? word : $"{this.UserInput} {word}";
    }

    bool CanGrade() => !this.IsGrading && !String.IsNullOrWhiteSpace(this.UserInput);

    [RelayCommand(CanExecute = nameof(CanGrade))]
    async Task Grade()
    {
        var gradeOwner = this.owner;
        if (!this.OwnerStillActive())
        {
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
            return;
        }

        var submitted = this.UserInput;
        var gen = this.generation;
        this.IsGrading = true;
        try
        {
            GradeResponse? grade;
            try
            {
                grade = await teacherService.GradeSentence(submitted, "");
            }
            catch (AiNotConfiguredException)
            {
                this.State = "AiNotConfigured";
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error grading sentence");
                if (!this.IsSuperseded(gen, gradeOwner))
                    _ = toaster.DangerAsync(LocalizationManager.Strings.Writing_GradeFailed);
                return;
            }

            if (this.IsSuperseded(gen, gradeOwner))
                return;

            if (grade == null)
            {
                _ = toaster.DangerAsync(LocalizationManager.Strings.Writing_GradeFailed);
                return;
            }

            this.Sentences.Add(GradedItem.From(submitted, grade, grade.GrammarNotes?.RecommendedTranslation));
            this.UpdateCounter();
            this.SessionGradedCount++;
            this.accuracySum += grade.Accuracy;
            this.fluencySum += grade.Fluency;
            this.AvgAccuracyText = $"{(int)(this.accuracySum / this.SessionGradedCount)}%";
            this.AvgFluencyText = $"{(int)(this.fluencySum / this.SessionGradedCount)}%";

            var saveFailed = false;
            var saved = await activityRepo.SaveAsync(new UserActivity
            {
                Activity = Activity.Writer.ToString(),
                Input = submitted,
                Accuracy = grade.Accuracy,
                Fluency = grade.Fluency,
                UserProfileId = gradeOwner,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            if (saved < 0)
                saveFailed = true;

            if (this.OwnerStillActive())
            {
                try
                {
                    await progressService.ExtractAndScoreVocabularyAsync(grade.VocabularyAnalysis, this.allVocabulary, gradeOwner, activity: "Writing", difficultyWeight: 1.5f);
                    cacheService.InvalidateVocabSummary();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Writing could not score vocabulary for a graded sentence.");
                    saveFailed = true;
                }
            }

            if (saveFailed)
                _ = toaster.DangerAsync(LocalizationManager.Strings.NativeCommon_SaveFailed);

            // the field is cleared after every grade
            this.UserInput = "";
            this.ShuffleVocab();
            _ = toaster.SuccessAsync(LocalizationManager.Strings.Writing_GradedAccuracyFormat((int)grade.Accuracy));
        }
        finally
        {
            this.IsGrading = false;
        }
    }

    bool CanTranslate() => !this.IsTranslating && !String.IsNullOrWhiteSpace(this.UserInput);

    [RelayCommand(CanExecute = nameof(CanTranslate))]
    async Task Translate()
    {
        var translateOwner = this.owner;
        if (!this.OwnerStillActive())
        {
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
            return;
        }

        var gen = this.generation;
        var text = this.UserInput;
        LookupTranslation? lookup = null;
        this.IsTranslating = true;
        try
        {
            lookup = await translationService.TranslateLookupAsync(text, userProfileId: translateOwner);
            if (!this.IsSuperseded(gen, translateOwner))
            {
                if (lookup is null)
                    _ = toaster.DangerAsync(LocalizationManager.Strings.Writing_TranslateFailed);
                else
                    _ = toaster.InfoAsync(lookup.Translation);
            }
        }
        catch (AiNotConfiguredException ex)
        {
            _ = toaster.DangerAsync(ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error translating");
            if (!this.IsSuperseded(gen, translateOwner))
                _ = toaster.DangerAsync(LocalizationManager.Strings.Writing_TranslateFailed);
        }
        finally
        {
            this.IsTranslating = false;
        }

        // a successful translation joins the lookup history; never after leaving or for another profile
        if (lookup is not null && !this.leaving && this.OwnerStillActive() && translateOwner == this.owner)
            await this.RecordLookup(translateOwner, text, lookup);
    }

    async Task RecordLookup(string lookupOwner, string text, LookupTranslation lookup)
    {
        try
        {
            var status = await lookupRepo.RecordAsync(lookupOwner, new VocabularyLookupEntry(
                text, lookup.Translation, lookup.Origin, VocabularyLookupActivity.Writing, this.ResourceId));
            if (status != VocabularyLookupRecordStatus.Recorded)
                logger.LogWarning("Writing did not record a lookup: {Status}", status);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Writing could not record a lookup");
        }
    }

    bool OwnerStillActive()
        => !String.IsNullOrWhiteSpace(this.owner) && this.owner == preferences.Get("active_profile_id", String.Empty);

    bool IsSuperseded(long gen, string actionOwner)
        => this.leaving || gen != this.generation || actionOwner != this.owner || !this.OwnerStillActive();

    [RelayCommand]
    void ShowSummary() => this.State = "Summary";

    bool NotGrading() => !this.IsGrading;

    [RelayCommand(CanExecute = nameof(NotGrading))]
    async Task ContinueAfterSummary()
    {
        this.generation++;
        this.SessionGradedCount = 0;
        this.accuracySum = 0;
        this.fluencySum = 0;
        this.AvgAccuracyText = "0%";
        this.AvgFluencyText = "0%";
        this.Sentences.Clear();
        await this.LoadVocabulary();
    }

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
