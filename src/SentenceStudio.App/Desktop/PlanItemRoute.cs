using SentenceStudio.Features.Shared.Plan;
using SentenceStudio.Services.Progress;

namespace SentenceStudio.Desktop;

/// <summary>
/// The Shell route (with its query) that starts a plan item: the same route and parameters the Dashboard's plan card
/// launches with.
/// </summary>
static class PlanItemRoute
{
    static readonly HashSet<string> MultiResourceRoutes = ["VocabQuiz", "VocabMatching"];
    static readonly HashSet<string> Reserved = new(StringComparer.Ordinal) { "ResourceId", "resourceId", "resourceIds", "SkillId", "skillId" };

    /// <summary>The next item to do: the first incomplete one by priority.</summary>
    public static DailyPlanItem? Next(TodaysPlan? plan) => plan?.Items
        .Where(x => !x.IsCompleted)
        .OrderBy(x => x.Priority)
        .FirstOrDefault();

    public static string For(DailyPlanItem item)
    {
        var route = PlanActivityPresentation.Route(item.ActivityType);
        var query = new List<(string Key, string Value)>();

        var withResource = item.ActivityType is not (PlanActivityType.VocabularyReview or PlanActivityType.VocabularyGame or PlanActivityType.Cloze or PlanActivityType.NumberDrill)
                           && !String.IsNullOrEmpty(item.ResourceId);
        if (withResource)
            query.Add((MultiResourceRoutes.Contains(route) ? "resourceIds" : "resourceId", item.ResourceId!));

        if (!String.IsNullOrEmpty(item.SkillId))
            query.Add(("skillId", item.SkillId));
        query.Add(("planItemId", item.Id));

        if (item.FocusVocabularyIds?.Count > 0)
            query.Add(("FocusVocabularyIds", String.Join(",", item.FocusVocabularyIds.Where(id => !String.IsNullOrWhiteSpace(id)))));

        var extra = (item.RouteParameters ?? [])
            .Where(kvp => !Reserved.Contains(kvp.Key))
            .Where(kvp => !query.Any(q => String.Equals(q.Key, kvp.Key, StringComparison.OrdinalIgnoreCase)));
        foreach (var kvp in extra)
            query.Add((kvp.Key, kvp.Value?.ToString() ?? String.Empty));

        var pairs = query.Select(q => $"{Uri.EscapeDataString(q.Key)}={Uri.EscapeDataString(q.Value)}");
        return $"{route}?{String.Join("&", pairs)}";
    }
}
