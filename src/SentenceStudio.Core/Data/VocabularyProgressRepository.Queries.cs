using Microsoft.Extensions.Logging;
using SentenceStudio.Application.Vocabulary;
using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>
/// The projection-only read side of a learner's vocabulary.
/// </summary>
/// <remarks>
/// Every query starts from the learner's own words and progress; a guessed identifier never reaches another
/// learner's word. <see cref="GetProgressFactsAsync"/> deliberately carries no terms. Text matching is the original's
/// SQLite LIKE (a case-insensitive substring), done in memory.
/// </remarks>
public partial class VocabularyProgressRepository
{
    public async Task<int> CountTrackedWordsAsync(
        string userProfileId,
        CancellationToken cancellationToken = default)
    {
        if (!HasWordOwner(userProfileId, nameof(CountTrackedWordsAsync)))
        {
            return 0;
        }

        // Progress follows its word: only the learner's own words (the one ownership rule).
        var (progress, _) = await LoadOwnedProgressAsync(userProfileId, null, cancellationToken);
        return progress.Count;
    }

    public async Task<VocabularyCountFacts> GetVocabularyCountsAsync(
        string userProfileId,
        CancellationToken cancellationToken = default)
    {
        // Checked here, not left to GetVocabSummaryCountsAsync: that method falls back to the
        // active user when it is handed no owner, and a coach read must never guess one.
        if (!HasWordOwner(userProfileId, nameof(GetVocabularyCountsAsync)))
        {
            return VocabularyCountFacts.Empty;
        }

        // The dashboard's own query, so the two numbers cannot drift apart.
        var (newCount, learning, familiar, review, known) = await GetVocabSummaryCountsAsync(userProfileId);
        cancellationToken.ThrowIfCancellationRequested();

        var allOwned = await _store.Query<VocabularyWord>()
            .OwnedBy(userProfileId)
            .CountAsync(cancellationToken);

        return new VocabularyCountFacts(newCount, learning, familiar, review, known, allOwned);
    }

    public async Task<IReadOnlyList<VocabularyProgressFacts>> GetProgressFactsAsync(
        string userProfileId,
        CancellationToken cancellationToken = default)
    {
        if (!HasWordOwner(userProfileId, nameof(GetProgressFactsAsync)))
        {
            return [];
        }

        var (progress, _) = await LoadOwnedProgressAsync(userProfileId, null, cancellationToken);
        return progress
            .Select(p => new VocabularyProgressFacts(
                p.MasteryScore,
                p.ProductionInStreak,
                p.TotalAttempts,
                p.CorrectAttempts,
                p.IsUserDeclared,
                p.VerificationState,
                p.NextReviewDate))
            .ToList();
    }

    public async Task<IReadOnlyList<string?>> GetDueWordTagsAsync(
        string userProfileId,
        DateTime asOfUtc,
        CancellationToken cancellationToken = default)
    {
        if (!HasWordOwner(userProfileId, nameof(GetDueWordTagsAsync)))
        {
            return [];
        }

        // A Known word is never due, so its tags are not focus areas.
        var mode = await _store.GetLearningModeAsync(userProfileId, cancellationToken);
        var notKnown = VocabularyKnownRule.IsNotKnownExpression(mode).Compile();
        var due = (await _store.Query<VocabularyProgress>()
                .Where(p => p.UserId == userProfileId && p.NextReviewDate != null)
                .ToList(cancellationToken))
            .Where(p => p.NextReviewDate <= asOfUtc)
            .Where(notKnown)
            .ToList();
        var words = await OwnedWordsAsync(userProfileId, due.Select(p => p.VocabularyWordId), cancellationToken);

        return due
            .Where(p => words.ContainsKey(p.VocabularyWordId))
            .Select(p => words[p.VocabularyWordId].Tags)
            .ToList();
    }

    public async Task<VocabularyWordPage> SearchUndueWordsAsync(
        string userProfileId,
        string? query,
        int maxResults,
        DateTime asOfUtc,
        CancellationToken cancellationToken = default)
    {
        if (!HasWordOwner(userProfileId, nameof(SearchUndueWordsAsync)) || maxResults <= 0)
        {
            return new VocabularyWordPage(0, 0, []);
        }

        // The learner's tracked words, narrowed by the query. Deliberately `is not null`: an empty
        // string that survived sanitising is still a query the caller asked for.
        var (progress, words) = await LoadOwnedProgressAsync(userProfileId, null, cancellationToken);
        var matched = progress
            .Where(p => query is null || MatchesQuery(words[p.VocabularyWordId], query))
            .ToList();

        // Being due for review is a scheduling fact the learner can see in their own app, not a
        // secret (issue 258): a due word is listed like any other.
        var summaries = matched
            .OrderByDescending(p => p.MasteryScore)
            .Take(maxResults)
            .Select(p =>
            {
                var w = words[p.VocabularyWordId];
                return new VocabularyWordSummary(
                    w.Id,
                    w.TargetLanguageTerm,
                    w.NativeLanguageTerm,
                    w.Lemma,
                    w.Language,
                    w.Tags,
                    p.MasteryScore,
                    p.LastPracticedAt,
                    p.IsUserDeclared);
            })
            .ToList();

        return new VocabularyWordPage(matched.Count, matched.Count, summaries);
    }

    public async Task<VocabularyWordPage> SearchOwnedWordsAsync(
        string userProfileId,
        VocabularySearchFilter filter,
        int maxResults,
        DateTime asOfUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (!HasWordOwner(userProfileId, nameof(SearchOwnedWordsAsync)) || maxResults <= 0)
        {
            return new VocabularyWordPage(0, 0, []);
        }

        IEnumerable<VocabularyWord> words = await _store.Query<VocabularyWord>()
            .OwnedBy(userProfileId)
            .ToList(cancellationToken);

        if (filter.Query is { } query)
        {
            words = words.Where(w => MatchesQuery(w, query));
        }

        if (filter.Tag is { } tag)
        {
            // Tags are stored comma separated, sometimes with spaces. Matched whole, so "food"
            // does not find "seafood", and without case, so "Food" finds "food".
            var needle = "," + tag.Replace(" ", string.Empty).ToLowerInvariant() + ",";
            words = words.Where(w => w.Tags != null
                && ("," + w.Tags.Replace(" ", string.Empty).ToLowerInvariant() + ",").Contains(needle, StringComparison.Ordinal));
        }

        if (filter.ResourceId is { } resourceId)
        {
            // Only the learner's own resource counts; another learner's identifier matches nothing.
            var resource = await _store.Get<LearningResource>(resourceId, cancellationToken: cancellationToken);
            var linked = new HashSet<string>(StringComparer.Ordinal);
            if (resource is not null && resource.UserProfileId == userProfileId)
            {
                linked = (await _store.Query<ResourceVocabularyMapping>()
                        .Where(m => m.ResourceId == resourceId)
                        .ToList(cancellationToken))
                    .Select(m => m.VocabularyWordId)
                    .ToHashSet(StringComparer.Ordinal);
            }
            words = words.Where(w => linked.Contains(w.Id));
        }

        var wordList = words.ToList();
        var progressByWord = (await _store.Query<VocabularyProgress>()
                .Where(p => p.UserId == userProfileId)
                .ToList(cancellationToken))
            .GroupBy(p => p.VocabularyWordId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        // Scheduling facts only, no terms; terms are read for the returned page alone.
        var rows = wordList
            .Select(w =>
            {
                progressByWord.TryGetValue(w.Id, out var p);
                return new
                {
                    w.Id,
                    HasProgress = p != null,
                    MasteryScore = p != null ? p.MasteryScore : 0f,
                    ProductionInStreak = p != null ? p.ProductionInStreak : 0,
                    TotalAttempts = p != null ? p.TotalAttempts : 0,
                    IsUserDeclared = p != null && p.IsUserDeclared,
                    VerificationState = p != null ? p.VerificationState : VerificationStatus.None,
                    NextReviewDate = p?.NextReviewDate,
                    LastPracticedAt = p != null ? (DateTime?)p.LastPracticedAt : null,
                    w.CreatedAt
                };
            })
            .Where(r => filter.IncludeNeverPracticed || r.HasProgress)
            .ToList();

        if (filter.Status is { } status)
        {
            // A status search classifies term-free rows with the one Known rule, as the dashboard's own count does.
            var mode = await _store.GetLearningModeAsync(userProfileId, cancellationToken);
            rows = rows
                .Where(r => IsInStatus(status, r.HasProgress, r.MasteryScore, r.ProductionInStreak,
                    r.TotalAttempts, r.VerificationState, r.NextReviewDate, asOfUtc, mode))
                .ToList();
        }

        var matched = rows.Count;
        var eligibleCount = rows.Count;
        var page = rows
            .OrderByDescending(r => r.HasProgress)
            .ThenByDescending(r => r.MasteryScore)
            .ThenBy(r => r.CreatedAt)
            .Take(maxResults)
            .ToList();

        var terms = wordList.ToDictionary(w => w.Id, StringComparer.Ordinal);
        var summaries = page
            .Select(r =>
            {
                var t = terms[r.Id];
                return new VocabularyWordSummary(
                    t.Id, t.TargetLanguageTerm, t.NativeLanguageTerm, t.Lemma, t.Language, t.Tags,
                    r.MasteryScore, r.LastPracticedAt, r.IsUserDeclared, r.HasProgress);
            })
            .ToList();

        return new VocabularyWordPage(matched, eligibleCount, summaries);
    }

    /// <summary>The original's <c>LIKE '%query%'</c> on the target term, native term or lemma (case-insensitive).</summary>
    private static bool MatchesQuery(VocabularyWord word, string query) =>
        (word.TargetLanguageTerm?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || (word.NativeLanguageTerm?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        || (word.Lemma?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// The dashboard's predicate for one tile (GetVocabSummaryCountsAsync), with Known from the one
    /// rule and the learner's mode. A Known word is in no other tile; Familiar is no longer a status.
    /// </summary>
    private static bool IsInStatus(
        VocabularySearchStatus status, bool hasProgress, float mastery, int productionInStreak,
        int totalAttempts, VerificationStatus mark, DateTime? nextReview,
        DateTime asOfUtc, LearningMode mode)
    {
        var known = hasProgress && VocabularyKnownRule.IsKnown(mode, mark, mastery, productionInStreak, totalAttempts);
        var due = nextReview != null && nextReview <= asOfUtc;

        return status switch
        {
            VocabularySearchStatus.New => !hasProgress || (totalAttempts == 0 && !known && !due),
            VocabularySearchStatus.Familiar => false,
            VocabularySearchStatus.Known => known,
            VocabularySearchStatus.Learning => hasProgress && !known && totalAttempts > 0 && !due,
            VocabularySearchStatus.Review => hasProgress && !known && due,
            _ => false
        };
    }

    public async Task<IReadOnlyList<VocabularyWordSummary>> GetOwnedWordsAsync(
        string userProfileId,
        IReadOnlyCollection<string> wordIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(wordIds);
        if (!HasWordOwner(userProfileId, nameof(GetOwnedWordsAsync)) || wordIds.Count == 0)
        {
            return [];
        }

        var ids = wordIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        var words = await _store.Query<VocabularyWord>()
            .OwnedBy(userProfileId)
            .Where(w => ids.Contains(w.Id))
            .ToList(cancellationToken);
        var progress = (await _store.Query<VocabularyProgress>()
                .Where(p => p.UserId == userProfileId && ids.Contains(p.VocabularyWordId))
                .ToList(cancellationToken))
            .ToLookup(p => p.VocabularyWordId, StringComparer.Ordinal);

        // a left join: one row per (word, progress row), or one with no progress
        return words
            .SelectMany(w => progress[w.Id].Any()
                ? progress[w.Id].Select(p => Summary(w, p))
                : [Summary(w, null)])
            .ToList();
    }

    private static VocabularyWordSummary Summary(VocabularyWord w, VocabularyProgress? p) =>
        new(
            w.Id,
            w.TargetLanguageTerm,
            w.NativeLanguageTerm,
            w.Lemma,
            w.Language,
            w.Tags,
            p != null ? p.MasteryScore : 0f,
            p != null ? p.LastPracticedAt : null,
            p != null && p.IsUserDeclared,
            p != null);

    public async Task<VocabularyWordDetailFacts?> GetTrackedWordAsync(
        string userProfileId,
        string wordId,
        CancellationToken cancellationToken = default)
    {
        if (!HasWordOwner(userProfileId, nameof(GetTrackedWordAsync)) || string.IsNullOrWhiteSpace(wordId))
        {
            return null;
        }

        // The word's owner is the check; progress is read when it exists. A word the learner owns
        // and has never practised has no progress row (issue 804).
        var w = await _store.Get<VocabularyWord>(wordId, cancellationToken: cancellationToken);
        if (w is null || w.UserProfileId != userProfileId)
            return null;

        var p = await _store.Query<VocabularyProgress>()
            .Where(row => row.UserId == userProfileId && row.VocabularyWordId == wordId)
            .FirstOrDefault(cancellationToken);

        return new VocabularyWordDetailFacts(
            w.Id,
            w.TargetLanguageTerm,
            w.NativeLanguageTerm,
            w.Lemma,
            w.Language,
            w.Tags,
            p != null ? p.MasteryScore : 0f,
            p != null ? p.LastPracticedAt : null,
            p != null ? p.TotalAttempts : 0,
            p != null ? p.CorrectAttempts : 0,
            p != null && p.IsUserDeclared);
    }

    public async Task<VocabularyExampleSentencePage?> GetWordExampleSentencesAsync(
        string userProfileId,
        string wordId,
        int maxResults,
        DateTime asOfUtc,
        CancellationToken cancellationToken = default)
    {
        if (!HasWordOwner(userProfileId, nameof(GetWordExampleSentencesAsync))
            || string.IsNullOrWhiteSpace(wordId))
        {
            return null;
        }

        var word = await _store.Get<VocabularyWord>(wordId, cancellationToken: cancellationToken);
        if (word is null || word.UserProfileId != userProfileId)
        {
            return null;
        }

        // This learner's progress row says the review is due now. Reported as a fact only.
        var isDue = (await _store.Query<VocabularyProgress>()
                .Where(p => p.UserId == userProfileId
                    && p.VocabularyWordId == wordId
                    && p.NextReviewDate != null)
                .ToList(cancellationToken))
            .Any(p => p.NextReviewDate <= asOfUtc);

        var owned = await _store.Query<ExampleSentence>()
            .OwnedBy(userProfileId)
            .Where(e => e.VocabularyWordId == wordId)
            .ToList(cancellationToken);

        var total = owned.Count;
        if (total == 0 || maxResults <= 0)
        {
            return new VocabularyExampleSentencePage(word.Id, word.TargetLanguageTerm, isDue, total, []);
        }

        var sentences = owned
            .OrderByDescending(e => e.IsCore)
            .ThenBy(e => e.CreatedAt)
            .Take(maxResults)
            .Select(e => new VocabularyExampleSentenceFacts(e.Id, e.TargetSentence, e.NativeSentence, e.IsCore))
            .ToList();

        // Due or not, the learner's own sentences are returned (issue 258); the flag is a fact.
        return new VocabularyExampleSentencePage(word.Id, word.TargetLanguageTerm, isDue, total, sentences);
    }

    private bool HasWordOwner(string userProfileId, string method)
    {
        if (!string.IsNullOrWhiteSpace(userProfileId))
        {
            return true;
        }

        _logger.LogWarning(
            "VocabularyProgressRepository.{Method} called without an owner — returning empty to prevent cross-tenant data leak.",
            method);
        return false;
    }
}
