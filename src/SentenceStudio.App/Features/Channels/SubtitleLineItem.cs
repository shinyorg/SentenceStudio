using CommunityToolkit.Mvvm.ComponentModel;

namespace SentenceStudio.Features.Channels;

/// <summary>One caption line in VideoWatching's transcript list.</summary>
public partial class SubtitleLineItem(int index, SubtitleSegment segment) : ObservableObject
{
    public int Index { get; } = index;
    public SubtitleSegment Segment { get; } = segment;
    public double Start => this.Segment.Start;
    public string Text => this.Segment.Text;
    public string TimeText { get; } = FormatTime(segment.Start);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTranslation), nameof(ShowTranslationLine))]
    public partial string? Translation { get; set; } = segment.Translation;

    [ObservableProperty] public partial bool IsCurrent { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTranslationLine))]
    public partial bool ShowTranslation { get; set; }

    public bool HasTranslation => !String.IsNullOrWhiteSpace(this.Translation);
    public bool ShowTranslationLine => this.ShowTranslation && this.HasTranslation;

    /// <summary>Picks up a translation filled in on the segment since (the AI translates in batches).</summary>
    public void Refresh() => this.Translation = this.Segment.Translation;

    public static string FormatTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
    }
}
