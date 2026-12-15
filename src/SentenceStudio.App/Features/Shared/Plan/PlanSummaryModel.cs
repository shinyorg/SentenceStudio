using System.Globalization;
using SentenceStudio.Fonts;
using SentenceStudio.Services.Progress;

namespace SentenceStudio.Features.Shared.Plan;

/// <summary>What <see cref="PlanSummaryCard"/> draws for one day of the activity log.</summary>
public sealed record PlanSummaryModel(string DateText, string BadgeText, bool AllCompleted, IReadOnlyList<PlanSummaryGroup> Plans)
{
    public Shiny.Maui.Controls.PillType BadgeType => this.AllCompleted ? Shiny.Maui.Controls.PillType.Success : Shiny.Maui.Controls.PillType.None;

    public static PlanSummaryModel From(ActivityLogDay day)
    {
        var loc = LocalizationManager.Strings;
        var completed = day.Plans.Sum(p => p.CompletedCount);
        var total = day.Plans.Sum(p => p.TotalCount);
        var badge = $"{completed}/{total} {loc.PlanSummary_Completed}";

        var groups = new List<PlanSummaryGroup>();
        var planIndex = 1;
        foreach (var plan in day.Plans)
        {
            var isAdHoc = plan.Items.Count > 0 && plan.Items.All(i => i.PlanItemId.StartsWith("adhoc-", StringComparison.Ordinal));
            var timeLabel = plan.GeneratedAt.ToLocalTime().ToString("h:mm tt", CultureInfo.CurrentCulture);
            var label = isAdHoc
                ? $"{loc.PlanSummary_Freeform} ({timeLabel})"
                : $"{loc.PlanSummary_Plan} {planIndex} ({timeLabel})";

            var items = plan.Items.Select(item => PlanSummaryEntry.From(item, isAdHoc)).ToList();
            groups.Add(new PlanSummaryGroup(
                day.Plans.Count > 1 || isAdHoc,
                label,
                isAdHoc,
                items,
                loc.PlanSummary_TotalTime,
                $"{plan.TotalMinutesSpent} min"));

            if (!isAdHoc)
                planIndex++;
        }

        return new PlanSummaryModel(day.Date.ToString("ddd, MMM d", CultureInfo.CurrentCulture), badge, day.AllPlansCompleted, groups);
    }
}

public sealed record PlanSummaryGroup(
    bool ShowLabel,
    string Label,
    bool IsAdHoc,
    IReadOnlyList<PlanSummaryEntry> Items,
    string TotalLabel,
    string TotalText);

public sealed record PlanSummaryEntry(
    string StatusGlyph,
    Color StatusColor,
    Color DotColor,
    string Name,
    bool IsCompleted,
    bool HasDetail,
    string Detail,
    string MinutesText)
{
    public static PlanSummaryEntry From(ActivityLogEntry item, bool isAdHoc)
    {
        var parts = new[] { item.ResourceTitle, item.SkillName }
            .Where(x => !String.IsNullOrWhiteSpace(x))
            .ToList();

        return new PlanSummaryEntry(
            item.IsCompleted ? MaterialSymbolsFont.Check_circle : MaterialSymbolsFont.Radio_button_unchecked,
            item.IsCompleted ? PlanActivityPresentation.ThemeColor("Success") : PlanActivityPresentation.ThemeColor("TextTertiary"),
            PlanActivityPresentation.DotColor(item.Category),
            PlanActivityPresentation.Label(item.ActivityType),
            item.IsCompleted,
            parts.Count > 0,
            String.Join(" · ", parts),
            isAdHoc ? $"{item.MinutesSpent} min" : $"{item.MinutesSpent}/{item.EstimatedMinutes} min");
    }
}
