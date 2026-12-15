using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Services.Plans;
using SentenceStudio.Services.Speech;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Activities.Language;

/// <summary>One phrase in the How Do You Say history.</summary>
public partial class HowDoYouSayHistoryItem(StreamHistory entry, string createdText) : ObservableObject
{
    [ObservableProperty] public partial StreamHistory Entry { get; set; } = entry;
    public string Phrase => this.Entry.Phrase ?? "";
    public string CreatedText { get; } = createdText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayIcon))]
    public partial bool IsPlaying { get; set; }

    [ObservableProperty] public partial bool IsRestoring { get; set; }

    public string PlayIcon => this.IsPlaying ? "pause" : "play";
}

/// <summary>
/// The original How Do You Say page: type a phrase in the target language and hear it in a chosen voice. Clips are
/// kept in the learner's StreamHistory (synthesized once, then played from the cache) and listed for replay.
/// </summary>
[ShellMap<HowDoYouSayPage>("HowDoYouSay")]
public partial class HowDoYouSayViewModel(
    ElevenLabsSpeechService speechService,
    StreamHistoryRepository historyRepo,
    UserProfileRepository profileRepo,
    SpeechVoicePreferences voicePrefs,
    IVoiceDiscoveryService voiceDiscovery,
    IFileSystemService fileSystem,
    IConnectivityService connectivity,
    IPlanDateContext learnerClock,
    IAudioPlayerFactory audioPlayerFactory,
    INavigator navigator,
    IToaster toaster,
    ILogger<HowDoYouSayViewModel> logger
) : ObservableObject, IPageLifecycleAware, IDisposable
{

    // the original page's voice settings
    const float Stability = 0.5f;
    const float SimilarityBoost = 0.75f;
    const float SpeechSpeed = 0.85f;
    const string ClipFilePrefix = "phrase";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSpeak))]
    public partial string Phrase { get; set; } = "";

    [ObservableProperty] public partial string PhraseLabel { get; set; } = "";
    [ObservableProperty] public partial IList<VoiceInfo> Voices { get; set; } = [];
    [ObservableProperty] public partial VoiceInfo? SelectedVoice { get; set; }
    [ObservableProperty] public partial bool HasVoices { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSpeak))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty] public partial bool IsLoadingHistory { get; set; } = true;
    [ObservableProperty] public partial bool HasHistory { get; set; }
    public ObservableCollection<HowDoYouSayHistoryItem> History { get; } = [];

    public bool CanSpeak => !this.IsBusy && !String.IsNullOrWhiteSpace(this.Phrase);

    readonly CancellationTokenSource lifetime = new();
    readonly UiAudioPlayerSession nativeAudio = new();
    UiSpeechClipCache? clipCache;
    CancellationTokenSource? requestCts;
    HowDoYouSayHistoryItem? playing;
    string targetLanguage = "Korean";
    bool started;
    bool disposed;

    UiSpeechClipCache ClipCache => this.clipCache ??= new UiSpeechClipCache(historyRepo, fileSystem, logger);

    Func<string, CancellationToken, Task<Stream>> SynthesizerFor(string text) =>
        (voice, token) => speechService.TextToSpeechAsync(text, voice, Stability, SimilarityBoost, SpeechSpeed, cancellationToken: token);

    public async void OnAppearing()
    {
        if (this.started)
            return;
        this.started = true;

        try
        {
            var profile = await profileRepo.GetAsync();
            this.targetLanguage = profile?.TargetLanguage ?? "Korean";
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No profile for How Do You Say");
        }
        this.PhraseLabel = LocalizationManager.Strings.HowDoYouSay_EnterPhraseFormat(this.targetLanguage);
        await Task.WhenAll(this.LoadVoices(), this.LoadHistory());
    }

    public void OnDisappearing() { }

    async Task LoadVoices()
    {
        try
        {
            var voices = await voiceDiscovery.GetVoicesForLanguageAsync(this.targetLanguage);
            this.Voices = voices ?? [];
            var preferred = voicePrefs.GetVoiceForLanguage(this.targetLanguage);
            this.SelectedVoice = this.Voices.FirstOrDefault(x => x.VoiceId == preferred) ?? this.Voices.FirstOrDefault();
            this.HasVoices = this.Voices.Count > 0;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load voices");
        }
    }

    async Task LoadHistory()
    {
        this.IsLoadingHistory = true;
        try
        {
            var items = await historyRepo.GetAllStreamHistoryAsync();
            this.History.Clear();
            var ordered = (items ?? []).OrderByDescending(x => x.CreatedAt);
            foreach (var item in ordered)
                this.History.Add(this.ToItem(item));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load history");
        }
        finally
        {
            this.HasHistory = this.History.Count > 0;
            this.IsLoadingHistory = false;
        }
    }

    HowDoYouSayHistoryItem ToItem(StreamHistory entry)
    {
        // stored in UTC, shown in the learner's time zone
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(entry.CreatedAt, DateTimeKind.Utc), learnerClock.TimeZone);
        return new HowDoYouSayHistoryItem(entry, local.ToString("g", CultureInfo.CurrentUICulture));
    }

    partial void OnSelectedVoiceChanged(VoiceInfo? value)
    {
        if (this.started && value is not null && !String.IsNullOrEmpty(value.VoiceId))
            voicePrefs.SetVoiceForLanguage(this.targetLanguage, value.VoiceId);
    }

    string VoiceId => this.SelectedVoice?.VoiceId ?? voicePrefs.GetVoiceForLanguage(this.targetLanguage);

    [RelayCommand]
    async Task Speak()
    {
        if (this.disposed || String.IsNullOrWhiteSpace(this.Phrase) || this.IsBusy)
            return;

        this.IsBusy = true;
        CancellationToken token = default;
        var playbackStarted = false;
        try
        {
            var voiceId = this.VoiceId;
            if (String.IsNullOrEmpty(voiceId) && speechService.CanSynthesizeToStream)
            {
                _ = toaster.WarningAsync(LocalizationManager.Strings.NativeHowDoYouSay_SelectVoice);
                return;
            }

            var text = this.Phrase.Trim();
            token = this.BeginRequest();

            // the device's own voice returns no audio: it just speaks, with nothing to keep
            if (!speechService.CanSynthesizeToStream)
            {
                playbackStarted = true;
                this.Phrase = "";
                await speechService.SpeakAsync(text, voiceId, SpeechSpeed, token);
                return;
            }

            // the learner's cached clip of this phrase in this voice plays without a new synthesis or history row
            var clip = await this.ClipCache.GetOrCreateAsync(text, voiceId, connectivity.IsInternetAvailable, ClipFilePrefix, this.SynthesizerFor(text), token);
            if (this.disposed || token.IsCancellationRequested)
                return;
            if (clip.Status == UiSpeechClipStatus.Offline)
            {
                _ = toaster.WarningAsync(LocalizationManager.Strings.OfflineAudioUnavailable);
                return;
            }
            if (clip.Status == UiSpeechClipStatus.Failed)
            {
                _ = toaster.DangerAsync(LocalizationManager.Strings.NativeHowDoYouSay_GenerateFailed);
                return;
            }

            playbackStarted = true;
            this.nativeAudio.CreatePlayer(audioPlayerFactory, new MemoryStream(clip.Audio!)).Play();

            HowDoYouSayHistoryItem? item = null;
            if (clip.Entry is { } stored)
            {
                item = this.History.FirstOrDefault(x => x.Entry.Id == stored.Id);
                if (item is null)
                {
                    item = this.ToItem(stored);
                    this.History.Insert(0, item);
                }
                else
                {
                    item.Entry = stored;
                }
                this.HasHistory = true;
            }
            this.SetPlaying(item);

            this.Phrase = "";
            _ = toaster.SuccessAsync(LocalizationManager.Strings.NativeHowDoYouSay_Generated);
        }
        catch (OperationCanceledException) when (this.disposed || token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!this.disposed && !token.IsCancellationRequested)
            {
                this.nativeAudio.Stop();
                logger.LogError(ex, "Failed to generate speech");
                _ = toaster.DangerAsync((playbackStarted ? LocalizationManager.Strings.NativeHowDoYouSay_PlaybackError : LocalizationManager.Strings.NativeHowDoYouSay_GenerateFailed));
            }
        }
        finally
        {
            this.IsBusy = false;
        }
    }

    [RelayCommand]
    async Task PlayHistoryItem(HowDoYouSayHistoryItem item)
    {
        if (this.disposed)
            return;

        CancellationToken token = default;
        try
        {
            if (this.playing == item && item.IsPlaying)
            {
                await this.StopAudio();
                return;
            }

            token = this.BeginRequest();
            var owned = await historyRepo.GetStreamHistoryAsync(item.Entry.Id);
            if (owned is null)
            {
                await this.LoadHistory();
                _ = toaster.WarningAsync(LocalizationManager.Strings.HowDoYouSay_AudioUnavailable);
                return;
            }

            if (!speechService.CanSynthesizeToStream)
            {
                this.SetPlaying(item);
                await speechService.SpeakAsync(owned.Phrase ?? "", owned.VoiceId ?? this.VoiceId, SpeechSpeed, token);
                this.SetPlaying(null);
                return;
            }

            // a clip made on another device (or before a reinstall) is synthesized again in the entry's own voice
            item.IsRestoring = UiSpeechClipCache.ResolveEntry(fileSystem.AppDataDirectory, owned) is null;
            UiSpeechClip clip;
            try
            {
                clip = await this.ClipCache.GetForEntryAsync(owned, this.VoiceId, connectivity.IsInternetAvailable, ClipFilePrefix, this.SynthesizerFor(owned.Phrase ?? ""), token);
            }
            finally
            {
                item.IsRestoring = false;
            }
            if (this.disposed || token.IsCancellationRequested)
                return;
            if (clip.Status == UiSpeechClipStatus.Offline)
            {
                _ = toaster.WarningAsync(LocalizationManager.Strings.OfflineAudioUnavailable);
                return;
            }
            if (clip.Status == UiSpeechClipStatus.Failed)
            {
                _ = toaster.WarningAsync(LocalizationManager.Strings.NativeHowDoYouSay_FileNotFound);
                return;
            }

            var player = this.nativeAudio.CreatePlayer(audioPlayerFactory, new MemoryStream(clip.Audio!));
            player.PlaybackEnded += (_, _) => this.OnEnded(player, item);
            player.Play();
            item.Entry = clip.Entry ?? owned;
            this.SetPlaying(item);
        }
        catch (OperationCanceledException) when (this.disposed || token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!this.disposed && !token.IsCancellationRequested)
            {
                this.nativeAudio.Stop();
                logger.LogError(ex, "Failed to play audio");
                _ = toaster.DangerAsync(LocalizationManager.Strings.NativeHowDoYouSay_PlaybackError);
            }
        }
    }

    void OnEnded(IUiAudioPlayer player, HowDoYouSayHistoryItem item)
    {
        if (ReferenceEquals(player, this.nativeAudio.Player) && this.playing == item)
            item.IsPlaying = false;
    }

    [RelayCommand]
    async Task DeleteHistoryItem(HowDoYouSayHistoryItem item)
    {
        try
        {
            if (this.playing == item)
                await this.StopAudio();

            var owned = await historyRepo.GetStreamHistoryAsync(item.Entry.Id);
            if (owned is null)
            {
                await this.LoadHistory();
                throw new InvalidOperationException("History item is unavailable for the active user.");
            }

            var deleted = await historyRepo.DeleteStreamHistoryAsync(owned);
            if (deleted <= 0)
                throw new InvalidOperationException($"History item {item.Entry.Id} was not deleted from storage.");

            // the audio file stays: another cached entry may point at the same clip
            this.History.Remove(item);
            this.HasHistory = this.History.Count > 0;
            _ = toaster.SuccessAsync(LocalizationManager.Strings.Deleted);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to delete history item");
            _ = toaster.DangerAsync(LocalizationManager.Strings.NativeHowDoYouSay_DeleteFailed);
        }
    }

    [RelayCommand]
    Task GoBack() => navigator.GoBack();

    void SetPlaying(HowDoYouSayHistoryItem? item)
    {
        if (this.playing is not null)
            this.playing.IsPlaying = false;
        this.playing = item;
        if (item is not null)
            item.IsPlaying = true;
    }

    CancellationToken BeginRequest()
    {
        this.CancelRequest();
        this.nativeAudio.Stop();
        this.SetPlaying(null);
        this.requestCts = CancellationTokenSource.CreateLinkedTokenSource(this.lifetime.Token);
        return this.requestCts.Token;
    }

    void CancelRequest()
    {
        var request = this.requestCts;
        this.requestCts = null;
        request?.Cancel();
        request?.Dispose();
    }

    async Task StopAudio()
    {
        this.CancelRequest();
        this.SetPlaying(null);
        await UiSpeechPlayback.StopAsync(speechService, this.nativeAudio);
    }

    public void Dispose()
    {
        if (this.disposed)
            return;
        this.disposed = true;
        this.lifetime.Cancel();
        this.CancelRequest();
        this.nativeAudio.Dispose();
        if (!speechService.CanSynthesizeToStream)
            _ = speechService.StopAsync();
        this.lifetime.Dispose();
    }
}
