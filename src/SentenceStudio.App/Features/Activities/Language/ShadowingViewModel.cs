using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Services.Timer;
using SentenceStudio.Settings;
using Shiny;
using Shiny.Speech;

namespace SentenceStudio.Features.Activities.Language;

/// <summary>
/// The original Shadowing page: one sentence at a time, its audio at normal or slow speed with a waveform to seek in,
/// then the learner says it back (speech to text) and sees how close it was.
/// </summary>
[ShellMap<ShadowingPage>("Shadowing")]
public partial class ShadowingViewModel(
    ShadowingService shadowingService,
    ElevenLabsSpeechService speechService,
    SpeechVoicePreferences voicePreferences,
    UserProfileRepository profileRepo,
    IConnectivityService connectivity,
    IAudioPlayerFactory audioPlayerFactory,
    ISpeechToTextService speechToText,
    ISettingsService settings,
    IActivityTimerService activityTimer,
    INavigator navigator,
    ILogger<ShadowingViewModel> logger
) : ObservableObject, IPageLifecycleAware, IQueryAttributable, IDisposable
{
    static string T(string key) => LocalizationManager.Instance[key];

    const string AudioOfflineKey = "OfflineAudioUnavailable";
    const string AudioFailedKey = "NativeShadowing_AudioFailed";
    const float SlowSpeed = 0.6f;

    [ShellProperty(required: false)] public string? ResourceId { get; set; }
    [ShellProperty(required: false)] public string? SkillId { get; set; }
    [ShellProperty(required: false)] public bool FromPlan { get; set; }
    [ShellProperty(required: false)] public int? TargetMinutes { get; set; }
    [ShellProperty(required: false)] public string? PlanItemId { get; set; }

    /// <summary>Loading, AiNotConfigured, Content or Empty.</summary>
    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial bool ShowTimer { get; set; }
    [ObservableProperty] public partial int TimerMinutes { get; set; } = 15;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNativeText), nameof(HasNotes), nameof(ShowNativeText))]
    public partial ShadowingSentence? CurrentSentence { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNativeText), nameof(TranslationToggleText))]
    public partial bool ShowTranslation { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Counter), nameof(CanGoBack), nameof(CanGoNext))]
    public partial int CurrentIndex { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Counter), nameof(CanGoNext))]
    public partial int SentenceCount { get; set; }

    /// <summary>The Slow / Normal segment: 0 slow, 1 normal.</summary>
    [ObservableProperty] public partial int SpeedIndex { get; set; } = 1;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPlay))]
    public partial bool IsBuffering { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayIcon))]
    public partial bool IsAudioPlaying { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWaveform))]
    public partial float[]? WaveformData { get; set; }
    [ObservableProperty] public partial TimeSpan AudioDuration { get; set; }
    [ObservableProperty] public partial double PlaybackPosition { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAudioIssue))]
    public partial string? AudioIssue { get; set; }

    // say it back
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordIcon), nameof(CanRecord))]
    public partial bool IsListening { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAttempt))]
    public partial string? Heard { get; set; }
    [ObservableProperty] public partial int MatchPercent { get; set; }
    [ObservableProperty] public partial Color MatchColor { get; set; } = Colors.Gray;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRecordIssue))]
    public partial string? RecordIssue { get; set; }

    public bool HasNativeText => !String.IsNullOrEmpty(this.CurrentSentence?.NativeLanguageText);
    public bool ShowNativeText => this.ShowTranslation && this.HasNativeText;
    public bool HasNotes => !String.IsNullOrEmpty(this.CurrentSentence?.PronunciationNotes);
    public string TranslationToggleText => $"{(this.ShowTranslation ? LocalizationManager.Strings.Shadowing_HideTranslation : LocalizationManager.Strings.Shadowing_ShowTranslation)} {LocalizationManager.Strings.Shadowing_Translation}";
    public string Counter => $"{this.CurrentIndex + 1} / {this.SentenceCount}";
    public bool CanGoBack => this.CurrentIndex > 0;
    public bool CanGoNext => this.CurrentIndex < this.SentenceCount - 1;
    public bool IsSlow => this.SpeedIndex == 0;
    public bool HasRecordIssue => this.RecordIssue != null;
    public bool CanPlay => !this.IsBuffering;
    public string PlayIcon => this.IsAudioPlaying ? "pause" : "play";
    public bool HasAudioIssue => this.AudioIssue != null;
    public bool HasAttempt => this.Heard != null;
    public bool HasWaveform => this.WaveformData != null;
    public bool CanRecord => speechToText.IsSupported;
    public string RecordIcon => this.IsListening ? "stop" : "microphone";

    List<ShadowingSentence> sentences = [];
    ActivityTimerLease? timerLease;
    IDispatcher? dispatcher;
    IDispatcherTimer? playbackTimer;
    IUiAudioPlayer? player;
    byte[]? clip;
    int clipIndex = -1;
    int audioVersion;
    string voiceId = "";
    string targetLanguage = "Korean";
    bool started;
    bool disposed;
    readonly CancellationTokenSource lifetime = new();
    CancellationTokenSource? listening;

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        this.ResourceId = QueryArgs.Text(query, nameof(this.ResourceId)) ?? this.ResourceId;
        this.SkillId = QueryArgs.Text(query, nameof(this.SkillId)) ?? this.SkillId;
        this.FromPlan = QueryArgs.Bool(query, nameof(this.FromPlan)) ?? this.FromPlan;
        this.TargetMinutes = QueryArgs.Int(query, nameof(this.TargetMinutes)) ?? this.TargetMinutes;
        this.PlanItemId = QueryArgs.Text(query, nameof(this.PlanItemId)) ?? this.PlanItemId;
    }

    public async void OnAppearing()
    {
        if (this.started)
            return;
        this.started = true;
        this.dispatcher = Dispatcher.GetForCurrentThread();

        this.timerLease = activityTimer.StartSession("Shadowing", this.PlanItemId, this.ResourceId, this.SkillId);
        this.ShowTimer = this.FromPlan;
        this.TimerMinutes = this.TargetMinutes ?? 15;

        try
        {
            var profile = await profileRepo.GetAsync();
            this.targetLanguage = profile?.TargetLanguage ?? "Korean";
            this.voiceId = voicePreferences.GetVoiceForLanguage(this.targetLanguage);
            await this.LoadSentences();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to initialize shadowing");
            this.State = "Empty";
        }
    }

    public void OnDisappearing()
    {
        this.StopAudio();
        this.listening?.Cancel();
    }

    async Task LoadSentences()
    {
        if (String.IsNullOrEmpty(this.ResourceId))
        {
            this.State = "Empty";
            return;
        }

        this.State = "Loading";
        try
        {
            this.sentences = await shadowingService.GetOrGenerateSentencesAsync(this.ResourceId, 10, this.SkillId ?? "") ?? [];
        }
        catch (AiNotConfiguredException)
        {
            this.State = "AiNotConfigured";
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load sentences");
            this.sentences = [];
        }

        if (this.sentences.Count == 0)
        {
            // sentences come from the transcript when there is one, else from the AI: without a key that is the reason
            await settings.EnsureLoaded();
            this.State = settings.Current.HasAi ? "Empty" : "AiNotConfigured";
            return;
        }

        this.SentenceCount = this.sentences.Count;
        this.State = "Content";
        await this.ShowSentence(0);
    }

    async Task ShowSentence(int index)
    {
        this.StopAudio();
        this.CurrentIndex = index;
        this.CurrentSentence = this.sentences[index];
        this.ShowTranslation = false;
        this.PlaybackPosition = 0;
        this.WaveformData = null;
        this.Heard = null;
        this.RecordIssue = null;
        await this.PrepareAudio();
    }

    /// <summary>Synthesizes (or reuses) the current sentence's clip and loads a player for it.</summary>
    async Task PrepareAudio()
    {
        var text = this.CurrentSentence?.TargetLanguageText;
        if (this.disposed || String.IsNullOrEmpty(text))
            return;

        var version = ++this.audioVersion;
        var index = this.CurrentIndex;
        this.IsBuffering = true;
        this.AudioIssue = null;
        try
        {
            // the device's own voice cannot return audio: it speaks on Play instead, with no waveform
            if (!speechService.CanSynthesizeToStream)
                return;

            var (audio, issueKey) = await this.GetClip(index, text);
            if (this.disposed || version != this.audioVersion)
                return;

            if (audio is null)
            {
                this.AudioIssue = T(issueKey ?? AudioFailedKey);
                return;
            }

            this.StopAudio();
            var created = audioPlayerFactory.CreatePlayer(new MemoryStream(audio));
            if (created is null)
            {
                this.AudioIssue = T(AudioFailedKey);
                return;
            }

            this.player = created;
            created.PlaybackEnded += (_, _) => this.OnUi(() =>
            {
                if (ReferenceEquals(created, this.player))
                {
                    this.IsAudioPlaying = false;
                    this.PlaybackPosition = 1;
                    this.StopPlaybackTimer();
                }
            });
            this.AudioDuration = TimeSpan.FromSeconds(created.Duration);
            this.WaveformData = PlaceholderWaveform();
            this.PlaybackPosition = 0;
        }
        catch (OperationCanceledException) when (this.disposed)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to generate audio");
            this.WaveformData = null;
            if (version == this.audioVersion)
                this.AudioIssue = T(AudioFailedKey);
        }
        finally
        {
            if (version == this.audioVersion)
                this.IsBuffering = false;
        }
    }

    async Task<(byte[]? Audio, string? IssueKey)> GetClip(int index, string text)
    {
        if (this.clip is { Length: > 0 } cached && this.clipIndex == index)
            return (cached, null);
        if (!connectivity.IsInternetAvailable)
            return (null, AudioOfflineKey);

        var vid = String.IsNullOrEmpty(this.voiceId) ? "echo" : this.voiceId;
        await using var stream = await speechService.TextToSpeechAsync(text, vid, speed: 1.0f, cancellationToken: this.lifetime.Token);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, this.lifetime.Token);
        if (buffer.Length == 0)
        {
            logger.LogWarning("Shadowing speech synthesis returned no audio.");
            return (null, AudioFailedKey);
        }

        var audio = buffer.ToArray();
        if (index == this.CurrentIndex)
        {
            this.clip = audio;
            this.clipIndex = index;
        }
        return (audio, null);
    }

    static float[] PlaceholderWaveform()
    {
        var rng = new Random(42);
        var data = new float[200];
        for (var i = 0; i < data.Length; i++)
            data[i] = (float)(0.3 + rng.NextDouble() * 0.7);
        return data;
    }

    [RelayCommand]
    async Task TogglePlayback()
    {
        var text = this.CurrentSentence?.TargetLanguageText;
        if (String.IsNullOrEmpty(text))
            return;

        if (!speechService.CanSynthesizeToStream)
        {
            await this.SpeakWithDevice(text);
            return;
        }

        if (this.player is null)
        {
            await this.PrepareAudio();
            if (this.player is null)
                return;
            this.PlayNative(this.player);
            return;
        }

        if (this.IsAudioPlaying)
        {
            this.player.Pause();
            this.IsAudioPlaying = false;
            this.StopPlaybackTimer();
        }
        else
        {
            if (this.player.CurrentPosition >= this.player.Duration - 0.1)
                this.player.Seek(0);
            this.PlayNative(this.player);
        }
    }

    async Task SpeakWithDevice(string text)
    {
        if (this.IsAudioPlaying)
        {
            await speechService.StopAsync();
            this.IsAudioPlaying = false;
            return;
        }

        this.IsAudioPlaying = true;
        try
        {
            await speechService.SpeakAsync(text, this.voiceId, this.IsSlow ? SlowSpeed : 1.0f, this.lifetime.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Device speech failed");
            this.AudioIssue = T(AudioFailedKey);
        }
        finally
        {
            this.IsAudioPlaying = false;
        }
    }

    void PlayNative(IUiAudioPlayer audioPlayer)
    {
        if (!audioPlayer.TrySetPlaybackRate(this.IsSlow ? SlowSpeed : 1.0) && this.IsSlow)
            logger.LogWarning("This audio player cannot change speed; playing at normal speed.");
        audioPlayer.Play();
        this.IsAudioPlaying = true;
        this.StartPlaybackTimer();
    }

    partial void OnSpeedIndexChanged(int value)
    {
        if (this.State == "Content")
            _ = this.ChangeSpeed();
    }

    async Task ChangeSpeed()
    {
        this.StopAudio();
        await this.PrepareAudio();
        if (this.player is not null)
            this.PlayNative(this.player);
    }

    [RelayCommand]
    void Seek(double position)
    {
        if (this.disposed || this.IsBuffering || this.player is null || !double.IsFinite(position))
            return;

        var duration = this.player.Duration;
        if (duration <= 0)
            return;

        position = Math.Clamp(position, 0, 1);
        this.player.Seek(position * duration);
        this.PlaybackPosition = position;
    }

    [RelayCommand]
    Task Next() => this.CanGoNext ? this.ShowSentence(this.CurrentIndex + 1) : Task.CompletedTask;

    [RelayCommand]
    Task Previous() => this.CanGoBack ? this.ShowSentence(this.CurrentIndex - 1) : Task.CompletedTask;

    [RelayCommand]
    void ToggleTranslation() => this.ShowTranslation = !this.ShowTranslation;

    /// <summary>Listens for the learner saying the sentence back, then scores how close it was. Started only by a tap.</summary>
    [RelayCommand]
    async Task Record()
    {
        if (this.IsListening)
        {
            this.listening?.Cancel();
            return;
        }

        var target = this.CurrentSentence?.TargetLanguageText;
        if (String.IsNullOrEmpty(target))
            return;

        this.StopAudio();
        this.RecordIssue = null;
        var access = await speechToText.RequestAccess();
        if (access != AccessState.Available)
        {
            this.RecordIssue = "Microphone or speech recognition access is not available.";
            return;
        }

        this.listening = CancellationTokenSource.CreateLinkedTokenSource(this.lifetime.Token);
        this.IsListening = true;
        try
        {
            var heard = await speechToText.ListenUntilSilence(
                new SpeechRecognitionOptions
                {
                    Culture = CultureFor(this.targetLanguage),
                    SilenceTimeout = TimeSpan.FromSeconds(2)
                },
                this.listening.Token
            );
            this.ShowAttempt(target, heard ?? "");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Shadowing speech recognition failed");
            this.RecordIssue = ex.Message;
        }
        finally
        {
            this.IsListening = false;
            this.listening?.Dispose();
            this.listening = null;
        }
    }

    void ShowAttempt(string target, string heard)
    {
        var percent = (int)Math.Round(Similarity(target, heard) * 100);
        this.MatchPercent = percent;
        this.MatchColor = ScoreColors.For(percent);
        this.Heard = heard;
    }

    /// <summary>1 - edit distance over length, ignoring spaces and punctuation.</summary>
    static double Similarity(string expected, string actual)
    {
        var a = Normalize(expected);
        var b = Normalize(actual);
        if (a.Length == 0 && b.Length == 0)
            return 1;

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
            previous[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return 1.0 - (double)previous[b.Length] / Math.Max(a.Length, b.Length);
    }

    static string Normalize(string text) => new(text.Where(Char.IsLetterOrDigit).Select(Char.ToLowerInvariant).ToArray());

    static CultureInfo CultureFor(string language) => language.ToLowerInvariant() switch
    {
        "korean" => CultureInfo.GetCultureInfo("ko-KR"),
        "japanese" => CultureInfo.GetCultureInfo("ja-JP"),
        "chinese" => CultureInfo.GetCultureInfo("zh-CN"),
        "spanish" => CultureInfo.GetCultureInfo("es-ES"),
        "french" => CultureInfo.GetCultureInfo("fr-FR"),
        "german" => CultureInfo.GetCultureInfo("de-DE"),
        "italian" => CultureInfo.GetCultureInfo("it-IT"),
        "portuguese" => CultureInfo.GetCultureInfo("pt-BR"),
        "english" => CultureInfo.GetCultureInfo("en-US"),
        _ => CultureInfo.CurrentUICulture
    };

    void StartPlaybackTimer()
    {
        this.StopPlaybackTimer();
        if (this.dispatcher is null)
            return;

        this.playbackTimer = this.dispatcher.CreateTimer();
        this.playbackTimer.Interval = TimeSpan.FromMilliseconds(100);
        this.playbackTimer.Tick += (_, _) => this.OnPlaybackTick();
        this.playbackTimer.Start();
    }

    void OnPlaybackTick()
    {
        var current = this.player;
        if (this.disposed || !this.IsAudioPlaying || current is null)
            return;

        try
        {
            var duration = current.Duration;
            if (duration > 0)
            {
                var position = current.CurrentPosition;
                this.PlaybackPosition = position / duration;
                if (position >= duration - 0.05)
                {
                    this.IsAudioPlaying = false;
                    this.PlaybackPosition = 1;
                    this.StopPlaybackTimer();
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // the player went away between ticks
        }
    }

    void StopPlaybackTimer()
    {
        this.playbackTimer?.Stop();
        this.playbackTimer = null;
    }

    void StopAudio()
    {
        this.StopPlaybackTimer();
        var current = this.player;
        this.player = null;
        current?.Stop();
        current?.Dispose();
        this.IsAudioPlaying = false;
    }

    void OnUi(Action action)
    {
        if (this.dispatcher is null)
            action();
        else
            this.dispatcher.Dispatch(action);
    }

    [RelayCommand]
    Task GoBack()
    {
        activityTimer.PauseAndStopOwnedSession(this.timerLease);
        this.timerLease = null;
        return navigator.GoBack();
    }

    public void Dispose()
    {
        if (this.disposed)
            return;
        this.disposed = true;
        this.lifetime.Cancel();
        activityTimer.PauseAndStopOwnedSession(this.timerLease);
        this.timerLease = null;
        this.StopAudio();
        this.lifetime.Dispose();
    }
}
