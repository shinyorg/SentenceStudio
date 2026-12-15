using SentenceStudio.Features.Activities.Language;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Features.Shared.Vocabulary;
using SentenceStudio.Models;
using SentenceStudio.Services.DTOs;
using SentenceStudio.Services.Progress;
using Shiny.Maui.Controls.Toast;
using Shiny;

namespace SentenceStudio.Features.Vocabulary;

/// <summary>
/// The original Vocabulary page: every word of the learner with search (filter syntax), filter shortcuts, sort, grid or
/// list view, bulk edit, and the cleanup tools (find duplicates, populate lemmas, fix swapped languages, assign
/// orphaned words).
/// </summary>
[ShellMap<VocabularyPage>("Vocabulary")]
public partial class VocabularyViewModel(
    LearningResourceRepository resourceRepo,
    VocabularyProgressService progressService,
    ISearchQueryParser searchParser,
    INavigator navigator,
    IDialogs dialogs,
    IToaster toaster,
    ILogger<VocabularyViewModel> logger,
    ILoggerFactory loggerFactory,
    AiService aiService,
    UserProfileRepository profileRepo,
    IPreferencesService preferences,
    ProgressCacheService cacheService
) : ObservableObject, IPageLifecycleAware, IQueryAttributable, IDisposable
{
    static string T(string key) => LocalizationManager.Instance[key];

    /// <summary>A search to start with (the original's ?q=).</summary>
    [ShellProperty(required: false)]
    public string? Query { get; set; }

    /// <summary>Opens the duplicate panel focused on this term (from a word's Find Duplicates).</summary>
    [ShellProperty(required: false)]
    public string? DuplicateTerm { get; set; }

    /// <summary>The word the focused duplicate panel was opened from.</summary>
    [ShellProperty(required: false)]
    public string? FocusWordId { get; set; }

    /// <summary>"all": opens the duplicate panel over all words.</summary>
    [ShellProperty(required: false)]
    public string? Duplicates { get; set; }

    // a string route's query ("Vocabulary?Query=...") does not reach [ShellProperty] on its own
    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        this.Query = QueryArgs.Text(query, nameof(this.Query)) ?? this.Query;
        this.DuplicateTerm = QueryArgs.Text(query, nameof(this.DuplicateTerm)) ?? this.DuplicateTerm;
        this.FocusWordId = QueryArgs.Text(query, nameof(this.FocusWordId)) ?? this.FocusWordId;
        this.Duplicates = QueryArgs.Text(query, nameof(this.Duplicates)) ?? this.Duplicates;
    }

    string ActiveUserId => preferences.Get("active_profile_id", String.Empty);

    List<VocabularyCardItem> allWords = [];
    List<LearningResource> availableResources = [];
    List<string> availableTags = [];
    List<string> availableLemmas = [];
    List<string> availableLanguages = [];
    ParsedQuery? parsedQuery;
    LearningMode learningMode;
    bool loadedOnce;
    readonly CancellationTokenSource pageLifetime = new();

    public ObservableCollection<VocabularyCardItem> Words { get; } = [];
    public ObservableCollection<SuggestionChip> Suggestions { get; } = [];
    public ObservableCollection<ActiveFilter> ActiveFilters { get; } = [];
    public List<FilterCategory> FilterCategories { get; private set; } = [];

    [ObservableProperty] public partial bool IsLoading { get; set; } = true;
    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial bool ShowFilters { get; set; }
    [ObservableProperty] public partial bool IsGridView { get; set; } = true;
    [ObservableProperty] public partial string SortField { get; set; } = "added";
    [ObservableProperty] public partial bool SortDescending { get; set; } = true;
    [ObservableProperty] public partial string StatsTotalText { get; set; } = "";
    [ObservableProperty] public partial string StatsUnknownText { get; set; } = "";
    [ObservableProperty] public partial string StatsLearningText { get; set; } = "";
    [ObservableProperty] public partial string StatsKnownText { get; set; } = "";
    [ObservableProperty] public partial string EmptyText { get; set; } = "";
    [ObservableProperty] public partial bool HasNoWordsAtAll { get; set; }
    [ObservableProperty] public partial bool IsEmpty { get; set; }

    public bool HasActiveFilters => !String.IsNullOrWhiteSpace(this.SearchText);
    public bool HasSuggestions => this.Suggestions.Count > 0;
    public bool HasActiveFilterChips => this.ActiveFilters.Count > 0;
    public int ActiveFilterCount => this.parsedQuery?.Filters.Count ?? 0;
    public string FiltersButtonText => this.ActiveFilterCount > 0
        ? $"{LocalizationManager.Strings.Vocabulary_Filters} ({this.ActiveFilterCount})"
        : LocalizationManager.Strings.Vocabulary_Filters;
    public string ViewToggleLabel => this.IsGridView ? LocalizationManager.Strings.Vocabulary_ListView : LocalizationManager.Strings.Vocabulary_GridView;
    public string SortAddedText => SortLabel("added", "Vocabulary_SortAdded");
    public string SortUpdatedText => SortLabel("updated", "Vocabulary_SortUpdated");
    public int SortIndex
    {
        get => this.SortField == "updated" ? 1 : 0;
        set => this.SetSort(value == 1 ? "updated" : "added");
    }
    public int ViewIndex
    {
        get => this.IsGridView ? 0 : 1;
        set => this.SetViewMode(value == 0);
    }

    string SortLabel(string field, string key) => this.SortField == field
        ? $"{T(key)} {(this.SortDescending ? "↓" : "↑")}"
        : T(key);

    public async void OnAppearing()
    {
        if (this.loadedOnce)
        {
            // back from the word editor: what it changed shows, and an open duplicate panel is scanned again
            await this.LoadData();
            if (this.ShowDuplicatePanel)
                await this.TryLoadDuplicateGroups();
            return;
        }

        this.loadedOnce = true;
        this.BuildFilterCategories();
        this.RestoreViewPreferences();
        // TEMPCHECK-BEGIN
        var tempMode = Environment.GetEnvironmentVariable("SS_VOCABCHECK");
        if (tempMode is not null)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(2500);
                await MainThread.InvokeOnMainThreadAsync(async () =>
                {
                    this.SetViewMode(false);
                    if (tempMode == "bulk")
                    {
                        this.EnterBulkEditMode();
                        await Task.Delay(500);
                        this.Words[0].IsSelected = true;
                        this.Words[2].IsSelected = true;
                        this.NotifyBulk();
                        await Task.Delay(500);
                        this.SetSort("updated");
                        await Task.Delay(800);
                        Console.WriteLine($"[vocabcheck] words={this.Words.Count} selected={string.Join(",", this.Words.Where(x => x.IsSelected).Select(x => x.TargetTerm))} text={this.BulkSelectedText}");
                    }
                });
            });
        }
        // TEMPCHECK-END
        if (!String.IsNullOrWhiteSpace(this.Query))
        {
            this.searchSync = true;
            this.SearchText = this.Query;
            this.searchSync = false;
            this.parsedQuery = searchParser.Parse(this.SearchText);
        }
        await this.LoadData();

        if (!String.IsNullOrWhiteSpace(this.DuplicateTerm))
            await this.OpenDuplicateManagerAsync(this.DuplicateTerm, this.FocusWordId);
        else if (String.Equals(this.Duplicates, "all", StringComparison.Ordinal))
            await this.OpenDuplicateManagerAsync();
    }

    public void OnDisappearing() { }

    public void Dispose()
    {
        // Resolve with AI stops between batches and merges when the page goes away.
        this.pageLifetime.Cancel();
        this.pageLifetime.Dispose();
    }

    void RestoreViewPreferences()
    {
        var mode = preferences.Get("vocab-view-mode", "grid");
        this.IsGridView = mode != "list";

        var sort = preferences.Get("vocab-sort", "");
        var parts = sort.Split(':');
        if (parts.Length == 2 && (parts[0] == "added" || parts[0] == "updated"))
        {
            this.SortField = parts[0];
            this.SortDescending = parts[1] != "asc";
        }
        this.NotifySortChanged();
    }

    async Task LoadData()
    {
        this.IsLoading = this.allWords.Count == 0;
        try
        {
            var wordsTask = resourceRepo.GetAllVocabularyWordsWithResourcesAsync();
            var progressTask = progressService.GetAllProgressDictionaryAsync();
            var resourcesTask = resourceRepo.GetAllResourcesLightweightAsync();
            await Task.WhenAll(wordsTask, progressTask, resourcesTask);

            var words = await wordsTask;
            var progressData = await progressTask;
            this.availableResources = await resourcesTask;
            var userResourceIds = this.availableResources.Select(r => r.Id).ToHashSet();
            this.learningMode = await progressService.GetLearningModeAsync(this.ActiveUserId);

            this.allWords = words
                .Select(w => VocabularyCardItem.Create(w, userResourceIds, progressData.GetValueOrDefault(w.Id), this.learningMode))
                .ToList();
            foreach (var item in this.allWords)
                item.SelectionChanged = this.OnItemSelectionChanged;

            this.availableTags = this.allWords
                .Where(w => !String.IsNullOrWhiteSpace(w.Word.Tags))
                .SelectMany(w => w.Word.Tags!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(t => t)
                .ToList();

            this.availableLemmas = this.allWords
                .Where(w => !String.IsNullOrWhiteSpace(w.Word.Lemma))
                .Select(w => w.Word.Lemma!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(l => l)
                .ToList();

            this.availableLanguages = this.allWords
                .Select(w => w.Word.Language ?? w.AssociatedResources.FirstOrDefault(r => !String.IsNullOrWhiteSpace(r.Language))?.Language)
                .Where(lang => !String.IsNullOrWhiteSpace(lang))
                .Select(lang => lang!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(l => l)
                .ToList();

            this.RefreshDynamicFilterOptions();
            this.ApplyFilters();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load vocabulary data");
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_LoadFailedFormat(ex.Message));
        }
        finally
        {
            this.IsLoading = false;
        }
    }

    #region search and filters

    bool searchSync;

    partial void OnSearchTextChanged(string value)
    {
        this.OnPropertyChanged(nameof(this.HasActiveFilters));
        if (this.searchSync)
            return;

        this.parsedQuery = searchParser.Parse(value ?? "");
        this.UpdateAutocomplete();
        this.ApplyFilters();
    }

    /// <summary>Sets the search from code (a chip, a shortcut, a suggestion) without reopening autocomplete.</summary>
    void SetSearch(string query)
    {
        this.searchSync = true;
        this.SearchText = query;
        this.searchSync = false;
        this.parsedQuery = String.IsNullOrWhiteSpace(query) ? null : searchParser.Parse(query);
        this.Suggestions.Clear();
        this.OnPropertyChanged(nameof(this.HasSuggestions));
        this.ApplyFilters();
    }

    void BuildFilterCategories()
    {
        FilterOption O(string value, string key) => new(value, T(key));
        void Changed(string type, string value) => this.OnDropdownChanged(type, value);

        this.FilterCategories =
        [
            new("association", LocalizationManager.Strings.Vocabulary_Association, Changed) { Options = [O("associated", "Vocabulary_Associated"), O("orphaned", "Vocabulary_Orphaned")] },
            new("type", LocalizationManager.Strings.NativeResources_TypeFilter, Changed) { Options = [O("word", "Vocabulary_FilterTypeWord"), O("phrase", "Vocabulary_FilterTypePhrase"), O("sentence", "Vocabulary_FilterTypeSentence")] },
            new("status", LocalizationManager.Strings.Vocabulary_StatusLabel, Changed) { Options = [O("known", "Vocabulary_Known"), O("learning", "Vocabulary_Learning"), O("unknown", "Vocabulary_Unknown")] },
            new("resource", LocalizationManager.Strings.Vocabulary_ResourceLabel, Changed),
            new("tag", LocalizationManager.Strings.Vocabulary_TagLabel, Changed),
            new("lemma", LocalizationManager.Strings.Vocabulary_LemmaLabel, Changed),
            new("language", LocalizationManager.Strings.Vocabulary_LanguageLabel, Changed),
            new("encoding", LocalizationManager.Strings.Vocabulary_EncodingStrength, Changed) { Options = [O("strong", "Vocabulary_Strong"), O("good", "Vocabulary_Good"), O("basic", "Vocabulary_Basic")] }
        ];
        this.OnPropertyChanged(nameof(this.FilterCategories));
    }

    void RefreshDynamicFilterOptions()
    {
        foreach (var category in this.FilterCategories)
        {
            IReadOnlyList<FilterOption>? options = category.Type switch
            {
                "resource" => this.availableResources.Select(r => new FilterOption(r.Title ?? "", TruncateTitle(r.Title, 30))).ToList(),
                "tag" => this.availableTags.Select(t => new FilterOption(t, t)).ToList(),
                "lemma" => this.availableLemmas.Select(l => new FilterOption(l, l)).ToList(),
                "language" => this.availableLanguages.Select(l => new FilterOption(l, l)).ToList(),
                _ => null
            };
            if (options is not null)
            {
                category.Options = options;
                category.IsAvailable = options.Count > 0;
            }
        }
    }

    static string TruncateTitle(string? title, int maxLen) =>
        title == null ? "" : title.Length <= maxLen ? title : title[..maxLen] + "…";

    string GetFilterValue(string type) =>
        this.parsedQuery?.Filters.FirstOrDefault(f => f.Type.Equals(type, StringComparison.OrdinalIgnoreCase))?.Value ?? "";

    void OnDropdownChanged(string filterType, string newValue)
    {
        var query = this.SearchText ?? "";
        var existing = this.parsedQuery?.Filters.FirstOrDefault(f => f.Type.Equals(filterType, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
            query = searchParser.RemoveFilter(query, existing);

        if (!String.IsNullOrEmpty(newValue))
        {
            var valueStr = newValue.Contains(' ') ? $"\"{newValue}\"" : newValue;
            query = (query.TrimEnd() + $" {filterType}:{valueStr}").Trim();
        }
        this.SetSearch(query);
    }

    void UpdateAutocomplete()
    {
        this.Suggestions.Clear();
        var text = this.SearchText ?? "";
        if (!String.IsNullOrWhiteSpace(text))
        {
            var (filterType, partialValue) = searchParser.DetectActiveFilter(text, text.Length);
            var partial = partialValue?.ToLower() ?? "";
            IEnumerable<AutocompleteSuggestion> found = filterType switch
            {
                "tag" => this.availableTags
                    .Where(t => String.IsNullOrEmpty(partial) || t.ToLower().Contains(partial))
                    .Take(10)
                    .Select(t => AutocompleteSuggestion.ForTag(t, this.allWords.Count(w =>
                        w.Word.Tags?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Any(tag => tag.Equals(t, StringComparison.OrdinalIgnoreCase)) == true))),
                "resource" => this.availableResources
                    .Where(r => String.IsNullOrEmpty(partial) || r.Title?.ToLower().Contains(partial) == true)
                    .Take(10)
                    .Select(r => AutocompleteSuggestion.ForResource(r.Title ?? "Unknown")),
                "lemma" => this.availableLemmas
                    .Where(l => String.IsNullOrEmpty(partial) || l.ToLower().Contains(partial))
                    .Take(10)
                    .Select(l => AutocompleteSuggestion.ForLemma(l, this.allWords.Count(w =>
                        w.Word.Lemma?.Equals(l, StringComparison.OrdinalIgnoreCase) == true))),
                // The value is the filter's own word; only the label is in the learner's language, and a learner types
                // what they see, so the label matches too.
                "status" => new[]
                    {
                        ("known", LocalizationManager.Strings.Vocabulary_Known),
                        ("learning", LocalizationManager.Strings.Vocabulary_Learning),
                        ("unknown", LocalizationManager.Strings.Vocabulary_Unknown)
                    }
                    .Where(s => String.IsNullOrEmpty(partial) || s.Item1.Contains(partial) || s.Item2.Contains(partial, StringComparison.CurrentCultureIgnoreCase))
                    .Select(s => AutocompleteSuggestion.ForStatus(s.Item1, s.Item2)),
                _ => []
            };
            foreach (var s in found)
                this.Suggestions.Add(new SuggestionChip(s));
        }
        this.OnPropertyChanged(nameof(this.HasSuggestions));
    }

    [RelayCommand]
    void AcceptSuggestion(SuggestionChip chip)
    {
        var text = this.SearchText ?? "";
        this.SetSearch(searchParser.InsertFilter(text, text.Length, chip.Suggestion.Type, chip.Suggestion.Value));
    }

    [RelayCommand]
    void RemoveFilter(ActiveFilter filter) => this.SetSearch(searchParser.RemoveFilter(this.SearchText ?? "", filter.Token));

    [RelayCommand]
    void ClearFilters() => this.SetSearch("");

    [RelayCommand]
    void ToggleFilters() => this.ShowFilters = !this.ShowFilters;

    void ApplyFilters()
    {
        var filtered = this.allWords.AsEnumerable();

        if (this.parsedQuery != null)
        {
            foreach (var filter in this.parsedQuery.Filters)
            {
                var val = filter.Value.ToLower();
                filtered = filter.Type.ToLower() switch
                {
                    "association" => val switch
                    {
                        "associated" => filtered.Where(v => v.AssociatedResources.Count > 0),
                        "orphaned" => filtered.Where(v => v.AssociatedResources.Count == 0),
                        _ => filtered
                    },
                    "status" => val switch
                    {
                        "known" => filtered.Where(v => v.StatusText == "Known"),
                        "learning" => filtered.Where(v => v.StatusText == "Learning"),
                        "unknown" => filtered.Where(v => v.StatusText == "Unknown"),
                        _ => filtered
                    },
                    "tag" => filtered.Where(v =>
                        v.Word.Tags != null &&
                        v.Word.Tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Any(t => t.Equals(filter.Value, StringComparison.OrdinalIgnoreCase))),
                    "resource" => filtered.Where(v =>
                        v.AssociatedResources.Any(r => r.Title != null && r.Title.Equals(filter.Value, StringComparison.OrdinalIgnoreCase))),
                    "lemma" => filtered.Where(v =>
                        v.Word.Lemma != null && v.Word.Lemma.Equals(filter.Value, StringComparison.OrdinalIgnoreCase)),
                    "language" => filtered.Where(v =>
                        (v.Word.Language != null && v.Word.Language.Equals(filter.Value, StringComparison.OrdinalIgnoreCase))
                        || (v.Word.Language == null && v.AssociatedResources.Any(r =>
                            r.Language != null && r.Language.Equals(filter.Value, StringComparison.OrdinalIgnoreCase)))),
                    "encoding" => filtered.Where(v => v.EncodingLabel.Equals(filter.Value, StringComparison.OrdinalIgnoreCase)),
                    "type" => val switch
                    {
                        "word" => filtered.Where(v => v.Word.LexicalUnitType == LexicalUnitType.Word),
                        "phrase" => filtered.Where(v => v.Word.LexicalUnitType == LexicalUnitType.Phrase),
                        "sentence" => filtered.Where(v => v.Word.LexicalUnitType == LexicalUnitType.Sentence),
                        _ => filtered
                    },
                    _ => filtered
                };
            }

            // Free text search (non-filter terms)
            foreach (var term in this.parsedQuery.FreeTextTerms)
            {
                var search = term.ToLower();
                filtered = filtered.Where(v =>
                    v.Word.TargetLanguageTerm?.ToLower().Contains(search) == true ||
                    v.Word.NativeLanguageTerm?.ToLower().Contains(search) == true ||
                    v.Word.Tags?.ToLower().Contains(search) == true ||
                    v.Word.Lemma?.ToLower().Contains(search) == true);
            }
        }

        filtered = (this.SortField, this.SortDescending) switch
        {
            ("updated", true) => filtered.OrderByDescending(v => v.Word.UpdatedAt),
            ("updated", false) => filtered.OrderBy(v => v.Word.UpdatedAt),
            (_, false) => filtered.OrderBy(v => v.Word.CreatedAt),
            _ => filtered.OrderByDescending(v => v.Word.CreatedAt)
        };

        var list = filtered.ToList();
        foreach (var item in list)
        {
            item.IsBulkMode = this.IsBulkEditMode;
            item.IsSelected = this.selectedWordIds.Contains(item.Word.Id);
        }
        this.Words.Clear();
        foreach (var item in list)
            this.Words.Add(item);

        this.StatsTotalText = LocalizationManager.Strings.Vocabulary_StatsTotalFormat(list.Count, this.allWords.Count);
        this.StatsUnknownText = LocalizationManager.Strings.Vocabulary_StatsUnknownFormat(list.Count(w => w.StatusText == "Unknown"));
        this.StatsLearningText = LocalizationManager.Strings.Vocabulary_StatsLearningFormat(list.Count(w => w.StatusText == "Learning"));
        this.StatsKnownText = LocalizationManager.Strings.Vocabulary_StatsKnownFormat(list.Count(w => w.StatusText == "Known"));
        this.HasNoWordsAtAll = this.allWords.Count == 0;
        this.IsEmpty = list.Count == 0;
        this.EmptyText = this.allWords.Count > 0 ? LocalizationManager.Strings.Vocabulary_NoMatchFilter : LocalizationManager.Strings.Vocabulary_NoWordsYet;

        // the chips and shortcuts follow the query
        this.ActiveFilters.Clear();
        foreach (var f in this.parsedQuery?.Filters ?? [])
            this.ActiveFilters.Add(new ActiveFilter(f));
        foreach (var category in this.FilterCategories)
            category.Sync(this.GetFilterValue(category.Type));

        this.OnPropertyChanged(nameof(this.HasActiveFilterChips));
        this.OnPropertyChanged(nameof(this.ActiveFilterCount));
        this.OnPropertyChanged(nameof(this.FiltersButtonText));
    }

    #endregion

    #region sort and view

    void SetSort(string field)
    {
        if (this.SortField == field)
            this.SortDescending = !this.SortDescending; // toggle direction on the active field
        else
        {
            this.SortField = field;
            this.SortDescending = true; // newest / most-recently-updated first
        }
        this.NotifySortChanged();
        this.ApplyFilters();
        preferences.Set("vocab-sort", $"{this.SortField}:{(this.SortDescending ? "desc" : "asc")}");
    }

    [RelayCommand]
    void Sort(string field) => this.SetSort(field);

    void NotifySortChanged()
    {
        this.OnPropertyChanged(nameof(this.SortIndex));
        this.OnPropertyChanged(nameof(this.SortAddedText));
        this.OnPropertyChanged(nameof(this.SortUpdatedText));
    }

    void SetViewMode(bool grid)
    {
        if (this.IsGridView == grid)
            return;
        this.IsGridView = grid;
        preferences.Set("vocab-view-mode", grid ? "grid" : "list");
    }

    partial void OnIsGridViewChanged(bool value)
    {
        this.OnPropertyChanged(nameof(this.ViewIndex));
        this.OnPropertyChanged(nameof(this.ViewToggleLabel));
    }

    [RelayCommand]
    void ToggleViewMode() => this.SetViewMode(!this.IsGridView);

    #endregion

    #region navigation

    [RelayCommand]
    Task AddWord()
    {
        // an add from a search that found nothing starts with what was typed
        string? initial = null;
        if (this.Words.Count == 0 && this.parsedQuery?.FreeTextTerms.Count > 0)
        {
            var term = String.Join(" ", this.parsedQuery.FreeTextTerms).Trim();
            initial = String.IsNullOrWhiteSpace(term) ? null : term;
        }
        return navigator.NavigateTo<VocabularyWordEditViewModel>(x =>
        {
            x.WordId = "0";
            x.InitialTargetTerm = initial;
        });
    }

    [RelayCommand]
    Task OpenRecentLookups() => navigator.NavigateTo("RecentLookups");

    Task EditWord(string id) => navigator.NavigateTo<VocabularyWordEditViewModel>(x => x.WordId = id);

    [RelayCommand]
    async Task CardTapped(VocabularyCardItem item)
    {
        if (this.IsBulkEditMode)
            item.IsSelected = !item.IsSelected;
        else
            await this.EditWord(item.Word.Id);
    }

    /// <summary>
    /// List view: the DataGrid's tapped row outside bulk edit. It opens the word like a card tap, then is cleared
    /// once the grid has finished selecting, so tapping the same row again still counts.
    /// </summary>
    [ObservableProperty] public partial object? GridSelectedItem { get; set; }

    partial void OnGridSelectedItemChanged(object? value)
    {
        // in bulk edit the grid runs Multiple selection itself (VocabularyPage keeps it in step with IsSelected)
        if (this.IsBulkEditMode || value is not VocabularyCardItem item)
            return;

        // queued, not inline: MainThread.BeginInvokeOnMainThread would run it now, while the grid is still selecting
        var dispatcher = Dispatcher.GetForCurrentThread();
        if (dispatcher is null)
            this.GridSelectedItem = null;
        else
            dispatcher.Dispatch(() => this.GridSelectedItem = null);
        _ = this.CardTapped(item);
    }

    async Task ShowAiNotConfigured(AiNotConfiguredException ex)
    {
        var go = await dialogs.Confirm(LocalizationManager.Strings.Nav_Settings, ex.Message, LocalizationManager.Strings.Nav_Settings, LocalizationManager.Strings.Common_Cancel);
        if (go)
            await navigator.NavigateTo("//Settings");
    }

    #endregion

    #region bulk edit: set status, set language, add tags, delete

    readonly HashSet<string> selectedWordIds = [];

    public IReadOnlyList<FilterOption> BulkActions { get; } =
    [
        new("status", LocalizationManager.Strings.Vocabulary_BulkActionSetStatus),
        new("language", LocalizationManager.Strings.Vocabulary_BulkActionSetLanguage),
        new("tags", LocalizationManager.Strings.Vocabulary_BulkActionAddTags),
        new("delete", LocalizationManager.Strings.Vocabulary_BulkActionDelete)
    ];

    public IReadOnlyList<string> Languages { get; } = SentenceStudio.Common.Constants.Languages;
    public ObservableCollection<string> BulkTags { get; } = [];

    [ObservableProperty] public partial bool IsBulkEditMode { get; set; }
    [ObservableProperty] public partial bool IsBulkSaving { get; set; }
    [ObservableProperty] public partial FilterOption? BulkAction { get; set; }
    [ObservableProperty] public partial FilterOption? BulkStatus { get; set; }
    [ObservableProperty] public partial string? BulkLanguage { get; set; }
    [ObservableProperty] public partial IReadOnlyList<FilterOption> BulkStatusOptions { get; set; } = [];

    public string BulkSelectedText => LocalizationManager.Strings.Vocabulary_BulkSelectedFormat(this.selectedWordIds.Count);
    public bool IsBulkStatus => this.BulkAction?.Value == "status";
    public bool IsBulkLanguage => this.BulkAction?.Value == "language";
    public bool IsBulkTags => this.BulkAction?.Value == "tags";
    public bool IsBulkDelete => this.BulkAction?.Value == "delete";
    public bool IsBulkNotDelete => !this.IsBulkDelete;
    public bool CanApplyBulk => !this.IsBulkSaving && this.CanApplyBulkAction();
    public bool CanBulkDelete => !this.IsBulkSaving && this.selectedWordIds.Count > 0;

    partial void OnBulkActionChanged(FilterOption? value) => this.NotifyBulk();
    partial void OnBulkStatusChanged(FilterOption? value) => this.NotifyBulk();
    partial void OnBulkLanguageChanged(string? value) => this.NotifyBulk();
    partial void OnIsBulkSavingChanged(bool value) => this.NotifyBulk();

    void NotifyBulk()
    {
        this.OnPropertyChanged(nameof(this.BulkSelectedText));
        this.OnPropertyChanged(nameof(this.IsBulkStatus));
        this.OnPropertyChanged(nameof(this.IsBulkLanguage));
        this.OnPropertyChanged(nameof(this.IsBulkTags));
        this.OnPropertyChanged(nameof(this.IsBulkDelete));
        this.OnPropertyChanged(nameof(this.IsBulkNotDelete));
        this.OnPropertyChanged(nameof(this.CanApplyBulk));
        this.OnPropertyChanged(nameof(this.CanBulkDelete));
    }

    void OnItemSelectionChanged(VocabularyCardItem item)
    {
        if (item.IsSelected)
            this.selectedWordIds.Add(item.Word.Id);
        else
            this.selectedWordIds.Remove(item.Word.Id);
        this.NotifyBulk();
    }

    [RelayCommand]
    void EnterBulkEditMode()
    {
        // docs/known-words-plan.md: Mark Known shows only in Learner-led.
        var options = new List<FilterOption>();
        if (this.learningMode == LearningMode.LearnerLed)
            options.Add(new(nameof(VocabularyLearnerAction.MarkKnown), LocalizationManager.Strings.Vocabulary_MarkKnown));
        options.Add(new(nameof(VocabularyLearnerAction.PracticeAgain), LocalizationManager.Strings.Vocabulary_PracticeAgain));
        options.Add(new(nameof(VocabularyLearnerAction.StartOver), LocalizationManager.Strings.Vocabulary_StartOver));
        this.BulkStatusOptions = options;

        this.ResetBulk();
        this.IsBulkEditMode = true;
        this.SetBulkMode(true);
    }

    [RelayCommand]
    void ExitBulkEditMode()
    {
        this.ResetBulk();
        this.IsBulkEditMode = false;
        this.SetBulkMode(false);
    }

    void ResetBulk()
    {
        this.selectedWordIds.Clear();
        this.BulkAction = this.BulkActions[0];
        this.BulkStatus = null;
        this.BulkLanguage = null;
        this.BulkTags.Clear();
        this.NotifyBulk();
    }

    void SetBulkMode(bool on)
    {
        foreach (var item in this.allWords)
        {
            item.SelectionChanged = null;
            item.IsSelected = false;
            item.IsBulkMode = on;
            item.SelectionChanged = this.OnItemSelectionChanged;
        }
    }

    [RelayCommand]
    void SelectAll()
    {
        foreach (var item in this.Words)
            item.IsSelected = true;
    }

    [RelayCommand]
    void SelectNone()
    {
        foreach (var item in this.allWords)
            item.IsSelected = false;
    }

    bool CanApplyBulkAction()
    {
        if (this.selectedWordIds.Count == 0)
            return false;

        return this.BulkAction?.Value switch
        {
            "status" => this.BulkStatus is not null,
            "language" => !String.IsNullOrWhiteSpace(this.BulkLanguage),
            "tags" => this.ParsedBulkTags().Count > 0,
            _ => false
        };
    }

    List<string> ParsedBulkTags() => this.BulkTags
        .SelectMany(t => t.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>The tag entry changed (its chips are not watched by the button state otherwise).</summary>
    [RelayCommand]
    void BulkTagsChanged() => this.NotifyBulk();

    [RelayCommand]
    async Task ApplyBulkAction()
    {
        if (!this.CanApplyBulkAction())
            return;

        switch (this.BulkAction?.Value)
        {
            case "status":
                await this.SaveBulkStatus();
                break;
            case "language":
                await this.SaveBulkLanguage();
                break;
            case "tags":
                await this.SaveBulkTags();
                break;
        }
    }

    [RelayCommand]
    async Task RequestBulkDelete()
    {
        if (this.selectedWordIds.Count == 0 || this.IsBulkSaving)
            return;

        var confirmed = await dialogs.Confirm(
            LocalizationManager.Strings.Vocabulary_BulkConfirmDeleteTitle,
            LocalizationManager.Strings.Vocabulary_BulkConfirmDeleteMessageFormat(this.selectedWordIds.Count),
            LocalizationManager.Strings.Common_Delete,
            LocalizationManager.Strings.Common_Cancel
        );
        if (confirmed)
            await this.ConfirmBulkDelete();
    }

    async Task ConfirmBulkDelete()
    {
        this.IsBulkSaving = true;
        try
        {
            var ids = this.selectedWordIds.ToList();
            // each word goes through the owner-scoped delete; words that others' data or Minimal Pairs answers still use stay
            var result = await resourceRepo.BulkDeleteVocabularyWordsAsync(ids, this.ActiveUserId);
            if (result.Deleted > 0)
                cacheService.InvalidateVocabSummary();
            // reload whenever the list no longer matches the store, so no gone word stays on screen to be selected again
            if (result.Deleted > 0 || result.NotFound > 0)
                await this.LoadData();
            if (result.Deleted > 0)
                _ = toaster.SuccessAsync(LocalizationManager.Strings.Vocabulary_BulkDeleteSuccessFormat(result.Deleted));
            if (result.KeptShared > 0)
                _ = toaster.InfoAsync(LocalizationManager.Strings.Vocabulary_BulkDeleteKeptFormat(result.KeptShared));
            if (result.KeptAnswers > 0)
                _ = toaster.InfoAsync(LocalizationManager.Strings.Vocabulary_BulkDeleteKeptAnswersFormat(result.KeptAnswers));
            if (result.NotFound > 0)
                _ = toaster.InfoAsync(LocalizationManager.Strings.Vocabulary_BulkDeleteNotFoundFormat(result.NotFound));

            if (result.Failed > 0)
                _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_BulkDeleteFailedGeneric);
            else
                this.ExitBulkEditMode();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Bulk delete failed");
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_BulkDeleteFailedFormat(ex.Message));
        }
        finally
        {
            this.IsBulkSaving = false;
        }
    }

    async Task SaveBulkStatus()
    {
        if (!Enum.TryParse<VocabularyLearnerAction>(this.BulkStatus?.Value, out var action))
            return;

        this.IsBulkSaving = true;
        try
        {
            var userId = this.ActiveUserId;
            if (String.IsNullOrEmpty(userId))
            {
                _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
                return;
            }

            // one save for every selected word; only the learner's own words change
            var count = this.selectedWordIds.Count;
            var marked = await progressService.SetLearnerMarkAsync(this.selectedWordIds.ToList(), action, userId);
            var failCount = count - marked.Changed;
            if (marked.Changed == 0)
            {
                // nothing changed: say why (Practice Again with no Known word, Mark Known in Practice-led)
                _ = toaster.WarningAsync(T(marked.RefusalKey ?? "Vocabulary_MarkRefusedNotYours"));
                return;
            }

            cacheService.InvalidateVocabSummary();
            this.ExitBulkEditMode();
            await this.LoadData();

            if (failCount == 0)
            {
                var statusKey = action switch
                {
                    VocabularyLearnerAction.MarkKnown => "Vocabulary_Known",
                    VocabularyLearnerAction.PracticeAgain => "Vocabulary_Learning",
                    _ => "Vocabulary_Unknown"
                };
                _ = toaster.SuccessAsync(LocalizationManager.Strings.Vocabulary_BulkUpdateSuccessFormat(marked.Changed, T(statusKey)));
            }
            else
            {
                _ = toaster.WarningAsync(LocalizationManager.Strings.Vocabulary_BulkUpdatePartialFormat(marked.Changed, failCount));
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Bulk status update failed");
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_BulkUpdateFailedFormat(ex.Message));
        }
        finally
        {
            this.IsBulkSaving = false;
        }
    }

    async Task SaveBulkLanguage()
    {
        var language = this.BulkLanguage;
        if (String.IsNullOrWhiteSpace(language))
            return;

        this.IsBulkSaving = true;
        try
        {
            var updated = await resourceRepo.BulkSetLanguageAsync(this.selectedWordIds.ToList(), language, this.ActiveUserId);
            cacheService.InvalidateVocabSummary();
            this.ExitBulkEditMode();
            await this.LoadData();
            _ = toaster.SuccessAsync(LocalizationManager.Strings.Vocabulary_BulkLanguageSuccessFormat(updated, language));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Bulk language update failed");
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_BulkLanguageFailedFormat(ex.Message));
        }
        finally
        {
            this.IsBulkSaving = false;
        }
    }

    async Task SaveBulkTags()
    {
        var tags = this.ParsedBulkTags();
        if (tags.Count == 0)
            return;

        this.IsBulkSaving = true;
        try
        {
            var updated = await resourceRepo.BulkAddTagsAsync(this.selectedWordIds.ToList(), tags, this.ActiveUserId);
            cacheService.InvalidateVocabSummary();
            this.ExitBulkEditMode();
            await this.LoadData();
            _ = toaster.SuccessAsync(LocalizationManager.Strings.Vocabulary_BulkTagsSuccessFormat(updated));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Bulk tags update failed");
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_BulkTagsFailedFormat(ex.Message));
        }
        finally
        {
            this.IsBulkSaving = false;
        }
    }

    #endregion

    #region the cleanup panel: populate lemmas, fix swapped languages, assign orphaned words

    public ObservableCollection<string> CleanupResults { get; } = [];

    [ObservableProperty] public partial bool ShowCleanupPanel { get; set; }
    [ObservableProperty] public partial bool ShowDuplicatePanel { get; set; }
    [ObservableProperty] public partial bool IsCleanupRunning { get; set; }
    [ObservableProperty] public partial string CleanupTitle { get; set; } = "";
    [ObservableProperty] public partial string CleanupStatus { get; set; } = "";
    [ObservableProperty] public partial int CleanupProgress { get; set; }
    [ObservableProperty] public partial int CleanupTotal { get; set; }

    public bool ShowCleanupProgress => this.IsCleanupRunning && this.CleanupTotal > 0;
    public double CleanupPercent => this.CleanupTotal == 0 ? 0 : this.CleanupProgress * 100.0 / this.CleanupTotal;
    public string CleanupProgressText => $"{this.CleanupProgress} / {this.CleanupTotal}";
    public bool ShowCleanupResults => this.CleanupResults.Count > 0 && !this.IsCleanupRunning;

    partial void OnIsCleanupRunningChanged(bool value)
    {
        this.NotifyCleanupProgress();
        this.NotifyDuplicates();
    }

    partial void OnCleanupProgressChanged(int value) => this.NotifyCleanupProgress();
    partial void OnCleanupTotalChanged(int value) => this.NotifyCleanupProgress();

    void NotifyCleanupProgress()
    {
        this.OnPropertyChanged(nameof(this.ShowCleanupProgress));
        this.OnPropertyChanged(nameof(this.CleanupPercent));
        this.OnPropertyChanged(nameof(this.CleanupProgressText));
        this.OnPropertyChanged(nameof(this.ShowCleanupResults));
    }

    void AddResult(string result)
    {
        this.CleanupResults.Add(result);
        this.OnPropertyChanged(nameof(this.ShowCleanupResults));
    }

    void ClearResults()
    {
        this.CleanupResults.Clear();
        this.OnPropertyChanged(nameof(this.ShowCleanupResults));
    }

    [RelayCommand]
    void CloseCleanupPanel()
    {
        this.ShowCleanupPanel = false;
        this.ShowDuplicatePanel = false;
        this.ClearResults();
        this.duplicateFocusLabel = null;
        this.duplicateFocusNormalizedTerm = null;
        this.focusedDuplicateWordId = null;
        this.skippedDuplicateTerms.Clear();
        this.excludedDuplicateWordIds.Clear();
        this.chosenDuplicateKeepers.Clear();
    }

    void StartCleanup(string title, string status)
    {
        this.ShowCleanupPanel = true;
        this.ShowDuplicatePanel = false;
        this.IsCleanupRunning = true;
        this.CleanupTitle = title;
        this.CleanupStatus = status;
        this.CleanupTotal = 0;
        this.CleanupProgress = 0;
        this.ClearResults();
    }

    // ===== POPULATE LEMMAS =====

    class LemmaResponse
    {
        public List<LemmaItem> Lemmas { get; set; } = [];
    }

    class LemmaItem
    {
        public int Id { get; set; }
        public string Lemma { get; set; } = "";
    }

    [RelayCommand]
    async Task PopulateLemmas()
    {
        this.StartCleanup("Populate Lemmas", "");
        try
        {
            var wordsNeedingLemma = this.allWords
                .Where(w => String.IsNullOrWhiteSpace(w.Word.Lemma))
                .Select(w => w.Word)
                .ToList();

            this.CleanupTotal = wordsNeedingLemma.Count;
            this.CleanupStatus = $"Processing {this.CleanupTotal} words missing lemmas...";

            if (this.CleanupTotal == 0)
            {
                this.AddResult("All words already have lemmas.");
                return;
            }

            var updated = 0;
            const int batchSize = 50;
            var batches = wordsNeedingLemma.Chunk(batchSize).ToList();
            foreach (var batch in batches)
            {
                this.CleanupStatus = $"Processing batch {this.CleanupProgress / batchSize + 1} of {batches.Count}...";
                updated += await this.PopulateLemmaBatch(batch);
                this.CleanupProgress += batch.Length;
                await Task.Delay(500);
            }

            this.AddResult($"Lemma population complete: updated {updated} of {this.CleanupTotal} words");
            await this.LoadData();
        }
        catch (AiNotConfiguredException ex)
        {
            this.AddResult(ex.Message);
            await this.ShowAiNotConfigured(ex);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error populating lemmas");
            this.AddResult($"Error: {ex.Message}");
        }
        finally
        {
            this.IsCleanupRunning = false;
        }
    }

    async Task<int> PopulateLemmaBatch(VocabularyWord[] batch)
    {
        try
        {
            var wordList = String.Join("\n", batch.Select((w, i) => $"{i + 1}. {w.TargetLanguageTerm} ({w.NativeLanguageTerm})"));
            var prompt = $@"For each word below, return its dictionary form (lemma). If the word is already in dictionary form, return it unchanged. Return ONLY a JSON object with a ""lemmas"" array where each item has ""id"" (the number) and ""lemma"" (the dictionary form in the target language).

Words:
{wordList}

Return JSON like: {{""lemmas"": [{{""id"": 1, ""lemma"": ""dictionary form""}}, ...]}}";

            var response = await aiService.SendPrompt<LemmaResponse>(prompt);
            var lemmaUpdates = (response?.Lemmas ?? [])
                .Where(item => item.Id - 1 >= 0 && item.Id - 1 < batch.Length && !String.IsNullOrWhiteSpace(item.Lemma))
                .GroupBy(item => batch[item.Id - 1].Id)
                .ToDictionary(g => g.Key, g => g.Last().Lemma);

            return lemmaUpdates.Count == 0 ? 0 : await resourceRepo.BulkUpdateLemmasAsync(lemmaUpdates, this.ActiveUserId);
        }
        catch (AiNotConfiguredException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing lemma batch");
            this.AddResult($"Batch error: {ex.Message}");
            return 0;
        }
    }

    // ===== FIX SWAPPED LANGUAGES =====

    static bool IsEnglish(string text) =>
        !String.IsNullOrWhiteSpace(text) && text.All(c => c <= 127 || Char.IsWhiteSpace(c));

    static bool IsKorean(string text) =>
        !String.IsNullOrWhiteSpace(text) && text.Any(c =>
            (c >= 0xAC00 && c <= 0xD7AF) ||  // Hangul Syllables
            (c >= 0x1100 && c <= 0x11FF) ||  // Hangul Jamo
            (c >= 0x3130 && c <= 0x318F));   // Hangul Compatibility Jamo

    [RelayCommand]
    async Task FixSwappedLanguages()
    {
        this.StartCleanup(LocalizationManager.Strings.Vocabulary_FixSwappedTitle, LocalizationManager.Strings.Vocabulary_FixSwappedScanning);
        try
        {
            var swappedCount = 0;
            var mergedCount = 0;
            var wordsToSwap = new List<(string Id, string NewTarget, string NewNative)>();
            var wordsToMerge = new List<(string FromId, string ToId)>();

            var candidates = this.allWords
                .Select(item => item.Word)
                .Where(word => !String.IsNullOrWhiteSpace(word.TargetLanguageTerm) && !String.IsNullOrWhiteSpace(word.NativeLanguageTerm))
                .Where(word => IsEnglish(word.TargetLanguageTerm!) && IsKorean(word.NativeLanguageTerm!))
                .ToList();

            foreach (var word in candidates)
            {
                var swappedTarget = word.NativeLanguageTerm!;
                var swappedNative = word.TargetLanguageTerm!;
                var existingWord = await resourceRepo.FindDuplicateVocabularyWordAsync(swappedTarget, swappedNative);
                if (existingWord != null && existingWord.Id != word.Id)
                    wordsToMerge.Add((word.Id, existingWord.Id));
                else
                    wordsToSwap.Add((word.Id, swappedTarget, swappedNative));
            }

            this.CleanupTotal = wordsToSwap.Count + wordsToMerge.Count;
            this.CleanupProgress = 0;
            this.CleanupStatus = LocalizationManager.Strings.Vocabulary_FixSwappedFixingFormat(this.CleanupTotal);

            // only words recorded to the learner change: a swapped copy folds into the existing word through the
            // owner-checked merge, and a term swap updates only a word recorded to the learner
            var userId = this.ActiveUserId;
            var keptCount = 0;
            var failedCount = 0;
            foreach (var (fromId, toId) in wordsToMerge)
            {
                var merged = await resourceRepo.MergeVocabularyWordsWithResultAsync(toId, [fromId], default, userId);
                if (merged.Changed)
                    mergedCount++;
                else
                    keptCount++;
                this.CleanupProgress++;
            }

            foreach (var (id, newTarget, newNative) in wordsToSwap)
            {
                switch (await resourceRepo.UpdateVocabularyWordTermsAsync(id, newTarget, newNative, userId))
                {
                    case VocabularyWordTermsUpdateResult.Updated:
                        swappedCount++;
                        break;
                    case VocabularyWordTermsUpdateResult.NotLearnersOwn:
                        keptCount++;
                        break;
                    default:
                        failedCount++;
                        break;
                }
                this.CleanupProgress++;
            }

            this.AddResult(LocalizationManager.Strings.Vocabulary_FixSwappedCompleteFormat(swappedCount, mergedCount));
            if (keptCount > 0)
                this.AddResult(LocalizationManager.Strings.Vocabulary_FixSwappedKeptFormat(keptCount));
            if (failedCount > 0)
            {
                this.AddResult(LocalizationManager.Strings.Vocabulary_FixSwappedFailedFormat(failedCount));
                _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_FixSwappedFailedFormat(failedCount));
            }

            await this.LoadData();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error fixing swapped languages");
            this.AddResult(LocalizationManager.Strings.Vocabulary_FixSwappedErrorFormat(ex.Message));
        }
        finally
        {
            this.IsCleanupRunning = false;
        }
    }

    // ===== ASSIGN ORPHANED WORDS =====

    [RelayCommand]
    async Task AssignOrphanedWords()
    {
        this.StartCleanup("Assign Orphaned Words", "Finding orphaned words...");
        try
        {
            var orphanedWords = await resourceRepo.GetOrphanedVocabularyWordsAsync();
            if (orphanedWords.Count == 0)
            {
                this.AddResult("No orphaned words found.");
                return;
            }

            this.CleanupStatus = $"Assigning {orphanedWords.Count} orphaned words...";
            var generalResource = this.availableResources.FirstOrDefault(r => r.Title == "General Vocabulary" && r.MediaType == "Vocabulary List");
            if (generalResource == null)
            {
                generalResource = new LearningResource
                {
                    Id = Guid.NewGuid().ToString(),
                    Title = "General Vocabulary",
                    Description = "Catch-all vocabulary list for words without a specific learning resource",
                    MediaType = "Vocabulary List",
                    Language = "Korean",
                    Tags = "general,unassigned",
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                await resourceRepo.SaveResourceAsync(generalResource);
            }

            var orphanIds = orphanedWords.Select(w => w.Id).ToList();
            await resourceRepo.BulkAssociateWordsWithResourceAsync(generalResource.Id, orphanIds);
            this.AddResult($"Assigned {orphanIds.Count} orphaned word(s) to 'General Vocabulary'");
            await this.LoadData();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error assigning orphaned words");
            this.AddResult($"Error: {ex.Message}");
        }
        finally
        {
            this.IsCleanupRunning = false;
        }
    }

    #endregion

    #region the duplicate panel (docs/duplicate-merge-plan.md, docs/duplicate-merge-ai-plan.md)

    List<VocabularyDuplicateGroup> duplicateGroups = [];
    List<VocabularyDuplicateDecisionSummary> duplicateDecisions = [];
    Dictionary<string, VocabularyDuplicateAiCall> duplicateAiSuggestions = new(StringComparer.Ordinal);
    string? duplicateFocusLabel;
    string? duplicateFocusNormalizedTerm;
    string? focusedDuplicateWordId;
    const int DuplicatePageSize = 20;
    int duplicateTotalGroupCount;
    int duplicateExtraRecordCount;
    int duplicateSafeCopyCount;
    int duplicateReviewGroupCount;
    int duplicateBlockedGroupCount;
    // review groups the learner skipped while the panel is open
    readonly HashSet<string> skippedDuplicateTerms = new(StringComparer.Ordinal);
    // copies the learner left out of their group's Merge
    readonly HashSet<string> excludedDuplicateWordIds = new(StringComparer.Ordinal);
    // the copy the learner chose to keep, by group term (Keep This)
    readonly Dictionary<string, string> chosenDuplicateKeepers = new(StringComparer.Ordinal);

    public ObservableCollection<DuplicateDecisionItem> DuplicateDecisionItems { get; } = [];
    public ObservableCollection<DuplicateGroupItem> ReviewGroupItems { get; } = [];
    public ObservableCollection<DuplicateGroupItem> BlockedGroupItems { get; } = [];

    public bool HasDuplicateFocus => !String.IsNullOrWhiteSpace(this.duplicateFocusLabel);
    public string DuplicateFocusText => $"Focused on {this.duplicateFocusLabel} so you can manage this word's copies faster.";
    public bool ShowMergeAll => !this.IsCleanupRunning && this.DuplicateMergeAllCopyCount > 0;
    public bool ShowNothingSafe => !this.IsCleanupRunning && this.DuplicateMergeAllCopyCount == 0 && this.duplicateGroups.Count > 0;
    public string DuplicatesSafeSummary => LocalizationManager.Strings.Vocabulary_DuplicatesSafeSummaryFormat(this.DuplicateMergeAllCopyCount);
    public string DuplicatesMergeAllText => LocalizationManager.Strings.Vocabulary_DuplicatesMergeAllFormat(this.DuplicateMergeAllCopyCount);
    public bool HasDuplicateDecisions => this.DuplicateDecisionItems.Count > 0;
    public bool ShowNoDuplicates => !this.IsCleanupRunning && this.duplicateGroups.Count == 0;
    public bool HasReviewGroups => !this.IsCleanupRunning && this.ReviewGroupItems.Count > 0;
    public bool HasBlockedGroups => !this.IsCleanupRunning && this.BlockedGroupItems.Count > 0;
    public bool ShowMoreDuplicatesButton => !this.IsCleanupRunning && this.duplicateGroups.Count > 0 && this.RemainingDuplicateGroupCount > 0;
    public string ShowMoreDuplicatesText => $"Show more ({this.RemainingDuplicateGroupCount} remaining)";
    public bool IsCleanupIdle => !this.IsCleanupRunning;

    /// <summary>Resolve with AI is offered: groups wait for review on the panel over every word.</summary>
    public bool CanResolveDuplicatesWithAi => !this.IsCleanupRunning && !this.HasDuplicateFocus && this.duplicateReviewGroupCount > 0;

    void NotifyDuplicates()
    {
        foreach (var name in new[]
        {
            nameof(this.HasDuplicateFocus), nameof(this.DuplicateFocusText), nameof(this.ShowMergeAll), nameof(this.ShowNothingSafe),
            nameof(this.DuplicatesSafeSummary), nameof(this.DuplicatesMergeAllText), nameof(this.HasDuplicateDecisions),
            nameof(this.ShowNoDuplicates), nameof(this.HasReviewGroups), nameof(this.HasBlockedGroups),
            nameof(this.ShowMoreDuplicatesButton), nameof(this.ShowMoreDuplicatesText), nameof(this.CanResolveDuplicatesWithAi),
            nameof(this.IsCleanupIdle)
        })
            this.OnPropertyChanged(name);
    }

    [RelayCommand]
    Task FindDuplicates() => this.OpenDuplicateManagerAsync();

    async Task OpenDuplicateManagerAsync(string? focusTerm = null, string? focusWordId = null)
    {
        this.ShowCleanupPanel = true;
        this.ShowDuplicatePanel = true;
        this.IsCleanupRunning = true;
        this.duplicateGroups.Clear();
        this.duplicateTotalGroupCount = 0;
        this.duplicateExtraRecordCount = 0;
        this.duplicateSafeCopyCount = 0;
        this.duplicateReviewGroupCount = 0;
        this.duplicateBlockedGroupCount = 0;
        this.skippedDuplicateTerms.Clear();
        this.excludedDuplicateWordIds.Clear();
        this.chosenDuplicateKeepers.Clear();
        this.duplicateDecisions.Clear();
        this.duplicateAiSuggestions.Clear();
        this.CleanupTotal = 0;
        this.CleanupProgress = 0;
        this.duplicateFocusLabel = String.IsNullOrWhiteSpace(focusTerm) ? null : focusTerm.Trim();
        this.duplicateFocusNormalizedTerm = VocabularyDuplicatePolicy.NormalizeTargetTerm(focusTerm);
        this.focusedDuplicateWordId = String.IsNullOrWhiteSpace(focusWordId) ? null : focusWordId;
        this.CleanupTitle = this.HasDuplicateFocus ? $"Find Duplicates for “{this.duplicateFocusLabel}”" : "Find Duplicates";
        this.CleanupStatus = this.HasDuplicateFocus
            ? $"Scanning for duplicates matching “{this.duplicateFocusLabel}”..."
            : "Scanning for duplicates...";
        this.ClearResults();
        this.RefreshDuplicateView();

        try
        {
            await this.LoadDuplicateGroupsAsync(append: false);
            if (this.duplicateGroups.Count > 0)
                _ = toaster.SuccessAsync(this.CleanupStatus);
            else
                _ = toaster.InfoAsync(this.CleanupStatus);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error finding duplicates");
            this.AddResult($"Error: {ex.Message}");
        }
        finally
        {
            this.IsCleanupRunning = false;
            this.RefreshDuplicateView();
        }
    }

    async Task TryLoadDuplicateGroups()
    {
        try
        {
            await this.LoadDuplicateGroupsAsync(append: false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error reloading duplicate groups");
            this.AddResult(LocalizationManager.Strings.Vocabulary_CleanupErrorFormat(ex.Message));
        }
    }

    async Task LoadDuplicateGroupsAsync(bool append)
    {
        var result = await resourceRepo.FindDuplicateVocabularyGroupsAsync(
            this.duplicateFocusLabel,
            append ? this.duplicateGroups.Count : 0,
            DuplicatePageSize,
            default,
            this.ActiveUserId);

        if (append)
            this.duplicateGroups.AddRange(result.Groups);
        else
            this.duplicateGroups = result.Groups.ToList();

        this.duplicateTotalGroupCount = result.TotalGroupCount;
        this.duplicateExtraRecordCount = result.ExtraRecordCount;
        this.duplicateSafeCopyCount = result.SafeCopyCount;
        this.duplicateReviewGroupCount = result.ReviewGroupCount;
        this.duplicateBlockedGroupCount = result.BlockedGroupCount;
        // the standing decisions, each with Undo; Show more keeps the list it has
        if (!append)
            this.duplicateDecisions = (await resourceRepo.GetStandingDuplicateDecisionsAsync(default, this.ActiveUserId, this.duplicateFocusLabel)).ToList();

        // safe groups merge together and are not listed, so a count of the loaded ones would mislead
        this.CleanupStatus = this.duplicateTotalGroupCount > 0
            ? $"Found {this.duplicateTotalGroupCount} group(s) of duplicate words with {this.duplicateExtraRecordCount} extra record(s)."
            : this.HasDuplicateFocus
                ? $"No duplicates found for '{this.duplicateFocusLabel}'."
                : "No duplicates found.";
        this.RefreshDuplicateView();
    }

    [RelayCommand]
    async Task ShowMoreDuplicates()
    {
        if (this.IsCleanupRunning)
            return;

        this.IsCleanupRunning = true;
        this.CleanupStatus = "Loading more duplicate groups...";
        try
        {
            await this.LoadDuplicateGroupsAsync(append: true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error loading more duplicate groups");
            this.AddResult($"Error loading more duplicate groups: {ex.Message}");
        }
        finally
        {
            this.IsCleanupRunning = false;
            this.RefreshDuplicateView();
        }
    }

    #region shared duplicate rules

    bool IsDuplicateCopyIncluded(string wordId) => !this.excludedDuplicateWordIds.Contains(wordId);

    void ToggleDuplicateCopy(string wordId)
    {
        if (!this.excludedDuplicateWordIds.Remove(wordId))
        {
            this.excludedDuplicateWordIds.Add(wordId);
            // a copy left out is no longer the chosen keeper
            var terms = this.chosenDuplicateKeepers.Where(pair => pair.Value == wordId).Select(pair => pair.Key).ToList();
            foreach (var term in terms)
                this.chosenDuplicateKeepers.Remove(term);
        }
        this.RefreshDuplicateView();
    }

    /// <summary>The copies Merge all must not take: skipped groups and left-out copies (shared rule).</summary>
    IReadOnlySet<string> DuplicateLeftOut => VocabularyDuplicatePolicy.LeftOut(this.duplicateGroups,
        group => group.Words, group => this.skippedDuplicateTerms.Contains(group.NormalizedTerm),
        info => this.IsDuplicateCopyIncluded(info.Word.Id), info => info.Word.Id);

    /// <summary>The copies Merge all will remove: the scan's count less the ones left out here.</summary>
    int DuplicateMergeAllCopyCount => Math.Max(0, this.duplicateSafeCopyCount
        - VocabularyDuplicatePolicy.CopiesLeftOut(this.duplicateGroups.SelectMany(group => group.MergeParts),
            this.DuplicateLeftOut, this.DuplicateKeepers));

    /// <summary>The chosen keepers, each only in its own loaded group (a stale choice is ignored).</summary>
    IReadOnlyCollection<string> DuplicateKeepers => this.duplicateGroups
        .Where(group => this.chosenDuplicateKeepers.TryGetValue(group.NormalizedTerm, out var id) && group.Words.Any(info => info.Word.Id == id))
        .Select(group => this.chosenDuplicateKeepers[group.NormalizedTerm])
        .ToArray();

    IReadOnlyList<VocabularyDuplicateWordInfo> ChosenDuplicateCopies(VocabularyDuplicateGroup group) =>
        VocabularyDuplicatePolicy.ChosenCopies(group.Words, info => this.IsDuplicateCopyIncluded(info.Word.Id));

    string DuplicateKeeperOf(VocabularyDuplicateGroup group) =>
        VocabularyDuplicatePolicy.KeeperOf(group.Words, info => this.IsDuplicateCopyIncluded(info.Word.Id),
            info => info.UsedByOthers, info => info.Word.Id == group.RecommendedKeeperId,
            info => this.chosenDuplicateKeepers.GetValueOrDefault(group.NormalizedTerm) == info.Word.Id)?.Word.Id
        ?? String.Empty;

    void ChooseDuplicateKeeper(VocabularyDuplicateGroup group, string wordId)
    {
        this.chosenDuplicateKeepers[group.NormalizedTerm] = wordId;
        this.excludedDuplicateWordIds.Remove(wordId);
        this.RefreshDuplicateView();
    }

    void SkipDuplicateGroup(VocabularyDuplicateGroup group)
    {
        this.skippedDuplicateTerms.Add(group.NormalizedTerm);
        this.RefreshDuplicateView();
    }

    int RemainingDuplicateGroupCount => Math.Max(0, this.duplicateReviewGroupCount + this.duplicateBlockedGroupCount
        - this.duplicateGroups.Count(g => g.EffectiveRisk != VocabularyDuplicateRisk.Safe));

    bool IsFocusedDuplicateGroup(VocabularyDuplicateGroup group) =>
        !String.IsNullOrWhiteSpace(this.duplicateFocusNormalizedTerm) && group.NormalizedTerm == this.duplicateFocusNormalizedTerm;

    string MergeRefusal(string term, string? key) =>
        LocalizationManager.Strings.Vocabulary_DuplicatesMergeRefusedFormat(term, T(key ?? "Vocabulary_MergeRefusedNothingToMove"));

    static string LexicalTypeKey(LexicalUnitType type) => type switch
    {
        LexicalUnitType.Phrase => "Vocabulary_FilterTypePhrase",
        LexicalUnitType.Sentence => "Vocabulary_FilterTypeSentence",
        LexicalUnitType.Unknown => "VocabWordEdit_Unknown",
        LexicalUnitType.Idiom => "NativeResources_LexicalIdiom",
        _ => "Vocabulary_FilterTypeWord"
    };

    static string DuplicateDifferences(VocabularyDuplicateGroup group) => String.Join(", ",
        (group.Differences ?? []).Select(difference => T($"Vocabulary_DuplicateDifference{difference}")));

    static string GetMemoryAidSummary(VocabularyDuplicateWordInfo wordInfo)
    {
        var word = wordInfo.Word;
        var aids = new List<string>();
        if (!String.IsNullOrWhiteSpace(word.MnemonicText))
            aids.Add($"Memory aid: {Truncate(word.MnemonicText, 120)}");
        if (!String.IsNullOrWhiteSpace(word.MnemonicImageUri))
            aids.Add("image aid");
        if (!String.IsNullOrWhiteSpace(word.AudioPronunciationUri))
            aids.Add("audio");
        return aids.Count > 0 ? String.Join(" | ", aids) : "No memory aids on this copy.";
    }

    static string Truncate(string value, int maxLength)
    {
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : $"{trimmed[..maxLength]}...";
    }

    /// <summary>A copy's language and kind, base form when the copies' differ, the learner's history and memory aids.</summary>
    static string DuplicateCopyDetails(VocabularyDuplicateGroup group, VocabularyDuplicateWordInfo wordInfo)
    {
        var word = wordInfo.Word;
        var differences = group.Differences ?? [];
        var lines = new List<string>
        {
            $"{(String.IsNullOrWhiteSpace(word.Language) ? LocalizationManager.Strings.VocabWordEdit_NotSet : word.Language)} | {T(LexicalTypeKey(word.LexicalUnitType))}"
        };
        if (differences.Contains(VocabularyDuplicateDifference.BaseForm))
            lines.Add($"{LocalizationManager.Strings.VocabWordEdit_Lemma}: {(String.IsNullOrWhiteSpace(word.Lemma) ? LocalizationManager.Strings.VocabWordEdit_NotSet : word.Lemma.Trim())}");
        lines.Add(VocabularyDuplicatePolicy.HistoryText(wordInfo.Mastery, wordInfo.Attempts, T));
        lines.Add(GetMemoryAidSummary(wordInfo));
        return String.Join("\n", lines);
    }

    #endregion

    /// <summary>Rebuilds what the panel lists from the groups and the learner's choices.</summary>
    void RefreshDuplicateView()
    {
        var idle = !this.IsCleanupRunning;

        this.DuplicateDecisionItems.Clear();
        foreach (var decision in this.duplicateDecisions)
        {
            this.DuplicateDecisionItems.Add(new DuplicateDecisionItem
            {
                Decision = decision,
                Text = VocabularyDuplicateAiText.Decision(decision.Kind, decision.DisplayTerm, decision.Meanings, T),
                Reason = decision.Reason,
                UndoCommand = new AsyncRelayCommand(() => this.UndoDuplicateDecision(decision), () => !this.IsCleanupRunning)
            });
        }

        this.ReviewGroupItems.Clear();
        var reviewGroups = this.duplicateGroups
            .Where(g => g.EffectiveRisk == VocabularyDuplicateRisk.Review && !this.skippedDuplicateTerms.Contains(g.NormalizedTerm));
        foreach (var group in reviewGroups)
        {
            var keeperId = this.DuplicateKeeperOf(group);
            var choice = VocabularyDuplicatePolicy.OffersChoice(group.Words.Count);
            var chosen = this.ChosenDuplicateCopies(group).Count;
            var copies = group.Words.OrderBy(info => info.Word.Id == keeperId ? 0 : 1).ToList();
            string? suggestion = null;
            if (this.duplicateAiSuggestions.TryGetValue(group.NormalizedTerm, out var call))
                suggestion = VocabularyDuplicateAiText.Suggestion(call.Usable, call.Unanswered, call.Verdict,
                    call.Sets.Select(set => set.Meaning).ToArray(), call.Reason, T);

            this.ReviewGroupItems.Add(new DuplicateGroupItem
            {
                Group = group,
                CopiesText = LocalizationManager.Strings.Vocabulary_DuplicatesCopiesFormat(group.Words.Count),
                IsFocused = this.IsFocusedDuplicateGroup(group),
                Differences = DuplicateDifferences(group),
                Suggestion = suggestion,
                OffersChoice = choice,
                CanMerge = idle && chosen >= 2,
                CanKeepApart = idle && chosen == group.Words.Count,
                Copies = copies.Select(info => this.CopyItem(group, info, keeperId, choice, idle)).ToList(),
                MergeCommand = new AsyncRelayCommand(() => this.MergeDuplicateGroup(group)),
                KeepApartCommand = new AsyncRelayCommand(() => this.KeepDuplicateGroupApart(group)),
                SkipCommand = new RelayCommand(() => this.SkipDuplicateGroup(group))
            });
        }

        this.BlockedGroupItems.Clear();
        foreach (var group in this.duplicateGroups.Where(g => g.EffectiveRisk == VocabularyDuplicateRisk.Blocked))
        {
            this.BlockedGroupItems.Add(new DuplicateGroupItem
            {
                Group = group,
                CopiesText = LocalizationManager.Strings.Vocabulary_DuplicatesCopiesFormat(group.Words.Count),
                BlockedReason = T(group.MergeBlockedReason ?? "Vocabulary_DuplicatesAllShared"),
                ShowMerge = group.KeeperId is not null,
                CanMerge = idle,
                MergeCommand = new AsyncRelayCommand(() => this.MergeDuplicateGroup(group))
            });
        }

        this.NotifyDuplicates();
    }

    DuplicateCopyItem CopyItem(VocabularyDuplicateGroup group, VocabularyDuplicateWordInfo info, string keeperId, bool choice, bool idle)
    {
        var item = new DuplicateCopyItem(this.ToggleDuplicateCopy)
        {
            WordId = info.Word.Id,
            NativeTerm = info.Word.NativeLanguageTerm ?? "",
            Details = DuplicateCopyDetails(group, info),
            OffersChoice = choice,
            IsKeeper = info.Word.Id == keeperId,
            IsCurrent = info.Word.Id == this.focusedDuplicateWordId,
            // Keep This: any other copy no one else uses can be the keeper
            CanKeepThis = info.Word.Id != keeperId && !info.UsedByOthers,
            IsEnabled = idle,
            EditCommand = new AsyncRelayCommand(() => this.EditWord(info.Word.Id)),
            KeepThisCommand = new RelayCommand(() => this.ChooseDuplicateKeeper(group, info.Word.Id))
        };
        item.Init(this.IsDuplicateCopyIncluded(info.Word.Id));
        return item;
    }

    async Task RunDuplicateAction(Func<Task> action, string errorLog)
    {
        if (this.IsCleanupRunning)
            return;

        this.IsCleanupRunning = true;
        this.RefreshDuplicateView();
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (this.pageLifetime.IsCancellationRequested)
        {
            // the page went away; what was merged before is already saved
        }
        catch (AiNotConfiguredException ex)
        {
            this.AddResult(ex.Message);
            await this.ShowAiNotConfigured(ex);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Action}", errorLog);
            this.AddResult(LocalizationManager.Strings.Vocabulary_CleanupErrorFormat(ex.Message));
            await this.ReloadAfterFailedMergeAsync();
        }
        finally
        {
            this.IsCleanupRunning = false;
            this.RefreshDuplicateView();
        }
    }

    /// <summary>
    /// Merge for one group: folds the other chosen copies into its keeper. Copies someone else uses stay, but the
    /// learner's history and links on them move to the keeper; a group with no keeper only says why.
    /// </summary>
    Task MergeDuplicateGroup(VocabularyDuplicateGroup group)
    {
        if (group.EffectiveRisk == VocabularyDuplicateRisk.Blocked && group.KeeperId is null)
        {
            _ = toaster.InfoAsync(T(group.MergeBlockedReason ?? "Vocabulary_DuplicatesAllShared"));
            return Task.CompletedTask;
        }

        var chosen = this.ChosenDuplicateCopies(group).Select(w => w.Word.Id).ToList();
        var keeperId = this.DuplicateKeeperOf(group);
        if (chosen.Count < 2 || String.IsNullOrEmpty(keeperId))
        {
            _ = toaster.InfoAsync(T(chosen.Count < 2 ? "Vocabulary_DuplicatesChooseTwo" : group.MergeBlockedReason ?? "Vocabulary_DuplicatesAllShared"));
            return Task.CompletedTask;
        }

        return this.RunDuplicateAction(async () =>
        {
            this.CleanupStatus = $"Merging group: {group.NormalizedTerm}...";
            var deleteIds = chosen.Where(id => id != keeperId).ToList();
            var result = await resourceRepo.MergeVocabularyWordsWithResultAsync(keeperId, deleteIds, default, this.ActiveUserId);
            if (!result.Changed)
            {
                var refused = this.MergeRefusal(group.DisplayTerm, result.RefusalKey);
                this.AddResult(refused);
                _ = toaster.WarningAsync(refused);
            }
            else
            {
                // what is left of the group starts with every copy chosen
                this.excludedDuplicateWordIds.ExceptWith(group.Words.Select(w => w.Word.Id));
                this.chosenDuplicateKeepers.Remove(group.NormalizedTerm);
                this.AddResult($"Merged '{group.DisplayTerm}': kept 1, removed {result.Deleted}");
                cacheService.InvalidateVocabSummary();
                await this.LoadData();
                _ = toaster.SuccessAsync($"Merged {result.Deleted} duplicate record(s) for '{group.DisplayTerm}'.");
            }
            await this.LoadDuplicateGroupsAsync(append: false);
        }, "Error merging duplicate group");
    }

    /// <summary>Keep Apart: the group's copies mean different things; they stop showing.</summary>
    Task KeepDuplicateGroupApart(VocabularyDuplicateGroup group)
    {
        // every copy of the group: a kept-apart decision hides the group only when it holds all
        if (this.ChosenDuplicateCopies(group).Count != group.Words.Count)
            return Task.CompletedTask;

        return this.RunDuplicateAction(async () =>
        {
            var kept = await resourceRepo.KeepDuplicatesApartAsync(
                group.Words.Select(info => info.Word.Id).ToArray(),
                VocabularyDuplicateDecider.Learner, null, default, this.ActiveUserId);
            var message = kept
                ? LocalizationManager.Strings.Vocabulary_DuplicatesKeptApartFormat(group.DisplayTerm)
                : this.MergeRefusal(group.DisplayTerm, "Vocabulary_DuplicatesKeepApartFailed");
            this.AddResult(message);
            if (kept)
            {
                await this.LoadDuplicateGroupsAsync(append: false);
                _ = toaster.SuccessAsync(message);
            }
            else
            {
                _ = toaster.WarningAsync(message);
            }
        }, "Error keeping duplicates apart");
    }

    /// <summary>Undo one standing duplicate decision: what it changed goes back.</summary>
    Task UndoDuplicateDecision(VocabularyDuplicateDecisionSummary decision) => this.RunDuplicateAction(async () =>
    {
        var undone = await resourceRepo.UndoDuplicateDecisionAsync(decision.Id, default, this.ActiveUserId);
        var message = undone
            ? LocalizationManager.Strings.Vocabulary_DuplicatesUndoneFormat(decision.DisplayTerm)
            : LocalizationManager.Strings.Vocabulary_DuplicatesUndoFailedFormat(decision.DisplayTerm);
        this.AddResult(message);
        if (undone)
        {
            cacheService.InvalidateVocabSummary();
            await this.LoadData();
            _ = toaster.SuccessAsync(message);
        }
        else
        {
            _ = toaster.WarningAsync(message);
        }
        await this.LoadDuplicateGroupsAsync(append: false);
    }, "Error undoing a duplicate decision");

    /// <summary>Merge all: every safe group on every page in one step (a focused panel merges only its own group).</summary>
    [RelayCommand]
    Task MergeAllSafeDuplicates()
    {
        if (this.DuplicateMergeAllCopyCount == 0)
            return Task.CompletedTask;

        return this.RunDuplicateAction(async () =>
        {
            this.CleanupTotal = 0;
            this.CleanupProgress = 0;
            this.CleanupStatus = LocalizationManager.Strings.Vocabulary_DuplicatesMerging;
            this.ClearResults();

            // never the copies left out or skipped here
            var merged = await resourceRepo.MergeSafeDuplicateGroupsAsync(default, this.ActiveUserId,
                this.duplicateFocusLabel, this.DuplicateLeftOut, this.DuplicateKeepers);
            this.chosenDuplicateKeepers.Clear();
            var message = merged.Refused.Count > 0
                ? LocalizationManager.Strings.Vocabulary_DuplicatesMergedAllWithRefusalsFormat(merged.RemovedCopies, merged.Refused.Count)
                : merged.MergedGroups > 0
                    ? LocalizationManager.Strings.Vocabulary_DuplicatesMergedAllFormat(merged.RemovedCopies)
                    : LocalizationManager.Strings.Vocabulary_DuplicatesNothingSafe;
            this.AddResult(message);
            foreach (var (term, key) in merged.Refused)
                this.AddResult(this.MergeRefusal(term, key));
            if (merged.MergedGroups > 0)
            {
                cacheService.InvalidateVocabSummary();
                await this.LoadData();
            }
            await this.LoadDuplicateGroupsAsync(append: false);
            if (merged.Refused.Count > 0)
                _ = toaster.WarningAsync(message);
            else
                _ = toaster.SuccessAsync(message);
        }, "Error merging all safe duplicate groups");
    }

    /// <summary>
    /// Resolve with AI: the safe merges, then the AI's confident calls apply, each with its Undo; the groups it was not
    /// sure of stay with its suggestion.
    /// </summary>
    [RelayCommand]
    Task ResolveDuplicatesWithAi()
    {
        if (!this.CanResolveDuplicatesWithAi)
            return Task.CompletedTask;

        return this.RunDuplicateAction(async () =>
        {
            this.CleanupStatus = LocalizationManager.Strings.Vocabulary_DuplicatesResolvingWithAi;
            this.ClearResults();

            var owner = this.ActiveUserId;
            var profile = await profileRepo.GetByIdAsync(owner);
            var cleanup = new VocabularyDuplicateAiCleanup(resourceRepo, loggerFactory.CreateLogger<VocabularyDuplicateAiCleanup>());
            var result = await cleanup.RunAsync(owner, profile?.NativeLanguage ?? "English", profile?.TargetLanguage ?? "Korean",
                async (prompt, tier, ct) => await aiService.SendPrompt<DuplicateResolutionResponse>(prompt, ct, tier),
                this.DuplicateLeftOut, this.DuplicateKeepers, this.pageLifetime.Token);
            if (this.pageLifetime.IsCancellationRequested)
                return;

            // the choices went with this pass; what is left starts from the scan's keepers
            this.chosenDuplicateKeepers.Clear();
            if (result.Rules.RemovedCopies > 0)
                this.AddResult(LocalizationManager.Strings.Vocabulary_DuplicatesMergedAllFormat(result.Rules.RemovedCopies));
            // the AI answered nothing: said as an error, not as "0 merged"
            var message = result.AiUnavailable
                ? LocalizationManager.Strings.Vocabulary_DuplicatesAiUnavailable
                : LocalizationManager.Strings.Vocabulary_DuplicatesAiSummaryFormat(result.Ai.MergedGroups,
                    result.Ai.KeptApartGroups, result.Rules.RemovedCopies + result.Ai.RemovedCopies, result.Ai.NeedsYou.Count);
            this.AddResult(message);
            foreach (var (term, key) in result.Rules.Refused.Concat(result.Ai.Refused))
                this.AddResult(this.MergeRefusal(term, key));
            if (!result.AiUnavailable)
                this.duplicateAiSuggestions = result.Ai.NeedsYou.GroupBy(open => open.Call.GroupId, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.First().Call, StringComparer.Ordinal);
            if (result.Rules.MergedGroups > 0 || result.Ai.Applied.Count > 0)
            {
                cacheService.InvalidateVocabSummary();
                await this.LoadData();
            }
            await this.LoadDuplicateGroupsAsync(append: false);
            if (result.AiUnavailable || result.Rules.Refused.Count + result.Ai.Refused.Count > 0)
                _ = toaster.WarningAsync(message);
            else
                _ = toaster.SuccessAsync(message);
        }, "Error resolving duplicates with AI");
    }

    /// <summary>After a merge failed partway the words and duplicate counts are read again.</summary>
    async Task ReloadAfterFailedMergeAsync()
    {
        try
        {
            cacheService.InvalidateVocabSummary();
            await this.LoadData();
            await this.LoadDuplicateGroupsAsync(append: false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error reloading vocabulary after a failed duplicate merge");
            this.AddResult(LocalizationManager.Strings.Vocabulary_CleanupErrorFormat(ex.Message));
        }
    }

    #endregion
}
