using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Features.Shared.Resources;
using Shiny.Maui.Controls;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Channels;

/// <summary>A monitored channel in the list; flipping <see cref="IsActive"/> pauses or resumes its monitoring.</summary>
public partial class ChannelRow(MonitoredChannel channel, Func<ChannelRow, bool, Task> toggle) : ObservableObject
{

    public MonitoredChannel Channel { get; } = channel;
    public string Name => this.Channel.ChannelName ?? this.Channel.ChannelHandle ?? "Unnamed Channel";
    public string Subtitle => String.Join(" • ", new[] { this.Channel.ChannelHandle, this.Channel.Language }.Where(x => !String.IsNullOrEmpty(x)));
    public string LastChecked => $"{LocalizationManager.Strings.Import_LastChecked} {this.Channel.LastCheckedAt?.ToLocalTime().ToString("g") ?? LocalizationManager.Strings.Import_Never}";

    public bool IsActive
    {
        get => this.Channel.IsActive;
        set
        {
            if (value != this.Channel.IsActive)
                _ = toggle(this, value);
        }
    }

    public void Refresh() => this.OnPropertyChanged(nameof(this.IsActive));
}

/// <summary>A video import in the history list; follows the import's status as the pipeline moves it on.</summary>
public partial class ImportHistoryRow : ObservableObject
{

    public ImportHistoryRow(VideoImport import, string channelName)
    {
        this.Import = import;
        this.ChannelName = channelName;
        import.PropertyChanged += this.OnImportChanged;
    }

    public VideoImport Import { get; }
    public string ChannelName { get; }
    public string Title => this.Import.VideoTitle ?? "Untitled";
    public string Created => this.Import.CreatedAt.ToLocalTime().ToString("d");
    public bool IsFailed => this.Import.Status == VideoImportStatus.Failed;
    public bool IsClickable => this.Import.Status == VideoImportStatus.Completed && !String.IsNullOrEmpty(this.Import.LearningResourceId);
    public bool IsStuck => !this.IsFailed && this.Import.Status != VideoImportStatus.Completed && this.Import.CreatedAt < DateTime.UtcNow.AddMinutes(-10);
    public bool CanRetry => this.IsFailed || this.IsStuck;
    public bool IsWorking => this.Import.Status >= VideoImportStatus.FetchingTranscript && this.Import.Status < VideoImportStatus.Completed;

    [ObservableProperty] public partial bool IsRetrying { get; set; }

    public string StatusText => this.Import.Status switch
    {
        VideoImportStatus.Pending => LocalizationManager.Strings.Import_Pending,
        VideoImportStatus.FetchingTranscript => LocalizationManager.Strings.Import_Fetching,
        VideoImportStatus.CleaningTranscript => LocalizationManager.Strings.Import_Cleaning,
        VideoImportStatus.GeneratingVocabulary => LocalizationManager.Strings.Import_Generating,
        VideoImportStatus.SavingResource => LocalizationManager.Strings.Import_Saving,
        VideoImportStatus.Completed => LocalizationManager.Strings.Import_Completed,
        VideoImportStatus.Failed => LocalizationManager.Strings.Import_Failed,
        _ => LocalizationManager.Strings.Vocabulary_Unknown
    };

    public PillType StatusType => this.Import.Status switch
    {
        VideoImportStatus.Pending => PillType.Warning,
        VideoImportStatus.Completed => PillType.Success,
        VideoImportStatus.Failed => PillType.Critical,
        _ => PillType.Info
    };

    void OnImportChanged(object? sender, PropertyChangedEventArgs e) => this.OnPropertyChanged(String.Empty);
}

/// <summary>
/// The original MediaImport page (YouTube import): the monitored channels, a single video's transcript turned into a
/// resource, and the import history. Opening the page (and Refresh) runs a channel polling pass
/// (<see cref="ChannelPollingService.PollOnceAsync"/>) - there is no server worker any more.
/// </summary>
[ShellMap<MediaImportPage>("MediaImport")]
public partial class MediaImportViewModel(
    IYouTubeImportService importSvc,
    TranscriptFormattingService formattingSvc,
    LearningResourceRepository resourceRepo,
    UserProfileRepository profileRepo,
    ChannelMonitorService channelMonitor,
    VideoImportPipelineService pipeline,
    ChannelPollingService polling,
    VideoSubtitleService subtitles,
    IPreferencesService preferences,
    INavigator navigator,
    IToaster toaster,
    ILogger<MediaImportViewModel> logger
) : ObservableObject, IPageLifecycleAware, IDisposable
{
    const int ImportsPageSize = 50;

    public ObservableCollection<ChannelRow> Channels { get; } = [];
    public ObservableCollection<ImportHistoryRow> DisplayedImports { get; } = [];
    public ObservableCollection<TranscriptTrack> Transcripts { get; } = [];

    // "Channels", "SingleVideo", "History"
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentTab))]
    public partial int TabIndex { get; set; }
    public string CurrentTab => this.TabIndex switch { 1 => "SingleVideo", 2 => "History", _ => "Channels" };

    [ObservableProperty] public partial string ChannelsState { get; set; } = "Loading";
    [ObservableProperty] public partial string HistoryState { get; set; } = "Loading";
    [ObservableProperty] public partial string ShowingText { get; set; } = "";
    [ObservableProperty] public partial bool CanShowMore { get; set; }
    [ObservableProperty] public partial bool IsPolling { get; set; }

    // single video
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FetchTranscriptsCommand))]
    public partial string VideoUrl { get; set; } = "";

    [ObservableProperty] public partial string TranscriptText { get; set; } = "";
    [ObservableProperty] public partial string ErrorMessage { get; set; } = "";
    [ObservableProperty] public partial bool IsLoadingTranscript { get; set; }
    [ObservableProperty] public partial bool HasTranscripts { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSingleTranscript))]
    public partial bool HasManyTranscripts { get; set; }
    public bool HasSingleTranscript => !this.HasManyTranscripts;
    [ObservableProperty] public partial string SingleTranscriptText { get; set; } = "";
    [ObservableProperty] public partial bool HasTranscriptText { get; set; }
    [ObservableProperty] public partial string SavedResourceId { get; set; } = "";
    [ObservableProperty] public partial TranscriptTrack? SelectedTrack { get; set; }

    public bool HasError => !String.IsNullOrEmpty(this.ErrorMessage);
    public bool HasSavedResource => !String.IsNullOrEmpty(this.SavedResourceId);

    List<VideoImport> imports = [];
    int importsDisplayCount = ImportsPageSize;
    string preferredLanguage = "ko";
    string? videoTitle;
    bool initialized;
    bool isPollingImports;
    bool suppressTrackChange;
    IDispatcherTimer? pollTimer;

    string UserId => preferences.Get(UserProfileRepository.ActiveProfileIdKey, String.Empty);

    partial void OnErrorMessageChanged(string value) => this.OnPropertyChanged(nameof(this.HasError));
    partial void OnSavedResourceIdChanged(string value) => this.OnPropertyChanged(nameof(this.HasSavedResource));
    partial void OnTranscriptTextChanged(string value) => this.HasTranscriptText = !String.IsNullOrEmpty(value);
    partial void OnTabIndexChanged(int value) => this.ErrorMessage = "";

    public async void OnAppearing()
    {
        this.StartPolling();
        if (!this.initialized)
        {
            this.initialized = true;
            await this.Initialize();
        }
        else
        {
            await Task.WhenAll(this.LoadChannels(), this.LoadImports());
        }

        // the channel monitor's pass: import new uploads of channels that are due, fail stuck imports
        _ = this.RunPollingPass(announce: false);
    }

    public void OnDisappearing() => this.pollTimer?.Stop();

    public void Dispose() => this.pollTimer?.Stop();

    async Task Initialize()
    {
        try
        {
            var profile = await profileRepo.GetAsync();
            var lang = profile?.TargetLanguage ?? "Korean";
            this.preferredLanguage = lang.ToLowerInvariant() switch
            {
                "korean" => "ko",
                "japanese" => "ja",
                "chinese" => "zh",
                "spanish" => "es",
                "french" => "fr",
                "german" => "de",
                _ => lang[..Math.Min(2, lang.Length)].ToLowerInvariant()
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The profile's language could not be read; imports keep their default language.");
        }

        await Task.WhenAll(this.LoadChannels(), this.LoadImports());

        // clean up stale imports (stuck in progress for >10 min) so they show retry buttons
        try
        {
            var cleaned = await pipeline.CleanupStaleImportsAsync(this.UserId);
            if (cleaned > 0)
            {
                logger.LogInformation("Cleaned up {Count} stale imports on page load", cleaned);
                await this.LoadImports();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Stale import cleanup failed");
        }
    }

    async Task RunPollingPass(bool announce)
    {
        if (this.IsPolling)
            return;

        this.IsPolling = true;
        try
        {
            var started = await Task.Run(() => polling.PollOnceAsync());
            if (started > 0)
                await Task.WhenAll(this.LoadChannels(), this.LoadImports());
            else if (announce)
                await this.LoadChannels();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Channel polling pass failed");
        }
        finally
        {
            this.IsPolling = false;
        }
    }

    // ============ channels ============

    async Task LoadChannels()
    {
        if (this.Channels.Count == 0)
            this.ChannelsState = "Loading";
        try
        {
            var channels = await channelMonitor.GetAllAsync(this.UserId);
            this.Channels.Clear();
            foreach (var c in channels)
                this.Channels.Add(new ChannelRow(c, this.ToggleChannelActive));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load channels");
            await toaster.DangerAsync("Failed to load channels");
        }
        finally
        {
            this.ChannelsState = this.Channels.Count == 0 ? "Empty" : "Content";
        }
    }

    [RelayCommand]
    Task AddChannel() => navigator.NavigateTo("ChannelDetail");

    [RelayCommand]
    Task EditChannel(ChannelRow row) => navigator.NavigateTo("ChannelDetail", args: [("ChannelId", row.Channel.Id)]);

    async Task ToggleChannelActive(ChannelRow row, bool active)
    {
        var channel = row.Channel;
        try
        {
            channel.IsActive = active;
            await channelMonitor.UpdateAsync(channel);
            await toaster.SuccessAsync(channel.IsActive ? LocalizationManager.Strings.Import_ChannelResumed : LocalizationManager.Strings.Import_ChannelPaused);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to toggle channel active state");
            await toaster.DangerAsync("Failed to update channel");
            channel.IsActive = !active; // revert
        }
        row.Refresh();
    }

    // ============ history ============

    async Task LoadImports()
    {
        if (this.DisplayedImports.Count == 0)
            this.HistoryState = "Loading";
        try
        {
            this.imports = await pipeline.GetImportHistoryAsync(this.UserId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load import history");
            await toaster.DangerAsync("Failed to load import history");
        }
        this.ShowImports();
    }

    void ShowImports()
    {
        this.DisplayedImports.Clear();
        foreach (var import in this.imports.Take(this.importsDisplayCount))
            this.DisplayedImports.Add(new ImportHistoryRow(import, this.GetChannelName(import.MonitoredChannelId)));

        this.ShowingText = LocalizationManager.Strings.Import_ShowingCountFormat(this.DisplayedImports.Count, this.imports.Count);
        this.CanShowMore = this.DisplayedImports.Count < this.imports.Count;
        this.HistoryState = this.imports.Count == 0 ? "Empty" : "Content";
    }

    string GetChannelName(string? monitoredChannelId)
    {
        if (String.IsNullOrEmpty(monitoredChannelId))
            return LocalizationManager.Strings.Import_ManualImport;

        var ch = this.Channels.FirstOrDefault(c => c.Channel.Id == monitoredChannelId)?.Channel;
        return ch?.ChannelName ?? ch?.ChannelHandle ?? "Channel";
    }

    [RelayCommand]
    async Task Refresh()
    {
        await this.RunPollingPass(announce: true);
        await this.LoadImports();
        await toaster.SuccessAsync(LocalizationManager.Strings.Import_ImportsRefreshed);
    }

    [RelayCommand]
    void ShowMoreImports()
    {
        this.importsDisplayCount += ImportsPageSize;
        this.ShowImports();
    }

    [RelayCommand]
    async Task OpenImport(ImportHistoryRow row)
    {
        var import = row.Import;
        if (row.IsClickable)
            await navigator.NavigateToResourceEdit(import.LearningResourceId!);
        else if (row.IsFailed && !String.IsNullOrEmpty(import.ErrorMessage))
            await toaster.DangerAsync(import.ErrorMessage);
    }

    [RelayCommand]
    async Task RetryImport(ImportHistoryRow row)
    {
        var import = row.Import;
        var userId = this.UserId;
        if (String.IsNullOrWhiteSpace(userId))
        {
            await toaster.DangerAsync("Please set up your profile before retrying an import.");
            return;
        }

        row.IsRetrying = true;
        try
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    // handles both failed and stuck imports
                    await pipeline.RetryImportAsync(import.Id, userId);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Retry failed for import {Title}", import.VideoTitle);
                }
            });

            // update local state at once for feedback
            import.Status = VideoImportStatus.Pending;
            import.ErrorMessage = null;
            await toaster.SuccessAsync($"Retrying \"{import.VideoTitle}\"...");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to retry import {Id}", import.Id);
            await toaster.DangerAsync($"Retry failed: {ex.Message}");
        }
        finally
        {
            row.IsRetrying = false;
        }
    }

    // poll every 5 seconds for imports that are in progress
    void StartPolling()
    {
        if (this.pollTimer is null)
        {
            this.pollTimer = Dispatcher.GetForCurrentThread()!.CreateTimer();
            this.pollTimer.Interval = TimeSpan.FromSeconds(5);
            this.pollTimer.Tick += async (_, _) => await this.PollActiveImports();
        }
        this.pollTimer.Start();
    }

    async Task PollActiveImports()
    {
        // prevent overlapping polls
        if (this.isPollingImports)
            return;

        this.isPollingImports = true;
        try
        {
            var active = this.imports.Any(i => i.Status != VideoImportStatus.Completed && i.Status != VideoImportStatus.Failed);
            if (active)
            {
                var updated = await pipeline.GetImportHistoryAsync(this.UserId);
                var byId = updated.ToDictionary(u => u.Id);
                foreach (var import in this.imports.Where(i => byId.ContainsKey(i.Id)))
                {
                    var u = byId[import.Id];
                    import.LearningResourceId = u.LearningResourceId;
                    import.CompletedAt = u.CompletedAt;
                    import.ErrorMessage = u.ErrorMessage;
                    import.Status = u.Status;
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Polling error");
        }
        finally
        {
            this.isPollingImports = false;
        }
    }

    // ============ single video ============

    bool CanFetch() => !String.IsNullOrWhiteSpace(this.VideoUrl);

    [RelayCommand(CanExecute = nameof(CanFetch))]
    async Task FetchTranscripts()
    {
        if (String.IsNullOrWhiteSpace(this.VideoUrl))
            return;

        this.ErrorMessage = "";
        this.Transcripts.Clear();
        this.HasTranscripts = false;
        this.TranscriptText = "";
        this.SavedResourceId = "";

        try
        {
            try
            {
                var meta = await importSvc.GetVideoMetadataAsync(this.VideoUrl);
                this.videoTitle = meta?.Title;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Video metadata unavailable");
                this.videoTitle = null;
            }

            var tracks = await importSvc.GetAvailableTranscriptsAsync(this.VideoUrl) ?? [];
            if (tracks.Count == 0)
            {
                this.ErrorMessage = LocalizationManager.Strings.Import_NoTranscripts;
                return;
            }

            foreach (var t in tracks)
                this.Transcripts.Add(t);
            this.HasTranscripts = true;
            this.HasManyTranscripts = tracks.Count > 1;
            this.SingleTranscriptText = $"Language: {tracks[0].LanguageName}{(tracks[0].IsAutoGenerated ? " (auto-generated)" : "")}";

            // pick the preferred language
            this.suppressTrackChange = true;
            this.SelectedTrack = tracks.FirstOrDefault(t => t.LanguageCode.StartsWith(this.preferredLanguage, StringComparison.OrdinalIgnoreCase)) ?? tracks[0];
            this.suppressTrackChange = false;
            await this.DownloadTranscript();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to fetch transcripts");
            this.ErrorMessage = $"Error fetching transcripts: {ex.Message}";
        }
    }

    partial void OnSelectedTrackChanged(TranscriptTrack? value)
    {
        if (!this.suppressTrackChange && value is not null)
            _ = this.DownloadTranscript();
    }

    async Task DownloadTranscript()
    {
        var track = this.SelectedTrack;
        if (track is null)
            return;

        this.IsLoadingTranscript = true;
        try
        {
            var raw = await importSvc.DownloadTranscriptTextAsync(track);
            this.TranscriptText = formattingSvc.SmartCleanup(raw, track.LanguageCode);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to download transcript");
            this.ErrorMessage = "Error downloading transcript.";
        }
        finally
        {
            this.IsLoadingTranscript = false;
        }
    }

    [RelayCommand]
    async Task PolishTranscript()
    {
        if (String.IsNullOrWhiteSpace(this.TranscriptText))
            return;

        try
        {
            this.TranscriptText = await formattingSvc.PolishWithAiAsync(this.TranscriptText, this.SelectedTrack?.LanguageCode);
            await toaster.SuccessAsync(LocalizationManager.Strings.Import_TranscriptPolished);
        }
        catch (AiNotConfiguredException)
        {
            await AiSetup.Prompt(navigator, toaster);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to polish transcript");
            await toaster.DangerAsync(LocalizationManager.Strings.Import_PolishingFailed);
        }
    }

    [RelayCommand]
    async Task SaveAsResource()
    {
        if (String.IsNullOrWhiteSpace(this.TranscriptText))
            return;

        this.ErrorMessage = "";
        try
        {
            var resource = new LearningResource
            {
                Title = this.videoTitle ?? "YouTube Import",
                MediaUrl = this.VideoUrl,
                Transcript = this.TranscriptText,
                MediaType = "Video",
                Language = NormalizeLanguageName(this.SelectedTrack?.LanguageName ?? "")
            };

            var id = await resourceRepo.SaveResourceAsync(resource);
            if (String.IsNullOrEmpty(id))
                throw new InvalidOperationException("Save returned no valid resource ID");

            this.SavedResourceId = id;
            _ = this.SaveSubtitles(id, this.VideoUrl, resource.Language, this.Transcripts.ToList());
            await toaster.SuccessAsync("Resource saved successfully!");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save resource");
            this.ErrorMessage = $"Error saving resource: {ex.Message}";
        }
    }

    /// <summary>The video's timed captions, kept for synced subtitles (VideoWatching fetches them later if this fails).</summary>
    async Task SaveSubtitles(string resourceId, string videoUrl, string? language, List<TranscriptTrack> tracks)
    {
        try
        {
            var profile = await profileRepo.GetAsync();
            await subtitles.FetchAndSaveAsync(resourceId, videoUrl, language, profile?.NativeLanguage, tracks);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not keep the video's captions");
        }
    }

    [RelayCommand]
    Task ViewSavedResource() => navigator.NavigateToResourceEdit(this.SavedResourceId);

    [RelayCommand]
    void Reset()
    {
        this.VideoUrl = "";
        this.TranscriptText = "";
        this.ErrorMessage = "";
        this.Transcripts.Clear();
        this.HasTranscripts = false;
        this.SelectedTrack = null;
        this.SavedResourceId = "";
        this.videoTitle = null;
    }

    static string NormalizeLanguageName(string language)
    {
        if (String.IsNullOrWhiteSpace(language))
            return language;

        // strip parenthetical suffixes like "(auto-generated)"
        var paren = language.IndexOf('(');
        return (paren > 0 ? language[..paren] : language).Trim();
    }
}
