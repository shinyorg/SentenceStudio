using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Data;
using Shiny.DocumentDb;

namespace SentenceStudio.Repositories;

/// <summary>
/// Repository for managing MinimalPair documents. Pairs are normalized (A &lt; B, ordinal).
/// Every call takes the owner explicitly: an empty owner reads nothing and writes nothing, and another owner's pair is
/// never read, changed or deleted. A pair is shown only while both of its words are the owner's.
/// </summary>
[Singleton(AsSelf = true)]
public class MinimalPairRepository
{
    private readonly IDocumentStore _store;
    private readonly ILogger<MinimalPairRepository> _logger;

    public MinimalPairRepository(IDocumentStore store, ILogger<MinimalPairRepository> logger)
    {
        _store = store;
        _logger = logger;
    }

    /// <summary>
    /// Creates a new minimal pair. Automatically normalizes word IDs so that A &lt; B.
    /// </summary>
    /// <returns>
    /// The created MinimalPair, or null if the owner is absent, the words are the same, either word is not the owner's
    /// vocabulary, or the pair already exists.
    /// </returns>
    public async Task<MinimalPair?> CreatePairAsync(string userId, string wordAId, string wordBId, string? contrastLabel = null)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("MinimalPairRepository.CreatePairAsync refused an absent owner.");
            return null;
        }
        if (string.IsNullOrWhiteSpace(wordAId) || string.IsNullOrWhiteSpace(wordBId)
            || string.Equals(wordAId, wordBId, StringComparison.Ordinal))
            return null;

        var (normalizedA, normalizedB) = Normalize(wordAId, wordBId);

        // Both words must be the owner's vocabulary (the words the create page lists).
        var ownedCount = await _store.Query<VocabularyWord>().OwnedBy(userId)
            .Where(word => word.Id == normalizedA || word.Id == normalizedB)
            .Count();
        if (ownedCount != 2)
        {
            _logger.LogWarning("MinimalPairRepository.CreatePairAsync refused words that are not the owner's vocabulary.");
            return null;
        }

        if (await PairExistsAsync(userId, normalizedA, normalizedB))
            return null; // Duplicate pair

        var pair = new MinimalPair
        {
            Id = SentenceStudio.Services.SyncIds.MinimalPair(userId, normalizedA, normalizedB),
            UserId = userId,
            VocabularyWordAId = normalizedA,
            VocabularyWordBId = normalizedB,
            ContrastLabel = contrastLabel,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        try
        {
            await _store.Insert(pair);
        }
        catch (UniqueConstraintException)
        {
            // created concurrently: a duplicate, as above
            return null;
        }
        return pair;
    }

    /// <summary>Gets all minimal pairs for a user, with their vocabulary words.</summary>
    public async Task<List<MinimalPair>> GetUserPairsAsync(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("MinimalPairRepository.GetUserPairsAsync called without an owner; returning no pairs.");
            return new List<MinimalPair>();
        }

        var pairs = await _store.Query<MinimalPair>()
            .Where(p => p.UserId == userId)
            .ToList();
        return (await WithOwnedWordsAsync(pairs, userId))
            .OrderBy(p => p.CreatedAt)
            .ToList();
    }

    /// <summary>
    /// Gets the owner's minimal pair by ID, with its vocabulary words. Null for an absent owner or a pair owned by
    /// anyone else.
    /// </summary>
    public async Task<MinimalPair?> GetPairByIdAsync(string userId, string pairId)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(pairId))
            return null;

        var pair = await _store.Get<MinimalPair>(pairId);
        if (pair is null || pair.UserId != userId)
            return null;
        return (await WithOwnedWordsAsync([pair], userId)).FirstOrDefault();
    }

    /// <summary>Checks if a minimal pair exists for the given word IDs (order-independent).</summary>
    public async Task<bool> PairExistsAsync(string userId, string wordAId, string wordBId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return false;

        var (normalizedA, normalizedB) = Normalize(wordAId, wordBId);

        return await _store.Query<MinimalPair>()
            .Where(p =>
                p.UserId == userId &&
                p.VocabularyWordAId == normalizedA &&
                p.VocabularyWordBId == normalizedB)
            .Any();
    }

    /// <summary>
    /// Deletes the owner's minimal pair by ID, with its attempts (the EF cascade). False for an absent owner or a pair
    /// owned by anyone else.
    /// </summary>
    public async Task<bool> DeletePairAsync(string userId, string pairId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("MinimalPairRepository.DeletePairAsync refused an absent owner.");
            return false;
        }

        var pair = string.IsNullOrWhiteSpace(pairId) ? null : await _store.Get<MinimalPair>(pairId);
        if (pair == null || pair.UserId != userId)
        {
            return false;
        }

        var attempts = await _store.Query<MinimalPairAttempt>()
            .Where(a => a.PairId == pairId)
            .ToList();

        await using var session = _store.OpenSession();
        foreach (var attempt in attempts)
        {
            session.Remove<MinimalPairAttempt>(attempt.Id);
        }
        session.Remove<MinimalPair>(pair.Id);
        await session.SaveChanges();
        return true;
    }

    /// <summary>Updates the contrast label for the owner's minimal pair.</summary>
    public async Task<bool> UpdateContrastLabelAsync(string userId, string pairId, string? contrastLabel)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("MinimalPairRepository.UpdateContrastLabelAsync refused an absent owner.");
            return false;
        }

        var pair = string.IsNullOrWhiteSpace(pairId) ? null : await _store.Get<MinimalPair>(pairId);
        if (pair == null || pair.UserId != userId)
        {
            return false;
        }

        pair.ContrastLabel = contrastLabel;
        pair.UpdatedAt = DateTime.UtcNow;
        await _store.Update(pair);
        return true;
    }

    /// <summary>Gets all pairs that include a specific vocabulary word, with their words.</summary>
    public async Task<List<MinimalPair>> GetPairsByWordIdAsync(string userId, string wordId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return new List<MinimalPair>();

        var pairs = await _store.Query<MinimalPair>()
            .Where(p => p.UserId == userId &&
                       (p.VocabularyWordAId == wordId || p.VocabularyWordBId == wordId))
            .ToList();
        return (await WithOwnedWordsAsync(pairs, userId))
            .OrderBy(p => p.CreatedAt)
            .ToList();
    }

    private static (string A, string B) Normalize(string wordAId, string wordBId) =>
        string.Compare(wordAId, wordBId, StringComparison.Ordinal) < 0 ? (wordAId, wordBId) : (wordBId, wordAId);

    /// <summary>
    /// The pairs whose two words are both the owner's (a pair follows its words), with
    /// <see cref="MinimalPair.VocabularyWordA"/> and <see cref="MinimalPair.VocabularyWordB"/> filled.
    /// </summary>
    private async Task<List<MinimalPair>> WithOwnedWordsAsync(IReadOnlyCollection<MinimalPair> pairs, string userId)
    {
        if (pairs.Count == 0)
            return new List<MinimalPair>();

        var wordIds = pairs
            .SelectMany(p => new[] { p.VocabularyWordAId, p.VocabularyWordBId })
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var words = (await _store.Query<VocabularyWord>().OwnedBy(userId)
                .Where(word => wordIds.Contains(word.Id))
                .ToList())
            .ToDictionary(word => word.Id, StringComparer.Ordinal);

        var visible = pairs
            .Where(p => words.ContainsKey(p.VocabularyWordAId) && words.ContainsKey(p.VocabularyWordBId))
            .ToList();
        foreach (var pair in visible)
        {
            pair.VocabularyWordA = words[pair.VocabularyWordAId];
            pair.VocabularyWordB = words[pair.VocabularyWordBId];
        }
        return visible;
    }
}
