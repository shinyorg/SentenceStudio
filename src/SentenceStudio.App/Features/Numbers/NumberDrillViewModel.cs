using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Services.Numbers;
using SentenceStudio.Services.Plans;
using SentenceStudio.Services.Timer;
using SentenceStudio.Shared.Models.Numbers;
using Shiny;
using Shiny.DocumentDb;
using Shiny.Maui.Controls;
using Shiny.Maui.Controls.Toast;
using GradeResult = SentenceStudio.Services.Numbers.GradeResult;

namespace SentenceStudio.Features.Numbers;

/// <summary>
/// The original NumberDrill page: pick a context and sub-mode, then drill Korean numbers (listen and type, read and
/// produce, tap the counter, disambiguate, listen and place) with SM-2 mastery, an "I was correct" override and a summary.
/// </summary>
[ShellMap<NumberDrillPage>("NumberDrill")]
public partial class NumberDrillViewModel(
    NumberSessionService sessionService,
    INumberAudioCache audioCache,
    IAudioPlayerFactory audioPlayers,
    ElevenLabsSpeechService speech,
    IDocumentStore store,
    UserProfileRepository profileRepo,
    IPreferencesService preferences,
    IConnectivityService connectivity,
    IActivityTimerService activityTimer,
    IPlanDateContext learnerClock,
    INavigator navigator,
    IToaster toaster,
    ILogger<NumberDrillViewModel> logger
) : ObservableObject, IPageLifecycleAware, IQueryAttributable, IDisposable
{
    const string LanguageCode = "ko";
    static readonly TimeSpan AutoAdvanceDelay = TimeSpan.FromMilliseconds(1500);
    static string T(string key) => LocalizationManager.Instance[key];

    // ---- query parameters (the original's names) ----

    /// <summary>Accepted as the original did; the setup card's own "due only" choice starts off.</summary>
    [ShellProperty(required: false)]
    public bool DueOnly { get; set; } = true;

    /// <summary>Ignored: Number Drill is vocabulary-driven (the original dropped it too).</summary>
    [ShellProperty(required: false)]
    public string? ResourceId { get; set; }

    [ShellProperty(required: false)]
    public string? PlanItemId { get; set; }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        var args = new Dictionary<string, object>(query, StringComparer.OrdinalIgnoreCase);
        if (args.TryGetValue(nameof(this.DueOnly), out var dueOnly) && Boolean.TryParse(Convert.ToString(dueOnly, CultureInfo.InvariantCulture), out var parsed))
            this.DueOnly = parsed;
        if (args.TryGetValue(nameof(this.ResourceId), out var resourceId))
            this.ResourceId = Convert.ToString(resourceId, CultureInfo.InvariantCulture);
        if (args.TryGetValue(nameof(this.PlanItemId), out var planItemId))
            this.PlanItemId = Convert.ToString(planItemId, CultureInfo.InvariantCulture);
    }

    // ---- page state ----

    /// <summary>Loading, Gate, Setup, InSession or Summary.</summary>
    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial string GateText { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartSessionCommand), nameof(SubmitAnswerCommand), nameof(SubmitBothCommand), nameof(NextCommand), nameof(PlayAudioCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayText), nameof(PlayIcon))]
    [NotifyCanExecuteChangedFor(nameof(PlayAudioCommand))]
    public partial bool IsPlayingAudio { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorMessage { get; set; }

    public bool HasError => !String.IsNullOrEmpty(this.ErrorMessage);

    // ---- setup ----

    public ObservableCollection<NumberContextOption> Contexts { get; } = [];
    public ObservableCollection<NumberSubModeOption> SubModes { get; } = [];

    [ObservableProperty] public partial NumberContextOption? SelectedContext { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartSessionCommand))]
    public partial NumberSubModeOption? SelectedSubMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ItemsLabel))]
    public partial int ItemCount { get; set; } = 10;

    public string ItemsLabel => LocalizationManager.Strings.NumberDrill_ItemsFormat(this.ItemCount);

    [ObservableProperty] public partial bool DueOnlySelected { get; set; }

    // ---- the current item ----

    [ObservableProperty] public partial string SystemText { get; set; } = "";
    [ObservableProperty] public partial PillType SystemPillType { get; set; } = PillType.Info;
    [ObservableProperty] public partial string ContextIcon { get; set; } = "";
    [ObservableProperty] public partial string ContextCode { get; set; } = "";

    /// <summary>ListenAndType, ReadAndProduce, TapTheCounter, Disambiguate or ListenAndPlace.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListenAndType), nameof(IsReadAndProduce), nameof(IsTapTheCounter), nameof(IsDisambiguate), nameof(IsListenAndPlace), nameof(IsTextEntry))]
    public partial string Mode { get; set; } = "ListenAndType";

    public bool IsListenAndType => this.Mode == "ListenAndType";
    public bool IsReadAndProduce => this.Mode == "ReadAndProduce";
    public bool IsTapTheCounter => this.Mode == "TapTheCounter";
    public bool IsDisambiguate => this.Mode == "Disambiguate";
    public bool IsListenAndPlace => this.Mode == "ListenAndPlace";
    public bool IsTextEntry => !this.IsTapTheCounter && !this.IsDisambiguate && !this.IsListenAndPlace;

    [ObservableProperty] public partial string DisplayPrompt { get; set; } = "";
    [ObservableProperty] public partial string PromptBefore { get; set; } = "";
    [ObservableProperty] public partial string PromptAfter { get; set; } = "";
    [ObservableProperty] public partial string? NounCue { get; set; }
    [ObservableProperty] public partial bool HasNounCue { get; set; }
    public ObservableCollection<NumberChoiceOption> Choices { get; } = [];
    public ObservableCollection<string> Hints { get; } = [];
    [ObservableProperty] public partial bool HasHints { get; set; }
    [ObservableProperty] public partial string Placeholder { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitAnswerCommand))]
    public partial string UserAnswer { get; set; } = "";

    // Disambiguate
    [ObservableProperty] public partial string? PromptA { get; set; }
    [ObservableProperty] public partial string? PromptB { get; set; }
    [ObservableProperty] public partial List<string>? ChoicesA { get; set; }
    [ObservableProperty] public partial List<string>? ChoicesB { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitBothCommand))]
    public partial string? SelectedAnswerA { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitBothCommand))]
    public partial string? SelectedAnswerB { get; set; }

    [ObservableProperty] public partial string? HintA { get; set; }
    [ObservableProperty] public partial string? HintB { get; set; }
    [ObservableProperty] public partial bool ShowHintA { get; set; }
    [ObservableProperty] public partial bool ShowHintB { get; set; }

    /// <summary>"" until graded, then "correct" or "incorrect" (drives the card outline).</summary>
    [ObservableProperty] public partial string ResultA { get; set; } = "";
    [ObservableProperty] public partial string ResultB { get; set; } = "";

    public string PlayText => this.IsPlayingAudio ? LocalizationManager.Strings.NumberDrillPlaying : LocalizationManager.Strings.NumberDrill_Play;
    public string PlayIcon => this.IsPlayingAudio ? Fonts.MaterialSymbolsFont.Volume_mute : Fonts.MaterialSymbolsFont.Volume_up;
    public string PlayAudioText => this.IsPlayingAudio ? LocalizationManager.Strings.NumberDrillPlaying : LocalizationManager.Strings.NumberDrillPlayAudio;

    // ---- feedback ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPrompt))]
    [NotifyCanExecuteChangedFor(nameof(SubmitAnswerCommand), nameof(SubmitBothCommand), nameof(NextCommand))]
    public partial bool ShowFeedback { get; set; }

    public bool ShowPrompt => !this.ShowFeedback;

    [ObservableProperty] public partial bool IsCorrect { get; set; }
    [ObservableProperty] public partial string Verdict { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasYouTyped))]
    public partial string? YouTyped { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDigitDisplay))]
    public partial string? DigitDisplay { get; set; }

    public bool HasYouTyped => !String.IsNullOrEmpty(this.YouTyped);
    public bool HasDigitDisplay => !String.IsNullOrEmpty(this.DigitDisplay);
    public bool HasMastery => !String.IsNullOrEmpty(this.MasteryText);
    [ObservableProperty] public partial string CanonicalAnswer { get; set; } = "";
    [ObservableProperty] public partial string? ErrorClass { get; set; }
    [ObservableProperty] public partial string? ErrorTip { get; set; }
    [ObservableProperty] public partial bool HasErrorTip { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMastery))]
    public partial string? MasteryText { get; set; }
    [ObservableProperty] public partial bool CanOverride { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OverrideAsCorrectCommand))]
    public partial bool Overriding { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    public partial bool OverrideInFlight { get; set; }

    [ObservableProperty] public partial string NextText { get; set; } = "";
    [ObservableProperty] public partial string ProgressText { get; set; } = "";
    [ObservableProperty] public partial string CorrectCountText { get; set; } = "";

    // ---- summary ----

    [ObservableProperty] public partial string SummaryCorrect { get; set; } = "";
    [ObservableProperty] public partial string SummaryMedian { get; set; } = "";
    public ObservableCollection<NumberPatternRow> Patterns { get; } = [];
    [ObservableProperty] public partial bool HasPatterns { get; set; }

    // ---- internals ----

    readonly CancellationTokenSource audioLifetime = new();
    List<NumberSubModeOption> allSubModes = [];
    ActivityTimerLease? timerLease;
    string? ownerId;
    bool loaded;
    bool disposed;
    NumberSession? session;
    int currentIndex;
    NumberItem? currentItem;
    DateTime itemStartTime;
    GradeResult? lastGrade;
    NumberAttemptResult? lastAttempt;
    int correctCount;
    int totalCount;
    long advance;
    IUiAudioPlayer? player;

    public async void OnAppearing()
    {
        if (this.loaded)
            return;
        this.loaded = true;

        logger.LogInformation("NumberDrill initialized — planItemId={PlanItemId}", this.PlanItemId ?? "(none)");
        if (!String.IsNullOrEmpty(this.ResourceId))
        {
            logger.LogWarning("NumberDrill received a ResourceId — ignoring (NumberDrill is vocabulary-driven)");
            this.ResourceId = null;
        }

        try
        {
            var owner = this.ActiveOwnerId();
            var profile = String.IsNullOrWhiteSpace(owner) ? null : await profileRepo.GetByIdAsync(owner);
            if (profile is null)
            {
                logger.LogWarning("NumberDrill refused: no active learner profile.");
                this.Gate("NativeActivity_LaunchUnavailable");
                return;
            }
            // the drill, its items, grader and audio are Korean only
            if (!String.Equals(profile.TargetLanguage, "Korean", StringComparison.OrdinalIgnoreCase))
            {
                this.Gate("NumberDrill_KoreanOnly");
                return;
            }
            this.ownerId = profile.Id;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Number Drill could not read the learner's profile.");
            this.Gate("NumberDrill_LoadFailed");
            return;
        }

        this.timerLease = activityTimer.StartSession("NumberDrill", this.PlanItemId, this.ResourceId, null);
        this.State = "Setup";
        await this.LoadSetupDataAsync();
    }

    public void OnDisappearing() { }

    void Gate(string key)
    {
        this.GateText = T(key);
        this.State = "Gate";
    }

    async Task LoadSetupDataAsync()
    {
        try
        {
            this.IsBusy = true;
            var contexts = (await store.Query<NumberContext>().ToList())
                .Where(c => c.IsActive)
                .OrderBy(c => c.SortOrder)
                .ToList();
            var modes = NumberSubModeOrder.InSeedOrder((await store.Query<NumberSubMode>().ToList())
                .Where(m => m.IsActive && m.Phase <= 2));

            this.Contexts.Clear();
            foreach (var c in contexts)
                this.Contexts.Add(new NumberContextOption(c.Code, c.DisplayName, NumberDrillIcons.ForContext(c.Code)));
            this.Contexts.Add(new NumberContextOption(null, LocalizationManager.Strings.NumberDrill_AnyContext, NumberDrillIcons.ForContext(null)));

            this.allSubModes = modes.Select(m => new NumberSubModeOption(m.Code, m.DisplayName)).ToList();
            this.SelectedContext = this.Contexts[^1];   // the original starts on "any context"
            this.RefreshSubModes();
            this.SelectedSubMode = this.SubModes.FirstOrDefault(m => m.Code == "ListenAndType") ?? this.SubModes.FirstOrDefault();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Number Drill could not load its setup.");
            this.ErrorMessage = LocalizationManager.Strings.NumberDrill_LoadFailed;
        }
        finally
        {
            this.IsBusy = false;
        }
    }

    partial void OnSelectedContextChanged(NumberContextOption? value)
    {
        var previous = this.SelectedSubMode?.Code;
        this.RefreshSubModes();
        // keep the sub-mode when it is still valid, otherwise the first valid one
        this.SelectedSubMode = this.SubModes.FirstOrDefault(m => m.Code == previous) ?? this.SubModes.FirstOrDefault();
    }

    void RefreshSubModes()
    {
        var code = this.SelectedContext?.Code;
        this.SubModes.Clear();
        foreach (var mode in this.allSubModes.Where(m => IsValidCombo(code, m.Code)))
            this.SubModes.Add(mode);
    }

    static bool IsValidCombo(string? contextCode, string subModeCode)
    {
        // "any" pseudo-context: hide the context-specific modes (a random rotation could pick an invalid context)
        var isAnyContext = String.IsNullOrEmpty(contextCode);
        if (isAnyContext && (subModeCode == "TapTheCounter" || subModeCode == "ListenAndPlace"))
            return false;
        // TapTheCounter: Counting only; ListenAndPlace: Time only
        if (subModeCode == "TapTheCounter" && contextCode != "Counting")
            return false;
        if (subModeCode == "ListenAndPlace" && contextCode != "Time")
            return false;
        return true;
    }

    [RelayCommand]
    void FewerItems() => this.ItemCount = Math.Max(5, this.ItemCount - 5);

    [RelayCommand]
    void MoreItems() => this.ItemCount = Math.Min(20, this.ItemCount + 5);

    string ActiveOwnerId() => preferences.Get(UserProfileRepository.ActiveProfileIdKey, String.Empty) ?? String.Empty;

    /// <summary>The page's learner, when it is still the active profile.</summary>
    bool TryOwner(out string userId)
    {
        userId = this.ActiveOwnerId();
        if (!String.IsNullOrWhiteSpace(this.ownerId) && String.Equals(userId, this.ownerId, StringComparison.Ordinal))
            return true;
        logger.LogWarning("NumberDrill refused: the active profile is absent or changed.");
        userId = String.Empty;
        return false;
    }

    bool CanStart() => !this.IsBusy && this.SelectedSubMode is not null;

    [RelayCommand(CanExecute = nameof(CanStart))]
    async Task StartSession()
    {
        if (this.SelectedSubMode is not { } subMode)
            return;
        if (!this.TryOwner(out var userId))
        {
            this.ErrorMessage = LocalizationManager.Strings.NativeActivity_LaunchUnavailable;
            return;
        }

        try
        {
            this.IsBusy = true;
            this.ErrorMessage = null;
            var request = new NumberSessionRequest(
                ContextCode: this.SelectedContext?.Code,
                SubModeCode: subMode.Code,
                ItemCount: this.ItemCount,
                DueOnly: this.DueOnlySelected,
                Difficulty: 1
            );
            var started = await sessionService.StartSessionAsync(userId, LanguageCode, request);
            if (started.Items.Count == 0)
            {
                await sessionService.EndSessionAsync(started.SessionId);
                this.ErrorMessage = LocalizationManager.Strings.NumberDrill_NoItems;
                return;
            }

            this.session = started;
            this.advance++;
            this.Mode = subMode.Code;
            this.correctCount = 0;
            this.totalCount = 0;
            this.State = "InSession";
            this.ShowItem(0);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Number Drill could not start a session.");
            this.ErrorMessage = LocalizationManager.Strings.NumberDrill_StartFailed;
        }
        finally
        {
            this.IsBusy = false;
        }
    }

    void ShowItem(int index)
    {
        this.currentIndex = index;
        var item = this.session!.Items[index];
        this.currentItem = item;
        this.UserAnswer = "";
        this.ShowFeedback = false;
        this.Overriding = false;
        this.lastGrade = null;
        this.lastAttempt = null;
        this.ErrorMessage = null;
        this.itemStartTime = DateTime.UtcNow;

        this.SystemText = item.System.ToString();
        this.SystemPillType = item.System switch
        {
            NumberSystem.Native => PillType.Info,
            NumberSystem.Sino => PillType.Success,
            NumberSystem.Mixed => PillType.Caution,
            _ => PillType.Warning
        };
        this.ContextIcon = NumberDrillIcons.ForContext(item.ContextCode);
        this.ContextCode = item.ContextCode;
        this.DisplayPrompt = item.DisplayPrompt;
        var parts = item.DisplayPrompt.Split("___");
        this.PromptBefore = parts[0];
        this.PromptAfter = parts.Length > 1 ? parts[1] : "";
        this.NounCue = item.NounCue;
        this.HasNounCue = !String.IsNullOrEmpty(item.NounCue);

        this.Choices.Clear();
        foreach (var choice in item.CounterChoices ?? [])
            this.Choices.Add(new NumberChoiceOption(choice));

        this.Hints.Clear();
        foreach (var hint in item.Hints)
            this.Hints.Add(hint);
        this.HasHints = this.IsTextEntry && this.Hints.Count > 0;
        this.Placeholder = LocalizationManager.Strings.NumberDrill_ExamplePatternFormat(GenerateSpacingHint(item.CanonicalAnswer));

        this.PromptA = item.PromptA;
        this.PromptB = item.PromptB;
        this.ChoicesA = item.ChoicesA;
        this.ChoicesB = item.ChoicesB;
        this.SelectedAnswerA = null;
        this.SelectedAnswerB = null;
        this.HintA = item.HintA;
        this.HintB = item.HintB;
        this.ShowHintA = false;
        this.ShowHintB = false;
        this.ResultA = "";
        this.ResultB = "";

        this.NextText = index < this.session.Items.Count - 1 ? LocalizationManager.Strings.Common_Next : LocalizationManager.Strings.NumberDrill_Finish;
        this.ProgressText = $"{index + 1} / {this.session.Items.Count}";
        this.UpdateCounts();
    }

    void UpdateCounts() => this.CorrectCountText = LocalizationManager.Strings.NumberDrill_CorrectCountFormat(this.correctCount);

    bool CanPlay() => !this.IsPlayingAudio && !this.IsBusy;

    [RelayCommand(CanExecute = nameof(CanPlay))]
    async Task PlayAudio()
    {
        if (this.disposed || this.IsPlayingAudio || this.currentItem is null || String.IsNullOrWhiteSpace(this.currentItem.AudioCue))
            return;

        this.IsPlayingAudio = true;
        this.OnPropertyChanged(nameof(this.PlayAudioText));
        try
        {
            // the cue is the item's answer: it is never logged
            var cue = this.currentItem.AudioCue;
            if (speech.CanSynthesizeToStream)
            {
                if (!connectivity.IsInternetAvailable)
                {
                    await toaster.WarningAsync(LocalizationManager.Strings.NumberDrill_AudioOffline);
                    return;
                }
                var path = await audioCache.GetOrCreateAsync(LanguageCode, cue, this.audioLifetime.Token);
                if (this.disposed)
                    return;
                if (path is null)
                {
                    await toaster.DangerAsync(LocalizationManager.Strings.NumberDrill_AudioFailed);
                    return;
                }
                this.PlayFile(path);
            }
            else
            {
                // the device's own voice can't return audio to cache: speak it directly
                await speech.SpeakAsync(cue, null, 1.0f, this.audioLifetime.Token);
            }
        }
        catch (OperationCanceledException) when (this.disposed)
        {
        }
        catch (Exception ex)
        {
            this.StopPlayer();
            logger.LogError(ex, "Failed to play number audio");
            if (!this.disposed)
                await toaster.DangerAsync(LocalizationManager.Strings.NumberDrill_AudioFailed);
        }
        finally
        {
            this.IsPlayingAudio = false;
            this.OnPropertyChanged(nameof(this.PlayAudioText));
        }
    }

    void PlayFile(string path)
    {
        this.StopPlayer();
        var stream = File.OpenRead(path);
        this.player = audioPlayers.CreatePlayer(stream);
        if (this.player is null)
        {
            stream.Dispose();
            return;
        }
        this.player.Play();
    }

    void StopPlayer()
    {
        var current = this.player;
        this.player = null;
        if (current is null)
            return;
        try
        {
            current.Stop();
        }
        finally
        {
            current.Dispose();
        }
    }

    /// <summary>Stores one attempt for the page's learner; null (and the learner told) when it could not be saved.</summary>
    async Task<NumberAttemptResult?> RecordAsync(string answer)
    {
        if (this.session is null || this.currentItem is null)
            return null;
        if (!this.TryOwner(out var userId))
        {
            this.ErrorMessage = LocalizationManager.Strings.NativeActivity_LaunchUnavailable;
            return null;
        }

        var latencyMs = (int)(DateTime.UtcNow - this.itemStartTime).TotalMilliseconds;
        try
        {
            var result = await sessionService.SubmitAnswerAsync(userId, this.session.SessionId, this.currentItem, answer, latencyMs);
            this.ErrorMessage = null;
            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Number Drill could not record an attempt.");
            this.ErrorMessage = LocalizationManager.Strings.NumberDrill_SubmitFailed;
            return null;
        }
    }

    void ApplyFeedback(GradeResult grade, NumberAttemptResult result)
    {
        this.lastGrade = grade;
        this.lastAttempt = result;
        this.totalCount++;
        if (grade.IsCorrect)
            this.correctCount++;
        this.RenderFeedback();
        this.ShowFeedback = true;
        this.UpdateCounts();
    }

    void RenderFeedback()
    {
        var grade = this.lastGrade!;
        this.IsCorrect = grade.IsCorrect;
        this.Verdict = grade.Verdict;
        this.YouTyped = String.IsNullOrEmpty(grade.UserAnswer) ? null : grade.UserAnswer;
        this.DigitDisplay = String.IsNullOrEmpty(this.currentItem?.DigitDisplay) ? null : this.currentItem.DigitDisplay;
        this.CanonicalAnswer = grade.CanonicalAnswer;
        this.HasErrorTip = !grade.IsCorrect && !String.IsNullOrEmpty(grade.ErrorClass);
        this.ErrorClass = grade.ErrorClass;
        this.ErrorTip = grade.Tip;
        this.MasteryText = this.lastAttempt?.Snapshot is { } snapshot
            ? LocalizationManager.Strings.NumberDrill_MasteryProgressFormat(snapshot.CorrectCount, snapshot.TotalCount, this.FormatReviewDate(snapshot.NextDueDate))
            : null;
        this.CanOverride = !grade.IsCorrect;
    }

    bool CanSubmitAnswer() => !this.IsBusy && !this.ShowFeedback && !String.IsNullOrWhiteSpace(this.UserAnswer);

    [RelayCommand(CanExecute = nameof(CanSubmitAnswer))]
    async Task SubmitAnswer()
    {
        if (this.IsBusy || this.ShowFeedback || String.IsNullOrWhiteSpace(this.UserAnswer) || this.currentItem is null || this.session is null)
            return;

        try
        {
            this.IsBusy = true;
            var result = await this.RecordAsync(this.UserAnswer.Trim());
            if (result is not null)
                this.ApplyFeedback(result.Grade, result);
        }
        finally
        {
            this.IsBusy = false;
        }
    }

    /// <summary>TapTheCounter chip or ListenAndPlace time card: graded immediately, then auto-advance after a pause.</summary>
    [RelayCommand]
    async Task TapChoice(NumberChoiceOption? choice)
    {
        if (choice is null || this.IsBusy || this.ShowFeedback || this.currentItem is null || this.session is null)
            return;
        if (!this.Choices.Contains(choice))
            return;

        var correctChoice = this.IsTapTheCounter ? this.currentItem.CounterText : this.currentItem.CanonicalAnswer;
        long next;
        try
        {
            this.IsBusy = true;
            var result = await this.RecordAsync(choice.Text);
            if (result is null)
                return;

            foreach (var option in this.Choices)
                option.Result = option.Text == correctChoice ? "correct" : ReferenceEquals(option, choice) ? "incorrect" : "";
            this.ApplyFeedback(result.Grade, result);
            next = ++this.advance;
        }
        finally
        {
            this.IsBusy = false;
        }
        await this.AutoAdvanceAsync(next);
    }

    bool CanSubmitBoth() => !this.IsBusy && !this.ShowFeedback
        && !String.IsNullOrEmpty(this.SelectedAnswerA) && !String.IsNullOrEmpty(this.SelectedAnswerB);

    [RelayCommand(CanExecute = nameof(CanSubmitBoth))]
    async Task SubmitBoth()
    {
        if (!this.CanSubmitBoth() || this.currentItem is not { } item || this.session is null)
            return;

        try
        {
            this.IsBusy = true;
            var correctA = this.SelectedAnswerA == item.CorrectAnswerA;
            var correctB = this.SelectedAnswerB == item.CorrectAnswerB;
            var bothCorrect = correctA && correctB;

            // both-or-nothing for mastery tracking
            var combined = $"{this.SelectedAnswerA} | {this.SelectedAnswerB}";
            var result = await this.RecordAsync(combined);
            if (result is null)
                return;

            this.ResultA = correctA ? "correct" : "incorrect";
            this.ResultB = correctB ? "correct" : "incorrect";
            this.ShowHintA = !String.IsNullOrEmpty(item.HintA);
            this.ShowHintB = !String.IsNullOrEmpty(item.HintB);

            var verdict = bothCorrect ? LocalizationManager.Strings.NumberDrillBothCorrect
                : (correctA || correctB) ? LocalizationManager.Strings.NumberDrillPartialCorrect
                : LocalizationManager.Strings.NumberDrillBothIncorrect;

            this.ApplyFeedback(new GradeResult(
                IsCorrect: bothCorrect,
                Verdict: verdict,
                ErrorClass: bothCorrect ? "" : "system_confusion",
                CanonicalAnswer: $"A: {item.CorrectAnswerA}, B: {item.CorrectAnswerB}",
                UserAnswer: combined,
                Tip: bothCorrect ? "" : LocalizationManager.Strings.NumberDrill_DisambiguateTip
            ), result);
        }
        finally
        {
            this.IsBusy = false;
        }
    }

    bool CanOverrideAsCorrect() => !this.Overriding;

    /// <summary>"I was correct": re-grades the stored attempt; only a stored correction flips the grade and counts.</summary>
    [RelayCommand(CanExecute = nameof(CanOverrideAsCorrect))]
    async Task OverrideAsCorrect()
    {
        if (this.Overriding || !this.ShowFeedback || this.lastGrade is not { IsCorrect: false } grade
            || this.lastAttempt is not { } attempt || this.currentItem is not { } item)
            return;
        if (!this.TryOwner(out var userId))
        {
            this.ErrorMessage = LocalizationManager.Strings.NativeActivity_LaunchUnavailable;
            return;
        }

        this.Overriding = true;
        this.OverrideInFlight = true;
        this.ErrorMessage = null;
        // a tapped choice's pending auto-advance gives way to the correction
        this.advance++;

        logger.LogInformation(
            "NumberDrill grader override: subMode={SubMode} context={Context} system={System} counter={Counter} digitValue={DigitValue} errorClass={ErrorClass}",
            item.SubModeCode, item.ContextCode, item.System, item.CounterId ?? "(none)", item.DigitValue, grade.ErrorClass ?? "(none)");

        NumberOverrideResult? stored = null;
        try
        {
            if (attempt.Receipt is { } receipt)
                stored = await sessionService.OverrideAttemptAsync(userId, receipt);
            else
                logger.LogWarning("NumberDrill override has no stored attempt to correct.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "NumberDrill could not store the override.");
        }
        finally
        {
            this.OverrideInFlight = false;
        }

        // Back or leaving the page while the correction was stored
        if (this.disposed || this.State != "InSession" || !ReferenceEquals(item, this.currentItem) || !this.ShowFeedback)
            return;
        if (stored is not { Outcome: NumberOverrideOutcome.Applied or NumberOverrideOutcome.AlreadyCorrect })
        {
            this.Overriding = false;
            this.ErrorMessage = LocalizationManager.Strings.NumberDrill_OverrideFailed;
            return;
        }

        this.lastGrade = grade with { IsCorrect = true, Verdict = LocalizationManager.Strings.NumberDrill_OverriddenVerdict };
        if (stored.Snapshot is { } snapshot)
            this.lastAttempt = attempt with { Snapshot = snapshot };
        this.correctCount++;
        this.RenderFeedback();
        this.UpdateCounts();
        await this.AutoAdvanceAsync(++this.advance);
    }

    /// <summary>Shows the graded item, then advances unless something newer happened during the pause.</summary>
    async Task AutoAdvanceAsync(long expected)
    {
        await Task.Delay(AutoAdvanceDelay);
        if (this.disposed || expected != this.advance || !this.ShowFeedback || this.State != "InSession" || this.IsBusy || this.OverrideInFlight)
            return;
        await this.AdvanceAsync();
    }

    bool CanNext() => this.ShowFeedback && !this.IsBusy && !this.OverrideInFlight;

    [RelayCommand(CanExecute = nameof(CanNext))]
    async Task Next()
    {
        if (!this.CanNext() || this.State != "InSession" || this.session is null)
            return;
        this.advance++;
        await this.AdvanceAsync();
    }

    async Task AdvanceAsync()
    {
        var next = this.currentIndex + 1;
        if (next >= this.session!.Items.Count)
            await this.EndSessionAsync();
        else
            this.ShowItem(next);
    }

    async Task EndSessionAsync()
    {
        try
        {
            this.IsBusy = true;
            // median time and patterns come from the session's stored attempts
            var summary = await sessionService.EndSessionAsync(this.session!.SessionId);
            this.SummaryCorrect = $"{this.correctCount}/{this.totalCount}";
            this.SummaryMedian = LocalizationManager.Strings.NumberDrill_MillisecondsFormat(summary.MedianLatencyMs);
            this.Patterns.Clear();
            var rows = summary.ErrorClassBreakdown
                .OrderByDescending(x => x.Value)
                .ThenBy(x => x.Key, StringComparer.Ordinal);
            foreach (var row in rows)
                this.Patterns.Add(new NumberPatternRow(row.Key, row.Value.ToString(CultureInfo.CurrentCulture)));
            this.HasPatterns = this.Patterns.Count > 0;
            this.State = "Summary";
            this.ErrorMessage = null;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Number Drill could not end its session.");
            this.ErrorMessage = LocalizationManager.Strings.NumberDrill_EndFailed;
        }
        finally
        {
            this.IsBusy = false;
        }
    }

    /// <summary>Keyboard 1-4: the counter chip or time card at that position.</summary>
    [RelayCommand]
    Task PickChoice(string number)
    {
        var choosing = this.State == "InSession" && !this.ShowFeedback && (this.IsTapTheCounter || this.IsListenAndPlace);
        if (!choosing || !int.TryParse(number, out var n) || n < 1 || n > this.Choices.Count)
            return Task.CompletedTask;
        return this.TapChoice(this.Choices[n - 1]);
    }

    /// <summary>
    /// Keyboard Enter: start from the setup, submit the answer, go on once graded, or another round from the summary.
    /// </summary>
    [RelayCommand]
    Task Advance()
    {
        switch (this.State)
        {
            case "Setup":
                return this.CanStart() ? this.StartSession() : Task.CompletedTask;
            case "Summary":
                this.TryAgain();
                return Task.CompletedTask;
            case "InSession":
                if (this.ShowFeedback)
                    return this.CanNext() ? this.Next() : Task.CompletedTask;
                if (this.IsDisambiguate)
                    return this.CanSubmitBoth() ? this.SubmitBoth() : Task.CompletedTask;
                return this.IsTextEntry && this.CanSubmitAnswer() ? this.SubmitAnswer() : Task.CompletedTask;
        }
        return Task.CompletedTask;
    }

    [RelayCommand]
    void TryAgain()
    {
        this.advance++;
        this.session = null;
        this.currentIndex = 0;
        this.currentItem = null;
        this.UserAnswer = "";
        this.ShowFeedback = false;
        this.lastGrade = null;
        this.lastAttempt = null;
        this.ErrorMessage = null;
        this.correctCount = 0;
        this.totalCount = 0;
        this.State = "Setup";
    }

    [RelayCommand]
    async Task GoBack()
    {
        // a pending auto-advance must not run after Back
        this.advance++;
        activityTimer.PauseAndStopOwnedSession(this.timerLease);
        await navigator.GoBack();
    }

    /// <summary>The next review in the learner's time zone (UTC is stored).</summary>
    string FormatReviewDate(DateTime dueUtc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(dueUtc, DateTimeKind.Utc), learnerClock.TimeZone)
            .ToString("MMM d", CultureInfo.CurrentUICulture);

    static readonly string[] SinoDigits = ["영", "일", "이", "삼", "사", "오", "육", "칠", "팔", "구", "십"];
    static readonly string[] NativeNumbers =
    [
        "하나", "한", "둘", "두", "셋", "세", "넷", "네", "다섯", "여섯", "일곱", "여덟", "아홉", "열",
        "스물", "스무", "서른", "마흔", "쉰", "예순", "일흔", "여든", "아흔"
    ];

    /// <summary>A spacing hint showing the answer's structure, e.g. "5시 30분" → "___시 ___분".</summary>
    static string GenerateSpacingHint(string answer)
    {
        if (String.IsNullOrEmpty(answer))
            return "___";

        var hint = Regex.Replace(answer, @"\d+", "___");
        hint = SinoDigits.Aggregate(hint, (current, digit) => current.Replace(digit, ""));
        hint = NativeNumbers.OrderByDescending(n => n.Length).Aggregate(hint, (current, num) => current.Replace(num, ""));
        hint = Regex.Replace(hint, @"\s+", " ").Trim();

        if (String.IsNullOrWhiteSpace(hint) || !hint.Contains('시') && !hint.Contains('분') && !hint.Contains('살') && !hint.Contains('개') && !hint.Contains('명'))
            return "___";

        return Regex.Replace(hint, @"(시|분|초|살|개|명|마리|권|잔|병|장|번|원|년|월|일)", "___$1");
    }

    public void Dispose()
    {
        if (this.disposed)
            return;
        this.disposed = true;
        this.advance++;
        this.audioLifetime.Cancel();
        activityTimer.PauseAndStopOwnedSession(this.timerLease);
        this.StopPlayer();
        this.audioLifetime.Dispose();
    }
}
