using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Pages.VocabularyMatching;
using SentenceStudio.Services.Progress;
using SentenceStudio.Services.Timer;
using SentenceStudio.Shared.Services;
using SentenceStudio.Features.Activities.Language;
using Shiny;
using Shiny.Maui.Controls;
using Shiny.Maui.Controls.Toast;
using static SentenceStudio.Features.Activities.Vocab.VocabText;

namespace SentenceStudio.Features.Activities.Vocab;

/// <summary>A matching tile as the page draws it (the Core <see cref="MatchingTile"/> holds the game state).</summary>
public partial class MatchingTileItem(MatchingTile tile) : ObservableObject
{
    public MatchingTile Tile { get; } = tile;
    public System.Windows.Input.ICommand? TapCommand { get; init; }
    public string Text => this.Tile.Text;
    public bool IsPlaceholder => !this.Tile.IsVisible && !this.Tile.IsMatched;
    public bool IsShown => !this.IsPlaceholder;
    public bool IsSelected => this.Tile.IsSelected;
    public bool IsMatched => this.Tile.IsMatched;
    public bool IsTarget => this.Tile.Language == "target" && !this.Tile.IsMatched && !this.Tile.IsSelected;
    public double TileOpacity => this.Tile.IsMatched ? 0.3 : 1.0;

    public void Refresh() => this.OnPropertyChanged(string.Empty);
}

/// <summary>
/// The original's /vocab-matching: eight words as sixteen shuffled tiles (native and target); tap a pair to match it.
/// In "hide native" mode only target tiles show until one is picked. Every pair tried is recorded as a vocabulary
/// attempt for the active learner.
/// </summary>
[ShellMap<VocabMatchingPage>("VocabMatching")]
public partial class VocabMatchingViewModel(
    INavigator navigator,
    IToaster toaster,
    IConfettiService confetti,
    ILogger<VocabMatchingViewModel> logger,
    LearningResourceRepository resourceRepo,
    VocabularyProgressService progressService,
    IPreferencesService preferences,
    ProgressCacheService cacheService,
    IActivityTimerService activityTimer
) : ObservableObject, IPageLifecycleAware, IQueryAttributable, IDisposable
{
    [ShellProperty(required: false)] public string? resourceIds { get; set; }
    [ShellProperty(required: false)] public string? planItemId { get; set; }
    [ShellProperty(required: false)] public bool DueOnly { get; set; }
    [ShellProperty(required: false)] public string? FocusVocabularyIds { get; set; }

    /// <summary>String routes ("VocabMatching?resourceIds=...") carry the original's query names; they don't reach [ShellProperty] on their own.</summary>
    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        this.resourceIds = QueryArgs.Text(query, nameof(this.resourceIds)) ?? this.resourceIds;
        this.planItemId = QueryArgs.Text(query, nameof(this.planItemId)) ?? this.planItemId;
        this.DueOnly = QueryArgs.Bool(query, nameof(this.DueOnly)) ?? this.DueOnly;
        this.FocusVocabularyIds = QueryArgs.Text(query, nameof(this.FocusVocabularyIds)) ?? this.FocusVocabularyIds;
    }


    ActivityTimerLease? activityTimerLease;
    bool started;
    readonly List<MatchingTile> selectedTiles = new();
    readonly Stopwatch responseTimer = new();
    // The learner the board was loaded for; attempts are recorded only for this owner while it is still active.
    string owner = string.Empty;

    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool IsGameComplete { get; set; }
    [ObservableProperty] public partial bool HideNativeWordsMode { get; set; } = true;
    [ObservableProperty] public partial int MatchedPairs { get; set; }
    [ObservableProperty] public partial int TotalPairs { get; set; }
    [ObservableProperty] public partial int IncorrectGuesses { get; set; }
    [ObservableProperty] public partial IReadOnlyList<MatchingTileItem> Tiles { get; set; } = [];

    public bool ShowBoard => !this.IsGameComplete && !this.IsBusy && this.Tiles.Count > 0;
    public bool ShowEmpty => !this.IsGameComplete && !this.IsBusy && this.Tiles.Count == 0 && this.started;
    public string MatchedText => $"{this.MatchedPairs}/{this.TotalPairs}";
    public string HideModeText => this.HideNativeWordsMode ? LocalizationManager.Strings.VocabMatching_ShowAll : LocalizationManager.Strings.VocabMatching_HideNative;
    public bool TimerActive => this.activityTimerLease != null;

    public async void OnAppearing()
    {
        if (this.started)
            return;
        this.started = true;
        logger.LogInformation("VocabMatching initialized — planItemId={PlanItemId}", this.planItemId ?? "(none)");
        var firstResourceId = this.resourceIds?.Split(',', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        this.activityTimerLease = activityTimer.StartSession("VocabularyGame", this.planItemId, firstResourceId, null);
        await this.LoadVocabulary();
    }

    public void OnDisappearing() { }

    void Refresh()
    {
        foreach (var tile in this.Tiles)
            tile.Refresh();
        this.OnPropertyChanged(string.Empty);
    }

    async Task LoadVocabulary()
    {
        this.IsBusy = true;
        this.Refresh();
        try
        {
            this.owner = preferences.Get(UserProfileRepository.ActiveProfileIdKey, string.Empty);
            if (string.IsNullOrWhiteSpace(this.owner))
            {
                logger.LogWarning("Activity {ActivityName} opened without an active profile; no board is loaded.", "VocabMatching");
                toaster.Error(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
                return;
            }

            var (allWords, usingFocus) = await this.LoadWordsAsync();
            if (!allWords.Any())
            {
                toaster.Warning(LocalizationManager.Strings.VocabMatching_NoVocab);
                return;
            }

            var progressDict = await progressService.GetProgressForWordsAsync(allWords.Select(w => w.Id).ToList(), this.owner);

            // Known words are never scheduled: a focus set built before a word was marked Known drops it here,
            // unless nothing else is left.
            var mode = await progressService.GetLearningModeAsync(this.owner);
            var open = allWords.Where(w => !VocabularyKnownRule.IsKnown(progressDict.GetValueOrDefault(w.Id), mode)).ToList();
            var selectedWords = usingFocus
                ? (open.Count > 0 ? open : allWords).Take(8).ToList()
                : open
                    .OrderBy(w => progressDict.GetValueOrDefault(w.Id)?.MasteryScore ?? 0f)
                    .ThenBy(_ => Guid.NewGuid())
                    .Take(8)
                    .ToList();

            if (!selectedWords.Any())
                selectedWords = allWords.OrderBy(_ => Guid.NewGuid()).Take(8).ToList();

            var tileId = 0;
            var newTiles = new List<MatchingTile>();
            foreach (var word in selectedWords)
            {
                newTiles.Add(new MatchingTile
                {
                    Id = tileId++,
                    Text = word.NativeLanguageTerm!.Trim(),
                    Language = "native",
                    VocabularyWordId = word.Id,
                    IsVisible = !this.HideNativeWordsMode,
                    Word = word,
                    LearningMode = mode
                });
            }
            foreach (var word in selectedWords)
            {
                newTiles.Add(new MatchingTile
                {
                    Id = tileId++,
                    Text = word.TargetLanguageTerm!.Trim(),
                    Language = "target",
                    VocabularyWordId = word.Id,
                    IsVisible = true,
                    Word = word,
                    LearningMode = mode
                });
            }

            // Shuffle
            var rng = new Random();
            for (var i = newTiles.Count - 1; i > 0; i--)
            {
                var j = rng.Next(0, i + 1);
                (newTiles[i], newTiles[j]) = (newTiles[j], newTiles[i]);
            }

            this.Tiles = newTiles.Select(t => new MatchingTileItem(t) { TapCommand = this.TileTappedCommand }).ToList();
            this.TotalPairs = selectedWords.Count;
            this.MatchedPairs = 0;
            this.IncorrectGuesses = 0;
            this.IsGameComplete = false;
            this.selectedTiles.Clear();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error loading vocabulary");
            toaster.Error(LocalizationManager.Strings.NativeActivity_LoadFailed);
        }
        finally
        {
            this.IsBusy = false;
            this.Refresh();
        }
    }

    async Task<(List<VocabularyWord> Words, bool UsingFocus)> LoadWordsAsync()
    {
        var focusIds = FocusVocabularySelection.ParseFocusVocabularyIds(this.FocusVocabularyIds);
        var words = new List<VocabularyWord>();
        if (focusIds.Count > 0)
        {
            var userVocabulary = await resourceRepo.GetAllVocabularyWordsWithResourcesAsync(this.owner);
            words.AddRange(FocusVocabularySelection.SelectFocusWords(userVocabulary, focusIds));
            if (words.Count == 0)
                logger.LogWarning("Activity {ActivityName} received FocusVocabularyIds but no matching vocabulary was found (planItemId={PlanItemId}); falling back to legacy selection", "VocabMatching", this.planItemId);
        }

        var usingFocus = words.Count > 0;
        if (!usingFocus)
        {
            if (focusIds.Count == 0)
                logger.LogWarning("Activity {ActivityName} launched without FocusVocabularyIds (planItemId={PlanItemId}); falling back to legacy selection", "VocabMatching", this.planItemId);

            if (this.DueOnly)
            {
                words.AddRange(await resourceRepo.GetAllVocabularyWordsWithResourcesAsync(this.owner));
            }
            else
            {
                foreach (var id in this.ParseResourceIds())
                {
                    var resource = await resourceRepo.GetResourceAsync(id, this.owner);
                    if (resource?.Vocabulary?.Any() == true)
                        words.AddRange(resource.Vocabulary);
                }
            }
        }

        var usable = words
            .Where(FocusVocabularySelection.IsUsableVocabularyWord)
            .GroupBy(w => w.Id, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
        return (usable, usingFocus);
    }

    [RelayCommand]
    void TileTapped(MatchingTileItem item)
    {
        var tile = item.Tile;
        if (tile.IsMatched || this.IsGameComplete || !tile.IsVisible)
            return;

        // In hide mode, only target words can be selected first
        if (this.HideNativeWordsMode && this.selectedTiles.Count == 0 && tile.Language == "native")
            return;

        if (tile.IsSelected)
        {
            this.DeselectTile(tile);
            this.Refresh();
            return;
        }

        if (this.selectedTiles.Count >= 2)
            return;

        if (this.selectedTiles.Count == 0)
            this.responseTimer.Restart();

        tile.IsSelected = true;
        this.selectedTiles.Add(tile);

        // In hide mode: show the native words once a target word is picked
        if (this.HideNativeWordsMode && tile.Language == "target" && this.selectedTiles.Count == 1)
            this.SetNativeVisibility(true);

        this.Refresh();
        if (this.selectedTiles.Count == 2)
            _ = this.CheckMatchWithDelay();
    }

    void SetNativeVisibility(bool visible)
    {
        foreach (var t in this.Tiles.Select(x => x.Tile).Where(t => t.Language == "native" && !t.IsMatched))
            t.IsVisible = visible;
    }

    void DeselectTile(MatchingTile tile)
    {
        tile.IsSelected = false;
        this.selectedTiles.RemoveAll(t => t.Id == tile.Id);
        if (this.HideNativeWordsMode && this.selectedTiles.Count == 0)
            this.SetNativeVisibility(false);
    }

    async Task CheckMatchWithDelay()
    {
        await Task.Delay(600);
        await this.CheckForMatch();
        this.Refresh();
    }

    async Task CheckForMatch()
    {
        if (this.selectedTiles.Count != 2)
            return;

        var tile1 = this.selectedTiles[0];
        var tile2 = this.selectedTiles[1];
        var isMatch = tile1.VocabularyWordId == tile2.VocabularyWordId && tile1.Language != tile2.Language;
        this.responseTimer.Stop();

        var matchedWord = tile1.Word ?? tile2.Word;
        if (matchedWord != null && !this.OwnerStillActive())
        {
            logger.LogWarning("Matching attempt not recorded: the active profile changed or is absent.");
        }
        else if (matchedWord != null)
        {
            try
            {
                await progressService.RecordAttemptAsync(new VocabularyAttempt
                {
                    VocabularyWordId = matchedWord.Id,
                    UserId = this.owner,
                    Activity = "VocabularyMatching",
                    InputMode = "MultipleChoice",
                    WasCorrect = isMatch,
                    DifficultyWeight = 0.8f,
                    ContextType = "Isolated",
                    UserInput = isMatch ? "correct_match" : "incorrect_match",
                    ExpectedAnswer = $"{matchedWord.NativeLanguageTerm} = {matchedWord.TargetLanguageTerm}",
                    ResponseTimeMs = (int)this.responseTimer.ElapsedMilliseconds
                });
                cacheService.InvalidateVocabSummary();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error recording match activity");
            }
        }

        tile1.IsSelected = false;
        tile2.IsSelected = false;
        this.selectedTiles.Clear();
        if (isMatch)
        {
            tile1.IsMatched = true;
            tile2.IsMatched = true;
            this.MatchedPairs++;
        }
        else
        {
            this.IncorrectGuesses++;
        }

        if (this.HideNativeWordsMode)
            this.SetNativeVisibility(false);

        if (isMatch && this.MatchedPairs >= this.TotalPairs)
        {
            this.IsGameComplete = true;
            foreach (var t in this.Tiles)
                t.Tile.IsVisible = true;
            _ = confetti.FireAsync(ConfettiPreset.Fireworks);
        }
    }

    [RelayCommand]
    async Task RestartGame()
    {
        this.Tiles = [];
        this.selectedTiles.Clear();
        this.MatchedPairs = 0;
        this.TotalPairs = 0;
        this.IncorrectGuesses = 0;
        this.IsGameComplete = false;
        await this.LoadVocabulary();
    }

    /// <summary>Keyboard Enter: play again once every pair is matched.</summary>
    [RelayCommand]
    Task Advance() => this.IsGameComplete ? this.RestartGame() : Task.CompletedTask;

    [RelayCommand]
    void ToggleHideMode()
    {
        this.HideNativeWordsMode = !this.HideNativeWordsMode;
        if (this.HideNativeWordsMode)
        {
            this.SetNativeVisibility(this.selectedTiles.Any(t => t.Language == "target"));
        }
        else
        {
            foreach (var t in this.Tiles.Select(x => x.Tile).Where(t => t.Language == "native"))
                t.IsVisible = true;
        }
        this.Refresh();
    }

    string[] ParseResourceIds() => string.IsNullOrEmpty(this.resourceIds)
        ? Array.Empty<string>()
        : this.resourceIds.Split(',', StringSplitOptions.RemoveEmptyEntries).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();

    bool OwnerStillActive() =>
        !string.IsNullOrWhiteSpace(this.owner)
        && string.Equals(this.owner, preferences.Get(UserProfileRepository.ActiveProfileIdKey, string.Empty), StringComparison.Ordinal);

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
