using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SentenceStudio.Shared.Models;

/// <summary>
/// A YouTube channel the user monitors for new video content.
/// </summary>
public partial class MonitoredChannel : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public string? UserProfileId { get; set; }

    /// <summary>Full canonical URL of the channel (e.g. https://www.youtube.com/@handle).</summary>
    [ObservableProperty]
    public partial string? ChannelUrl { get; set; }

    /// <summary>Display name of the channel.</summary>
    [ObservableProperty]
    public partial string? ChannelName { get; set; }

    /// <summary>YouTube handle (e.g. @KoreanLessons).</summary>
    [ObservableProperty]
    public partial string? ChannelHandle { get; set; }

    /// <summary>YouTube internal channel ID (e.g. UCxxxxxxxx).</summary>
    [ObservableProperty]
    public partial string? YouTubeChannelId { get; set; }

    /// <summary>When we last checked this channel for new videos.</summary>
    public DateTime? LastCheckedAt { get; set; }

    /// <summary>Whether the background worker should poll this channel.</summary>
    [ObservableProperty]
    public partial bool IsActive { get; set; } = true;

    /// <summary>How often to check for new videos (hours). Default 6.</summary>
    [ObservableProperty]
    public partial int CheckIntervalHours { get; set; } = 6;

    /// <summary>Target language of the channel content (e.g. "Korean").</summary>
    [ObservableProperty]
    public partial string? Language { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    // Navigation — imports spawned from this channel
    [JsonIgnore]
    public List<VideoImport> VideoImports { get; set; } = new();
}
