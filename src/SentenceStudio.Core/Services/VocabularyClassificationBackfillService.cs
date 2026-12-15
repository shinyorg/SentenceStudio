using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Data;
using SentenceStudio.Shared.Models;
using Shiny.DocumentDb;

namespace SentenceStudio.Services;

/// <summary>
/// One-time backfill service that classifies existing VocabularyWord rows where LexicalUnitType == Unknown
/// and populates PhraseConstituent rows for phrases/sentences by matching against user's vocabulary.
/// Idempotent — safe to call multiple times. The original ran it after sync; the port has no sync, so whoever wants
/// it (startup, an import) calls it.
/// </summary>
[Singleton(AsSelf = true)]
public class VocabularyClassificationBackfillService
{
    private readonly IDocumentStore _store;
    private readonly ILogger<VocabularyClassificationBackfillService> _logger;

    /// <summary>
    /// Korean particles stripped from tokens before lemma lookup. Best-effort for backfill.
    /// </summary>
    private static readonly string[] KoreanParticles =
    {
        "이", "가", "을", "를", "은", "는", "에", "의", "로", "으로",
        "와", "과", "에서", "에게", "도", "만", "부터", "까지"
    };

    public VocabularyClassificationBackfillService(
        IDocumentStore store,
        ILogger<VocabularyClassificationBackfillService> logger)
    {
        _store = store;
        _logger = logger;
    }

    /// <summary>
    /// Backfills LexicalUnitType for existing VocabularyWord rows where LexicalUnitType == Unknown.
    /// Uses heuristics: tags, terminal punctuation, whitespace, length threshold, and CJK single-char guard.
    /// </summary>
    public async Task BackfillLexicalUnitTypesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startTime = DateTime.UtcNow;
        _logger.LogInformation("Starting vocabulary classification backfill...");

        var unknownWords = await _store.Query<VocabularyWord>()
            .Where(w => w.LexicalUnitType == LexicalUnitType.Unknown)
            .ToListAsync(cancellationToken);

        if (unknownWords.Count == 0)
        {
            _logger.LogInformation("No vocabulary words with Unknown classification found. Backfill complete.");
            return;
        }

        var counts = new Dictionary<LexicalUnitType, int>
        {
            { LexicalUnitType.Word, 0 },
            { LexicalUnitType.Phrase, 0 },
            { LexicalUnitType.Sentence, 0 },
            { LexicalUnitType.Idiom, 0 },
            { LexicalUnitType.Unknown, 0 }
        };

        await using var session = _store.OpenSession();
        foreach (var word in unknownWords)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var classification = ClassifyHeuristic(word.TargetLanguageTerm ?? string.Empty, word.Tags);
            counts[classification]++;
            if (classification != LexicalUnitType.Unknown)
            {
                word.LexicalUnitType = classification;
                session.Update(word);
            }
        }
        await session.SaveChanges(cancellationToken);

        var elapsed = (DateTime.UtcNow - startTime).TotalMilliseconds;
        _logger.LogInformation(
            "Vocabulary classification backfill complete. " +
            "Total: {Total}, Word: {Word}, Phrase: {Phrase}, Idiom: {Idiom}, Sentence: {Sentence}, Unknown: {StillUnknown}. " +
            "Elapsed: {ElapsedMs}ms",
            unknownWords.Count,
            counts[LexicalUnitType.Word],
            counts[LexicalUnitType.Phrase],
            counts[LexicalUnitType.Idiom],
            counts[LexicalUnitType.Sentence],
            counts[LexicalUnitType.Unknown],
            elapsed);
    }

    /// <summary>The original's heuristic (now <see cref="VocabularyClassificationHeuristic"/>), kept here for callers.</summary>
    public static LexicalUnitType ClassifyHeuristic(string term, string? tags)
        => VocabularyClassificationHeuristic.ClassifyHeuristic(term, tags);

    /// <summary>
    /// Backfills PhraseConstituent rows for existing Phrase/Sentence VocabularyWords
    /// by tokenizing and matching against that user's Word vocabulary: phrases and parts both
    /// recorded to that user (VocabularyWord.UserProfileId) that the user has practised.
    /// Idempotent — skips phrases that already have constituents.
    /// </summary>
    public async Task BackfillPhraseConstituentsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startTime = DateTime.UtcNow;
        _logger.LogInformation("Starting phrase constituent backfill...");

        var allProgress = await _store.Query<VocabularyProgress>().ToListAsync(cancellationToken);
        var userIds = allProgress
            .Select(vp => vp.UserId)
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (userIds.Count == 0)
        {
            _logger.LogInformation("No user vocabulary progress found. Phrase constituent backfill complete.");
            return;
        }

        // the phrases that already have parts are skipped (idempotency guard)
        var phrasesWithParts = (await _store.Query<PhraseConstituent>().ToListAsync(cancellationToken))
            .Select(pc => pc.PhraseWordId)
            .ToHashSet(StringComparer.Ordinal);

        int totalPhrasesProcessed = 0;
        int totalConstituentsInserted = 0;
        int phrasesSkipped = 0;

        foreach (var userId in userIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogDebug("Processing phrase constituents for user {UserId}", userId);

            // The learner's practised words, and only those recorded to them (the owner-only rule).
            var practisedIds = allProgress
                .Where(vp => vp.UserId == userId)
                .Select(vp => vp.VocabularyWordId)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var userWords = await _store.Query<VocabularyWord>()
                .Where(w => practisedIds.Contains(w.Id) && w.UserProfileId == userId)
                .ToListAsync(cancellationToken);

            var wordLookup = userWords
                .Where(w => w.LexicalUnitType == LexicalUnitType.Word)
                .GroupBy(w => NormalizeLookupKey(w.Lemma ?? w.TargetLanguageTerm))
                .Where(g => !string.IsNullOrEmpty(g.Key))
                .ToDictionary(g => g.Key!, g => g.First());

            _logger.LogDebug("Built lemma dictionary with {Count} entries for user {UserId}",
                wordLookup.Count, userId);

            var phrases = userWords
                .Where(w => w.LexicalUnitType == LexicalUnitType.Phrase
                         || w.LexicalUnitType == LexicalUnitType.Sentence)
                .ToList();

            var skipped = phrases.Count(p => phrasesWithParts.Contains(p.Id));
            phrasesSkipped += skipped;

            // skip phrases that already have parts and garbage data
            var toProcess = phrases
                .Where(p => !phrasesWithParts.Contains(p.Id))
                .Where(p => !string.IsNullOrWhiteSpace(p.TargetLanguageTerm) && p.TargetLanguageTerm.Trim().Length >= 2)
                .ToList();

            var constituentsToInsert = new List<PhraseConstituent>();
            foreach (var phrase in toProcess)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tokens = TokenizePhrase(phrase.TargetLanguageTerm!, phrase.Language ?? "ko");
                var matched = MatchConstituents(phrase, tokens, wordLookup, userWords);
                constituentsToInsert.AddRange(matched);
                totalConstituentsInserted += matched.Count;
                totalPhrasesProcessed++;

                _logger.LogTrace(
                    "Phrase {PhraseId} ({Term}): {TokenCount} tokens, {MatchCount} constituents matched",
                    phrase.Id, phrase.TargetLanguageTerm, tokens.Count, matched.Count);
            }

            // Save per-user to keep transaction size reasonable
            if (constituentsToInsert.Count > 0)
            {
                await using var session = _store.OpenSession();
                foreach (var constituent in constituentsToInsert)
                    session.Add(constituent);
                await session.SaveChanges(cancellationToken);
            }
        }

        var elapsed = (DateTime.UtcNow - startTime).TotalMilliseconds;
        _logger.LogInformation(
            "Phrase constituent backfill complete. " +
            "Phrases processed: {Processed}, Constituents inserted: {Inserted}, Skipped: {Skipped}. " +
            "Elapsed: {ElapsedMs}ms",
            totalPhrasesProcessed,
            totalConstituentsInserted,
            phrasesSkipped,
            elapsed);
    }

    /// <summary>
    /// The phrase's parts: each token by exact lemma first, else (2+ chars) the first Word that contains it.
    /// A word is linked at most once per phrase.
    /// </summary>
    static List<PhraseConstituent> MatchConstituents(
        VocabularyWord phrase,
        IReadOnlyList<string> tokens,
        Dictionary<string, VocabularyWord> wordLookup,
        List<VocabularyWord> userWords)
    {
        var result = new List<PhraseConstituent>();
        var matchedConstituentIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var token in tokens.Where(t => !string.IsNullOrWhiteSpace(t)))
        {
            VocabularyWord? match;
            if (wordLookup.TryGetValue(NormalizeLookupKey(token), out var exact))
            {
                match = exact;
            }
            else if (token.Length >= 2)
            {
                match = userWords
                    .Where(w => w.LexicalUnitType == LexicalUnitType.Word)
                    .FirstOrDefault(w =>
                        !string.IsNullOrWhiteSpace(w.TargetLanguageTerm)
                        && w.TargetLanguageTerm.Contains(token, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                match = null;
            }

            if (match is not null && matchedConstituentIds.Add(match.Id))
            {
                result.Add(new PhraseConstituent
                {
                    Id = Guid.NewGuid().ToString(),
                    PhraseWordId = phrase.Id,
                    ConstituentWordId = match.Id,
                    CreatedAt = DateTime.UtcNow
                });
            }
        }

        return result;
    }

    /// <summary>
    /// Tokenizes a phrase into constituent tokens for matching.
    /// Exposed as public static for unit testing without DB dependency.
    /// </summary>
    /// <param name="term">The phrase or sentence to tokenize</param>
    /// <param name="languageCode">Language code (e.g., "ko" for Korean) to enable language-specific rules</param>
    /// <returns>List of normalized tokens</returns>
    public static IReadOnlyList<string> TokenizePhrase(string term, string languageCode)
    {
        if (string.IsNullOrWhiteSpace(term))
            return Array.Empty<string>();

        var tokens = new List<string>();

        // Split on whitespace (including CJK ideographic space U+3000)
        var rawTokens = term.Split(
            new[] { ' ', '\t', '\n', '\r', '　' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var rawToken in rawTokens.Where(t => !string.IsNullOrWhiteSpace(t)))
        {
            var token = rawToken.Trim();

            // Strip terminal punctuation
            token = token.TrimEnd('.', '?', '!', '。', '？', '！', ',', '、');

            // Korean-specific: strip trailing particles
            if (languageCode?.Equals("ko", StringComparison.OrdinalIgnoreCase) == true)
            {
                token = StripKoreanParticles(token);
            }

            if (!string.IsNullOrWhiteSpace(token))
            {
                tokens.Add(token);
            }
        }

        return tokens;
    }

    private static string StripKoreanParticles(string token)
    {
        foreach (var particle in KoreanParticles)
        {
            if (token.EndsWith(particle) && token.Length > particle.Length)
            {
                // Only strip if it leaves at least 1 character
                var stripped = token.Substring(0, token.Length - particle.Length);
                if (!string.IsNullOrWhiteSpace(stripped))
                {
                    return stripped;
                }
            }
        }
        return token;
    }

    private static string NormalizeLookupKey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        return text.Trim().ToLowerInvariant();
    }
}
