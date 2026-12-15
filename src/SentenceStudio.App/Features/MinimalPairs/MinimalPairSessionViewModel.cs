using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Repositories;
using Shiny;

namespace SentenceStudio.Features.MinimalPairs;

/// <summary>How an answer tile looks: before checking, selected, or after checking.</summary>
public enum AnswerTileState
{
    None,
    Selected,
    Correct,
    Wrong
}

/// <summary>One of the two answer tiles.</summary>
public partial class AnswerTile : ObservableObject
{
    [ObservableProperty] public partial VocabularyWord? Word { get; set; }
    [ObservableProperty] public partial AnswerTileState TileState { get; set; }
    [ObservableProperty] public partial bool ShowCheck { get; set; }

    public string Text => this.Word?.TargetLanguageTerm ?? "";

    partial void OnWordChanged(VocabularyWord? value) => this.OnPropertyChanged(nameof(this.Text));
}

/// <summary>
/// The original MinimalPairSession page: hear one word of a pair, pick which one it was. Route parameters keep the
/// original's names: the path id ("Id") and the query's pairIds, mode and trials.
/// </summary>
[ShellMap<MinimalPairSessionPage>("MinimalPairSession")]
public partial class MinimalPairSessionViewModel(
    MinimalPairRepository pairRepo,
    MinimalPairSessionRepository sessionRepo,
    ElevenLabsSpeechService speech,
    SpeechVoicePreferences voicePrefs,
    IPreferencesService preferences,
    INavigator navigator,
    ILogger<MinimalPairSessionViewModel> logger
) : ObservableObject, IPageLifecycleAware, IQueryAttributable, IDisposable
{

    [ShellProperty(required: false)] public string? Id { get; set; }
    [ShellProperty(required: false)] public string? PairIds { get; set; }
    [ShellProperty(required: false)] public string? Mode { get; set; }
    [ShellProperty(required: false)] public int? Trials { get; set; }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        var args = new Dictionary<string, object>(query, StringComparer.OrdinalIgnoreCase);
        if (args.TryGetValue("id", out var id))
            this.Id = id?.ToString();
        if (args.TryGetValue("pairIds", out var pairIds))
            this.PairIds = pairIds?.ToString();
        if (args.TryGetValue("mode", out var mode))
            this.Mode = mode?.ToString();
        if (args.TryGetValue("trials", out var trials) && Int32.TryParse(trials?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
            this.Trials = count;
    }

    public AnswerTile Left { get; } = new();
    public AnswerTile Right { get; } = new();

    /// <summary>Loading, Session, Summary or Empty.</summary>
    [ObservableProperty] public partial string State { get; set; } = "Loading";

    [ObservableProperty] public partial string TrialText { get; set; } = "";
    [ObservableProperty] public partial int CorrectCount { get; set; }
    [ObservableProperty] public partial int IncorrectCount { get; set; }
    [ObservableProperty] public partial string ErrorMessage { get; set; } = "";
    [ObservableProperty] public partial string AccuracyText { get; set; } = "";
    [ObservableProperty] public partial string DurationText { get; set; } = "";
    [ObservableProperty] public partial double Progress { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReplayCommand))]
    public partial bool IsPlayingAudio { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckAnswerCommand), nameof(ReplayCommand))]
    public partial bool HasCheckedAnswer { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckAnswerCommand))]
    public partial string? SelectedWordId { get; set; }

    readonly List<MinimalPair> pairs = [];
    readonly Random random = new();
    readonly CancellationTokenSource lifetime = new();
    string owner = String.Empty;
    string? sessionId;
    DateTime? sessionStartedAt;
    int currentTrialIndex;
    int totalTrials = 20;
    MinimalPair? currentPair;
    VocabularyWord? promptWord;
    bool started;
    bool disposed;

    public async void OnAppearing()
    {
        if (this.started)
            return;
        this.started = true;
        await this.InitializeSession();
    }

    public void OnDisappearing() => _ = speech.StopAsync();

    async Task InitializeSession()
    {
        try
        {
            this.owner = preferences.Get("active_profile_id", String.Empty);
            if (String.IsNullOrWhiteSpace(this.owner))
            {
                logger.LogWarning("Minimal Pairs session opened without an active profile; nothing is loaded.");
                this.ErrorMessage = LocalizationManager.Strings.Vocabulary_NoActiveProfile;
                this.State = "Empty";
                return;
            }

            foreach (var id in this.ParsePairIds())
            {
                // Only the owner's pairs whose two words still exist.
                var pair = await pairRepo.GetPairByIdAsync(this.owner, id);
                if (pair?.VocabularyWordA != null && pair.VocabularyWordB != null)
                    this.pairs.Add(pair);
            }

            if (this.pairs.Count == 0)
            {
                this.State = "Empty";
                return;
            }

            var mode = this.Mode ?? "Focus";
            this.totalTrials = this.Trials ?? 20;

            var session = await sessionRepo.StartSessionAsync(this.owner, mode, this.totalTrials);
            if (session is null)
            {
                this.pairs.Clear();
                this.State = "Empty";
                return;
            }
            this.sessionId = session.Id;
            this.sessionStartedAt = DateTime.UtcNow;
            this.State = "Session";

            await this.NextTrial();
            await Task.Delay(500);
            await this.PlayPromptAudio();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to initialize session");
            this.State = "Empty";
        }
    }

    string[] ParsePairIds()
    {
        if (String.IsNullOrEmpty(this.PairIds))
            return [];
        return this.PairIds.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString)
            .Where(id => !String.IsNullOrWhiteSpace(id))
            .ToArray();
    }

    async Task NextTrial()
    {
        if (this.currentTrialIndex >= this.totalTrials)
        {
            await this.EndSession();
            return;
        }

        var pair = this.pairs[this.random.Next(this.pairs.Count)];
        var isAPrompt = this.random.Next(2) == 0;
        var prompt = isAPrompt ? pair.VocabularyWordA : pair.VocabularyWordB;
        var other = isAPrompt ? pair.VocabularyWordB : pair.VocabularyWordA;
        var left = this.random.Next(2) == 0 ? prompt : other;
        var right = left?.Id == prompt?.Id ? other : prompt;

        this.currentPair = pair;
        this.promptWord = prompt;
        this.Left.Word = left;
        this.Right.Word = right;
        this.SelectedWordId = null;
        this.HasCheckedAnswer = false;
        this.ErrorMessage = "";
        this.UpdateTiles(null);
        this.TrialText = LocalizationManager.Strings.MinimalPairSession_TrialFormat(this.currentTrialIndex + 1, this.totalTrials);
        this.Progress = this.totalTrials == 0 ? 0 : 100.0 * this.currentTrialIndex / this.totalTrials;
    }

    async Task PlayPromptAudio()
    {
        if (this.disposed || this.promptWord == null)
            return;

        this.IsPlayingAudio = true;
        try
        {
            var text = this.promptWord.TargetLanguageTerm;
            if (String.IsNullOrWhiteSpace(text))
            {
                this.ErrorMessage = LocalizationManager.Strings.NativeMinimalPairs_PlaybackError;
                return;
            }
            // slower than conversation speed, as the original's synthesis settings were
            await speech.SpeakAsync(text, voicePrefs.VoiceId, 0.75f, this.lifetime.Token);
        }
        catch (OperationCanceledException) when (this.disposed)
        {
        }
        catch (Exception ex)
        {
            if (!this.disposed)
            {
                logger.LogError(ex, "Failed to play audio");
                this.ErrorMessage = LocalizationManager.Strings.NativeMinimalPairs_PlaybackError;
            }
        }
        finally
        {
            this.IsPlayingAudio = false;
        }
    }

    [RelayCommand]
    void SelectWord(AnswerTile tile)
    {
        if (this.HasCheckedAnswer || tile.Word == null)
            return;
        this.SelectedWordId = tile.Word.Id;
        this.UpdateTiles(null);
    }

    /// <summary>Keyboard 1 / 2: the left or the right word.</summary>
    [RelayCommand]
    void PickChoice(string number)
    {
        var tile = number switch
        {
            "1" => this.Left,
            "2" => this.Right,
            _ => null
        };
        if (tile is not null)
            this.SelectWord(tile);
    }

    bool CanCheckAnswer() => this.SelectedWordId != null && !this.HasCheckedAnswer;

    [RelayCommand(CanExecute = nameof(CanCheckAnswer))]
    async Task CheckAnswer()
    {
        if (this.SelectedWordId == null || this.HasCheckedAnswer)
            return;

        var selected = this.SelectedWordId;
        var isCorrect = selected == this.promptWord?.Id;
        this.HasCheckedAnswer = true;
        if (isCorrect)
            this.CorrectCount++;
        else
            this.IncorrectCount++;
        this.UpdateTiles(isCorrect);

        if (this.sessionId is not null && this.currentPair != null && this.promptWord != null)
        {
            if (!this.OwnerStillActive())
            {
                logger.LogWarning("Minimal pair attempt not recorded: the active profile changed or is absent.");
            }
            else
            {
                var attempt = await sessionRepo.RecordAttemptAsync(this.owner, this.sessionId, this.currentPair.Id, this.promptWord.Id, selected, isCorrect);
                if (attempt is null)
                    logger.LogWarning("Minimal pair attempt was refused by the repository.");
            }
        }

        this.currentTrialIndex++;
        await Task.Delay(1500);
        if (this.disposed)
            return;

        await this.NextTrial();
        if (this.State == "Session")
            _ = this.PlayPromptAudio();
    }

    bool CanReplay() => !this.IsPlayingAudio && !this.HasCheckedAnswer;

    [RelayCommand(CanExecute = nameof(CanReplay))]
    Task Replay() => this.PlayPromptAudio();

    void UpdateTiles(bool? answerWasCorrect)
    {
        foreach (var tile in new[] { this.Left, this.Right })
        {
            var isSelected = tile.Word != null && tile.Word.Id == this.SelectedWordId;
            var isCorrectAnswer = tile.Word != null && tile.Word.Id == this.promptWord?.Id;
            tile.TileState = answerWasCorrect switch
            {
                null => isSelected ? AnswerTileState.Selected : AnswerTileState.None,
                true when isSelected => AnswerTileState.Correct,
                false when isSelected => AnswerTileState.Wrong,
                false when isCorrectAnswer => AnswerTileState.Correct,
                _ => AnswerTileState.None
            };
            tile.ShowCheck = answerWasCorrect != null && isCorrectAnswer;
        }
    }

    async Task EndSession()
    {
        if (this.sessionId is not null && this.OwnerStillActive())
            await sessionRepo.EndSessionAsync(this.owner, this.sessionId);

        var answered = this.CorrectCount + this.IncorrectCount;
        var accuracy = answered > 0 ? (double)this.CorrectCount / answered * 100 : 0;
        var minutes = this.sessionStartedAt.HasValue ? (DateTime.UtcNow - this.sessionStartedAt.Value).TotalMinutes : 0;
        this.AccuracyText = $"{accuracy:F1}%";
        this.DurationText = LocalizationManager.Strings.NativeMinimalPairs_DurationValueFormat(minutes);
        this.Progress = 100;
        this.State = "Summary";
    }

    bool OwnerStillActive() =>
        !String.IsNullOrWhiteSpace(this.owner)
        && String.Equals(this.owner, preferences.Get("active_profile_id", String.Empty), StringComparison.Ordinal);

    [RelayCommand]
    Task GoBack() => navigator.GoBack();

    public void Dispose()
    {
        if (this.disposed)
            return;
        this.disposed = true;
        this.lifetime.Cancel();
        _ = speech.StopAsync();
        this.lifetime.Dispose();
    }
}
