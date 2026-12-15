using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Common;
using Shiny.Maui.Controls;
using Shiny.Maui.Controls.Toast;

using SentenceStudio.Features.Activities.Language;

namespace SentenceStudio.Features.Channels;

public sealed record IntervalOption(int Hours, string Name)
{
    public override string ToString() => this.Name;
}

/// <summary>A video found on the channel, with what is already known about importing it.</summary>
public partial class DiscoveredVideo(string videoId, string title, string url, VideoImportStatus? importStatus) : ObservableObject
{

    public string VideoId { get; } = videoId;
    public string Title { get; } = title;
    public string Url { get; } = url;
    public VideoImportStatus? ImportStatus { get; } = importStatus;

    public bool IsCompleted => this.ImportStatus == VideoImportStatus.Completed;
    public bool IsFailed => this.ImportStatus == VideoImportStatus.Failed;
    public bool IsInProgress => this.ImportStatus.HasValue && !this.IsCompleted && !this.IsFailed;
    public bool CanSelect => !this.IsCompleted && !this.IsInProgress;
    public bool HasBadge => this.IsCompleted || this.IsFailed || this.IsInProgress;
    public double RowOpacity => this.IsCompleted ? 0.5 : 1.0;

    public string BadgeText => this.IsCompleted ? LocalizationManager.Strings.ChannelDetail_Imported : this.IsFailed ? LocalizationManager.Strings.Import_Failed : LocalizationManager.Strings.ChannelDetail_Importing;
    public PillType BadgeType => this.IsCompleted ? PillType.Success : this.IsFailed ? PillType.Critical : PillType.Info;

    [ObservableProperty] public partial bool IsSelected { get; set; }
    [ObservableProperty] public partial bool IsRetrying { get; set; }
}

/// <summary>The original ChannelDetail page: add or edit a monitored YouTube channel, and (editing) discover and import its videos.</summary>
[ShellMap<ChannelDetailPage>("ChannelDetail")]
public partial class ChannelDetailViewModel(
    ChannelMonitorService channelMonitor,
    VideoImportPipelineService pipeline,
    UserProfileRepository profileRepo,
    IPreferencesService preferences,
    INavigator navigator,
    IToaster toaster,
    ILogger<ChannelDetailViewModel> logger
) : ObservableObject, IPageLifecycleAware, IQueryAttributable
{

    /// <summary>The channel to edit; empty adds a new one.</summary>
    [ShellProperty(required: false)]
    public string? ChannelId { get; set; }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
        => this.ChannelId = QueryArgs.Text(query, nameof(this.ChannelId)) ?? this.ChannelId;

    public bool IsNewChannel => String.IsNullOrEmpty(this.ChannelId);
    public bool IsExisting => !this.IsNewChannel && this.channel is not null;
    public string PageTitle => this.IsNewChannel ? LocalizationManager.Strings.ChannelDetail_AddChannel : LocalizationManager.Strings.ChannelDetail_EditChannel;

    public IReadOnlyList<string> Languages { get; } = Constants.Languages;
    public IReadOnlyList<IntervalOption> Intervals { get; } =
    [
        new(6, LocalizationManager.Strings.ChannelDetail_Every6Hours),
        new(12, LocalizationManager.Strings.ChannelDetail_Every12Hours),
        new(24, LocalizationManager.Strings.ChannelDetail_Every24Hours),
        new(48, LocalizationManager.Strings.ChannelDetail_Every48Hours)
    ];

    public ObservableCollection<DiscoveredVideo> DiscoveredVideos { get; } = [];

    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial bool IsSaving { get; set; }
    [ObservableProperty] public partial bool IsResolving { get; set; }
    [ObservableProperty] public partial string ErrorMessage { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveChannelCommand))]
    public partial string ChannelUrl { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveChannelCommand))]
    public partial string? Language { get; set; }

    [ObservableProperty] public partial IntervalOption? Interval { get; set; }
    [ObservableProperty] public partial bool IsActive { get; set; } = true;

    // discovery
    [ObservableProperty] public partial bool IsCheckingVideos { get; set; }
    [ObservableProperty] public partial bool IsImportingVideos { get; set; }
    [ObservableProperty] public partial bool HasCheckedVideos { get; set; }
    [ObservableProperty] public partial string DiscoveryError { get; set; } = "";
    [ObservableProperty] public partial string ResolutionError { get; set; } = "";
    [ObservableProperty] public partial bool IsChannelResolved { get; set; }
    [ObservableProperty] public partial string VideosFoundText { get; set; } = "";
    [ObservableProperty] public partial string ImportSelectedText { get; set; } = "";
    [ObservableProperty] public partial string SelectAllText { get; set; } = "";
    [ObservableProperty] public partial bool HasVideos { get; set; }
    [ObservableProperty] public partial bool NoVideosFound { get; set; }

    public bool HasError => !String.IsNullOrEmpty(this.ErrorMessage);
    public bool HasDiscoveryError => !String.IsNullOrEmpty(this.DiscoveryError);
    public bool HasResolutionError => !String.IsNullOrEmpty(this.ResolutionError);
    public bool IsChannelUnresolved => !this.IsChannelResolved;
    public bool ShowUnresolved => this.IsExisting && !this.IsChannelResolved;
    public bool ShowDiscovery => this.IsExisting && this.IsChannelResolved;

    partial void OnErrorMessageChanged(string value) => this.OnPropertyChanged(nameof(this.HasError));
    partial void OnDiscoveryErrorChanged(string value) => this.OnPropertyChanged(nameof(this.HasDiscoveryError));
    partial void OnResolutionErrorChanged(string value) => this.OnPropertyChanged(nameof(this.HasResolutionError));
    partial void OnIsChannelResolvedChanged(bool value) => this.NotifyChannelState();

    void NotifyChannelState()
    {
        this.OnPropertyChanged(nameof(this.IsChannelUnresolved));
        this.OnPropertyChanged(nameof(this.IsNewChannel));
        this.OnPropertyChanged(nameof(this.IsExisting));
        this.OnPropertyChanged(nameof(this.PageTitle));
        this.OnPropertyChanged(nameof(this.ShowUnresolved));
        this.OnPropertyChanged(nameof(this.ShowDiscovery));
    }

    MonitoredChannel? channel;
    string UserId => preferences.Get(UserProfileRepository.ActiveProfileIdKey, String.Empty);

    public async void OnAppearing()
    {
        if (this.State != "Loading")
            return;

        this.Interval = this.Intervals.First(x => x.Hours == 24);
        if (!this.IsNewChannel)
        {
            try
            {
                this.channel = await channelMonitor.GetByIdAsync(this.ChannelId!);
                if (this.channel is null)
                {
                    this.ErrorMessage = "Channel not found";
                }
                else
                {
                    this.ChannelUrl = this.channel.ChannelUrl ?? "";
                    this.Language = this.channel.Language ?? "";
                    this.Interval = this.Intervals.FirstOrDefault(x => x.Hours == this.channel.CheckIntervalHours) ?? this.Interval;
                    this.IsActive = this.channel.IsActive;
                    this.IsChannelResolved = !String.IsNullOrEmpty(this.channel.YouTubeChannelId);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to load channel");
                this.ErrorMessage = "Failed to load channel";
            }
        }
        else
        {
            // pre-populate the language from the profile
            try
            {
                var profile = await profileRepo.GetAsync();
                this.Language = profile?.TargetLanguage ?? "";
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The profile's language could not be read; the channel form starts blank.");
            }
        }

        this.NotifyChannelState();
        this.State = "Content";
    }

    public void OnDisappearing() { }

    bool CanSave() => !String.IsNullOrWhiteSpace(this.ChannelUrl) && !String.IsNullOrWhiteSpace(this.Language);

    [RelayCommand]
    Task Cancel() => navigator.GoBack();

    [RelayCommand(CanExecute = nameof(CanSave))]
    async Task SaveChannel()
    {
        if (this.IsSaving || this.IsResolving)
            return;

        if (String.IsNullOrWhiteSpace(this.ChannelUrl) || String.IsNullOrWhiteSpace(this.Language))
        {
            this.ErrorMessage = "Channel URL and Language are required";
            return;
        }

        this.IsSaving = true;
        this.ErrorMessage = "";
        try
        {
            var done = this.IsNewChannel ? await this.AddChannel() : await this.UpdateChannel();
            if (done)
                await navigator.GoBack();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save channel");
            this.ErrorMessage = $"Failed to save channel: {ex.Message}";
        }
        finally
        {
            this.IsSaving = false;
            this.IsResolving = false;
        }
    }

    async Task<bool> AddChannel()
    {
        this.IsResolving = true;
        try
        {
            var newChannel = new MonitoredChannel
            {
                ChannelUrl = this.ChannelUrl,
                Language = this.Language,
                CheckIntervalHours = this.Interval?.Hours ?? 24,
                IsActive = this.IsActive,
                ChannelHandle = ExtractChannelHandle(this.ChannelUrl),
                UserProfileId = this.UserId
            };

            // AddAsync resolves the channel's metadata
            var (saved, metadataResolved, resolveError) = await channelMonitor.AddAsync(newChannel);
            if (!metadataResolved)
            {
                // saved, but the YouTube id wasn't resolved: carry on in the edit page
                this.ResolutionError = resolveError ?? "Unknown error";
                await toaster.DangerAsync($"Channel saved but YouTube ID couldn't be resolved: {this.ResolutionError}");
                this.ChannelId = saved.Id;
                this.channel = saved;
                this.IsChannelResolved = false;
                this.NotifyChannelState();
                return false;
            }

            await toaster.SuccessAsync(LocalizationManager.Strings.ChannelDetail_ChannelAddedFormat(saved.ChannelName ?? saved.ChannelHandle));
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to add channel");
            this.ErrorMessage = "Failed to add channel. Check the URL and try again.";
            return false;
        }
    }

    async Task<bool> UpdateChannel()
    {
        var existing = this.channel;
        if (existing is null)
            return false;

        existing.ChannelUrl = this.ChannelUrl;
        existing.Language = this.Language;
        existing.CheckIntervalHours = this.Interval?.Hours ?? 24;
        existing.IsActive = this.IsActive;

        // re-attempt resolution while the YouTube channel id is still missing
        if (String.IsNullOrEmpty(existing.YouTubeChannelId) && !String.IsNullOrWhiteSpace(this.ChannelUrl))
        {
            this.IsResolving = true;
            var (resolved, resolveError) = await channelMonitor.ResolveChannelMetadataAsync(existing);
            this.IsResolving = false;
            if (!resolved)
            {
                this.ResolutionError = resolveError ?? "Unknown error";
                await toaster.DangerAsync($"Channel updated but YouTube ID still couldn't be resolved: {this.ResolutionError}");
                await channelMonitor.UpdateAsync(existing);
                return false;
            }
            this.IsChannelResolved = true;
        }

        await channelMonitor.UpdateAsync(existing);
        await toaster.SuccessAsync(LocalizationManager.Strings.ChannelDetail_ChannelUpdated);
        return true;
    }

    static string ExtractChannelHandle(string url)
    {
        // @handle from a URL like https://www.youtube.com/@My_easykorean
        if (!url.Contains("/@"))
            return "";

        var parts = url.Split("/@");
        return parts.Length > 1 ? "@" + parts[1].Split('/')[0].Split('?')[0] : "";
    }

    // ============ video discovery ============

    [RelayCommand]
    async Task CheckForNewVideos()
    {
        var current = this.channel;
        if (current is null || String.IsNullOrEmpty(current.YouTubeChannelId))
            return;

        this.IsCheckingVideos = true;
        this.DiscoveryError = "";
        this.DiscoveredVideos.Clear();
        this.UpdateSelection();
        try
        {
            var videos = await channelMonitor.GetRecentVideosAsync(current, maxResults: 20);
            var userId = this.UserId;
            foreach (var (videoId, title, url) in videos)
            {
                var status = await channelMonitor.GetVideoImportStatusAsync(videoId, userId);
                var video = new DiscoveredVideo(videoId, title, url, status);

                // select every new (not yet imported) video
                video.IsSelected = video.CanSelect && !video.IsFailed;
                video.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(DiscoveredVideo.IsSelected))
                        this.UpdateSelection();
                };
                this.DiscoveredVideos.Add(video);
            }
            this.HasCheckedVideos = true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to check for new videos");
            this.DiscoveryError = $"Failed to check for videos: {ex.Message}";
        }
        finally
        {
            this.IsCheckingVideos = false;
            this.UpdateSelection();
        }
    }

    void UpdateSelection()
    {
        var selected = this.DiscoveredVideos.Count(v => v.IsSelected);
        var selectable = this.DiscoveredVideos.Count(v => v.CanSelect && !v.IsFailed);
        this.HasVideos = this.DiscoveredVideos.Count > 0;
        this.NoVideosFound = this.HasCheckedVideos && !this.IsCheckingVideos && !this.HasVideos;
        this.VideosFoundText = LocalizationManager.Strings.ChannelDetail_VideosFoundFormat(this.DiscoveredVideos.Count);
        this.ImportSelectedText = LocalizationManager.Strings.ChannelDetail_ImportSelectedFormat(selected);
        this.SelectAllText = selected == selectable ? LocalizationManager.Strings.ChannelDetail_SelectNone : LocalizationManager.Strings.ChannelDetail_SelectAllNew;
    }

    [RelayCommand]
    void ToggleSelectAll()
    {
        var selectable = this.DiscoveredVideos.Where(v => v.CanSelect).ToList();
        var allSelected = selectable.Count(v => v.IsSelected) == selectable.Count;
        foreach (var v in selectable)
            v.IsSelected = !allSelected;
    }

    [RelayCommand]
    async Task ImportSelectedVideos()
    {
        var current = this.channel;
        var selected = this.DiscoveredVideos.Where(v => v.IsSelected && v.CanSelect).ToList();
        if (current is null || selected.Count == 0)
            return;

        this.IsImportingVideos = true;
        this.DiscoveryError = "";
        try
        {
            var userId = this.UserId;
            foreach (var video in selected)
            {
                var import = new VideoImport
                {
                    UserProfileId = userId,
                    MonitoredChannelId = current.Id,
                    VideoId = video.VideoId,
                    VideoTitle = video.Title,
                    VideoUrl = video.Url,
                    Language = current.Language,
                    CreatedAt = DateTime.UtcNow
                };

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await pipeline.RunPipelineAsync(import);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Pipeline failed for video {Title}", video.Title);
                    }
                });
            }

            await toaster.SuccessAsync(LocalizationManager.Strings.ChannelDetail_ImportStartedFormat(selected.Count));

            // refresh the list to show the videos now importing
            await this.CheckForNewVideos();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to import selected videos");
            this.DiscoveryError = $"Import failed: {ex.Message}";
        }
        finally
        {
            this.IsImportingVideos = false;
        }
    }

    [RelayCommand]
    async Task RetryResolveMetadata()
    {
        var current = this.channel;
        if (current is null)
            return;

        this.ResolutionError = "";
        try
        {
            // the URL may have been changed
            current.ChannelUrl = this.ChannelUrl;
            var (resolved, error) = await channelMonitor.ResolveChannelMetadataAsync(current);
            if (resolved)
            {
                await channelMonitor.UpdateAsync(current);
                this.IsChannelResolved = true;
                await toaster.SuccessAsync($"Resolved! Channel: {current.ChannelName} ({current.YouTubeChannelId})");
            }
            else
            {
                this.ResolutionError = error ?? "Unknown error resolving channel";
                await toaster.DangerAsync($"Resolution failed: {this.ResolutionError}");
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Retry resolve failed");
            this.ResolutionError = ex.Message;
            await toaster.DangerAsync($"Resolution failed: {ex.Message}");
        }
    }

    [RelayCommand]
    async Task RetryFailedVideo(DiscoveredVideo video)
    {
        var userId = this.UserId;
        if (String.IsNullOrWhiteSpace(userId))
        {
            await toaster.DangerAsync("Please set up your profile before retrying an import.");
            return;
        }

        video.IsRetrying = true;
        try
        {
            var failedImport = await pipeline.GetFailedImportForVideoAsync(video.VideoId, userId);
            if (failedImport is null)
            {
                await toaster.DangerAsync("Could not find the failed import to retry.");
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await pipeline.RetryImportAsync(failedImport.Id, userId);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Retry failed for video {Title}", video.Title);
                }
            });

            await toaster.SuccessAsync($"Retrying import for \"{video.Title}\". Check Import History for progress.");

            // refresh the list to update the status
            await Task.Delay(1000);
            await this.CheckForNewVideos();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Retry failed for video {Title}", video.Title);
            await toaster.DangerAsync($"Retry failed: {ex.Message}");
        }
        finally
        {
            video.IsRetrying = false;
        }
    }
}
