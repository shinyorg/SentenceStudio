using SentenceStudio.Features.Activities.Language;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Features.Shared.Vocabulary;
using SentenceStudio.Services.Progress;
using Shiny;
using Shiny.DocumentDb;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Vocabulary;

public sealed record LexicalOption(LexicalUnitType Type, string Label)
{
    public override string ToString() => this.Label;
}

/// <summary>A resource the word can be linked to, with its check.</summary>
public partial class ResourceChoice(LearningResource resource, bool selected, Action changed) : ObservableObject
{
    public string Id => resource.Id;
    public string Title => resource.Title ?? "Unknown Resource";

    bool isSelected = selected;
    public bool IsSelected
    {
        get => this.isSelected;
        set
        {
            if (this.SetProperty(ref this.isSelected, value))
                changed();
        }
    }
}

/// <summary>One practice attempt or exposure in the word's history.</summary>
public sealed record HistoryEntry(string Icon, Color IconColor, string Label, string When, string? Badge, bool IsExposure)
{
    public bool HasBadge => !String.IsNullOrEmpty(this.Badge);
}

/// <summary>
/// The original VocabularyWordEdit page: a word's terms, memory aids, type and constituents, reference sentences,
/// learning progress with Mark Known / Practice again / Start over, practice history with the mastery chart, and
/// its resource links. WordId "0" adds a word.
/// </summary>
[ShellMap<VocabularyWordEditPage>("VocabularyWordEdit")]
public partial class VocabularyWordEditViewModel(
    LearningResourceRepository resourceRepo,
    UserProfileRepository profileRepo,
    VocabularyProgressService progressService,
    VocabularyLearningContextRepository contextRepo,
    ElevenLabsSpeechService speechService,
    IDocumentStore store,
    IPreferencesService preferences,
    ProgressCacheService cacheService,
    IServiceProvider services,
    INavigator navigator,
    IDialogs dialogs,
    IToaster toaster,
    ILogger<VocabularyWordEditViewModel> logger
) : ObservableObject, IPageLifecycleAware, IQueryAttributable, IDisposable
{
    static string T(string key) => LocalizationManager.Instance[key];

    [ShellProperty]
    public string WordId { get; set; } = "0";

    /// <summary>A new word starts with this target term (an add from a search that found nothing).</summary>
    [ShellProperty(required: false)]
    public string? InitialTargetTerm { get; set; }

    // a string route's query ("VocabularyWordEdit?WordId=...") does not reach [ShellProperty] on its own
    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        this.WordId = QueryArgs.Text(query, nameof(this.WordId)) ?? this.WordId;
        this.InitialTargetTerm = QueryArgs.Text(query, nameof(this.InitialTargetTerm)) ?? this.InitialTargetTerm;
    }

    string ActiveUserId => preferences.Get("active_profile_id", String.Empty);

    VocabularyWord word = new();
    VocabularyProgress? progress;
    LearningMode learningMode;
    LexicalUnitType previousLexicalUnitType = LexicalUnitType.Unknown;
    HashSet<string> originalResourceIds = [];
    int? exampleSentenceCount;
    bool loaded;
    readonly CancellationTokenSource lifetime = new();

    public bool IsExistingWord => !String.IsNullOrEmpty(this.WordId) && this.WordId != "0";
    public bool IsNewWord => !this.IsExistingWord;
    public string PageTitle => this.IsExistingWord ? LocalizationManager.Strings.VocabWordEdit_EditTitle : LocalizationManager.Strings.VocabWordEdit_AddTitle;
    public string SaveText => this.IsExistingWord ? LocalizationManager.Strings.Common_Save : LocalizationManager.Strings.Common_Add;

    public IReadOnlyList<FilterOption> LanguageOptions { get; } =
        [new FilterOption("", LocalizationManager.Strings.VocabWordEdit_NotSet), .. SentenceStudio.Common.Constants.Languages.Select(l => new FilterOption(l, l))];

    public IReadOnlyList<LexicalOption> LexicalOptions { get; } =
    [
        new(LexicalUnitType.Word, "Word"),
        new(LexicalUnitType.Phrase, "Phrase"),
        new(LexicalUnitType.Sentence, "Sentence")
    ];

    public ObservableCollection<string> Tags { get; } = [];
    public ObservableCollection<VocabularyWord> SelectedConstituents { get; } = [];
    public ObservableCollection<VocabularyWord> ConstituentSuggestions { get; } = [];
    public ObservableCollection<ResourceChoice> Resources { get; } = [];
    public ObservableCollection<HistoryEntry> History { get; } = [];

    /// <summary>The reference sentences section (existing words only).</summary>
    [ObservableProperty] public partial ReferenceSentencesViewModel? Sentences { get; set; }

    [ObservableProperty] public partial bool IsLoading { get; set; } = true;
    [ObservableProperty] public partial bool IsSaving { get; set; }
    [ObservableProperty] public partial bool IsPlayingAudio { get; set; }
    [ObservableProperty] public partial bool IsSettingStatus { get; set; }
    [ObservableProperty] public partial string ErrorMessage { get; set; } = "";
    [ObservableProperty] public partial string TargetLanguageTerm { get; set; } = "";
    [ObservableProperty] public partial string NativeLanguageTerm { get; set; } = "";
    [ObservableProperty] public partial string Lemma { get; set; } = "";
    [ObservableProperty] public partial string MnemonicText { get; set; } = "";
    [ObservableProperty] public partial string MnemonicImageUri { get; set; } = "";
    [ObservableProperty] public partial FilterOption? WordLanguage { get; set; }
    [ObservableProperty] public partial LexicalOption? SelectedLexicalType { get; set; }
    [ObservableProperty] public partial string TypeChangeWarning { get; set; } = "";
    [ObservableProperty] public partial string ConstituentSearchQuery { get; set; } = "";
    [ObservableProperty] public partial string EncodingStrengthLabel { get; set; } = "Basic";
    [ObservableProperty] public partial LearningStatus CurrentLearningStatus { get; set; } = LearningStatus.Unknown;
    [ObservableProperty] public partial string ProgressDetails { get; set; } = "";
    [ObservableProperty] public partial string ReviewDateText { get; set; } = "Not scheduled";
    [ObservableProperty] public partial string HistorySummary { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<MasteryChartPoint> ChartPoints { get; set; } = [];

    public bool HasError => !String.IsNullOrEmpty(this.ErrorMessage);
    public bool CanSave => !this.IsSaving && !String.IsNullOrWhiteSpace(this.TargetLanguageTerm) && !String.IsNullOrWhiteSpace(this.NativeLanguageTerm);
    public bool CanPlayAudio => !this.IsPlayingAudio && !String.IsNullOrWhiteSpace(this.TargetLanguageTerm);
    public bool HasMnemonicImage => !String.IsNullOrWhiteSpace(this.MnemonicImageUri);
    public bool IsPhraseOrSentence => this.SelectedLexicalType?.Type is LexicalUnitType.Phrase or LexicalUnitType.Sentence;
    public bool ShowStandaloneTypeWarning => !this.IsPhraseOrSentence && this.HasTypeWarning;
    public bool HasTypeWarning => !String.IsNullOrEmpty(this.TypeChangeWarning);
    public string ConstituentHelp => $"Build this {this.SelectedLexicalType?.Type.ToString().ToLower()} from individual words";
    public bool HasConstituents => this.SelectedConstituents.Count > 0;
    public bool HasNoConstituents => this.SelectedConstituents.Count == 0;
    public bool HasConstituentSuggestions => this.ConstituentSuggestions.Count > 0;

    public string EncodingText => T(EncodingScoreHelper.GetLabelKey(this.EncodingStrengthLabel));
    public Shiny.Maui.Controls.PillType EncodingPill => this.EncodingStrengthLabel switch
    {
        "Strong" => Shiny.Maui.Controls.PillType.Success,
        "Good" => Shiny.Maui.Controls.PillType.Warning,
        _ => Shiny.Maui.Controls.PillType.None
    };

    public string StatusText => T($"VocabWordEdit_{this.CurrentLearningStatus}");
    public Shiny.Maui.Controls.PillType StatusPill => this.CurrentLearningStatus switch
    {
        LearningStatus.Known => Shiny.Maui.Controls.PillType.Success,
        LearningStatus.Learning => Shiny.Maui.Controls.PillType.Info,
        _ => Shiny.Maui.Controls.PillType.None
    };
    VocabularyKnownSource KnownSource => VocabularyKnownRule.Source(this.progress, this.learningMode);
    public bool HasStatusSource => this.KnownSource != VocabularyKnownSource.None;
    public string StatusSourceText => this.KnownSource == VocabularyKnownSource.Learner ? LocalizationManager.Strings.VocabWordEdit_KnownMarked : LocalizationManager.Strings.VocabWordEdit_EarnedThrough;
    public bool ShowPracticeAgain => this.CurrentLearningStatus == LearningStatus.Known;
    // docs/known-words-plan.md: Mark Known shows only in Learner-led
    public bool ShowMarkKnown => this.CurrentLearningStatus != LearningStatus.Known && this.learningMode == LearningMode.LearnerLed;
    public bool ShowStartOver => this.progress is { TotalAttempts: > 0 } || this.CurrentLearningStatus != LearningStatus.Unknown;
    public bool HasHistory => this.History.Count > 0;
    public bool HasNoHistory => this.History.Count == 0;
    public bool HasChart => this.ChartPoints.Count > 0;
    public string SelectedResourcesText => LocalizationManager.Strings.VocabWordEdit_SelectedCountFormat(this.Resources.Count(r => r.IsSelected));
    public bool HasResources => this.Resources.Count > 0;
    public bool HasNoResources => this.Resources.Count == 0;

    partial void OnErrorMessageChanged(string value) => this.OnPropertyChanged(nameof(this.HasError));
    partial void OnIsSavingChanged(bool value) => this.OnPropertyChanged(nameof(this.CanSave));
    partial void OnNativeLanguageTermChanged(string value) => this.OnPropertyChanged(nameof(this.CanSave));
    partial void OnTargetLanguageTermChanged(string value)
    {
        this.OnPropertyChanged(nameof(this.CanSave));
        this.OnPropertyChanged(nameof(this.CanPlayAudio));
    }
    partial void OnIsPlayingAudioChanged(bool value) => this.OnPropertyChanged(nameof(this.CanPlayAudio));
    partial void OnMnemonicImageUriChanged(string value) => this.OnPropertyChanged(nameof(this.HasMnemonicImage));
    partial void OnEncodingStrengthLabelChanged(string value)
    {
        this.OnPropertyChanged(nameof(this.EncodingText));
        this.OnPropertyChanged(nameof(this.EncodingPill));
    }
    partial void OnChartPointsChanged(IReadOnlyList<MasteryChartPoint> value) => this.OnPropertyChanged(nameof(this.HasChart));
    partial void OnTypeChangeWarningChanged(string value)
    {
        this.OnPropertyChanged(nameof(this.HasTypeWarning));
        this.OnPropertyChanged(nameof(this.ShowStandaloneTypeWarning));
    }

    partial void OnSelectedLexicalTypeChanged(LexicalOption? value)
    {
        var selected = value?.Type ?? LexicalUnitType.Unknown;
        if (this.previousLexicalUnitType != selected)
        {
            // warn when changing from phrase/sentence to word with constituents
            this.TypeChangeWarning = this.previousLexicalUnitType is LexicalUnitType.Phrase or LexicalUnitType.Sentence
                && selected == LexicalUnitType.Word
                && this.SelectedConstituents.Count > 0
                    ? $"Changing to Word will remove {this.SelectedConstituents.Count} constituent link(s) on save."
                    : "";
            this.previousLexicalUnitType = selected;
        }
        this.OnPropertyChanged(nameof(this.IsPhraseOrSentence));
        this.OnPropertyChanged(nameof(this.ShowStandaloneTypeWarning));
        this.OnPropertyChanged(nameof(this.ConstituentHelp));
    }

    partial void OnConstituentSearchQueryChanged(string value) => _ = this.SearchConstituents(value);

    public async void OnAppearing()
    {
        if (this.loaded)
            return;
        this.loaded = true;
        this.OnPropertyChanged(nameof(this.PageTitle));
        this.OnPropertyChanged(nameof(this.SaveText));
        this.OnPropertyChanged(nameof(this.IsExistingWord));
        this.OnPropertyChanged(nameof(this.IsNewWord));
        await this.LoadData();
    }

    public void OnDisappearing() { }

    public void Dispose()
    {
        this.lifetime.Cancel();
        this.lifetime.Dispose();
        if (this.IsPlayingAudio)
            _ = speechService.StopAsync();
    }

    async Task LoadData()
    {
        this.IsLoading = true;
        try
        {
            if (this.IsExistingWord)
            {
                // owner-scoped: only a word recorded to the learner opens
                var loadedWord = await resourceRepo.GetVocabularyWordForLearnerAsync(this.WordId, this.ActiveUserId);
                if (loadedWord == null)
                {
                    _ = toaster.DangerAsync(LocalizationManager.Strings.VocabWordEdit_NotFound);
                    await navigator.GoBack();
                    return;
                }
                this.word = loadedWord;
                this.TargetLanguageTerm = this.word.TargetLanguageTerm ?? "";
                this.NativeLanguageTerm = this.word.NativeLanguageTerm ?? "";
                this.Lemma = this.word.Lemma ?? "";
                this.SetTags(this.word.Tags);
                this.WordLanguage = this.LanguageOption(this.word.Language);
                this.MnemonicText = this.word.MnemonicText ?? "";
                this.MnemonicImageUri = this.word.MnemonicImageUri ?? "";
                this.previousLexicalUnitType = this.word.LexicalUnitType;
                this.SelectedLexicalType = this.LexicalOptions.FirstOrDefault(x => x.Type == this.word.LexicalUnitType);

                // each part loads on its own so one failure doesn't block the others
                var progressTask = this.SafeLoadAsync(() => progressService.GetProgressAsync(this.WordId));
                var associatedTask = this.SafeLoadAsync(() => resourceRepo.GetResourcesForVocabularyWordAsync(this.WordId, this.ActiveUserId));
                var resourcesTask = this.SafeLoadAsync(() => resourceRepo.GetAllResourcesLightweightAsync());
                var constituentsTask = this.SafeLoadAsync(() => this.LoadConstituentsAsync(this.WordId));
                await Task.WhenAll(progressTask, associatedTask, resourcesTask, constituentsTask);

                this.progress = await progressTask;
                this.learningMode = await progressService.GetLearningModeAsync(this.ActiveUserId);
                var associated = await associatedTask ?? [];
                this.originalResourceIds = associated.Select(r => r.Id).ToHashSet();
                this.SetResources(await resourcesTask ?? [], this.originalResourceIds);
                foreach (var c in await constituentsTask ?? [])
                    this.SelectedConstituents.Add(c);
                this.NotifyConstituents();

                await this.LoadHistoryAsync();
                this.UpdateProgressDisplay();
                this.UpdateEncodingStrength();
                await this.LoadSentences();
            }
            else
            {
                this.word = new VocabularyWord { CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
                this.SetResources(await resourceRepo.GetAllResourcesLightweightAsync(), new HashSet<string>());
                if (!String.IsNullOrWhiteSpace(this.InitialTargetTerm))
                    this.TargetLanguageTerm = this.InitialTargetTerm;

                var profile = await profileRepo.GetAsync();
                this.WordLanguage = this.LanguageOption(profile?.TargetLanguage ?? "Korean");
                this.previousLexicalUnitType = LexicalUnitType.Word;
                this.SelectedLexicalType = this.LexicalOptions[0];
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load vocabulary word data");
            _ = toaster.DangerAsync(LocalizationManager.Strings.Common_LoadFailedFormat(ex.Message));
        }
        finally
        {
            this.IsLoading = false;
        }
    }

    async Task LoadSentences()
    {
        var sentences = ActivatorUtilities.CreateInstance<ReferenceSentencesViewModel>(services);
        sentences.CountChanged = count =>
        {
            this.exampleSentenceCount = count;
            this.UpdateEncodingStrength();
        };
        var language = this.WordLanguage?.Value;
        await sentences.Load(this.word, "English", String.IsNullOrWhiteSpace(language) ? "Korean" : language);
        this.Sentences = sentences;
    }

    FilterOption LanguageOption(string? language) =>
        this.LanguageOptions.FirstOrDefault(x => x.Value.Equals(language ?? "", StringComparison.OrdinalIgnoreCase))
        ?? (String.IsNullOrWhiteSpace(language) ? this.LanguageOptions[0] : new FilterOption(language, language));

    void SetTags(string? tags)
    {
        this.Tags.Clear();
        var split = (tags ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var t in split)
            this.Tags.Add(t);
    }

    void SetResources(IEnumerable<LearningResource> resources, IReadOnlySet<string> selected)
    {
        this.Resources.Clear();
        foreach (var r in resources)
            this.Resources.Add(new ResourceChoice(r, selected.Contains(r.Id), () => this.OnPropertyChanged(nameof(this.SelectedResourcesText))));
        this.OnPropertyChanged(nameof(this.SelectedResourcesText));
        this.OnPropertyChanged(nameof(this.HasResources));
        this.OnPropertyChanged(nameof(this.HasNoResources));
    }

    async Task<TResult?> SafeLoadAsync<TResult>(Func<Task<TResult>> loader) where TResult : class
    {
        try
        {
            return await loader();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Non-fatal error loading {Type}", typeof(TResult).Name);
            return null;
        }
    }

    void UpdateProgressDisplay()
    {
        this.CurrentLearningStatus = VocabularyKnownRule.Status(this.progress, this.learningMode);
        var isKnown = this.CurrentLearningStatus == LearningStatus.Known;

        if (isKnown)
            this.ProgressDetails = "Known";
        else if (this.progress == null || this.CurrentLearningStatus == LearningStatus.Unknown)
            this.ProgressDetails = "Start practicing to track progress.";
        else
            this.ProgressDetails = String.Join("\n",
                $"Streak: {this.progress.CurrentStreak:F1}",
                $"Production: {this.progress.ProductionInStreak}/2",
                $"Mastery: {(int)(this.progress.MasteryScore * 100)}%");

        if (this.progress?.NextReviewDate == null)
        {
            this.ReviewDateText = "Not scheduled";
        }
        else
        {
            var now = DateTime.Now.Date;
            var reviewDate = this.progress.NextReviewDate.Value.ToLocalTime().Date;
            this.ReviewDateText = reviewDate <= now ? "Due now"
                : reviewDate == now.AddDays(1) ? "Tomorrow"
                : reviewDate <= now.AddDays(7) ? $"{(reviewDate - now).Days} days away"
                : $"{reviewDate:MMM d}";
        }

        foreach (var name in new[]
        {
            nameof(this.StatusText), nameof(this.StatusPill), nameof(this.HasStatusSource), nameof(this.StatusSourceText),
            nameof(this.ShowPracticeAgain), nameof(this.ShowMarkKnown), nameof(this.ShowStartOver)
        })
            this.OnPropertyChanged(name);
    }

    async Task LoadHistoryAsync()
    {
        this.History.Clear();
        this.ChartPoints = [];
        this.HistorySummary = "";
        if (this.progress != null)
        {
            // newest first for the list; the chart replays oldest first
            var contexts = await this.SafeLoadAsync(() => contextRepo.GetByProgressIdAsync(this.progress.Id)) ?? [];
            if (contexts.Count > 0)
                this.BuildHistory(contexts);
        }
        this.OnPropertyChanged(nameof(this.HasHistory));
        this.OnPropertyChanged(nameof(this.HasNoHistory));
    }

    void BuildHistory(List<VocabularyLearningContext> contexts)
    {
        // replay every attempt chronologically through the shared scoring engine, so the chart and each entry's
        // mastery are what the live attempt path produced
        var ordered = contexts.OrderBy(c => c.LearnedAt).ThenBy(c => c.CreatedAt).ToList();
        var clone = new VocabularyProgress
        {
            Id = this.progress!.Id,
            VocabularyWordId = this.progress.VocabularyWordId,
            UserId = this.progress.UserId
        };

        var masteryAfter = new Dictionary<string, float>();
        var points = new List<MasteryChartPoint>();
        var active = ordered.Where(ctx => !VocabularyMasteryCalculator.IsPassive(ctx)).ToList();
        var exposures = ordered.Count - active.Count;
        foreach (var ctx in active)
        {
            var attempt = VocabularyMasteryCalculator.ToAttempt(ctx, clone.VocabularyWordId, clone.UserId);
            VocabularyMasteryCalculator.ApplyAttempt(clone, attempt, ctx.LearnedAt);
            masteryAfter[ctx.Id] = clone.MasteryScore;
            points.Add(new MasteryChartPoint(Math.Clamp(clone.MasteryScore, 0f, 1f), ctx.WasCorrect));
        }
        this.ChartPoints = points;
        this.HistorySummary = LocalizationManager.Strings.VocabWordEdit_HistorySummaryFormat(active.Count, exposures);

        var success = Color(nameof(Microsoft.Maui.Graphics.Colors.Green), "Success");
        var danger = Color(nameof(Microsoft.Maui.Graphics.Colors.Red), "Danger");
        var muted = Color(nameof(Microsoft.Maui.Graphics.Colors.Gray), "TextTertiary");
        foreach (var ctx in contexts)
        {
            var passive = VocabularyMasteryCalculator.IsPassive(ctx);
            var label = passive
                ? LocalizationManager.Strings.VocabWordEdit_HistoryExposure
                : String.IsNullOrWhiteSpace(ctx.Activity) ? LocalizationManager.Strings.VocabWordEdit_HistoryPractice : ctx.Activity;
            var when = ctx.LearnedAt.ToLocalTime().ToString("MMM d, yyyy · h:mm tt");
            if (!String.IsNullOrWhiteSpace(ctx.LearningResource?.Title))
                when += $" · {ctx.LearningResource.Title}";
            string? badge = passive
                ? LocalizationManager.Strings.VocabWordEdit_HistoryExposure
                : masteryAfter.TryGetValue(ctx.Id, out var m) ? $"{(int)Math.Round(m * 100)}%" : null;

            this.History.Add(new HistoryEntry(
                passive ? Fonts.MaterialSymbolsFont.Visibility : ctx.WasCorrect ? Fonts.MaterialSymbolsFont.Check_circle : Fonts.MaterialSymbolsFont.Cancel,
                passive ? muted : ctx.WasCorrect ? success : danger,
                label,
                when,
                badge,
                passive
            ));
        }
    }

    static Color Color(string fallback, string key) =>
        Microsoft.Maui.Controls.Application.Current?.Resources.TryGetValue(key, out var value) == true && value is Color c
            ? c
            : Microsoft.Maui.Graphics.Color.Parse(fallback);

    void UpdateEncodingStrength()
    {
        var exampleCount = this.exampleSentenceCount ?? this.word.ExampleSentences?.Count ?? 0;
        var (_, label) = EncodingScoreHelper.CalculateWithLabel(this.word, exampleCount);
        this.EncodingStrengthLabel = label;
    }

    #region constituents

    async Task<List<VocabularyWord>> LoadConstituentsAsync(string phraseWordId)
    {
        var owner = this.ActiveUserId;
        if (String.IsNullOrWhiteSpace(owner))
            return [];

        var links = await store.Query<PhraseConstituent>()
            .Where(pc => pc.PhraseWordId == phraseWordId && pc.ConstituentWordId != null)
            .ToList();
        var ids = links.Select(pc => pc.ConstituentWordId!).Distinct().ToList();
        if (ids.Count == 0)
            return [];

        // only constituents recorded to the learner (the one ownership rule)
        var owned = await store.Query<VocabularyWord>().OwnedBy(owner).ToList();
        return owned.Where(w => ids.Contains(w.Id)).ToList();
    }

    async Task SearchConstituents(string query)
    {
        this.ConstituentSuggestions.Clear();
        this.OnPropertyChanged(nameof(this.HasConstituentSuggestions));
        if (String.IsNullOrWhiteSpace(query) || query.Length < 2)
            return;

        try
        {
            var owner = this.ActiveUserId;
            if (String.IsNullOrWhiteSpace(owner))
                return;

            var lower = query.ToLower();
            var currentLanguage = this.WordLanguage?.Value;
            // only the learner's own words, in the same language, never this word
            var words = await store.Query<VocabularyWord>().OwnedBy(owner).ToList();
            var suggestions = words
                .Where(w => w.Id != this.word.Id)
                .Where(w => String.IsNullOrEmpty(currentLanguage) || w.Language == currentLanguage)
                .Where(w => w.TargetLanguageTerm?.ToLower().Contains(lower) == true || w.NativeLanguageTerm?.ToLower().Contains(lower) == true)
                .Where(w => this.SelectedConstituents.All(c => c.Id != w.Id))
                .OrderBy(w => w.TargetLanguageTerm)
                .Take(10)
                .ToList();

            if (query == this.ConstituentSearchQuery)
            {
                foreach (var s in suggestions)
                    this.ConstituentSuggestions.Add(s);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to search constituent words");
        }
        this.OnPropertyChanged(nameof(this.HasConstituentSuggestions));
    }

    [RelayCommand]
    void AddConstituent(VocabularyWord constituent)
    {
        if (this.SelectedConstituents.Any(c => c.Id == constituent.Id))
            return;
        this.SelectedConstituents.Add(constituent);
        this.ConstituentSearchQuery = "";
        this.NotifyConstituents();
    }

    [RelayCommand]
    void RemoveConstituent(VocabularyWord constituent)
    {
        var existing = this.SelectedConstituents.FirstOrDefault(c => c.Id == constituent.Id);
        if (existing is not null)
            this.SelectedConstituents.Remove(existing);
        this.NotifyConstituents();
    }

    void NotifyConstituents()
    {
        this.OnPropertyChanged(nameof(this.HasConstituents));
        this.OnPropertyChanged(nameof(this.HasNoConstituents));
    }

    #endregion

    [RelayCommand]
    async Task Save()
    {
        if (this.IsSaving)
            return;

        this.IsSaving = true;
        this.ErrorMessage = "";
        try
        {
            var target = this.TargetLanguageTerm.Trim();
            var native = this.NativeLanguageTerm.Trim();
            if (String.IsNullOrEmpty(target) || String.IsNullOrEmpty(native))
            {
                this.ErrorMessage = LocalizationManager.Strings.VocabWordEdit_BothRequired;
                return;
            }

            var existing = await resourceRepo.FindDuplicateVocabularyWordAsync(target, native);
            if (existing != null && existing.Id != this.word.Id)
            {
                this.ErrorMessage = LocalizationManager.Strings.VocabWordEdit_DuplicateExists;
                return;
            }

            var selectedType = this.SelectedLexicalType?.Type ?? this.word.LexicalUnitType;
            var language = this.WordLanguage?.Value;
            this.word.TargetLanguageTerm = target;
            this.word.NativeLanguageTerm = native;
            this.word.Lemma = this.Lemma.Trim();
            this.word.Tags = String.Join(",", this.Tags.Select(t => t.Trim()).Where(t => t.Length > 0));
            this.word.Language = String.IsNullOrWhiteSpace(language) ? null : language.Trim();
            this.word.MnemonicText = this.MnemonicText.Trim();
            this.word.MnemonicImageUri = this.MnemonicImageUri.Trim();
            this.word.LexicalUnitType = selectedType;
            this.word.UpdatedAt = DateTime.UtcNow;

            // owner-scoped: an existing word is written only when it is the learner's
            var saveResult = await resourceRepo.SaveLearnersVocabularyWordAsync(this.word, this.ActiveUserId);
            if (saveResult == VocabularyWordSaveResult.NotLearnersOwn)
            {
                this.ErrorMessage = LocalizationManager.Strings.VocabWordEdit_NotFound;
                return;
            }
            if (saveResult != VocabularyWordSaveResult.Saved)
            {
                this.ErrorMessage = LocalizationManager.Strings.VocabWordEdit_SaveFailed;
                return;
            }

            // the word is saved; a link that went through is recorded as done, so saving again retries only what failed
            var linksSaved = await this.SaveResourceLinks();

            // Phrase/Sentence keep the selected parts; a Word has none. Only the learner's own parts change.
            if (!String.IsNullOrEmpty(this.word.Id) && selectedType is LexicalUnitType.Phrase or LexicalUnitType.Sentence or LexicalUnitType.Word)
            {
                IReadOnlyCollection<string> parts = selectedType == LexicalUnitType.Word ? [] : this.SelectedConstituents.Select(c => c.Id).ToList();
                if (!await resourceRepo.SetPhraseConstituentsForLearnerAsync(this.word.Id, parts, this.ActiveUserId))
                    linksSaved = false;
            }

            if (!linksSaved)
            {
                this.ErrorMessage = LocalizationManager.Strings.VocabWordEdit_LinksNotUpdated;
                return;
            }

            cacheService.InvalidateVocabSummary();
            _ = toaster.SuccessAsync(this.IsExistingWord ? LocalizationManager.Strings.VocabWordEdit_UpdatedSuccess : LocalizationManager.Strings.VocabWordEdit_AddedSuccess);
            await navigator.GoBack();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save vocabulary word");
            this.ErrorMessage = LocalizationManager.Strings.Common_SaveFailedFormat(ex.Message);
        }
        finally
        {
            this.IsSaving = false;
        }
    }

    async Task<bool> SaveResourceLinks()
    {
        if (String.IsNullOrEmpty(this.word.Id))
            return true;

        var linksSaved = true;
        var selected = this.Resources.Where(r => r.IsSelected).Select(r => r.Id).ToHashSet();
        HashSet<string>? savedResourceIds = null;

        // a link call also answers false when the relationship is already as asked, so a false is checked against
        // the learner's saved links before it counts as a failure
        async Task<bool> IsSavedAsync(string resourceId, bool linked)
        {
            try
            {
                savedResourceIds ??= (await resourceRepo.GetResourcesForVocabularyWordAsync(this.word.Id, this.ActiveUserId)).Select(r => r.Id).ToHashSet();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not confirm the saved resource links of word {WordId}", this.word.Id);
                return false;
            }
            return savedResourceIds.Contains(resourceId) == linked;
        }

        foreach (var resourceId in this.originalResourceIds.Except(selected).ToList())
        {
            if (await resourceRepo.RemoveVocabularyFromResourceAsync(resourceId, this.word.Id) || await IsSavedAsync(resourceId, linked: false))
                this.originalResourceIds.Remove(resourceId);
            else
                linksSaved = false;
        }

        foreach (var resourceId in selected.Except(this.originalResourceIds).ToList())
        {
            if (await resourceRepo.AddVocabularyToResourceAsync(resourceId, this.word.Id) || await IsSavedAsync(resourceId, linked: true))
                this.originalResourceIds.Add(resourceId);
            else
                linksSaved = false;
        }
        return linksSaved;
    }

    [RelayCommand]
    async Task Delete()
    {
        if (!this.IsExistingWord || this.IsSaving)
            return;

        var confirmed = await dialogs.Confirm(
            LocalizationManager.Strings.VocabWordEdit_ConfirmDelete,
            LocalizationManager.Strings.VocabWordEdit_DeleteMessageFormat(this.word.TargetLanguageTerm),
            LocalizationManager.Strings.Common_Delete,
            LocalizationManager.Strings.Common_Cancel
        );
        if (!confirmed)
            return;

        try
        {
            // the shared delete is owner-scoped and says what happened
            var result = await resourceRepo.DeleteVocabularyWordAsync(this.word.Id, this.ActiveUserId);
            switch (result)
            {
                case VocabularyWordDeleteResult.Deleted:
                    cacheService.InvalidateVocabSummary();
                    _ = toaster.SuccessAsync(LocalizationManager.Strings.VocabWordEdit_DeletedSuccess);
                    await navigator.GoBack();
                    break;
                case VocabularyWordDeleteResult.RefusedShared:
                    _ = toaster.DangerAsync(LocalizationManager.Strings.VocabWordEdit_DeleteRefusedShared);
                    break;
                case VocabularyWordDeleteResult.RefusedAnswers:
                    _ = toaster.DangerAsync(LocalizationManager.Strings.NativeVocabulary_DeleteUsedByAnswers);
                    break;
                case VocabularyWordDeleteResult.NotFound:
                    _ = toaster.DangerAsync(LocalizationManager.Strings.VocabWordEdit_NotFound);
                    break;
                default:
                    _ = toaster.DangerAsync(LocalizationManager.Strings.Common_DeleteFailedFormat(this.word.TargetLanguageTerm));
                    break;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to delete vocabulary word");
            _ = toaster.DangerAsync(LocalizationManager.Strings.Common_DeleteFailedFormat(ex.Message));
        }
    }

    [RelayCommand]
    Task FindDuplicates()
    {
        if (!this.IsExistingWord || String.IsNullOrWhiteSpace(this.TargetLanguageTerm))
            return Task.CompletedTask;

        return navigator.NavigateTo<VocabularyViewModel>(x =>
        {
            x.DuplicateTerm = this.TargetLanguageTerm.Trim();
            x.FocusWordId = this.word.Id;
        });
    }

    /// <summary>Mark Known, Practice again or Start over for this word (the learner's own).</summary>
    [RelayCommand]
    async Task SetStatus(string actionName)
    {
        if (this.IsSettingStatus || !this.IsExistingWord || !Enum.TryParse<VocabularyLearnerAction>(actionName, out var action))
            return;

        this.IsSettingStatus = true;
        try
        {
            var userId = this.ActiveUserId;
            var marked = await progressService.SetLearnerMarkAsync([this.WordId], action, userId);
            if (marked.Changed == 0)
            {
                _ = toaster.WarningAsync(T(marked.RefusalKey ?? "Vocabulary_MarkRefusedNotYours"));
                return;
            }
            this.progress = await progressService.GetProgressAsync(this.WordId, userId);
            cacheService.InvalidateVocabSummary();
            this.UpdateProgressDisplay();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to set word status for {WordId}", this.WordId);
            _ = toaster.DangerAsync(LocalizationManager.Strings.VocabWordEdit_StatusUpdateFailedFormat(ex.Message));
        }
        finally
        {
            this.IsSettingStatus = false;
        }
    }

    [RelayCommand]
    async Task PlayTermAudio()
    {
        if (this.IsPlayingAudio || String.IsNullOrWhiteSpace(this.TargetLanguageTerm))
            return;

        this.IsPlayingAudio = true;
        try
        {
            await speechService.SpeakAsync(this.TargetLanguageTerm, null, 0.85f, this.lifetime.Token);
        }
        catch (OperationCanceledException) when (this.lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to play term audio");
            _ = toaster.DangerAsync(LocalizationManager.Strings.NativeVocabulary_AudioUnavailable);
        }
        finally
        {
            this.IsPlayingAudio = false;
        }
    }
}
