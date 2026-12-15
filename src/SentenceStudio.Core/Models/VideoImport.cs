using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SentenceStudio.Shared.Models;

/// <summary>
/// Tracks a single YouTube video import through the processing pipeline.
/// Created either from a monitored channel poll or a manual paste-URL import.
/// </summary>
public partial class VideoImport : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public string? UserProfileId { get; set; }

    /// <summary>YouTube video ID (the 11-char identifier).</summary>
    [ObservableProperty]
    public partial string? VideoId { get; set; }

    /// <summary>Video title from YouTube metadata.</summary>
    [ObservableProperty]
    public partial string? VideoTitle { get; set; }

    /// <summary>Full YouTube video URL.</summary>
    [ObservableProperty]
    public partial string? VideoUrl { get; set; }

    /// <summary>FK to MonitoredChannel (null when imported via manual paste).</summary>
    public string? MonitoredChannelId { get; set; }

    /// <summary>Current pipeline status.</summary>
    [ObservableProperty]
    public partial VideoImportStatus Status { get; set; } = VideoImportStatus.Pending;

    /// <summary>Human-readable error when Status == Failed.</summary>
    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    /// <summary>FK to the LearningResource created on completion (null until Completed).</summary>
    public string? LearningResourceId { get; set; }

    /// <summary>Raw transcript text fetched from YouTube.</summary>
    [ObservableProperty]
    public partial string? RawTranscript { get; set; }

    /// <summary>Cleaned/polished transcript after AI processing.</summary>
    [ObservableProperty]
    public partial string? CleanedTranscript { get; set; }

    /// <summary>Language of the transcript (e.g. "Korean").</summary>
    [ObservableProperty]
    public partial string? Language { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? CompletedAt { get; set; }

    // Navigation properties
    [JsonIgnore]
    public MonitoredChannel? MonitoredChannel { get; set; }

    [JsonIgnore]
    public LearningResource? LearningResource { get; set; }
}
