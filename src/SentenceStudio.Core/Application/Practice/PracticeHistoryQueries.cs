using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Data;
using Shiny.DocumentDb;

namespace SentenceStudio.Application.Practice;

/// <inheritdoc cref="IPracticeHistoryQueries"/>
/// <remarks>
/// Loads the owner's documents with an owner-only query and does the date windows, grouping and maxima in memory
/// (stored DateTimes are ISO strings, and a caller's DateTimeKind may differ from the stored one).
/// </remarks>
[Singleton(Type = typeof(IPracticeHistoryQueries), TryAdd = true)]
public sealed class PracticeHistoryQueries : IPracticeHistoryQueries
{
    private readonly IDocumentStore _store;
    private readonly ILogger<PracticeHistoryQueries> _logger;

    public PracticeHistoryQueries(IDocumentStore store, ILogger<PracticeHistoryQueries> logger)
    {
        _store = store;
        _logger = logger;
    }

    private Task<IReadOnlyList<DailyPlanCompletion>> CompletionsOf(string userProfileId, CancellationToken ct) =>
        _store.Query<DailyPlanCompletion>().Where(c => c.UserProfileId == userProfileId).ToList(ct);

    private Task<IReadOnlyList<UserActivity>> ActivitiesOf(string userProfileId, CancellationToken ct) =>
        _store.Query<UserActivity>().Where(a => a.UserProfileId == userProfileId).ToList(ct);

    public async Task<IReadOnlyList<PracticeCompletionFacts>> GetCompletionsInRangeAsync(
        string userProfileId,
        DateTime startUtcInclusive,
        DateTime endUtcExclusive,
        CancellationToken cancellationToken = default)
    {
        if (!HasOwner(userProfileId, nameof(GetCompletionsInRangeAsync)))
        {
            return [];
        }

        return (await CompletionsOf(userProfileId, cancellationToken))
            .Where(c => c.Date >= startUtcInclusive && c.Date < endUtcExclusive)
            .Select(c => new PracticeCompletionFacts(c.ActivityType, c.MinutesSpent, c.IsCompleted, c.Date))
            .ToList();
    }

    public async Task<int> CountActivityAttemptsAsync(
        string userProfileId,
        DateTime startUtcInclusive,
        DateTime endUtcExclusive,
        CancellationToken cancellationToken = default)
    {
        if (!HasOwner(userProfileId, nameof(CountActivityAttemptsAsync)))
        {
            return 0;
        }

        return (await ActivitiesOf(userProfileId, cancellationToken))
            .Count(a => a.CreatedAt >= startUtcInclusive && a.CreatedAt < endUtcExclusive);
    }

    public async Task<IReadOnlyDictionary<string, DateTime>> GetResourceLastUsedAsync(
        string userProfileId,
        CancellationToken cancellationToken = default)
    {
        if (!HasOwner(userProfileId, nameof(GetResourceLastUsedAsync)))
        {
            return new Dictionary<string, DateTime>();
        }

        return (await CompletionsOf(userProfileId, cancellationToken))
            .Where(c => !string.IsNullOrEmpty(c.ResourceId))
            .GroupBy(c => c.ResourceId!)
            .ToDictionary(g => g.Key, g => g.Max(c => c.Date));
    }

    public async Task<DateTime?> GetResourceLastUsedAsync(
        string userProfileId,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        if (!HasOwner(userProfileId, nameof(GetResourceLastUsedAsync)) || string.IsNullOrWhiteSpace(resourceId))
        {
            return null;
        }

        return (await _store.Query<DailyPlanCompletion>()
                .Where(c => c.UserProfileId == userProfileId && c.ResourceId == resourceId)
                .ToList(cancellationToken))
            .Max(c => (DateTime?)c.Date);
    }

    public async Task<DailyPlanFacts?> GetPlanForDateAsync(
        string userProfileId,
        DateTime planDateUtc,
        CancellationToken cancellationToken = default)
    {
        if (!HasOwner(userProfileId, nameof(GetPlanForDateAsync)))
        {
            return null;
        }

        return (await _store.Query<DailyPlan>()
                .Where(p => p.UserProfileId == userProfileId)
                .ToList(cancellationToken))
            .Where(p => p.Date == planDateUtc)
            .OrderByDescending(p => p.GeneratedAtUtc)
            .Select(p => new DailyPlanFacts(p.Strategy))
            .FirstOrDefault();
    }

    public async Task<IReadOnlyList<PlanItemFacts>> GetPlanItemsForDateAsync(
        string userProfileId,
        DateTime planDateUtc,
        CancellationToken cancellationToken = default)
    {
        if (!HasOwner(userProfileId, nameof(GetPlanItemsForDateAsync)))
        {
            return [];
        }

        return (await CompletionsOf(userProfileId, cancellationToken))
            .Where(c => c.Date == planDateUtc)
            .Select(c => new PlanItemFacts(c.ActivityType, c.IsCompleted, c.EstimatedMinutes, c.MinutesSpent))
            .ToList();
    }

    public async Task<DateTime?> GetLastPracticeUtcAsync(
        string userProfileId,
        CancellationToken cancellationToken = default)
    {
        if (!HasOwner(userProfileId, nameof(GetLastPracticeUtcAsync)))
        {
            return null;
        }

        // Max date across plan-item completions and free-form activity attempts.
        var lastCompletion = (await CompletionsOf(userProfileId, cancellationToken)).Max(c => (DateTime?)c.Date);
        var lastAttempt = (await ActivitiesOf(userProfileId, cancellationToken)).Max(a => (DateTime?)a.CreatedAt);

        return (lastCompletion, lastAttempt) switch
        {
            (null, null) => null,
            (null, { } b) => b,
            ({ } a, null) => a,
            ({ } a, { } b) => a > b ? a : b
        };
    }

    private bool HasOwner(string userProfileId, string method)
    {
        if (!string.IsNullOrWhiteSpace(userProfileId))
        {
            return true;
        }

        _logger.LogWarning(
            "PracticeHistoryQueries.{Method} called without an owner — returning empty to prevent cross-tenant data leak.",
            method);
        return false;
    }
}
