using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Services.Plans;
using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>
/// The learner's progress per vocabulary word (one <see cref="VocabularyProgress"/> per word and learner, a unique
/// index in <see cref="AppDocuments"/>). Navigation properties (<see cref="VocabularyProgress.VocabularyWord"/>,
/// <see cref="VocabularyProgress.LearningContexts"/> and their <see cref="VocabularyLearningContext.LearningResource"/>)
/// are not stored: they are loaded here wherever the original's Include loaded them.
/// </summary>
[Singleton(AsSelf = true)]
public partial class VocabularyProgressRepository : SentenceStudio.Application.Vocabulary.IVocabularyQueries
{
    private readonly IDocumentStore _store;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<VocabularyProgressRepository> _logger;
    private readonly IPreferencesService? _preferences;

    public VocabularyProgressRepository(
        IDocumentStore store,
        ILogger<VocabularyProgressRepository> logger,
        IPreferencesService preferences,
        IServiceProvider serviceProvider)
    {
        _store = store;
        _logger = logger;
        _preferences = preferences;
        _serviceProvider = serviceProvider;
    }

    private string ActiveUserId => _preferences?.Get(ActiveOwner.PreferenceKey, string.Empty) ?? string.Empty;

    public async Task<List<VocabularyProgress>> ListAsync()
    {
        var userId = ActiveUserId;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("VocabularyProgressRepository.ListAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<VocabularyProgress>();
        }

        // Progress follows its word: only the learner's own words (the one ownership rule).
        var (progress, words) = await LoadOwnedProgressAsync(userId, null, default);
        await FillAsync(progress, words, includeContextResources: false, default);
        return progress;
    }

    public async Task<VocabularyProgress?> GetByWordIdAndUserIdAsync(string vocabularyWordId, string userId)
    {
        if (string.IsNullOrEmpty(userId))
            userId = !string.IsNullOrEmpty(ActiveUserId) ? ActiveUserId : string.Empty;

        var progress = await _store.Query<VocabularyProgress>()
            .Where(vp => vp.VocabularyWordId == vocabularyWordId && vp.UserId == userId)
            .FirstOrDefault();
        if (progress is null)
            return null;

        await FillAsync([progress], null, includeContextResources: true, default);
        return progress;
    }

    public async Task<VocabularyProgress?> GetByWordIdAsync(string vocabularyWordId)
    {
        var userId = ActiveUserId;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("VocabularyProgressRepository.GetByWordIdAsync called without an active user — returning null to prevent cross-tenant data leak.");
            return null;
        }

        return await GetByWordIdAndUserIdAsync(vocabularyWordId, userId);
    }

    /// <summary>
    /// Get progress for specific vocabulary word IDs.
    /// WARNING: Returns rows for ALL users. Callers MUST post-filter by UserId or use
    /// GetByWordIdsForUserAsync instead.
    /// </summary>
    public async Task<List<VocabularyProgress>> GetByWordIdsAsync(List<string> vocabularyWordIds)
    {
        if (!vocabularyWordIds.Any())
            return new List<VocabularyProgress>();

        var ids = vocabularyWordIds.Distinct(StringComparer.Ordinal).ToArray();
        var results = await _store.Query<VocabularyProgress>()
            .Where(vp => ids.Contains(vp.VocabularyWordId))
            .ToListAsync();
        await FillAsync(results, null, includeContextResources: true, default);
        return results;
    }

    /// <summary>
    /// Get progress for specific vocabulary word IDs scoped to the active user (or <paramref name="userId"/>).
    /// Returns an empty list when no user is available.
    /// </summary>
    public async Task<List<VocabularyProgress>> GetByWordIdsForUserAsync(List<string> vocabularyWordIds, string? userId = null)
    {
        userId ??= ActiveUserId;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("VocabularyProgressRepository.GetByWordIdsForUserAsync called without an active user — returning empty list to prevent cross-tenant data leak.");
            return new List<VocabularyProgress>();
        }

        if (!vocabularyWordIds.Any())
            return new List<VocabularyProgress>();

        var (progress, words) = await LoadOwnedProgressAsync(userId, vocabularyWordIds, default);
        await FillAsync(progress, words, includeContextResources: true, default);
        return progress;
    }

    /// <summary>All progress records for a user's own words (no navigation properties loaded).</summary>
    public async Task<List<VocabularyProgress>> GetAllForUserAsync(string userId = "")
    {
        if (string.IsNullOrEmpty(userId)) userId = !string.IsNullOrEmpty(ActiveUserId) ? ActiveUserId : string.Empty;
        if (string.IsNullOrEmpty(userId))
            return new List<VocabularyProgress>();

        var (progress, _) = await LoadOwnedProgressAsync(userId, null, default);
        return progress;
    }

    public async Task<VocabularyProgress> GetOrCreateAsync(string vocabularyWordId)
    {
        var existing = await GetByWordIdAsync(vocabularyWordId);
        if (existing != null)
        {
            return existing;
        }

        var newProgress = new VocabularyProgress
        {
            VocabularyWordId = vocabularyWordId,
            FirstSeenAt = DateTime.UtcNow,
            LastPracticedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        try
        {
            return await SaveAsync(newProgress);
        }
        catch (UniqueConstraintException)
        {
            // another write created this word's row first: use that one
            var raced = await GetByWordIdAsync(vocabularyWordId);
            if (raced is null)
                throw;
            return raced;
        }
    }

    /// <summary>
    /// Inserts or replaces the progress row. Unlike the original (an EF tracking workaround), the navigation
    /// properties of <paramref name="item"/> are left as they are: they are never stored.
    /// </summary>
    public async Task<VocabularyProgress> SaveAsync(VocabularyProgress item)
    {
        try
        {
            item.UpdatedAt = DateTime.UtcNow;

            // Auto-set UserId for new items if not already set
            if (string.IsNullOrEmpty(item.UserId) && !string.IsNullOrEmpty(ActiveUserId))
                item.UserId = ActiveUserId;

            if (string.IsNullOrEmpty(item.Id))
                item.Id = Guid.NewGuid().ToString();

            await _store.Save(item, item.Id);
            return item;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in SaveAsync");
            throw;
        }
    }

    /// <summary>Removes the progress row and its learning contexts (the original's cascade).</summary>
    public async Task<int> DeleteAsync(VocabularyProgress item)
    {
        try
        {
            var contexts = await _store.Query<VocabularyLearningContext>()
                .Where(context => context.VocabularyProgressId == item.Id)
                .ToList();
            var exists = await _store.Exists<VocabularyProgress>(item.Id);
            if (!exists && contexts.Count == 0)
                return 0;

            await using var session = _store.OpenSession();
            foreach (var context in contexts)
                session.Remove<VocabularyLearningContext>(context.Id);
            if (exists)
                session.Remove<VocabularyProgress>(item.Id);
            await session.SaveChanges();

            return contexts.Count + (exists ? 1 : 0);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in DeleteAsync");
            return -1;
        }
    }

    // ===== AGGREGATION QUERIES (computed in memory over the learner's documents) =====

    /// <summary>Vocabulary summary counts for the dashboard tiles.</summary>
    public async Task<(int New, int Learning, int Familiar, int Review, int Known)> GetVocabSummaryCountsAsync(string userId = "")
    {
        if (string.IsNullOrEmpty(userId)) userId = !string.IsNullOrEmpty(ActiveUserId) ? ActiveUserId : string.Empty;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("GetVocabSummaryCountsAsync called with no active userId — returning empty counts");
            return (0, 0, 0, 0, 0);
        }

        // The learner's own words that their resources link.
        var reachable = await ReachableWordIdsAsync(userId, default);
        var ownedReachable = await OwnedWordIdsAsync(userId, reachable, default);
        var totalVocabWords = ownedReachable.Count;

        // Only progress for words still mapped to one of this user's resources: orphan progress rows
        // (left over from a deleted resource) would inflate Learning/Review/Known counts.
        var allProgress = (await _store.Query<VocabularyProgress>()
                .Where(vp => vp.UserId == userId)
                .ToList())
            .Where(vp => ownedReachable.Contains(vp.VocabularyWordId))
            .ToList();

        // Due means due by the last instant of the learner's local day, as the plan and Daily Review count it.
        var now = DueCutoffUtc();
        var mode = await _store.GetLearningModeAsync(userId);
        var rows = allProgress.Select(p => new
        {
            p.TotalAttempts, p.NextReviewDate,
            Known = VocabularyKnownRule.IsKnown(mode, p.VerificationState, p.MasteryScore,
                p.ProductionInStreak, p.TotalAttempts)
        }).ToList();

        var learning = rows.Count(p => !p.Known && p.TotalAttempts > 0
            && (p.NextReviewDate == null || p.NextReviewDate > now));
        var review = rows.Count(p => !p.Known && p.NextReviewDate != null && p.NextReviewDate <= now);
        var known = rows.Count(p => p.Known);

        // "New" = never practised and not Known (no progress record, or one with 0 attempts)
        var newFromProgress = rows.Count(p => !p.Known && p.TotalAttempts == 0
            && !(p.NextReviewDate != null && p.NextReviewDate <= now));
        var wordsNeverSeen = totalVocabWords - rows.Count;
        var newCount = wordsNeverSeen + newFromProgress;

        return (newCount, learning, 0, review, known);
    }

    /// <summary>7-day success rate (correct / total attempts of the rows practised in the last 7 days).</summary>
    public async Task<double> GetSuccessRate7dAsync(string userId = "")
    {
        if (string.IsNullOrEmpty(userId)) userId = !string.IsNullOrEmpty(ActiveUserId) ? ActiveUserId : string.Empty;
        if (string.IsNullOrEmpty(userId))
            return 0; // No learner: nothing is read (fail closed).

        var sevenDaysAgo = DateTime.UtcNow.AddDays(-7);
        var recent = (await _store.Query<VocabularyProgress>()
                .Where(vp => vp.UserId == userId)
                .ToList())
            .Where(vp => vp.LastPracticedAt >= sevenDaysAgo)
            .ToList();

        var totalAttempts = recent.Sum(p => p.TotalAttempts);
        if (recent.Count == 0 || totalAttempts == 0)
            return 0;

        return (double)recent.Sum(p => p.CorrectAttempts) / totalAttempts;
    }

    /// <summary>
    /// Count of the learner's words due for review, not Known, and reachable through one of their resources
    /// (orphan progress rows are never due).
    /// </summary>
    public async Task<int> GetDueVocabCountAsync(DateTime asOfDate, string userId = "")
    {
        if (string.IsNullOrEmpty(userId)) userId = !string.IsNullOrEmpty(ActiveUserId) ? ActiveUserId : string.Empty;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("GetDueVocabCountAsync called without an active user — returning 0 to prevent cross-tenant data leak.");
            return 0;
        }

        return (await LoadDueAsync(asOfDate, userId, default)).Progress.Count;
    }

    /// <summary>
    /// The learner's words due for review with word and resource details for planning. Excludes Known words and
    /// words no resource of theirs reaches.
    /// </summary>
    public async Task<List<VocabularyProgress>> GetDueVocabularyAsync(DateTime asOfDate, string userId = "")
    {
        if (string.IsNullOrEmpty(userId)) userId = !string.IsNullOrEmpty(ActiveUserId) ? ActiveUserId : string.Empty;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("GetDueVocabularyAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<VocabularyProgress>();
        }

        var (due, words) = await LoadDueAsync(asOfDate, userId, default);
        await FillAsync(due, words, includeContextResources: true, default);
        return due;
    }

    /// <summary>
    /// Mapped vocabulary words that have no progress row for this user.
    /// Returned records are synthetic, unsaved progress objects for plan preview only.
    /// </summary>
    public async Task<List<VocabularyProgress>> GetUnseenMappedVocabularyAsync(string userId = "", int limit = 15, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(userId)) userId = !string.IsNullOrEmpty(ActiveUserId) ? ActiveUserId : string.Empty;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("GetUnseenMappedVocabularyAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<VocabularyProgress>();
        }

        if (limit <= 0)
            return new List<VocabularyProgress>();

        var mappings = await OwnedResourceMappingsAsync(userId, ct);
        if (mappings.Count == 0)
            return new List<VocabularyProgress>();

        var mappedWordIds = mappings.Select(m => m.VocabularyWordId).Distinct(StringComparer.Ordinal).ToArray();
        var wordsById = (await _store.Query<VocabularyWord>()
                .Where(word => word.UserProfileId == userId && mappedWordIds.Contains(word.Id))
                .ToList(ct))
            .ToDictionary(word => word.Id, StringComparer.Ordinal);
        var practised = (await _store.Query<VocabularyProgress>()
                .Where(progress => progress.UserId == userId && mappedWordIds.Contains(progress.VocabularyWordId))
                .ToList(ct))
            .Select(progress => progress.VocabularyWordId)
            .ToHashSet(StringComparer.Ordinal);

        var candidates = mappings
            .Where(mapping => wordsById.ContainsKey(mapping.VocabularyWordId)
                && !practised.Contains(mapping.VocabularyWordId))
            .GroupBy(mapping => mapping.VocabularyWordId, StringComparer.Ordinal)
            .Select(group => new
            {
                VocabularyWordId = group.Key,
                ResourceId = group.Select(mapping => mapping.ResourceId).Min(StringComparer.Ordinal)
            })
            .OrderBy(candidate => candidate.VocabularyWordId, StringComparer.Ordinal)
            .Take(limit)
            .ToList();

        var now = DateTime.UtcNow;
        return candidates
            .Select(candidate =>
            {
                var syntheticProgressId = $"unseen-{candidate.VocabularyWordId}";
                return new VocabularyProgress
                {
                    Id = syntheticProgressId,
                    VocabularyWordId = candidate.VocabularyWordId,
                    UserId = userId,
                    MasteryScore = 0f,
                    TotalAttempts = 0,
                    CorrectAttempts = 0,
                    CurrentStreak = 0f,
                    ProductionInStreak = 0,
                    ReviewInterval = 1,
                    EaseFactor = 2.5f,
                    NextReviewDate = null,
                    FirstSeenAt = now,
                    LastPracticedAt = DateTime.MinValue,
                    CreatedAt = now,
                    UpdatedAt = now,
                    VocabularyWord = wordsById[candidate.VocabularyWordId],
                    LearningContexts = new List<VocabularyLearningContext>
                    {
                        new()
                        {
                            Id = $"unseen-context-{candidate.VocabularyWordId}",
                            VocabularyProgressId = syntheticProgressId,
                            LearningResourceId = candidate.ResourceId,
                            Activity = "VocabularyReview",
                            InputMode = "Bootstrap",
                            LearnedAt = now,
                            CreatedAt = now,
                            UpdatedAt = now
                        }
                    }
                };
            })
            .ToList();
    }

    /// <summary>Aggregated progress of the learner's words in one resource (null when none is practised).</summary>
    public async Task<ResourceProgressAggregation?> GetResourceProgressAggregationAsync(string resourceId, string userId = "")
    {
        if (string.IsNullOrEmpty(userId)) userId = !string.IsNullOrEmpty(ActiveUserId) ? ActiveUserId : string.Empty;
        if (string.IsNullOrEmpty(userId))
            return null; // No learner: nothing is read (fail closed).

        var mappings = await _store.Query<ResourceVocabularyMapping>()
            .Where(rvm => rvm.ResourceId == resourceId)
            .ToList();
        var progressByWord = await OwnedProgressByWordAsync(userId, mappings.Select(m => m.VocabularyWordId), default);

        // one row per (mapping, progress) pair, as the original's join
        var rows = mappings
            .SelectMany(mapping => progressByWord[mapping.VocabularyWordId])
            .ToList();
        if (rows.Count == 0)
            return null;

        return new ResourceProgressAggregation
        {
            AverageMasteryScore = rows.Average(p => p.MasteryScore),
            TotalAttempts = rows.Sum(p => p.TotalAttempts),
            TotalCorrectAttempts = rows.Sum(p => p.CorrectAttempts),
            KnownCount = rows.Count(p => p.MasteryScore >= 0.85f && p.ProductionInStreak >= 2)
        };
    }

    /// <summary>Aggregated progress for several resources (resources with no practised word are absent).</summary>
    public async Task<Dictionary<string, ResourceProgressAggregation>> GetMultipleResourceProgressAggregationsAsync(List<string> resourceIds, string userId = "")
    {
        if (string.IsNullOrEmpty(userId)) userId = !string.IsNullOrEmpty(ActiveUserId) ? ActiveUserId : string.Empty;
        if (string.IsNullOrEmpty(userId))
            return new Dictionary<string, ResourceProgressAggregation>(); // No learner: nothing is read (fail closed).

        var ids = resourceIds.Distinct(StringComparer.Ordinal).ToArray();
        var mappings = await _store.Query<ResourceVocabularyMapping>()
            .Where(rvm => ids.Contains(rvm.ResourceId))
            .ToList();
        var progressByWord = await OwnedProgressByWordAsync(userId, mappings.Select(m => m.VocabularyWordId), default);

        return mappings
            .SelectMany(mapping => progressByWord[mapping.VocabularyWordId]
                .Select(progress => new { mapping.ResourceId, Progress = progress }))
            .GroupBy(x => x.ResourceId, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => new ResourceProgressAggregation
                {
                    AverageMasteryScore = g.Average(x => x.Progress.MasteryScore),
                    TotalAttempts = g.Sum(x => x.Progress.TotalAttempts),
                    TotalCorrectAttempts = g.Sum(x => x.Progress.CorrectAttempts),
                    KnownCount = g.Count(x => x.Progress.MasteryScore >= 0.8f)
                },
                StringComparer.Ordinal);
    }

    /// <summary>Overall progress aggregation of the learner's own words (null when none is practised).</summary>
    public async Task<ResourceProgressAggregation?> GetOverallProgressAggregationAsync(string userId = "")
    {
        if (string.IsNullOrEmpty(userId)) userId = !string.IsNullOrEmpty(ActiveUserId) ? ActiveUserId : string.Empty;
        if (string.IsNullOrEmpty(userId))
            return null; // No learner: nothing is read (fail closed).

        var (rows, _) = await LoadOwnedProgressAsync(userId, null, default);
        if (rows.Count == 0)
            return null;

        return new ResourceProgressAggregation
        {
            AverageMasteryScore = rows.Average(p => p.MasteryScore),
            TotalAttempts = rows.Sum(p => p.TotalAttempts),
            TotalCorrectAttempts = rows.Sum(p => p.CorrectAttempts),
            KnownCount = rows.Count(p => p.MasteryScore >= 0.8f)
        };
    }

    // ===== helpers =====

    /// <summary>
    /// The learner's progress rows whose word is recorded to them (optionally only for <paramref name="wordIds"/>),
    /// and those words by id.
    /// </summary>
    private async Task<(List<VocabularyProgress> Progress, Dictionary<string, VocabularyWord> Words)> LoadOwnedProgressAsync(
        string userId, IEnumerable<string>? wordIds, CancellationToken ct)
    {
        var query = _store.Query<VocabularyProgress>().Where(vp => vp.UserId == userId);
        if (wordIds is not null)
        {
            var ids = wordIds.Distinct(StringComparer.Ordinal).ToArray();
            query = query.Where(vp => ids.Contains(vp.VocabularyWordId));
        }
        var progress = await query.ToListAsync(ct);
        if (progress.Count == 0)
            return (progress, new Dictionary<string, VocabularyWord>(StringComparer.Ordinal));

        var words = await OwnedWordsAsync(userId, progress.Select(p => p.VocabularyWordId), ct);
        return (progress.Where(p => words.ContainsKey(p.VocabularyWordId)).ToList(), words);
    }

    /// <summary>The learner's own words among <paramref name="ids"/>, by id.</summary>
    private async Task<Dictionary<string, VocabularyWord>> OwnedWordsAsync(
        string userId, IEnumerable<string> ids, CancellationToken ct)
    {
        var wanted = ids.Distinct(StringComparer.Ordinal).ToArray();
        if (wanted.Length == 0)
            return new Dictionary<string, VocabularyWord>(StringComparer.Ordinal);

        return (await _store.Query<VocabularyWord>()
                .Where(word => word.UserProfileId == userId && wanted.Contains(word.Id))
                .ToList(ct))
            .ToDictionary(word => word.Id, StringComparer.Ordinal);
    }

    private async Task<HashSet<string>> OwnedWordIdsAsync(string userId, IEnumerable<string> ids, CancellationToken ct)
        => (await OwnedWordsAsync(userId, ids, ct)).Keys.ToHashSet(StringComparer.Ordinal);

    /// <summary>The mappings of the learner's own resources.</summary>
    private async Task<List<ResourceVocabularyMapping>> OwnedResourceMappingsAsync(string userId, CancellationToken ct)
    {
        var resourceIds = (await _store.Query<LearningResource>()
                .Where(resource => resource.UserProfileId == userId)
                .ToList(ct))
            .Select(resource => resource.Id)
            .ToArray();
        if (resourceIds.Length == 0)
            return new List<ResourceVocabularyMapping>();

        return await _store.Query<ResourceVocabularyMapping>()
            .Where(mapping => resourceIds.Contains(mapping.ResourceId))
            .ToListAsync(ct);
    }

    /// <summary>Word ids that one of the learner's own resources links.</summary>
    private async Task<HashSet<string>> ReachableWordIdsAsync(string userId, CancellationToken ct)
        => (await OwnedResourceMappingsAsync(userId, ct))
            .Select(mapping => mapping.VocabularyWordId)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>The learner's progress rows on their own words among <paramref name="wordIds"/>, by word.</summary>
    private async Task<ILookup<string, VocabularyProgress>> OwnedProgressByWordAsync(
        string userId, IEnumerable<string> wordIds, CancellationToken ct)
    {
        var ids = wordIds.ToList();
        if (ids.Count == 0)
            return Array.Empty<VocabularyProgress>().ToLookup(p => p.VocabularyWordId, StringComparer.Ordinal);

        var (progress, _) = await LoadOwnedProgressAsync(userId, ids, ct);
        return progress.ToLookup(p => p.VocabularyWordId, StringComparer.Ordinal);
    }

    /// <summary>Due (NextReviewDate at or before <paramref name="asOfDate"/>), not Known, own and reachable rows.</summary>
    private async Task<(List<VocabularyProgress> Progress, Dictionary<string, VocabularyWord> Words)> LoadDueAsync(
        DateTime asOfDate, string userId, CancellationToken ct)
    {
        var mode = await _store.GetLearningModeAsync(userId, ct);
        var notKnown = VocabularyKnownRule.IsNotKnownExpression(mode).Compile();

        var candidates = (await _store.Query<VocabularyProgress>()
                .Where(vp => vp.UserId == userId && vp.NextReviewDate != null)
                .ToList(ct))
            .Where(vp => vp.NextReviewDate <= asOfDate)
            .Where(notKnown)
            .ToList();
        if (candidates.Count == 0)
            return (candidates, new Dictionary<string, VocabularyWord>(StringComparer.Ordinal));

        var words = await OwnedWordsAsync(userId, candidates.Select(p => p.VocabularyWordId), ct);
        var reachable = await ReachableWordIdsAsync(userId, ct);
        var due = candidates
            .Where(p => words.ContainsKey(p.VocabularyWordId) && reachable.Contains(p.VocabularyWordId))
            .ToList();
        return (due, words);
    }

    /// <summary>
    /// Loads the navigation properties the original's Include loaded: the word, the learning contexts (with their
    /// progress back-reference) and, when asked, each context's resource.
    /// </summary>
    private async Task FillAsync(
        List<VocabularyProgress> items, Dictionary<string, VocabularyWord>? words,
        bool includeContextResources, CancellationToken ct)
    {
        if (items.Count == 0)
            return;

        if (words is null)
        {
            var wordIds = items.Select(p => p.VocabularyWordId).Distinct(StringComparer.Ordinal).ToArray();
            words = (await _store.Query<VocabularyWord>()
                    .Where(word => wordIds.Contains(word.Id))
                    .ToList(ct))
                .ToDictionary(word => word.Id, StringComparer.Ordinal);
        }

        var progressIds = items.Select(p => p.Id).Distinct(StringComparer.Ordinal).ToArray();
        var contexts = await _store.Query<VocabularyLearningContext>()
            .Where(context => progressIds.Contains(context.VocabularyProgressId))
            .ToList(ct);

        var resources = new Dictionary<string, LearningResource>(StringComparer.Ordinal);
        if (includeContextResources)
        {
            var resourceIds = contexts
                .Where(context => !string.IsNullOrEmpty(context.LearningResourceId))
                .Select(context => context.LearningResourceId!)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (resourceIds.Length > 0)
            {
                resources = (await _store.Query<LearningResource>()
                        .Where(resource => resourceIds.Contains(resource.Id))
                        .ToList(ct))
                    .ToDictionary(resource => resource.Id, StringComparer.Ordinal);
            }
        }

        var contextsByProgress = contexts.ToLookup(context => context.VocabularyProgressId, StringComparer.Ordinal);
        foreach (var progress in items)
        {
            if (words.TryGetValue(progress.VocabularyWordId, out var word))
                progress.VocabularyWord = word;

            progress.LearningContexts = contextsByProgress[progress.Id].ToList();
            foreach (var context in progress.LearningContexts)
            {
                context.VocabularyProgress = progress;
                if (context.LearningResourceId is { } resourceId && resources.TryGetValue(resourceId, out var resource))
                    context.LearningResource = resource;
            }
        }
    }

    /// <summary>
    /// The last UTC instant of the learner's local today (<see cref="PlanDateContextExtensions.DueCutoffUtc(IPlanDateContext)"/>).
    /// Uses the registered <see cref="IPlanDateContext"/>; until the services register one, the device's time zone.
    /// </summary>
    private DateTime DueCutoffUtc()
    {
        var context = _serviceProvider.GetService<IPlanDateContext>();
        if (context is not null)
            return context.DueCutoffUtc();

        var zone = TimeZoneInfo.Local;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone));
        var nextMidnight = today.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(nextMidnight))
            nextMidnight = nextMidnight.AddHours(1);
        return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(nextMidnight, zone), DateTimeKind.Utc).AddTicks(-1);
    }
}

/// <summary>
/// DTO for aggregated resource progress data
/// </summary>
public class ResourceProgressAggregation
{
    public double AverageMasteryScore { get; set; }
    public int TotalAttempts { get; set; }
    public int TotalCorrectAttempts { get; set; }
    public int KnownCount { get; set; }

    public double CorrectRate => TotalAttempts > 0 ? (double)TotalCorrectAttempts / TotalAttempts : 0;
}
