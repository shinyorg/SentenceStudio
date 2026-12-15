using SentenceStudio.Fonts;
using SentenceStudio.Features.Shared.Plan;
using SentenceStudio.Services.Progress;

namespace SentenceStudio.Features.Dashboard;

/// <summary>One of Today's Plan's activities, as its card draws it.</summary>
public sealed record PlanItemModel(
    DailyPlanItem Item,
    string Glyph,
    Color GlyphColor,
    string Label,
    string Subtitle,
    bool ShowProgress,
    double Progress,
    TextDecorations Decorations,
    double Opacity)
{
    public static PlanItemModel From(DailyPlanItem item)
    {
        var loc = LocalizationManager.Strings;
        var parts = new List<string>();
        if (!String.IsNullOrEmpty(item.ResourceTitle))
            parts.Add(item.ResourceTitle);

        parts.Add(item.MinutesSpent > 0
            ? loc.Dashboard_SpentOfEstimateFormat(item.MinutesSpent, item.EstimatedMinutes)
            : loc.Dashboard_EstimateMinutesFormat(item.EstimatedMinutes));

        if (item.VocabDueCount is > 0)
            parts.Add(loc.Dashboard_VocabDueCountFormat(item.VocabDueCount));

        var progress = item.EstimatedMinutes > 0
            ? Math.Min(100, (int)((double)item.MinutesSpent / item.EstimatedMinutes * 100))
            : 0;

        return new PlanItemModel(
            item,
            item.IsCompleted ? MaterialSymbolsFont.Check_circle : PlanActivityPresentation.Icon(item.ActivityType),
            item.IsCompleted ? PlanActivityPresentation.ThemeColor("Success") : PlanActivityPresentation.ThemeColor("Primary"),
            PlanActivityPresentation.Label(item.ActivityType),
            String.Join(" · ", parts),
            item.MinutesSpent > 0 && !item.IsCompleted,
            progress,
            item.IsCompleted ? TextDecorations.Strikethrough : TextDecorations.None,
            item.IsCompleted ? 0.75 : 1.0);
    }
}

/// <summary>A resource the plan's narrative picked, with why.</summary>
public sealed record NarrativeResourceModel(string Id, string Glyph, string Title, string Reason)
{
    public static string MediaTypeGlyph(string? mediaType) => mediaType switch
    {
        "Video" => MaterialSymbolsFont.Videocam,
        "Podcast" => MaterialSymbolsFont.Mic,
        "Text" => MaterialSymbolsFont.Description,
        "Vocabulary List" => MaterialSymbolsFont.List_alt,
        _ => MaterialSymbolsFont.Book
    };
}

/// <summary>An activity tile in Choose My Own.</summary>
public sealed record ActivityTile(string LabelKey, string Glyph, string Route)
{
    public string Label => LocalizationManager.Instance.GetString(this.LabelKey);
}

/// <summary>A number-practice context (Time, Age, Counting) and how well it is mastered.</summary>
public sealed record NumberStatModel(string ContextCode, string Glyph, int DueCount, int CorrectCount, int TotalCount, int MasteryPercentage)
{
    public bool HasDue => this.DueCount > 0;
    public string DueText => $"{this.DueCount} due";
    public string CorrectText => $"{this.CorrectCount}/{this.TotalCount} correct";

    public static string ContextGlyph(string contextCode) => contextCode switch
    {
        "Time" => MaterialSymbolsFont.Schedule,
        "Counting" => MaterialSymbolsFont.Local_cafe,
        "Age" => MaterialSymbolsFont.Cake,
        _ => MaterialSymbolsFont.Pin
    };
}

/// <summary>A tag chip in the plan's vocabulary insight: the tag and, once practised, its accuracy.</summary>
public sealed record TagChip(string Text, Shiny.Maui.Controls.PillType Type);
