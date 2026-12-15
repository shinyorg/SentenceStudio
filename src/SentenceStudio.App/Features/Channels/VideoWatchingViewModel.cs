using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Features.Activities.Language;
using SentenceStudio.Features.Shared.Resources;
using SentenceStudio.Features.Shared.WordLookup;
using SentenceStudio.Services.Timer;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Channels;

/// <summary>
/// The original VideoWatching activity, with synced subtitles: the official YouTube player (IFrame Player API in a
/// WebView, driven by script), the line being spoken large with its translation, and the whole transcript that follows
/// the video. A tap on a line seeks to it, a tap on a word in the current line looks it up (the Reading word panel),
/// and a line can be repeated for shadowing.
/// Where the host has no scriptable web view (Linux, Windows: a placeholder), the subtitles are a transcript to read
/// without sync. A video without captions shows the plain transcript, as before.
/// </summary>
[ShellMap<VideoWatchingPage>("VideoWatching")]
public partial class VideoWatchingViewModel(
    VideoWatchingService videoSvc,
    VideoSubtitleService subtitleSvc,
    LearningResourceRepository resourceRepo,
    UserProfileRepository profileRepo,
    WordLookup lookup,
    IActivityTimerService activityTimer,
    IPreferencesService preferences,
    IServiceProvider services,
    INavigator navigator,
    IToaster toaster,
    ILogger<VideoWatchingViewModel> logger
) : ObservableObject, IPageLifecycleAware, IQueryAttributable, IDisposable
{
    const string ModePreference = "VideoWatching_SubtitleMode";
    const string SpeedPreference = "VideoWatching_SpeedIndex";
    public const int ModeOff = 0;
    public const int ModeTarget = 1;
    public const int ModeBoth = 2;
    static readonly double[] Speeds = [0.75, 1.0, 1.25];

    // how long the player may take to report ready before the subtitles stop trying to follow it
    static readonly TimeSpan PlayerReadyTimeout = TimeSpan.FromSeconds(25);
    static readonly TimeSpan PlayingPoll = TimeSpan.FromMilliseconds(220);
    static readonly TimeSpan IdlePoll = TimeSpan.FromMilliseconds(800);

    [ShellProperty(required: false)] public string? ResourceId { get; set; }
    [ShellProperty(required: false)] public bool FromPlan { get; set; }
    [ShellProperty(required: false)] public int? TargetMinutes { get; set; }
    [ShellProperty(required: false)] public string? PlanItemId { get; set; }

    // string routes ("VideoWatching?resourceId=...&fromPlan=true") use the original's lowercase names
    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        this.ResourceId = QueryArgs.Text(query, nameof(this.ResourceId)) ?? this.ResourceId;
        this.FromPlan = QueryArgs.Bool(query, nameof(this.FromPlan)) ?? this.FromPlan;
        this.TargetMinutes = QueryArgs.Int(query, nameof(this.TargetMinutes)) ?? this.TargetMinutes;
        this.PlanItemId = QueryArgs.Text(query, nameof(this.PlanItemId)) ?? this.PlanItemId;
    }

    // "Loading", "Content", "Error"
    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial WebViewSource? PlayerSource { get; set; }
    [ObservableProperty] public partial string? MediaUrl { get; set; }
    [ObservableProperty] public partial string Transcript { get; set; } = "";
    [ObservableProperty] public partial string ErrorMessage { get; set; } = "";
    [ObservableProperty] public partial bool ShowTimer { get; set; }
    [ObservableProperty] public partial int TimerMinutes { get; set; } = 20;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TranscriptToggleText))]
    public partial bool ShowTranscript { get; set; }

    /// <summary>The subtitle area: "Loading", "Lines" (timed captions) or "Transcript" (no captions: the plain text).</summary>
    [ObservableProperty] public partial string SubtitleState { get; set; } = "Loading";
    [ObservableProperty] public partial IList<SubtitleLineItem> Lines { get; set; } = [];
    [ObservableProperty] public partial IList<VocabularyWord> VocabularyWords { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LineCounter))]
    public partial int CurrentIndex { get; set; } = -1;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentText), nameof(CurrentTranslation), nameof(ShowCurrentTranslation), nameof(ShowNoTranslation), nameof(HasCurrentLine))]
    public partial SubtitleLineItem? CurrentLine { get; set; }

    /// <summary>0 off, 1 the target language, 2 the target language and the translation.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSubtitle), nameof(ShowLineCard), nameof(ShowTranslation), nameof(ShowCurrentTranslation), nameof(ShowNoTranslation), nameof(ShowAiHint))]
    public partial int ModeIndex { get; set; } = ModeBoth;
    [ObservableProperty] public partial int SpeedIndex { get; set; } = 1;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RepeatAppearance))]
    public partial bool IsRepeating { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayIcon))]
    public partial bool IsPlaying { get; set; }
    [ObservableProperty] public partial string PositionText { get; set; } = "0:00";

    /// <summary>The player reports its position: the subtitles follow the video.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNotSynced))]
    public partial bool IsSynced { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNotSynced))]
    public partial bool SyncChecked { get; set; }

    // translations
    [ObservableProperty] public partial bool IsTranslating { get; set; }
    [ObservableProperty] public partial double TranslationProgress { get; set; }
    [ObservableProperty] public partial string TranslationStatusText { get; set; } = "";
    [ObservableProperty] public partial string TranslationSourceText { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAiHint), nameof(ShowNoTranslation))]
    public partial bool NeedsAi { get; set; }

    public WordLookup Lookup => lookup;
    public bool HasMediaUrl => !String.IsNullOrEmpty(this.MediaUrl);
    public bool HasTranscript => !String.IsNullOrEmpty(this.Transcript);
    public string TranscriptToggleText => this.ShowTranscript ? LocalizationManager.Strings.VideoWatching_Hide : LocalizationManager.Strings.VideoWatching_Show;
    public bool HasLines => this.Lines.Count > 0;
    public bool ShowSubtitle => this.ModeIndex != ModeOff;
    /// <summary>The current-line card: subtitles on, and captions (not just the plain transcript).</summary>
    public bool ShowLineCard => this.ShowSubtitle && this.SubtitleState != "Transcript";
    public bool ShowTranslation => this.ModeIndex == ModeBoth;
    public bool HasCurrentLine => this.CurrentLine is not null;
    public string CurrentText => this.CurrentLine?.Text ?? "";
    public string CurrentTranslation => this.CurrentLine?.Translation ?? "";
    public bool ShowCurrentTranslation => this.ShowTranslation && this.CurrentLine?.HasTranslation == true;
    public bool ShowNoTranslation => this.ShowTranslation && this.CurrentLine is { HasTranslation: false } && !this.NeedsAi && !this.IsTranslating;
    public bool ShowAiHint => this.ShowTranslation && this.NeedsAi;
    public bool ShowNotSynced => this.SyncChecked && !this.IsSynced;
    public string PlayIcon => this.IsPlaying ? "pause" : "play";
    public Shiny.Maui.Controls.ButtonAppearance RepeatAppearance => this.IsRepeating ? Shiny.Maui.Controls.ButtonAppearance.Filled : Shiny.Maui.Controls.ButtonAppearance.Outlined;
    public string LineCounter => this.Lines.Count == 0 ? "" : $"{Math.Max(0, this.CurrentIndex) + 1} / {this.Lines.Count}";
    public string AiHintText { get; } = new AiNotConfiguredException().Message;

    partial void OnMediaUrlChanged(string? value) => this.OnPropertyChanged(nameof(this.HasMediaUrl));
    partial void OnTranscriptChanged(string value) => this.OnPropertyChanged(nameof(this.HasTranscript));
    partial void OnLinesChanged(IList<SubtitleLineItem> value)
    {
        this.OnPropertyChanged(nameof(this.LineCounter));
        this.OnPropertyChanged(nameof(this.HasLines));
    }
    partial void OnSubtitleStateChanged(string value) => this.OnPropertyChanged(nameof(this.ShowLineCard));
    partial void OnIsTranslatingChanged(bool value) => this.OnPropertyChanged(nameof(this.ShowNoTranslation));

    /// <summary>Raised when the current line changes, so the page can scroll the transcript to it.</summary>
    public event EventHandler<int>? CurrentLineChanged;

    ActivityTimerLease? timerLease;
    LearningResource? resource;
    VideoSubtitles? subtitles;
    IVideoPlayerControl? player;
    IDispatcherTimer? pollTimer;
    IDispatcher? dispatcher;
    DateTime playerAttachedAt;
    CancellationTokenSource lifetime = new();
    string nativeLanguage = "English";
    int loopIndex = -1;
    bool polling;
    bool started;
    bool disposed;

    public async void OnAppearing()
    {
        if (this.started)
            return;

        this.started = true;
        this.dispatcher = Dispatcher.GetForCurrentThread();
        logger.LogInformation("VideoWatching initialized - planItemId={PlanItemId}", this.PlanItemId ?? "(none)");
        this.timerLease = activityTimer.StartSession("VideoWatching", this.PlanItemId, this.ResourceId, null);
        this.ShowTimer = this.FromPlan;
        this.TimerMinutes = this.TargetMinutes ?? 20;
        this.ModeIndex = Math.Clamp(preferences.Get(ModePreference, ModeBoth), ModeOff, ModeBoth);
        this.SpeedIndex = Math.Clamp(preferences.Get(SpeedPreference, 1), 0, Speeds.Length - 1);
        await this.LoadVideo();
    }

    public void OnDisappearing() { }

    /// <summary>The page hands over its player once the WebView is on screen.</summary>
    public void AttachPlayer(IVideoPlayerControl control)
    {
        this.player = control;
        this.playerAttachedAt = DateTime.UtcNow;
        this.StartPolling();
    }

    async Task LoadVideo()
    {
        if (String.IsNullOrEmpty(this.ResourceId))
        {
            this.ErrorMessage = LocalizationManager.Strings.VideoWatching_NoResource;
            this.State = "Error";
            return;
        }

        this.State = "Loading";
        try
        {
            var owner = preferences.Get(ActiveOwner.PreferenceKey, String.Empty);
            this.resource = await resourceRepo.GetResourceAsync(this.ResourceId);
            if (this.resource is null)
            {
                this.ErrorMessage = LocalizationManager.Strings.ResourceEdit_NotFound;
                this.State = "Error";
                return;
            }

            this.Title = String.IsNullOrEmpty(this.resource.Title) ? LocalizationManager.Strings.VideoWatching_DefaultTitle : this.resource.Title;
            this.MediaUrl = this.resource.MediaUrl;
            this.Transcript = this.resource.Transcript ?? "";
            this.VocabularyWords = this.resource.Vocabulary ?? [];
            lookup.Configure(owner, this.resource, Activity.VideoWatching.ToString(), VocabularyLookupActivity.VideoWatching, () => this.CurrentLine?.Text);
            lookup.VocabularyChanged += this.OnVocabularyChanged;

            var videoId = videoSvc.ExtractYouTubeVideoId(this.resource.MediaUrl);
            if (String.IsNullOrEmpty(videoId))
            {
                this.ErrorMessage = LocalizationManager.Strings.VideoWatching_NoVideoId;
                this.State = "Error";
                return;
            }

            this.PlayerSource = YouTubePlayerBridge.CreateSource(videoId);
            this.State = "Content";
            // the WebView's handler connects now: the sync check's clock starts here
            this.playerAttachedAt = DateTime.UtcNow;
            this.StartPolling();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load video");
            this.ErrorMessage = LocalizationManager.Strings.VideoWatching_LoadErrorFormat(ex.Message);
            this.State = "Error";
            return;
        }

        await this.LoadSubtitles();
    }

    async Task LoadSubtitles()
    {
        this.SubtitleState = "Loading";
        try
        {
            var profile = await profileRepo.GetAsync();
            this.nativeLanguage = String.IsNullOrWhiteSpace(profile?.NativeLanguage) ? "English" : profile.NativeLanguage;
            // stored at import; fetched once here for videos imported before captions were kept
            this.subtitles = await subtitleSvc.EnsureAsync(this.resource!, this.lifetime.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Subtitles unavailable");
            this.subtitles = null;
        }

        if (this.disposed)
            return;

        this.ShowSubtitles(this.subtitles);
    }

    /// <summary>Shows a set of captions (also used by the dev hooks to show a fixed set).</summary>
    public void ShowSubtitles(VideoSubtitles? value)
    {
        this.subtitles = value;
        if (value is null || !value.HasCaptions || value.Segments.Count == 0)
        {
            // no captions on YouTube: the plain transcript, as before
            this.Lines = [];
            this.SubtitleState = "Transcript";
            this.ShowTranscript = true;
            return;
        }

        var items = value.Segments.Select((x, i) => new SubtitleLineItem(i, x)).ToList();
        foreach (var item in items)
            item.ShowTranslation = this.ShowTranslation;
        this.Lines = items;
        this.SubtitleState = "Lines";
        this.SetCurrent(0, scroll: false);
        this.UpdateTranslationSource();
        _ = this.TranslateIfNeeded();
    }

    void UpdateTranslationSource()
        => this.TranslationSourceText = this.subtitles?.TranslationSource switch
        {
            SubtitleTranslationSource.YouTube => LocalizationManager.Strings.VideoWatching_TranslationFromYouTube,
            SubtitleTranslationSource.Ai => LocalizationManager.Strings.VideoWatching_TranslationFromAi,
            _ => ""
        };

    async Task TranslateIfNeeded()
    {
        var subs = this.subtitles;
        if (subs is null || subs.IsFullyTranslated)
            return;

        var hasTrack = subs.TranslationSource == SubtitleTranslationSource.YouTube;
        var plan = VideoSubtitleService.ChooseTranslation(hasTrack, subtitleSvc.HasAi);
        // a YouTube track that left a few lines without a match: those stay as they are
        if (plan == SubtitleTranslationPlan.YouTubeTrack)
            return;
        if (plan == SubtitleTranslationPlan.None)
        {
            this.NeedsAi = true;
            return;
        }

        this.IsTranslating = true;
        this.TranslationProgress = 0;
        this.TranslationStatusText = LocalizationManager.Strings.VideoWatching_TranslatingFormat(0);
        var progress = new Progress<double>(this.OnTranslationProgress);
        try
        {
            await subtitleSvc.TranslateMissingAsync(subs, this.resource?.Language, this.nativeLanguage, progress, this.lifetime.Token);
        }
        catch (AiNotConfiguredException)
        {
            this.NeedsAi = true;
        }
        catch (OperationCanceledException)
        {
            // the page closed: what was translated is saved
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Subtitle translation failed");
            if (!this.disposed)
                _ = toaster.DangerAsync(LocalizationManager.Strings.VideoWatching_TranslateFailed);
        }
        finally
        {
            this.IsTranslating = false;
        }
        this.RefreshTranslations();
    }

    void OnTranslationProgress(double value)
    {
        this.TranslationProgress = value;
        this.TranslationStatusText = LocalizationManager.Strings.VideoWatching_TranslatingFormat((int)Math.Round(value * 100));
        this.RefreshTranslations();
    }

    void RefreshTranslations()
    {
        foreach (var line in this.Lines)
            line.Refresh();
        this.UpdateTranslationSource();
        this.OnPropertyChanged(nameof(this.CurrentTranslation));
        this.OnPropertyChanged(nameof(this.ShowCurrentTranslation));
        this.OnPropertyChanged(nameof(this.ShowNoTranslation));
    }

    partial void OnModeIndexChanged(int value)
    {
        foreach (var line in this.Lines)
            line.ShowTranslation = value == ModeBoth;
        if (this.started)
            preferences.Set(ModePreference, value);
        if (value == ModeBoth && this.NeedsAi)
            _ = AiSetup.Prompt(navigator, toaster);
    }

    partial void OnSpeedIndexChanged(int value)
    {
        if (this.started)
            preferences.Set(SpeedPreference, value);
        if (this.player is { } p && this.IsSynced)
            _ = p.SetRateAsync(Speeds[Math.Clamp(value, 0, Speeds.Length - 1)]);
    }

    // ── following the player ──

    void StartPolling()
    {
        if (this.pollTimer is not null || this.dispatcher is null || this.player is null || this.disposed)
            return;
        this.pollTimer = this.dispatcher.CreateTimer();
        this.pollTimer.Interval = IdlePoll;
        this.pollTimer.Tick += this.OnPollTick;
        this.pollTimer.Start();
    }

    void StopPolling()
    {
        var timer = this.pollTimer;
        this.pollTimer = null;
        if (timer is not null)
        {
            timer.Stop();
            timer.Tick -= this.OnPollTick;
        }
    }

    async void OnPollTick(object? sender, EventArgs e)
    {
        if (this.polling || this.player is null || this.disposed)
            return;

        this.polling = true;
        try
        {
            await this.Poll(this.player);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Player poll failed");
        }
        finally
        {
            this.polling = false;
        }
    }

    async Task Poll(IVideoPlayerControl control)
    {
        if (this.State != "Content")
            return;

        var waited = DateTime.UtcNow - this.playerAttachedAt;
        if (!control.CanControl)
        {
            // the handler can connect a moment after the page: give it a few seconds, then read without sync
            if (waited > TimeSpan.FromSeconds(4))
                this.GiveUpSync("no scriptable web view on this host");
            return;
        }

        var state = await control.GetStateAsync();
        if (!state.IsReady)
        {
            if (state.Error is not null)
                this.GiveUpSync($"player error {state.Error}");
            else if (waited > PlayerReadyTimeout)
                this.GiveUpSync("player never reported ready");
            return;
        }

        if (!this.IsSynced)
        {
            this.IsSynced = true;
            this.SyncChecked = true;
            logger.LogInformation("VideoWatching: player scripted, subtitles synced");
            if (Math.Abs(Speeds[this.SpeedIndex] - state.Rate) > 0.01)
                await control.SetRateAsync(Speeds[this.SpeedIndex]);
        }

        this.IsPlaying = state.IsPlaying;
        if (this.pollTimer is { } timer)
        {
            var interval = state.IsPlaying ? PlayingPoll : IdlePoll;
            if (timer.Interval != interval)
                timer.Interval = interval;
        }
        this.ApplyPosition(state.Position);

        if (this.IsRepeating && state.IsPlaying && this.loopIndex >= 0 && this.loopIndex < this.Lines.Count)
        {
            var end = this.LineEnd(this.loopIndex);
            var start = this.Lines[this.loopIndex].Start;
            if (state.Position >= end - 0.05 || state.Position < start - 0.5)
            {
                await control.SeekAsync(start);
                this.SetCurrent(this.loopIndex, scroll: true);
            }
        }
    }

    void GiveUpSync(string reason)
    {
        if (this.SyncChecked)
            return;
        logger.LogInformation("VideoWatching: subtitles not synced ({Reason})", reason);
        this.SyncChecked = true;
        this.IsSynced = false;
        this.StopPolling();
    }

    /// <summary>Moves the current line to the one playing at <paramref name="seconds"/> (also the dev hooks' entry).</summary>
    public void ApplyPosition(double seconds)
    {
        this.PositionText = SubtitleLineItem.FormatTime(seconds);
        if (this.subtitles is null || this.Lines.Count == 0)
            return;
        var index = SubtitleTimeline.IndexAt(this.subtitles.Segments, seconds);
        if (index >= 0 && index != this.CurrentIndex)
            this.SetCurrent(index, scroll: true);
    }

    double LineEnd(int index)
        => index + 1 < this.Lines.Count
            ? Math.Min(this.Lines[index + 1].Start, Math.Max(this.Lines[index].Segment.End, this.Lines[index].Start + 0.5))
            : this.Lines[index].Segment.End;

    void SetCurrent(int index, bool scroll)
    {
        if (index < 0 || index >= this.Lines.Count)
            return;
        if (this.CurrentLine is { } previous)
            previous.IsCurrent = false;
        var line = this.Lines[index];
        line.IsCurrent = true;
        this.CurrentIndex = index;
        this.CurrentLine = line;
        if (scroll)
            this.CurrentLineChanged?.Invoke(this, index);
    }

    // ── commands ──

    [RelayCommand]
    async Task TogglePlay()
    {
        if (this.player is not { } p || !this.IsSynced)
            return;
        if (this.IsPlaying)
            await p.PauseAsync();
        else
            await p.PlayAsync();
        this.IsPlaying = !this.IsPlaying;
    }

    [RelayCommand]
    Task SeekToLine(SubtitleLineItem? line) => line is null ? Task.CompletedTask : this.GoToLine(line.Index, play: true);

    [RelayCommand]
    Task PreviousLine() => this.GoToLine(Math.Max(0, this.CurrentIndex - 1), play: false);

    [RelayCommand]
    Task NextLine() => this.GoToLine(Math.Min(this.Lines.Count - 1, this.CurrentIndex + 1), play: false);

    async Task GoToLine(int index, bool play)
    {
        if (index < 0 || index >= this.Lines.Count)
            return;
        this.SetCurrent(index, scroll: true);
        if (this.IsRepeating)
            this.loopIndex = index;
        if (this.player is not { } p || !this.IsSynced)
            return;

        await p.SeekAsync(this.Lines[index].Start);
        if (play && !this.IsPlaying)
        {
            await p.PlayAsync();
            this.IsPlaying = true;
        }
    }

    [RelayCommand]
    void ToggleRepeat()
    {
        this.IsRepeating = !this.IsRepeating;
        this.loopIndex = this.IsRepeating ? Math.Max(0, this.CurrentIndex) : -1;
    }

    [RelayCommand]
    void ToggleTranslation() => this.ModeIndex = this.ModeIndex == ModeBoth ? ModeTarget : ModeBoth;

    /// <summary>A word in the current line: the video pauses while the word panel is open.</summary>
    [RelayCommand]
    async Task WordTapped(string word)
    {
        if (this.IsPlaying && this.player is { } p)
        {
            await p.PauseAsync();
            this.IsPlaying = false;
        }
        await lookup.WordTappedCommand.ExecuteAsync(word);
    }

    [RelayCommand]
    async Task VocabularyWordTapped(VocabularyWord word)
    {
        if (this.IsPlaying && this.player is { } p)
        {
            await p.PauseAsync();
            this.IsPlaying = false;
        }
        lookup.VocabularyWordTappedCommand.Execute(word);
    }

    void OnVocabularyChanged(object? sender, IList<VocabularyWord> words) => this.VocabularyWords = words;

    [RelayCommand]
    void ToggleTranscript() => this.ShowTranscript = !this.ShowTranscript;

    [RelayCommand]
    Task OpenInBrowser() => String.IsNullOrEmpty(this.MediaUrl) ? Task.CompletedTask : ExternalLinks.OpenAsync(services, this.MediaUrl);

    [RelayCommand]
    Task GoBack()
    {
        this.Leave();
        return navigator.GoBack();
    }

    void Leave()
    {
        if (this.disposed)
            return;
        this.disposed = true;
        this.StopPolling();
        this.lifetime.Cancel();
        lookup.Close();
        lookup.VocabularyChanged -= this.OnVocabularyChanged;
        activityTimer.PauseAndStopOwnedSession(this.timerLease);
        this.timerLease = null;
        if (this.player is { } p && this.IsSynced)
            _ = p.PauseAsync();
    }

    public void Dispose()
    {
        this.Leave();
        this.lifetime.Dispose();
    }
}
