using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Fonts;
using SentenceStudio.Services.Progress;
using SentenceStudio.Shared.Models.Numbers;
using Shiny;
using Shiny.DocumentDb;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Dashboard;

/// <summary>
/// The original Index page: a new learner's welcome (Quick Start / create your own), then Today's Plan or Choose My
/// Own, the vocabulary summary and number mastery.
/// </summary>
[ShellMap<DashboardPage>("Dashboard", registerRoute: false)]
public partial class DashboardViewModel(
    IProgressService progressService,
    LearningResourceRepository resourceRepo,
    SkillProfileRepository skillRepo,
    UserProfileRepository profileRepo,
    IAppState appState,
    IPreferencesService preferences,
    LocalProfileBootstrapper bootstrapper,
    IDocumentStore store,
    INavigator navigator,
    IToaster toaster,
    ILogger<DashboardViewModel> logger
) : ObservableObject, IPageLifecycleAware, IDisposable
{
    const string PrefDashboardMode = "DashboardMode";
    const double MaxContentWidth = 1000;
    const double PagePadding = 16;
    const double Gap = 12;
    const int MobileActivityCount = 6;

    static readonly ActivityTile[] AllActivities =
    [
        new("Activity_Conversation", MaterialSymbolsFont.Chat, "Conversation"),
        new("Activity_DescribeScene", MaterialSymbolsFont.Image, "Scene"),
        new("Activity_Translate", MaterialSymbolsFont.Translate, "Translation"),
        new("Activity_Cloze", MaterialSymbolsFont.Extension, "Cloze"),
        new("Activity_Writing", MaterialSymbolsFont.Edit_note, "Writing"),
        new("Activity_Diary", MaterialSymbolsFont.Auto_stories, "Diary"),
        new("Activity_Reading", MaterialSymbolsFont.Book, "Reading"),
        new("Activity_VocabQuiz", MaterialSymbolsFont.Checklist, "VocabQuiz"),
        new("Activity_VocabMatching", MaterialSymbolsFont.Grid_view, "VocabMatching"),
        new("Activity_Shadowing", MaterialSymbolsFont.Graphic_eq, "Shadowing"),
        new("Activity_HowDoYouSay", MaterialSymbolsFont.Forum, "HowDoYouSay"),
        new("Activity_MinimalPairs", MaterialSymbolsFont.Hearing, "MinimalPairs"),
        new("Activity_WordAssociation", MaterialSymbolsFont.Lightbulb, "WordAssociation"),
        new("Activity_NumberDrill", MaterialSymbolsFont.Pin, "NumberDrill"),
    ];

    // Choose My Own: these take a comma-separated resourceIds, the rest a single resourceId
    static readonly HashSet<string> MultiResourceRoutes = ["VocabQuiz", "VocabMatching", "WordAssociation"];

    // Today's Plan: plan items for these never carry a resource (the original's exclusions)
    static readonly HashSet<string> PlanMultiResourceRoutes = ["VocabQuiz", "VocabMatching"];

    readonly ChooseOwnSelectionState chooseOwnSelection = new();
    List<LearningResource>? allResources;
    List<SkillProfile>? allSkills;
    TodaysPlan? todaysPlan;
    bool applyingSelection;
    bool subscribed;
    double width;

    // ---- page state ----
    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial bool IsRefreshing { get; set; }
    [ObservableProperty] public partial string? WelcomeMessage { get; set; }
    [ObservableProperty] public partial bool IsNarrow { get; set; }

    // ---- new user ----
    [ObservableProperty] public partial bool ShowQuickStartCard { get; set; } = true;
    [ObservableProperty] public partial string QuickStartDescription { get; set; } = "";
    [ObservableProperty] public partial bool IsCreatingStarter { get; set; }
    [ObservableProperty] public partial string? StarterError { get; set; }
    [ObservableProperty] public partial double WelcomeCardWidth { get; set; } = 300;
    string? welcomeTargetLanguage;

    // ---- mode ----
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlanMode), nameof(IsChooseMode), nameof(IsPlanShown))]
    public partial int ModeIndex { get; set; }

    public bool IsPlanMode => this.ModeIndex == 0;
    public bool IsChooseMode => this.ModeIndex == 1;

    // ---- today's plan ----
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlanShown))]
    public partial string PlanState { get; set; } = "Loading";

    /// <summary>Today's Plan is on screen with a plan in it (the tour's progress and plan steps need it).</summary>
    public bool IsPlanShown => this.IsPlanMode && this.PlanState == "Plan";
    [ObservableProperty] public partial bool IsPlanLoading { get; set; }
    [ObservableProperty] public partial string? PlanError { get; set; }
    [ObservableProperty] public partial bool HasStreak { get; set; }
    [ObservableProperty] public partial string? StreakText { get; set; }
    [ObservableProperty] public partial bool HasBestStreak { get; set; }
    [ObservableProperty] public partial string? BestStreakText { get; set; }
    [ObservableProperty] public partial string? ProgressCountsText { get; set; }
    [ObservableProperty] public partial double CompletionPercentage { get; set; }
    [ObservableProperty] public partial double MinutesDone { get; set; }
    [ObservableProperty] public partial double MinutesTarget { get; set; } = 1;
    [ObservableProperty] public partial string? MinutesOfTargetText { get; set; }

    /// <summary>The dashboard has loaded for a learner past onboarding: the page may start the first-run tour.</summary>
    [ObservableProperty] public partial bool IsTourReady { get; set; }
    [ObservableProperty] public partial bool IsNarrativeExpanded { get; set; }
    [ObservableProperty] public partial bool HasNarrative { get; set; }
    [ObservableProperty] public partial string? NarrativeStory { get; set; }
    [ObservableProperty] public partial bool HasNarrativeResources { get; set; }
    [ObservableProperty] public partial bool HasVocabInsight { get; set; }
    [ObservableProperty] public partial string? InsightNewText { get; set; }
    [ObservableProperty] public partial string? InsightReviewText { get; set; }
    [ObservableProperty] public partial string? InsightTotalDueText { get; set; }
    [ObservableProperty] public partial bool HasMastery { get; set; }
    [ObservableProperty] public partial string? MasteryText { get; set; }
    [ObservableProperty] public partial bool HasPreviewWords { get; set; }
    [ObservableProperty] public partial bool HasStrugglingTags { get; set; }
    [ObservableProperty] public partial bool HasNewTags { get; set; }
    [ObservableProperty] public partial bool HasOkTags { get; set; }
    [ObservableProperty] public partial string? PatternInsight { get; set; }
    [ObservableProperty] public partial bool HasPatternInsight { get; set; }
    [ObservableProperty] public partial bool HasSampleWords { get; set; }
    [ObservableProperty] public partial string? SampleWordsGlyph { get; set; }
    [ObservableProperty] public partial string? SampleWordsText { get; set; }
    [ObservableProperty] public partial bool HasFocusAreas { get; set; }
    [ObservableProperty] public partial bool HasRationale { get; set; }
    [ObservableProperty] public partial string? RationaleText { get; set; }
    [ObservableProperty] public partial string? RationaleResources { get; set; }
    [ObservableProperty] public partial bool HasRationaleResources { get; set; }

    public ObservableCollection<PlanItemModel> PlanItems { get; } = [];
    public ObservableCollection<NarrativeResourceModel> NarrativeResources { get; } = [];
    public ObservableCollection<TagChip> StrugglingTags { get; } = [];
    public ObservableCollection<TagChip> NewTags { get; } = [];
    public ObservableCollection<TagChip> OkTags { get; } = [];
    public ObservableCollection<string> FocusAreas { get; } = [];

    // ---- choose my own ----
    public ObservableCollection<LearningResource> Resources { get; } = [];
    public ObservableCollection<object> SelectedResources { get; } = [];
    public ObservableCollection<SkillProfile> Skills { get; } = [];
    public ObservableCollection<ActivityTile> Activities { get; } = [];
    [ObservableProperty] public partial SkillProfile? SelectedSkill { get; set; }
    [ObservableProperty] public partial bool ShowAllActivities { get; set; }
    [ObservableProperty] public partial string? SeeAllText { get; set; }
    [ObservableProperty] public partial string? SeeAllGlyph { get; set; }
    [ObservableProperty] public partial double ActivityTileWidth { get; set; } = 200;

    // ---- vocabulary ----
    [ObservableProperty] public partial string VocabState { get; set; } = "Loading";
    [ObservableProperty] public partial int VocabNew { get; set; }
    [ObservableProperty] public partial int VocabLearning { get; set; }
    [ObservableProperty] public partial int VocabReview { get; set; }
    [ObservableProperty] public partial int VocabKnown { get; set; }
    [ObservableProperty] public partial int VocabTotal { get; set; }
    [ObservableProperty] public partial bool HasVocabTotal { get; set; }
    [ObservableProperty] public partial string? WeeklyAccuracyText { get; set; }
    [ObservableProperty] public partial double StatTileWidth { get; set; } = 200;

    // ---- numbers ----
    [ObservableProperty] public partial string NumbersState { get; set; } = "Loading";
    [ObservableProperty] public partial double NumberTileWidth { get; set; } = 260;
    public ObservableCollection<NumberStatModel> NumberStats { get; } = [];

    public async void OnAppearing()
    {
        // the tour's "already seen" flag lives with the app's other preferences (MAUI Preferences is not on every head)
        if (Shiny.Maui.Controls.Walkthrough.Store is not DashboardTourStore)
            Shiny.Maui.Controls.Walkthrough.Store = new DashboardTourStore(preferences);

        if (!this.subscribed)
        {
            this.SelectedResources.CollectionChanged += this.OnSelectedResourcesChanged;
            this.subscribed = true;
        }
        await this.LoadDashboardAsync();
    }

    public void OnDisappearing() { }

    public void Dispose()
    {
        this.SelectedResources.CollectionChanged -= this.OnSelectedResourcesChanged;
        this.subscribed = false;
    }

    /// <summary>The page reports its width so the cards can lay out like the original's Bootstrap grid.</summary>
    public void SetWidth(double pageWidth)
    {
        if (pageWidth <= 0 || Math.Abs(pageWidth - this.width) < 1)
            return;

        this.width = pageWidth;
        this.Relayout();
    }

    void Relayout()
    {
        if (this.width <= 0)
            return;

        var content = Math.Min(this.width, MaxContentWidth) - PagePadding * 2;
        var narrow = this.width < 768;
        this.IsNarrow = narrow;

        // col-6 col-md-4 col-lg-3
        var activityColumns = narrow ? 2 : content >= 900 ? 4 : 3;
        this.ActivityTileWidth = Tile(content, activityColumns);
        // col-6 col-md (four across)
        this.StatTileWidth = Tile(content, narrow ? 2 : 4);
        // col-6 col-md-4
        this.NumberTileWidth = Tile(content, narrow ? 2 : 3);
        // col-12 col-md-6 (or col-md-8 when it is alone)
        this.WelcomeCardWidth = narrow
            ? content
            : this.ShowQuickStartCard ? Tile(Math.Min(content, 640), 2) : Math.Min(content, 640) * 2 / 3;

        this.RefreshActivities();
    }

    static double Tile(double content, int columns) => Math.Floor((content - Gap * (columns - 1)) / columns);

    async Task LoadDashboardAsync()
    {
        this.ResetChooseOwnStateIfProfileChanged(this.ResolveActiveProfileId());
        await this.CheckNewUserAsync();

        if (this.State == "NewUser")
            return;

        await this.ShowDashboardAsync();
    }

    async Task ShowDashboardAsync()
    {
        var profile = appState.CurrentUserProfile ?? await profileRepo.GetAsync();
        this.WelcomeMessage = String.IsNullOrWhiteSpace(profile?.Name)
            ? null
            : LocalizationManager.Strings.Dashboard_WelcomeGreetingFormat(profile.Name);

        var savedMode = preferences.Get(PrefDashboardMode, "TodaysPlan");
        this.ModeIndex = savedMode == "TodaysPlan" ? 0 : 1;
        this.State = "Dashboard";

        await this.LoadVocabStatsAsync();
        await this.LoadNumberStatsAsync();

        if (this.IsPlanMode)
            await this.LoadPlanAsync();
        else
            await this.InitChooseOwnAsync();

        this.IsTourReady = this.State == "Dashboard" && !bootstrapper.NeedsOnboarding;
    }

    // ---- mode ----

    partial void OnModeIndexChanged(int value)
    {
        if (this.State != "Dashboard")
            return;

        var planMode = value == 0;
        preferences.Set(PrefDashboardMode, planMode ? "TodaysPlan" : "ChooseOwn");
        if (planMode)
            _ = this.LoadPlanAsync();
        else
            _ = this.InitChooseOwnAsync();
    }

    // ---- new user ----

    async Task CheckNewUserAsync()
    {
        try
        {
            var resources = await resourceRepo.GetAllResourcesLightweightAsync();
            var vocab = await resourceRepo.GetAllVocabularyWordsAsync();

            // The smart lists are made for every learner the first time anything reads their profile, so they
            // don't count: a learner with only those has not started.
            var isNewUser = resources.Count(resource => !resource.IsSmartResource) == 0 && vocab.Count == 0;
            if (isNewUser)
            {
                this.welcomeTargetLanguage = (appState.CurrentUserProfile ?? await profileRepo.GetAsync())?.TargetLanguage;
                var pack = DashboardStarterPack.ForLanguage(this.welcomeTargetLanguage);
                // Only a language with a vetted starter set is offered Quick Start; a learner with no language yet
                // is sent to onboarding by the button, so the card stays for them.
                this.ShowQuickStartCard = String.IsNullOrWhiteSpace(this.welcomeTargetLanguage) || pack is not null;
                this.QuickStartDescription = pack is not null ? LocalizationManager.Strings.Dashboard_QuickStartDescription : LocalizationManager.Strings.NativeDashboard_QuickStartDescription;
                this.State = "NewUser";
                this.Relayout();
            }
            else
            {
                this.State = "Dashboard";
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to check new-user status");
            this.State = "Dashboard";
        }
    }

    [RelayCommand]
    async Task CreateStarterResource()
    {
        this.IsCreatingStarter = true;
        this.StarterError = null;
        var loc = LocalizationManager.Strings;

        try
        {
            var profile = appState.CurrentUserProfile ?? await profileRepo.GetAsync();
            var targetLang = profile?.TargetLanguage;

            if (String.IsNullOrEmpty(targetLang))
            {
                // no language yet: onboarding asks for it
                await navigator.NavigateTo("Onboarding");
                return;
            }

            if (await resourceRepo.StarterResourceExistsAsync(targetLang))
            {
                logger.LogInformation("Starter resource already exists — transitioning to dashboard");
                await this.ShowDashboardAsync();
                return;
            }

            // only a language with a vetted set gets a starter pack
            var starterWords = DashboardStarterPack.ForLanguage(targetLang);
            if (starterWords is null)
            {
                this.StarterError = loc.Dashboard_StarterUnavailableFormat(targetLang);
                return;
            }

            var skills = await skillRepo.ListAsync();
            if (skills.Count == 0)
            {
                var skill = new SkillProfile
                {
                    Title = $"{targetLang} Basics",
                    Description = $"Foundational {targetLang} vocabulary and grammar",
                    Language = targetLang
                };
                await skillRepo.SaveAsync(skill);
            }

            // the resource and its words in one write, so a failure leaves nothing behind
            var resource = new LearningResource
            {
                Title = $"{targetLang} Starter Pack",
                Description = $"Common everyday {targetLang} words to get you started",
                MediaType = "Vocabulary List",
                Language = targetLang,
                Tags = $"starter,beginner,{targetLang.ToLowerInvariant()}"
            };

            var created = await resourceRepo.CreateOwnedResourceWithVocabularyAsync(resource, starterWords, profile!.Id);
            if (created.Status == ResourceCreationStatus.AlreadyExists)
            {
                logger.LogInformation("Starter resource appeared while saving — transitioning to dashboard");
                await this.ShowDashboardAsync();
                return;
            }
            if (created.Status != ResourceCreationStatus.Success)
            {
                this.StarterError = loc.Dashboard_StarterCreateFailed;
                return;
            }

            await this.ShowDashboardAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to create starter resource");
            var duplicate = ex.Message.Contains("unique", StringComparison.OrdinalIgnoreCase)
                            || ex.Message.Contains("duplicate", StringComparison.OrdinalIgnoreCase);
            this.StarterError = duplicate ? loc.Dashboard_StarterAlreadyExists : loc.Dashboard_StarterGenericError;
        }
        finally
        {
            this.IsCreatingStarter = false;
        }
    }

    [RelayCommand]
    Task AddResource() => this.Go("ResourceAdd");

    // ---- today's plan ----

    async Task LoadPlanAsync()
    {
        this.IsPlanLoading = true;
        this.PlanError = null;
        this.PlanState = "Loading";
        try
        {
            var plan = await progressService.GetCachedPlanAsync();
            plan ??= await progressService.GenerateTodaysPlanAsync();
            this.ShowPlan(plan);
        }
        catch (AiNotConfiguredException ex)
        {
            this.PlanError = ex.Message;
            this.ShowPlan(null);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Failed to load today's plan - network error");
            this.PlanError = LocalizationManager.Strings.Common_NetworkError;
            this.ShowPlan(null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load today's plan: {Message}", ex.Message);
            this.PlanError = LocalizationManager.Strings.Dashboard_UnableToLoadPlanFormat(ex.Message);
            this.ShowPlan(null);
        }
        finally
        {
            this.IsPlanLoading = false;
        }
    }

    [RelayCommand]
    async Task GeneratePlan()
    {
        this.IsPlanLoading = true;
        this.PlanError = null;
        try
        {
            var plan = await progressService.GenerateTodaysPlanAsync();
            if (plan is null)
                this.PlanError = LocalizationManager.Strings.Dashboard_UnableToGeneratePlan;
            this.ShowPlan(plan);
        }
        catch (AiNotConfiguredException ex)
        {
            this.PlanError = ex.Message;
            this.ShowPlan(null);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Failed to generate plan - network error");
            this.PlanError = LocalizationManager.Strings.Dashboard_NetworkErrorTryAgain;
            this.ShowPlan(null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to generate plan");
            this.PlanError = LocalizationManager.Strings.Dashboard_UnableToGeneratePlanLater;
            this.ShowPlan(null);
        }
        finally
        {
            this.IsPlanLoading = false;
        }
    }

    [RelayCommand]
    async Task RegeneratePlan()
    {
        if (this.State != "Dashboard" || !this.IsPlanMode)
            return;

        this.IsPlanLoading = true;
        this.PlanState = "Loading";
        try
        {
            // the service resolves "today" from the learner's local day
            await progressService.ClearCachedPlanAsync();
            var plan = await progressService.GenerateTodaysPlanAsync();
            this.ShowPlan(plan);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to regenerate plan");
            this.ShowPlan(this.todaysPlan);
        }
        finally
        {
            this.IsPlanLoading = false;
        }
    }

    [RelayCommand]
    async Task Refresh()
    {
        this.IsRefreshing = true;
        try
        {
            if (this.State != "Dashboard")
            {
                await this.LoadDashboardAsync();
                return;
            }

            await this.LoadVocabStatsAsync();
            if (this.IsPlanMode)
                await this.LoadPlanAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to refresh dashboard");
        }
        finally
        {
            this.IsRefreshing = false;
        }
    }

    [RelayCommand]
    void ToggleNarrative() => this.IsNarrativeExpanded = !this.IsNarrativeExpanded;

    void ShowPlan(TodaysPlan? plan)
    {
        this.todaysPlan = plan;
        this.PlanItems.Clear();
        this.NarrativeResources.Clear();
        this.StrugglingTags.Clear();
        this.NewTags.Clear();
        this.OkTags.Clear();
        this.FocusAreas.Clear();

        if (plan is null)
        {
            this.PlanState = "NoPlan";
            return;
        }

        var loc = LocalizationManager.Strings;
        this.HasStreak = plan.Streak is { CurrentStreak: > 0 };
        this.StreakText = loc.Dashboard_DayStreakFormat(plan.Streak?.CurrentStreak ?? 0);
        this.HasBestStreak = this.HasStreak && plan.Streak!.LongestStreak > plan.Streak.CurrentStreak;
        this.BestStreakText = loc.Dashboard_BestStreakFormat(plan.Streak?.LongestStreak ?? 0);

        this.ProgressCountsText = loc.Dashboard_ProgressCountsFormat(
            plan.CompletedCount,
            plan.TotalCount,
            plan.Items.Sum(i => i.MinutesSpent),
            plan.EstimatedTotalMinutes);
        this.CompletionPercentage = plan.CompletionPercentage;
        var target = Math.Max(1, plan.EstimatedTotalMinutes);
        this.MinutesTarget = target;
        this.MinutesDone = Math.Min(target, plan.Items.Sum(i => i.MinutesSpent));
        this.MinutesOfTargetText = loc.Dashboard_MinutesOfTargetFormat(target);

        var narrative = plan.Narrative;
        this.HasNarrative = narrative is not null;
        this.NarrativeStory = narrative?.Story;
        foreach (var resource in narrative?.Resources ?? [])
            this.NarrativeResources.Add(new NarrativeResourceModel(resource.Id, NarrativeResourceModel.MediaTypeGlyph(resource.MediaType), resource.Title, resource.SelectionReason));
        this.HasNarrativeResources = this.NarrativeResources.Count > 0;

        var insight = narrative?.VocabInsight;
        this.HasVocabInsight = insight is not null;
        if (insight is not null)
            this.ShowInsight(insight);
        else
        {
            this.HasPreviewWords = false;
            this.HasStrugglingTags = false;
            this.HasNewTags = false;
            this.HasOkTags = false;
            this.HasPatternInsight = false;
            this.HasSampleWords = false;
        }

        foreach (var focus in narrative?.FocusAreas ?? [])
            this.FocusAreas.Add(focus);
        this.HasFocusAreas = this.FocusAreas.Count > 0;

        // backward compatibility: plans without a narrative showed their rationale
        this.HasRationale = narrative is null && !String.IsNullOrEmpty(plan.Rationale);
        this.RationaleText = plan.Rationale;
        var resourceNames = plan.Items
            .Where(i => !String.IsNullOrEmpty(i.ResourceTitle))
            .Select(i => i.ResourceTitle!)
            .Distinct()
            .ToList();
        this.RationaleResources = String.Join(", ", resourceNames);
        this.HasRationaleResources = resourceNames.Count > 0;

        foreach (var item in plan.Items)
            this.PlanItems.Add(PlanItemModel.From(item));

        this.PlanState = "Plan";
    }

    void ShowInsight(VocabInsight insight)
    {
        var loc = LocalizationManager.Strings;
        this.InsightNewText = $"{insight.NewCount} {loc.Dashboard_InsightNew}";
        this.InsightReviewText = $"{insight.ReviewCount} {loc.Dashboard_InsightReview}";
        this.InsightTotalDueText = $"{insight.TotalDue} {loc.Dashboard_InsightTotalDue}";
        this.HasMastery = insight.AverageMastery > 0;
        this.MasteryText = loc.Dashboard_InsightMasteryFormat((insight.AverageMastery * 100).ToString("F0"));
        this.HasPreviewWords = insight.PreviewWords?.Count > 0;

        foreach (var tag in insight.StrugglingCategories.Where(t => t.TotalAttempts > 0 && t.AverageAccuracy < 0.6f))
            this.StrugglingTags.Add(new TagChip($"{tag.Tag} ({tag.AverageAccuracy * 100:F0}%)", Shiny.Maui.Controls.PillType.Warning));
        foreach (var tag in insight.StrugglingCategories.Where(t => t.TotalAttempts == 0))
            this.NewTags.Add(new TagChip(tag.Tag, Shiny.Maui.Controls.PillType.None));
        foreach (var tag in insight.StrugglingCategories.Where(t => t.TotalAttempts > 0 && t.AverageAccuracy >= 0.6f))
            this.OkTags.Add(new TagChip($"{tag.Tag} ({tag.AverageAccuracy * 100:F0}%)", Shiny.Maui.Controls.PillType.Success));
        this.HasStrugglingTags = this.StrugglingTags.Count > 0;
        this.HasNewTags = this.NewTags.Count > 0;
        this.HasOkTags = this.OkTags.Count > 0;

        this.PatternInsight = insight.PatternInsight;
        this.HasPatternInsight = !String.IsNullOrEmpty(insight.PatternInsight);

        this.HasSampleWords = insight.SampleStrugglingWords.Count > 0;
        var words = String.Join(", ", insight.SampleStrugglingWords);
        this.SampleWordsGlyph = this.HasStrugglingTags ? MaterialSymbolsFont.Subdirectory_arrow_right : MaterialSymbolsFont.Stars;
        this.SampleWordsText = this.HasStrugglingTags ? loc.Dashboard_WordsToReviewFormat(words) : loc.Dashboard_WordsToDiscoverFormat(words);
    }

    [RelayCommand]
    Task LaunchPlanItem(PlanItemModel model)
    {
        var item = model.Item;
        var route = PlanActivityRoute(item.ActivityType);
        var query = new List<(string Key, string Value)>();

        var withResource = item.ActivityType is not (PlanActivityType.VocabularyReview or PlanActivityType.VocabularyGame or PlanActivityType.Cloze or PlanActivityType.NumberDrill)
                           && !String.IsNullOrEmpty(item.ResourceId);
        if (withResource)
            query.Add((PlanMultiResourceRoutes.Contains(route) ? "resourceIds" : "resourceId", item.ResourceId!));

        if (!String.IsNullOrEmpty(item.SkillId))
            query.Add(("skillId", item.SkillId));
        query.Add(("planItemId", item.Id));

        if (item.FocusVocabularyIds?.Count > 0)
            query.Add(("FocusVocabularyIds", String.Join(",", item.FocusVocabularyIds.Where(id => !String.IsNullOrWhiteSpace(id)))));

        // the item's own parameters, except the ids set above
        var reserved = new HashSet<string>(StringComparer.Ordinal) { "ResourceId", "resourceId", "resourceIds", "SkillId", "skillId" };
        var extra = (item.RouteParameters ?? [])
            .Where(kvp => !reserved.Contains(kvp.Key))
            .Where(kvp => !query.Any(q => String.Equals(q.Key, kvp.Key, StringComparison.OrdinalIgnoreCase)));
        foreach (var kvp in extra)
            query.Add((kvp.Key, kvp.Value?.ToString() ?? String.Empty));

        return this.Go(WithQuery(route, query));
    }

    static string PlanActivityRoute(PlanActivityType type) => Shared.Plan.PlanActivityPresentation.Route(type);

    [RelayCommand]
    Task OpenFlashcards()
    {
        var date = this.todaysPlan?.GeneratedForDate.Date ?? DateTime.UtcNow.Date;
        return this.Go(WithQuery("Flashcards", [("date", date.ToString("yyyy-MM-dd"))]));
    }

    [RelayCommand]
    Task OpenResource(NarrativeResourceModel resource) => this.Go(WithQuery("ResourceEdit", [("ResourceId", resource.Id)]));

    // ---- choose my own ----

    async Task InitChooseOwnAsync()
    {
        this.RefreshActivities();
        try
        {
            var activeProfileId = this.ResolveActiveProfileId();
            this.ResetChooseOwnStateIfProfileChanged(activeProfileId);

            if (String.IsNullOrWhiteSpace(activeProfileId))
            {
                this.allResources = [];
                this.allSkills = [];
            }
            else
            {
                this.allResources ??= await resourceRepo.GetAllResourcesLightweightAsync(userProfileId: activeProfileId);
                this.allSkills ??= await skillRepo.ListAsync(activeProfileId);

                var saved = ChooseOwnSelectionPreferences.Load(preferences, activeProfileId);
                var reconciliation = ChooseOwnSelectionPreferences.Reconcile(
                    saved,
                    this.allResources.Select(r => r.Id),
                    this.allSkills.Select(s => s.Id));

                this.chooseOwnSelection.Replace(reconciliation.Selection);
                ChooseOwnSelectionPreferences.Save(preferences, activeProfileId, reconciliation.Selection);

                if (reconciliation.RejectedCount > 0)
                    logger.LogWarning("Choose My Own rejected {RejectedCount} unavailable saved selections.", reconciliation.RejectedCount);
            }

            this.applyingSelection = true;
            this.Resources.Clear();
            foreach (var r in this.allResources)
                this.Resources.Add(r);
            this.Skills.Clear();
            foreach (var s in this.allSkills)
                this.Skills.Add(s);
            this.ApplySelectionToUi();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to initialize Choose My Own selectors");
        }
        finally
        {
            this.applyingSelection = false;
        }
    }

    void ApplySelectionToUi()
    {
        var wasApplying = this.applyingSelection;
        this.applyingSelection = true;
        this.SelectedResources.Clear();
        var selected = this.Resources.Where(r => this.chooseOwnSelection.ResourceIds.Contains(r.Id));
        foreach (var r in selected)
            this.SelectedResources.Add(r);
        this.SelectedSkill = this.Skills.FirstOrDefault(s => s.Id == this.chooseOwnSelection.SkillId);
        this.applyingSelection = wasApplying;
    }

    void OnSelectedResourcesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (this.applyingSelection)
            return;

        var ids = this.SelectedResources.OfType<LearningResource>().Select(r => r.Id).ToList();
        this.ApplyChooseOwnSelectionFromUi(new ChooseOwnSelection(ids, this.chooseOwnSelection.SkillId));
    }

    partial void OnSelectedSkillChanged(SkillProfile? value)
    {
        if (this.applyingSelection)
            return;

        this.ApplyChooseOwnSelectionFromUi(new ChooseOwnSelection(this.chooseOwnSelection.ResourceIds, value?.Id));
    }

    void ApplyChooseOwnSelectionFromUi(ChooseOwnSelection candidate)
    {
        var activeProfileId = this.ResolveActiveProfileId();
        if (this.ResetChooseOwnStateIfProfileChanged(activeProfileId))
            return;

        if (String.IsNullOrWhiteSpace(activeProfileId) || this.allResources is null || this.allSkills is null)
            return;

        var reconciliation = ChooseOwnSelectionPreferences.Reconcile(
            candidate,
            this.allResources.Select(r => r.Id),
            this.allSkills.Select(s => s.Id));

        if (reconciliation.RejectedCount > 0)
        {
            this.chooseOwnSelection.Replace(new ChooseOwnSelection([], null));
            ChooseOwnSelectionPreferences.Save(preferences, activeProfileId, new ChooseOwnSelection([], null));
            this.ApplySelectionToUi();
            this.RefuseChooseOwnNavigation(reconciliation.RejectedCount);
            return;
        }

        this.chooseOwnSelection.Replace(reconciliation.Selection);
        ChooseOwnSelectionPreferences.Save(preferences, activeProfileId, reconciliation.Selection);
    }

    [RelayCommand]
    void ToggleActivitiesExpanded()
    {
        this.ShowAllActivities = !this.ShowAllActivities;
        this.RefreshActivities();
    }

    void RefreshActivities()
    {
        var loc = LocalizationManager.Strings;
        this.SeeAllText = this.ShowAllActivities ? loc.Dashboard_ShowLess : loc.Dashboard_SeeAll;
        this.SeeAllGlyph = this.ShowAllActivities ? MaterialSymbolsFont.Expand_less : MaterialSymbolsFont.Expand_more;

        // beyond six are hidden on a phone until "See all"
        var count = this.IsNarrow && !this.ShowAllActivities ? MobileActivityCount : AllActivities.Length;
        if (this.Activities.Count == count)
            return;

        this.Activities.Clear();
        foreach (var a in AllActivities.Take(count))
            this.Activities.Add(a);
    }

    [RelayCommand]
    async Task NavigateToActivity(ActivityTile activity)
    {
        var activeProfileId = this.ResolveActiveProfileId();
        this.ResetChooseOwnStateIfProfileChanged(activeProfileId);
        if (String.IsNullOrWhiteSpace(activeProfileId))
        {
            this.RefuseChooseOwnNavigation(1);
            return;
        }

        var ownedResources = await resourceRepo.GetAllResourcesLightweightAsync(userProfileId: activeProfileId);
        var ownedSkills = await skillRepo.ListAsync(activeProfileId);
        this.allResources = ownedResources;
        this.allSkills = ownedSkills;

        var reconciliation = ChooseOwnSelectionPreferences.Reconcile(
            new ChooseOwnSelection(this.chooseOwnSelection.ResourceIds, this.chooseOwnSelection.SkillId),
            ownedResources.Select(r => r.Id),
            ownedSkills.Select(s => s.Id));

        this.chooseOwnSelection.Replace(reconciliation.Selection);
        ChooseOwnSelectionPreferences.Save(preferences, activeProfileId, reconciliation.Selection);

        if (reconciliation.RejectedCount > 0)
        {
            this.ApplySelectionToUi();
            this.RefuseChooseOwnNavigation(reconciliation.RejectedCount);
            return;
        }

        var query = new List<(string Key, string Value)>();
        var resourceIds = this.chooseOwnSelection.ResourceIds;
        if (resourceIds.Count > 0)
        {
            query.Add(MultiResourceRoutes.Contains(activity.Route)
                ? ("resourceIds", String.Join(",", resourceIds))
                : ("resourceId", resourceIds[0]));
        }
        if (!String.IsNullOrEmpty(this.chooseOwnSelection.SkillId))
            query.Add(("skillId", this.chooseOwnSelection.SkillId));

        await this.Go(WithQuery(activity.Route, query));
    }

    string ResolveActiveProfileId()
    {
        var id = appState.CurrentUserProfile?.Id;
        return !String.IsNullOrWhiteSpace(id)
            ? id
            : preferences.Get(UserProfileRepository.ActiveProfileIdKey, String.Empty) ?? String.Empty;
    }

    bool ResetChooseOwnStateIfProfileChanged(string? activeProfileId)
    {
        if (!this.chooseOwnSelection.ActivateProfile(activeProfileId))
            return false;

        this.allResources = null;
        this.allSkills = null;
        return true;
    }

    void RefuseChooseOwnNavigation(int rejectedCount)
    {
        logger.LogWarning("Choose My Own navigation refused because {RejectedCount} selections were unavailable.", rejectedCount);
        _ = toaster.WarningAsync(LocalizationManager.Strings.Dashboard_ChooseOwnSelectionUnavailable);
    }

    // ---- statistics ----

    async Task LoadVocabStatsAsync()
    {
        this.VocabState = "Loading";
        try
        {
            var summary = await progressService.GetVocabSummaryAsync(DateTime.UtcNow.AddDays(-30));
            this.VocabNew = summary.New;
            this.VocabLearning = summary.Learning;
            this.VocabReview = summary.Review;
            this.VocabKnown = summary.Known;
            this.VocabTotal = summary.New + summary.Learning + summary.Review + summary.Known;
            this.HasVocabTotal = this.VocabTotal > 0;
            this.WeeklyAccuracyText = $"{Math.Round(summary.SuccessRate7d * 100)}%";
            this.VocabState = "Stats";
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load vocabulary stats");
            this.VocabState = "Empty";
        }
    }

    async Task LoadNumberStatsAsync()
    {
        this.NumberStats.Clear();
        try
        {
            var userId = this.ResolveActiveProfileId();
            if (!String.IsNullOrEmpty(userId))
            {
                var progress = await store.Query<NumberMasteryProgress>()
                    .Where(p => p.UserProfileId == userId && p.LanguageCode == "ko")
                    .ToListAsync();

                var now = DateTime.UtcNow;
                var grouped = progress
                    .GroupBy(p => p.ContextCode)
                    .Select(g =>
                    {
                        var correct = g.Sum(p => p.CorrectCount);
                        var total = g.Sum(p => p.TotalCount);
                        return new NumberStatModel(
                            g.Key,
                            NumberStatModel.ContextGlyph(g.Key),
                            g.Count(p => p.DueDate <= now),
                            correct,
                            total,
                            total > 0 ? (int)Math.Round(100.0 * correct / total) : 0);
                    })
                    .OrderBy(s => s.ContextCode);

                foreach (var stat in grouped)
                    this.NumberStats.Add(stat);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load number stats");
            this.NumberStats.Clear();
        }
        this.NumbersState = this.NumberStats.Count > 0 ? "Stats" : "Empty";
    }

    // ---- navigation ----

    static string WithQuery(string route, IReadOnlyCollection<(string Key, string Value)> query)
    {
        if (query.Count == 0)
            return route;

        var pairs = query.Select(q => $"{Uri.EscapeDataString(q.Key)}={Uri.EscapeDataString(q.Value)}");
        return $"{route}?{String.Join("&", pairs)}";
    }

    // the activity pages are separate areas; one that is not there yet says so rather than failing silently
    async Task Go(string uri)
    {
        try
        {
            await navigator.NavigateTo(uri);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Navigation to {Uri} failed", uri);
            await toaster.WarningAsync(ex.Message);
        }
    }
}
