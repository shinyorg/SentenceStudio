using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Models;
using SentenceStudio.Shared.Services;
using SentenceStudio.Services.Timer;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Activities.Language;

/// <summary>
/// The original Reading page: a resource's transcript as tappable text, read aloud with the sentence being spoken
/// highlighted (timestamped audio), and a word panel for lookups that can save a word to the resource.
/// </summary>
[ShellMap<ReadingPage>("Reading")]
public partial class ReadingViewModel(
    LearningResourceRepository resourceRepo,
    ElevenLabsSpeechService speechService,
    SentenceStudio.Features.Shared.WordLookup.WordLookup lookup,
    UserActivityRepository activityRepo,
    SentenceTimingCalculator timingCalculator,
    IAudioPlayerFactory audioPlayerFactory,
    IActivityTimerService activityTimer,
    IPreferencesService preferences,
    INavigator navigator,
    IToaster toaster,
    ILogger<ReadingViewModel> logger,
    ILogger<TimestampedAudioManager> audioManagerLogger
) : ObservableObject, IPageLifecycleAware, IQueryAttributable, IDisposable
{

    [ShellProperty(required: false)] public string? ResourceId { get; set; }
    [ShellProperty(required: false)] public string? SkillId { get; set; }
    [ShellProperty(required: false)] public bool FromPlan { get; set; }
    [ShellProperty(required: false)] public int? TargetMinutes { get; set; }
    [ShellProperty(required: false)] public string? PlanItemId { get; set; }
    [ShellProperty(required: false)] public string? FocusVocabularyIds { get; set; }

    public IReadOnlyList<string> Speeds { get; } = ["0.5×", "0.75×", "1.0×", "1.25×", "1.5×", "2.0×"];
    static readonly float[] SpeedValues = [0.5f, 0.75f, 1.0f, 1.25f, 1.5f, 2.0f];

    /// <summary>Loading, Error, Content or Empty.</summary>
    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial string ErrorMessage { get; set; } = "";
    [ObservableProperty] public partial string ResourceTitle { get; set; } = "";
    [ObservableProperty] public partial bool ShowTimer { get; set; }
    [ObservableProperty] public partial int TimerMinutes { get; set; } = 15;
    [ObservableProperty] public partial IList<string> Sentences { get; set; } = [];
    [ObservableProperty] public partial IList<VocabularyWord> VocabularyWords { get; set; } = [];
    [ObservableProperty] public partial IList<string> FocusIds { get; set; } = [];
    [ObservableProperty] public partial double FontSize { get; set; } = 20;
    [ObservableProperty] public partial string? SelectedSpeed { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SentenceCounter))]
    public partial int CurrentSentenceIndex { get; set; } = -1;

    // audio
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAudioBanner), nameof(CanPlay))]
    public partial bool IsGeneratingAudio { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAudioBanner))]
    public partial bool AudioFailed { get; set; }
    [ObservableProperty] public partial string AudioStatusText { get; set; } = "";
    [ObservableProperty] public partial double AudioProgress { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPlay))]
    public partial bool IsAudioLoaded { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayIcon))]
    public partial bool IsAudioPlaying { get; set; }
    [ObservableProperty] public partial string TimeText { get; set; } = "";

    /// <summary>The shared word panel (lookups and "remember this word").</summary>
    public SentenceStudio.Features.Shared.WordLookup.WordLookup Lookup => lookup;

    public bool ShowAudioBanner => this.IsGeneratingAudio || this.AudioFailed;
    public bool CanPlay => this.IsAudioLoaded || this.IsGeneratingAudio;
    public string PlayIcon => this.IsAudioPlaying ? "pause" : "play";
    public string SentenceCounter => this.CurrentSentenceIndex >= 0
        ? $"{this.CurrentSentenceIndex + 1} / {this.Sentences.Count}"
        : $"— / {this.Sentences.Count}";

    LearningResource? resource;
    TimestampedAudioManager? audioManager;
    ActivityTimerLease? timerLease;
    string owner = "";
    bool hasShownJumpHint;
    bool disposed;
    bool started;
    double audioDuration;
    readonly CancellationTokenSource lifetime = new();
    IDispatcher? dispatcher;

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        this.ResourceId = QueryArgs.Text(query, nameof(this.ResourceId)) ?? this.ResourceId;
        this.SkillId = QueryArgs.Text(query, nameof(this.SkillId)) ?? this.SkillId;
        this.FromPlan = QueryArgs.Bool(query, nameof(this.FromPlan)) ?? this.FromPlan;
        this.TargetMinutes = QueryArgs.Int(query, nameof(this.TargetMinutes)) ?? this.TargetMinutes;
        this.PlanItemId = QueryArgs.Text(query, nameof(this.PlanItemId)) ?? this.PlanItemId;
        this.FocusVocabularyIds = QueryArgs.Text(query, nameof(this.FocusVocabularyIds)) ?? this.FocusVocabularyIds;
    }

    public async void OnAppearing()
    {
        if (this.started)
            return;
        this.started = true;
        this.dispatcher = Dispatcher.GetForCurrentThread();

        this.timerLease = activityTimer.StartSession("Reading", this.PlanItemId, this.ResourceId, this.SkillId);
        this.ShowTimer = this.FromPlan;
        this.TimerMinutes = this.TargetMinutes ?? 15;
        this.FontSize = preferences.Get("ReadingActivity_FontSize", 20.0);
        var speed = preferences.Get("ReadingActivity_PlaybackSpeed", 1.0f);
        var speedIndex = Array.IndexOf(SpeedValues, speed);
        this.SelectedSpeed = this.Speeds[speedIndex < 0 ? 2 : speedIndex];
        this.hasShownJumpHint = preferences.Get("ReadingActivity_HasShownJumpHint", false);

        await this.LoadResource();
    }

    public void OnDisappearing() { }

    async Task LoadResource()
    {
        if (String.IsNullOrEmpty(this.ResourceId))
        {
            this.State = "Empty";
            return;
        }

        this.State = "Loading";
        try
        {
            this.owner = preferences.Get("active_profile_id", String.Empty);
            if (String.IsNullOrWhiteSpace(this.owner))
            {
                this.ShowError(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
                return;
            }

            this.resource = await resourceRepo.GetResourceAsync(this.ResourceId, this.owner);
            if (this.resource is null)
            {
                this.ShowError(LocalizationManager.Strings.Reading_ResourceNotFound);
                return;
            }

            if (String.IsNullOrEmpty(this.resource.Transcript))
            {
                this.ShowError(LocalizationManager.Strings.Reading_NoTranscript);
                return;
            }

            this.ResourceTitle = this.resource.Title ?? "";
            var words = this.resource.Vocabulary ?? [];
            var focusIds = FocusVocabularySelection.ParseFocusVocabularyIds(this.FocusVocabularyIds);
            this.FocusIds = focusIds.Count == 0
                ? []
                : FocusVocabularySelection.SelectFocusWords(words, focusIds).Select(x => x.Id).ToList();
            this.VocabularyWords = words;
            lookup.Configure(this.owner, this.resource, Activity.Reading.ToString(), VocabularyLookupActivity.Reading, this.CurrentSentence);
            lookup.VocabularyChanged += this.OnVocabularyChanged;
            this.Sentences = SentenceTimingCalculator.SplitIntoSentences(this.resource.Transcript).Where(x => x != "PARAGRAPH_BREAK").ToList();
            this.State = this.Sentences.Count > 0 ? "Content" : "Empty";
            this.OnPropertyChanged(nameof(this.SentenceCounter));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load reading resource");
            this.ShowError(LocalizationManager.Strings.NativeActivity_LoadFailed);
            return;
        }

        // audio is generated in the background; the passage is readable meanwhile
        if (this.State == "Content")
            _ = this.InitializeAudio();
    }

    string? CurrentSentence()
        => this.CurrentSentenceIndex >= 0 && this.CurrentSentenceIndex < this.Sentences.Count
            ? this.Sentences[this.CurrentSentenceIndex]
            : null;

    void OnVocabularyChanged(object? sender, IList<VocabularyWord> words) => this.VocabularyWords = words;

    void ShowError(string message)
    {
        this.ErrorMessage = message;
        this.State = "Error";
    }

    async Task InitializeAudio()
    {
        if (this.disposed || this.resource?.Transcript is null)
            return;

        this.IsGeneratingAudio = true;
        this.AudioFailed = false;
        this.AudioStatusText = LocalizationManager.Strings.Reading_AudioInitializing;
        this.AudioProgress = 0.1;
        try
        {
            this.audioManager = new TimestampedAudioManager(timingCalculator, audioPlayerFactory, audioManagerLogger);
            this.AudioStatusText = LocalizationManager.Strings.Reading_AudioGenerating;
            this.AudioProgress = 0.3;

            var result = await speechService.GenerateTimestampedAudioAsync(this.resource, cancellationToken: this.lifetime.Token);
            if (this.disposed)
                return;

            this.AudioStatusText = LocalizationManager.Strings.Reading_AudioProcessing;
            this.AudioProgress = 0.7;
            var audio = new TimestampedAudio
            {
                AudioData = result.AudioData.ToArray(),
                Characters = result.Characters,
                FullTranscript = this.resource.Transcript,
                Duration = result.Duration.TotalSeconds
            };

            this.AudioStatusText = LocalizationManager.Strings.Reading_AudioLoading;
            this.AudioProgress = 0.9;
            await this.audioManager.LoadAudioAsync(audio);
            if (this.disposed)
                return;

            if (!this.audioManager.HasNativePlayer)
            {
                logger.LogWarning("Reading audio is unavailable on this device");
                this.AudioStatusText = LocalizationManager.Strings.Reading_AudioFailed;
                this.AudioFailed = true;
                return;
            }

            this.audioManager.SentenceChanged += this.OnSentenceChanged;
            this.audioManager.ProgressUpdated += this.OnProgressUpdated;
            this.audioManager.PlaybackEnded += this.OnPlaybackEnded;

            var audioSentences = this.audioManager.GetSentences().Where(x => x != "PARAGRAPH_BREAK").ToList();
            if (audioSentences.Count > 0)
                this.Sentences = audioSentences;

            this.audioDuration = audio.Duration;
            this.UpdateTime(0);
            this.IsAudioLoaded = true;
            this.AudioStatusText = "";
        }
        catch (OperationCanceledException) when (this.disposed)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error initializing audio");
            this.AudioStatusText = LocalizationManager.Strings.Reading_AudioErrorFormat(ex.Message);
            this.AudioFailed = true;
        }
        finally
        {
            this.IsGeneratingAudio = false;
            this.AudioProgress = 0;
        }
    }

    // audio manager events arrive on background threads
    void OnSentenceChanged(object? sender, int index)
        => this.OnUi(() => this.CurrentSentenceIndex = index);

    void OnProgressUpdated(object? sender, double time)
        => this.OnUi(() => this.UpdateTime(time));

    void OnPlaybackEnded(object? sender, EventArgs e) => this.OnUi(() =>
    {
        this.IsAudioPlaying = false;
        this.CurrentSentenceIndex = -1;
    });

    void OnUi(Action action)
    {
        if (this.dispatcher is null)
            action();
        else
            this.dispatcher.Dispatch(action);
    }

    void UpdateTime(double seconds) => this.TimeText = $"{FormatTime(seconds)} / {FormatTime(this.audioDuration)}";

    static string FormatTime(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds))
            seconds = 0;
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
    }

    [RelayCommand]
    async Task TogglePlayback()
    {
        if (this.IsGeneratingAudio)
        {
            _ = toaster.DangerAsync(LocalizationManager.Strings.Reading_AudioStillLoading);
            return;
        }
        if (!this.IsAudioLoaded || this.audioManager is null)
        {
            _ = toaster.DangerAsync(LocalizationManager.Strings.Reading_NoAudio);
            return;
        }

        if (this.IsAudioPlaying)
        {
            this.audioManager.Pause();
            this.IsAudioPlaying = false;
        }
        else
        {
            var start = this.CurrentSentenceIndex >= 0 ? this.CurrentSentenceIndex : 0;
            await this.audioManager.PlayFromSentenceAsync(start);
            this.IsAudioPlaying = true;
            this.CurrentSentenceIndex = start;
        }
    }

    [RelayCommand]
    async Task PreviousSentence()
    {
        if (this.audioManager is null || !this.IsAudioLoaded || this.CurrentSentenceIndex <= 0)
            return;

        this.CurrentSentenceIndex--;
        if (this.IsAudioPlaying)
            await this.audioManager.PreviousSentenceAsync();
    }

    [RelayCommand]
    async Task NextSentence()
    {
        if (this.audioManager is null || !this.IsAudioLoaded || this.CurrentSentenceIndex >= this.Sentences.Count - 1)
            return;

        this.CurrentSentenceIndex++;
        if (this.IsAudioPlaying)
            await this.audioManager.NextSentenceAsync();
    }

    partial void OnSelectedSpeedChanged(string? value)
    {
        var index = value is null ? -1 : this.Speeds.ToList().IndexOf(value);
        if (index >= 0 && this.started)
            preferences.Set("ReadingActivity_PlaybackSpeed", SpeedValues[index]);
    }

    partial void OnFontSizeChanged(double value)
    {
        if (this.started)
            preferences.Set("ReadingActivity_FontSize", Math.Round(value));
    }

    [RelayCommand]
    void SentenceTapped(int index) => this.CurrentSentenceIndex = index == this.CurrentSentenceIndex ? -1 : index;

    [RelayCommand]
    async Task SentenceDoubleTapped(int index)
    {
        if (this.audioManager is null || !this.IsAudioLoaded)
            return;

        if (!this.hasShownJumpHint)
        {
            _ = toaster.SuccessAsync(LocalizationManager.Strings.Reading_JumpHintWeb);
            this.hasShownJumpHint = true;
            preferences.Set("ReadingActivity_HasShownJumpHint", true);
        }

        this.CurrentSentenceIndex = index;
        await this.audioManager.PlayFromSentenceAsync(index);
        this.IsAudioPlaying = true;
    }

    [RelayCommand]
    async Task GoBack()
    {
        await this.Leave();
        await navigator.GoBack();
    }

    async Task Leave()
    {
        if (this.disposed)
            return;
        this.disposed = true;
        lookup.Close();
        lookup.VocabularyChanged -= this.OnVocabularyChanged;
        this.lifetime.Cancel();
        this.audioManager?.Stop();
        this.IsAudioPlaying = false;
        activityTimer.PauseAndStopOwnedSession(this.timerLease);
        this.timerLease = null;

        if (this.resource is not null && this.OwnerStillActive())
            await this.RecordActivity(this.owner, $"Reading session: {this.resource.Title}");
    }

    bool OwnerStillActive()
        => !String.IsNullOrWhiteSpace(this.owner) && this.owner == preferences.Get("active_profile_id", String.Empty);

    async Task RecordActivity(string activityOwner, string input)
    {
        var saved = await activityRepo.SaveAsync(new UserActivity
        {
            Activity = Activity.Reading.ToString(),
            Input = input,
            Accuracy = 100,
            Fluency = 100,
            UserProfileId = activityOwner,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        if (saved < 0)
            logger.LogError("Reading could not save a UserActivity row.");
    }

    public void Dispose()
    {
        if (!this.disposed)
        {
            // left by the shell's back button: the session is still recorded
            _ = this.Leave();
        }

        var manager = this.audioManager;
        this.audioManager = null;
        if (manager is not null)
        {
            manager.SentenceChanged -= this.OnSentenceChanged;
            manager.ProgressUpdated -= this.OnProgressUpdated;
            manager.PlaybackEnded -= this.OnPlaybackEnded;
            manager.Dispose();
        }
        this.lifetime.Dispose();
    }
}
