using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Data;
using Shiny.DocumentDb;

namespace SentenceStudio.Repositories;

/// <summary>
/// Repository for MinimalPairSession and MinimalPairAttempt documents: creating sessions, recording attempts, and
/// practice history. Every call takes the owner explicitly: an empty owner reads nothing and writes nothing, and
/// another owner's sessions, pairs and attempts are never touched.
/// </summary>
[Singleton(AsSelf = true)]
public class MinimalPairSessionRepository
{
    private readonly IDocumentStore _store;
    private readonly ILogger<MinimalPairSessionRepository> _logger;

    public MinimalPairSessionRepository(IDocumentStore store, ILogger<MinimalPairSessionRepository> logger)
    {
        _store = store;
        _logger = logger;
    }

    #region Session Management

    /// <summary>Starts a new minimal pair practice session; null when the owner is absent.</summary>
    /// <param name="mode">Practice mode: "Focus" (one pair), "Mixed" (multiple pairs), or "Adaptive"</param>
    /// <param name="plannedTrialCount">Optional number of planned trials (null for open-ended)</param>
    public async Task<MinimalPairSession?> StartSessionAsync(string userId, string mode, int? plannedTrialCount = null)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("MinimalPairSessionRepository.StartSessionAsync refused an absent owner.");
            return null;
        }

        var session = new MinimalPairSession
        {
            UserId = userId,
            Mode = mode,
            PlannedTrialCount = plannedTrialCount,
            StartedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        await _store.Insert(session);
        return session;
    }

    /// <summary>Ends the owner's session by setting the EndedAt timestamp.</summary>
    public async Task<bool> EndSessionAsync(string userId, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("MinimalPairSessionRepository.EndSessionAsync refused an absent owner.");
            return false;
        }

        var session = await OwnedSessionAsync(userId, sessionId);
        if (session == null)
        {
            return false;
        }

        session.EndedAt = DateTime.UtcNow;
        session.UpdatedAt = DateTime.UtcNow;
        await _store.Update(session);
        return true;
    }

    /// <summary>
    /// Gets the owner's session by ID, with its attempts (ordered by sequence) and each attempt's pair (with its
    /// words), prompt word and selected word.
    /// </summary>
    public async Task<MinimalPairSession?> GetSessionByIdAsync(string userId, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return null;

        var session = await OwnedSessionAsync(userId, sessionId);
        if (session is null)
            return null;

        var attempts = await _store.Query<MinimalPairAttempt>()
            .Where(a => a.SessionId == session.Id)
            .ToList();
        var loaded = await FillAttemptsAsync(attempts, includePairs: true);
        foreach (var attempt in loaded)
        {
            attempt.Session = session;
        }
        session.Attempts = loaded.OrderBy(a => a.SequenceNumber).ToList();
        return session;
    }

    /// <summary>Gets the owner's sessions, most recent first.</summary>
    public async Task<List<MinimalPairSession>> GetUserSessionsAsync(string userId, int limit = 20)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return new List<MinimalPairSession>();

        return await _store.Query<MinimalPairSession>()
            .Where(s => s.UserId == userId)
            .OrderByDescending(s => s.StartedAt)
            .Paginate(0, limit)
            .ToListAsync();
    }

    #endregion

    #region Attempt Recording

    /// <summary>
    /// Records a single trial attempt within a session. Null (nothing written) unless the owner is present, the
    /// session and pair are the owner's, and both words belong to the pair.
    /// </summary>
    public async Task<MinimalPairAttempt?> RecordAttemptAsync(
        string userId,
        string sessionId,
        string pairId,
        string promptWordId,
        string selectedWordId,
        bool isCorrect)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("MinimalPairSessionRepository.RecordAttemptAsync refused an absent owner.");
            return null;
        }

        if (await OwnedSessionAsync(userId, sessionId) is null)
        {
            _logger.LogWarning("MinimalPairSessionRepository.RecordAttemptAsync refused a session the owner does not own.");
            return null;
        }

        var pair = string.IsNullOrWhiteSpace(pairId) ? null : await _store.Get<MinimalPair>(pairId);
        if (pair == null || pair.UserId != userId || !InPair(pair, promptWordId) || !InPair(pair, selectedWordId))
        {
            _logger.LogWarning("MinimalPairSessionRepository.RecordAttemptAsync refused a pair or word the owner does not own.");
            return null;
        }

        // The next sequence number for this session
        var last = await _store.Query<MinimalPairAttempt>()
            .Where(a => a.SessionId == sessionId)
            .OrderByDescending(a => a.SequenceNumber)
            .FirstOrDefault();
        var maxSequence = last?.SequenceNumber ?? 0;

        var attempt = new MinimalPairAttempt
        {
            UserId = userId,
            SessionId = sessionId,
            PairId = pairId,
            PromptWordId = promptWordId,
            SelectedWordId = selectedWordId,
            IsCorrect = isCorrect,
            SequenceNumber = maxSequence + 1,
            CreatedAt = DateTime.UtcNow
        };

        await _store.Insert(attempt);
        return attempt;
    }

    /// <summary>
    /// Gets all attempts for the owner's session, ordered by sequence number, with pair (and its words), prompt word
    /// and selected word.
    /// </summary>
    public async Task<List<MinimalPairAttempt>> GetSessionAttemptsAsync(string userId, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return new List<MinimalPairAttempt>();

        var attempts = await _store.Query<MinimalPairAttempt>()
            .Where(a => a.SessionId == sessionId && a.UserId == userId)
            .ToList();
        return (await FillAttemptsAsync(attempts, includePairs: true))
            .OrderBy(a => a.SequenceNumber)
            .ToList();
    }

    #endregion

    #region Analytics & History

    /// <summary>
    /// Practice history for a specific minimal pair across all sessions, most recent first, with prompt and selected
    /// words.
    /// </summary>
    public async Task<List<MinimalPairAttempt>> GetPairHistoryAsync(string userId, string pairId, int limit = 50)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return new List<MinimalPairAttempt>();

        var attempts = await _store.Query<MinimalPairAttempt>()
            .Where(a => a.UserId == userId && a.PairId == pairId)
            .OrderByDescending(a => a.CreatedAt)
            .Paginate(0, limit)
            .ToList();
        return (await FillAttemptsAsync(attempts, includePairs: false))
            .OrderByDescending(a => a.CreatedAt)
            .ToList();
    }

    /// <summary>Accuracy statistics for a specific pair.</summary>
    public async Task<(int TotalAttempts, int Correct, double AccuracyPercent)> GetPairAccuracyAsync(string userId, string pairId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return (0, 0, 0);

        var attempts = await _store.Query<MinimalPairAttempt>()
            .Where(a => a.UserId == userId && a.PairId == pairId)
            .ToList();
        return Accuracy(attempts);
    }

    /// <summary>Statistics (total attempts, correct, accuracy) for the owner's session.</summary>
    public async Task<(int TotalAttempts, int Correct, double AccuracyPercent)> GetSessionAccuracyAsync(string userId, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return (0, 0, 0);

        var attempts = await _store.Query<MinimalPairAttempt>()
            .Where(a => a.SessionId == sessionId && a.UserId == userId)
            .ToList();
        return Accuracy(attempts);
    }

    #endregion

    private static (int TotalAttempts, int Correct, double AccuracyPercent) Accuracy(IReadOnlyCollection<MinimalPairAttempt> attempts)
    {
        var total = attempts.Count;
        var correct = attempts.Count(a => a.IsCorrect);
        var accuracy = total > 0 ? (double)correct / total * 100 : 0;
        return (total, correct, accuracy);
    }

    private async Task<MinimalPairSession?> OwnedSessionAsync(string userId, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;
        var session = await _store.Get<MinimalPairSession>(sessionId);
        return session is not null && session.UserId == userId ? session : null;
    }

    /// <summary>
    /// Fills each attempt's <see cref="MinimalPairAttempt.PromptWord"/> and <see cref="MinimalPairAttempt.SelectedWord"/>
    /// and, with <paramref name="includePairs"/>, its <see cref="MinimalPairAttempt.Pair"/> with the pair's two words.
    /// </summary>
    private async Task<List<MinimalPairAttempt>> FillAttemptsAsync(IReadOnlyCollection<MinimalPairAttempt> attempts, bool includePairs)
    {
        var list = attempts.ToList();
        if (list.Count == 0)
            return list;

        var pairs = new Dictionary<string, MinimalPair>(StringComparer.Ordinal);
        if (includePairs)
        {
            var pairIds = list.Select(a => a.PairId).Distinct(StringComparer.Ordinal).ToArray();
            pairs = (await _store.Query<MinimalPair>()
                    .Where(p => pairIds.Contains(p.Id))
                    .ToList())
                .ToDictionary(p => p.Id, StringComparer.Ordinal);
        }

        var wordIds = list
            .SelectMany(a => new[] { a.PromptWordId, a.SelectedWordId })
            .Concat(pairs.Values.SelectMany(p => new[] { p.VocabularyWordAId, p.VocabularyWordBId }))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var words = (await _store.Query<VocabularyWord>()
                .Where(w => wordIds.Contains(w.Id))
                .ToList())
            .ToDictionary(w => w.Id, StringComparer.Ordinal);

        foreach (var pair in pairs.Values)
        {
            pair.VocabularyWordA = words.GetValueOrDefault(pair.VocabularyWordAId);
            pair.VocabularyWordB = words.GetValueOrDefault(pair.VocabularyWordBId);
        }
        foreach (var attempt in list)
        {
            attempt.PromptWord = words.GetValueOrDefault(attempt.PromptWordId);
            attempt.SelectedWord = words.GetValueOrDefault(attempt.SelectedWordId);
            if (includePairs)
                attempt.Pair = pairs.GetValueOrDefault(attempt.PairId);
        }
        return list;
    }

    private static bool InPair(MinimalPair pair, string wordId) =>
        pair.VocabularyWordAId == wordId || pair.VocabularyWordBId == wordId;
}
