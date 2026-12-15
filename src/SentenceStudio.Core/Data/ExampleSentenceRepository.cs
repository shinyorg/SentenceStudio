using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Services;
using Shiny.DocumentDb;
using System.Text.RegularExpressions;

namespace SentenceStudio.Data;

/// <summary>
/// Example sentence CRUD. Each sentence belongs to a learner: the learner who created it, else its resource's or
/// word's owner. Reads, updates and deletes for pages are scoped to the active learner (<see cref="ActiveOwner"/>).
/// </summary>
/// <remarks>
/// The original was scoped to one EF context and joined the caller's import transaction; this port is a singleton
/// over the store and writes immediately (the batch create is one <c>BatchInsert</c>).
/// </remarks>
[Singleton(AsSelf = true)]
public class ExampleSentenceRepository
{
    // Matches ExampleSentence.TargetSentence / NativeSentence [MaxLength(500)].
    private const int MaxSentenceLength = 500;
    private const int MaxQuizHintWordIds = 20;
    private const int MaxQuizHintsPerWord = 3;

    private readonly IDocumentStore _store;
    private readonly IPreferencesService? _preferences;
    private readonly ILogger<ExampleSentenceRepository> _logger;

    public ExampleSentenceRepository(
        IDocumentStore store,
        ILogger<ExampleSentenceRepository> logger,
        IPreferencesService? preferences = null)
    {
        _store = store;
        _logger = logger;
        _preferences = preferences;
    }

    /// <summary>The active learner, or null (then reads return nothing).</summary>
    private string? VisibleOwner(string operation) =>
        ActiveOwner.TryResolve(_preferences, _logger, operation, out var owner) ? owner : null;

    private async Task<List<ExampleSentence>> VisibleAsync(string operation, string vocabularyWordId)
    {
        if (VisibleOwner(operation) is not { } owner)
            return new List<ExampleSentence>();
        return await _store.Query<ExampleSentence>().OwnedBy(owner)
            .Where(es => es.VocabularyWordId == vocabularyWordId)
            .ToListAsync();
    }

    private async Task<ExampleSentence?> VisibleByIdAsync(string operation, string id)
    {
        if (VisibleOwner(operation) is not { } owner || string.IsNullOrEmpty(id))
            return null;
        var sentence = await _store.Get<ExampleSentence>(id);
        return sentence is not null && sentence.UserProfileId == owner ? sentence : null;
    }

    /// <summary>
    /// The owner of a new sentence: the active learner who creates it; with none (an import running in the
    /// background), the owner of its resource, else of its word. Null when none is proven, and then nothing is written.
    /// </summary>
    private async Task<string?> OwnerForNewAsync(
        string vocabularyWordId, string? learningResourceId, CancellationToken ct)
    {
        if (ActiveOwner.TryResolve(_preferences, NullLoggerForBackground, "ExampleSentence create", out var active))
            return active;
        if (!string.IsNullOrWhiteSpace(learningResourceId))
        {
            var resource = await _store.Get<LearningResource>(learningResourceId, cancellationToken: ct);
            if (!string.IsNullOrEmpty(resource?.UserProfileId))
                return resource.UserProfileId;
        }
        var word = await _store.Get<VocabularyWord>(vocabularyWordId, cancellationToken: ct);
        return string.IsNullOrEmpty(word?.UserProfileId) ? null : word.UserProfileId;
    }

    // A background import has no active learner by design; that is not worth a warning.
    private static readonly ILogger NullLoggerForBackground =
        Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    /// <summary>Get all example sentences for a vocabulary word.</summary>
    public async Task<List<ExampleSentence>> GetByVocabularyWordIdAsync(string vocabularyWordId) =>
        (await VisibleAsync(nameof(GetByVocabularyWordIdAsync), vocabularyWordId))
            .OrderBy(es => es.CreatedAt)
            .ToList();

    /// <summary>Get core example sentences for a vocabulary word (IsCore = true).</summary>
    public async Task<List<ExampleSentence>> GetCoreExamplesAsync(string vocabularyWordId) =>
        (await VisibleAsync(nameof(GetCoreExamplesAsync), vocabularyWordId))
            .Where(es => es.IsCore)
            .OrderBy(es => es.CreatedAt)
            .ToList();

    /// <summary>Get example sentence counts for multiple vocabulary words (one query).</summary>
    public async Task<Dictionary<string, int>> GetCountsByVocabularyWordIdsAsync(List<string> vocabularyWordIds)
    {
        if (!vocabularyWordIds.Any())
            return new Dictionary<string, int>();
        if (VisibleOwner(nameof(GetCountsByVocabularyWordIdsAsync)) is not { } owner)
            return new Dictionary<string, int>();

        var sentences = await _store.Query<ExampleSentence>().OwnedBy(owner)
            .Where(es => vocabularyWordIds.Contains(es.VocabularyWordId))
            .ToList();
        return sentences
            .GroupBy(es => es.VocabularyWordId)
            .ToDictionary(g => g.Key, g => g.Count());
    }

    /// <summary>
    /// Get quiz/review-eligible example sentences for a vocabulary word (Curated or Verified, not flagged). Core first,
    /// then by creation order.
    /// </summary>
    public async Task<List<ExampleSentence>> GetQuizEligibleAsync(string vocabularyWordId) =>
        (await VisibleAsync(nameof(GetQuizEligibleAsync), vocabularyWordId))
            .Where(es => !es.IsFlagged
                && (es.Status == ExampleSentenceStatus.Curated || es.Status == ExampleSentenceStatus.Verified))
            .OrderByDescending(es => es.IsCore)
            .ThenBy(es => es.CreatedAt)
            .ToList();

    /// <summary>
    /// The single best example to surface for a word: the core example if one exists, otherwise the earliest
    /// quiz-eligible sentence. Null when the word has no eligible example.
    /// </summary>
    public async Task<ExampleSentence?> GetCoreOrFirstEligibleAsync(string vocabularyWordId)
    {
        var eligible = await GetQuizEligibleAsync(vocabularyWordId);
        return eligible.FirstOrDefault();
    }

    /// <summary>
    /// Target-language-only sentence hints for a bounded vocabulary batch. Ownership is proven by an exact
    /// word/resource mapping to a learning resource owned by the explicit user. Unlinked or ambiguously owned examples
    /// are omitted.
    /// </summary>
    public async Task<IReadOnlyList<VocabQuizSentenceHint>> GetQuizHintsForWordsAsync(
        string userId,
        IEnumerable<string>? vocabularyWordIds,
        string? targetCefrLevel,
        int maxHintsPerWord = MaxQuizHintsPerWord,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("GetQuizHintsForWordsAsync called with no userId — returning empty result.");
            return Array.Empty<VocabQuizSentenceHint>();
        }

        var requestedWordIds = vocabularyWordIds?
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList() ?? new List<string>();

        if (requestedWordIds.Count == 0)
        {
            _logger.LogWarning("GetQuizHintsForWordsAsync called with no vocabulary word IDs — returning empty result.");
            return Array.Empty<VocabQuizSentenceHint>();
        }

        if (requestedWordIds.Count > MaxQuizHintWordIds)
        {
            _logger.LogWarning(
                "GetQuizHintsForWordsAsync called with {WordCount} distinct vocabulary word IDs; maximum is {Maximum}. Returning empty result.",
                requestedWordIds.Count,
                MaxQuizHintWordIds);
            return Array.Empty<VocabQuizSentenceHint>();
        }

        if (maxHintsPerWord is < 1 or > MaxQuizHintsPerWord)
        {
            _logger.LogWarning(
                "GetQuizHintsForWordsAsync called with maxHintsPerWord {Maximum}; supported range is 1-{SupportedMaximum}. Returning empty result.",
                maxHintsPerWord,
                MaxQuizHintsPerWord);
            return Array.Empty<VocabQuizSentenceHint>();
        }

        var normalizedUserId = userId.Trim();
        var user = await _store.Get<UserProfile>(normalizedUserId, cancellationToken: ct);
        if (user is null)
        {
            _logger.LogWarning("GetQuizHintsForWordsAsync called with an unknown userId — returning empty result.");
            return Array.Empty<VocabQuizSentenceHint>();
        }

        // The learner's own sentences on their own words, eligible for a quiz.
        var ownWordIds = (await _store.Query<VocabularyWord>()
                .Where(word => requestedWordIds.Contains(word.Id) && word.UserProfileId == normalizedUserId)
                .ToList(ct))
            .Select(word => word.Id)
            .ToHashSet(StringComparer.Ordinal);
        var sentences = (await _store.Query<ExampleSentence>()
                .Where(sentence => requestedWordIds.Contains(sentence.VocabularyWordId)
                    && sentence.UserProfileId == normalizedUserId
                    && !sentence.IsFlagged
                    && (sentence.Status == ExampleSentenceStatus.Curated
                        || sentence.Status == ExampleSentenceStatus.Verified))
                .ToList(ct))
            .Where(sentence => ownWordIds.Contains(sentence.VocabularyWordId)
                && sentence.LearningResourceId != null
                && sentence.TargetSentence.Trim() != string.Empty)
            .ToList();

        // Joined to a mapping of the same word and resource, on a resource the user owns.
        var resourceIds = sentences.Select(s => s.LearningResourceId!).Distinct(StringComparer.Ordinal).ToArray();
        var ownedResourceIds = resourceIds.Length == 0
            ? new HashSet<string>(StringComparer.Ordinal)
            : (await _store.Query<LearningResource>()
                    .Where(resource => resourceIds.Contains(resource.Id) && resource.UserProfileId == normalizedUserId)
                    .ToList(ct))
                .Select(resource => resource.Id)
                .ToHashSet(StringComparer.Ordinal);
        var mappingKeys = ownedResourceIds.Count == 0
            ? new HashSet<(string, string)>()
            : (await _store.Query<ResourceVocabularyMapping>()
                    .Where(mapping => requestedWordIds.Contains(mapping.VocabularyWordId))
                    .ToList(ct))
                .Where(mapping => ownedResourceIds.Contains(mapping.ResourceId))
                .Select(mapping => (mapping.VocabularyWordId, mapping.ResourceId))
                .ToHashSet();

        var candidates = sentences
            .Where(sentence => mappingKeys.Contains((sentence.VocabularyWordId, sentence.LearningResourceId!)))
            .Select(sentence => new QuizHintCandidate(
                sentence.Id,
                sentence.VocabularyWordId,
                sentence.TargetSentence,
                sentence.DifficultyLevel,
                sentence.IsCore,
                sentence.Status,
                sentence.CreatedAt));
        var targetDifficulty = MapCefrToDifficulty(targetCefrLevel);
        var wordOrder = requestedWordIds
            .Select((id, index) => new { id, index })
            .ToDictionary(item => item.id, item => item.index, StringComparer.Ordinal);

        return candidates
            .DistinctBy(candidate => candidate.ExampleSentenceId)
            .GroupBy(candidate => candidate.VocabularyWordId, StringComparer.Ordinal)
            .OrderBy(group => wordOrder[group.Key])
            .SelectMany(group => RankQuizHintCandidates(group, targetDifficulty)
                .Take(maxHintsPerWord)
                .Select(candidate => new VocabQuizSentenceHint(
                    candidate.ExampleSentenceId,
                    candidate.VocabularyWordId,
                    candidate.TargetSentence.Trim())))
            .ToList();
    }

    /// <summary>Create a new example sentence (a core one demotes the word's other core examples).</summary>
    public async Task<ExampleSentence> CreateAsync(ExampleSentence sentence)
    {
        sentence.UserProfileId = await OwnerForNewAsync(
            sentence.VocabularyWordId, sentence.LearningResourceId, default)
            ?? throw new InvalidOperationException("An example sentence needs a proven owner.");
        sentence.CreatedAt = DateTime.UtcNow;
        sentence.UpdatedAt = DateTime.UtcNow;
        if (string.IsNullOrWhiteSpace(sentence.Id))
            sentence.Id = Guid.NewGuid().ToString();

        await using var session = _store.OpenSession();
        // Enforce a single core example per word.
        if (sentence.IsCore)
            await DemoteOtherCoresAsync(session, sentence.VocabularyWordId, exceptId: null);
        session.Add(sentence);
        await session.SaveChanges();

        _logger.LogInformation("Created example sentence {Id} for word {WordId}",
            sentence.Id, sentence.VocabularyWordId);

        return sentence;
    }

    public async Task<ExampleSentence?> CreateFromReadingIfNewAsync(
        string vocabularyWordId,
        string? learningResourceId,
        string targetSentence,
        string? nativeSentence,
        ExampleSentenceStatus status = ExampleSentenceStatus.Curated,
        SpeechRegister register = SpeechRegister.Unspecified,
        int capPerWordPerResource = 2,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(vocabularyWordId) || string.IsNullOrWhiteSpace(targetSentence))
            return null;

        var word = await _store.Get<VocabularyWord>(vocabularyWordId, cancellationToken: ct);
        if (word == null)
            return null;

        var existingForWord = await _store.Query<ExampleSentence>()
            .Where(es => es.VocabularyWordId == vocabularyWordId)
            .ToListAsync(ct);

        return await CreateFromReadingIfNewAsync(
            word,
            learningResourceId,
            targetSentence,
            nativeSentence,
            existingForWord,
            status,
            register,
            capPerWordPerResource,
            ct);
    }

    public async Task<ExampleSentence?> CreateFromReadingIfNewAsync(
        VocabularyWord word,
        string? learningResourceId,
        string targetSentence,
        string? nativeSentence,
        IReadOnlyCollection<ExampleSentence> existingForWord,
        ExampleSentenceStatus status = ExampleSentenceStatus.Curated,
        SpeechRegister register = SpeechRegister.Unspecified,
        int capPerWordPerResource = 2,
        CancellationToken ct = default)
    {
        if (ReadingSentence(word, targetSentence, requireTermInSentence: true) is not { } prepared)
            return null;
        var (trimmedTargetSentence, normalizedTargetSentence) = prepared;

        var sentencesForChecks = (existingForWord ?? Array.Empty<ExampleSentence>())
            .Where(es => es.VocabularyWordId == word.Id)
            .ToList();

        if (HasOrIsCapped(sentencesForChecks, normalizedTargetSentence, learningResourceId, capPerWordPerResource))
            return null;

        if (await OwnerForNewAsync(word.Id, learningResourceId, ct) is not { } owner)
        {
            _logger.LogWarning("CreateFromReadingIfNewAsync skipped a sentence with no proven owner.");
            return null;
        }

        var sentence = NewReadingSentence(owner, word.Id, learningResourceId, trimmedTargetSentence,
            nativeSentence, status, register);

        await _store.Insert(sentence, cancellationToken: ct);

        _logger.LogInformation("Created FromReading example sentence {Id} for word {WordId}",
            sentence.Id, sentence.VocabularyWordId);

        return sentence;
    }

    /// <summary>One sentence an import keeps as a word's example (see the batch <c>CreateFromReadingIfNewAsync</c>).</summary>
    /// <param name="RequireTermInSentence">
    /// False only for an import row whose term the learner edited in the preview: its sentence was checked against the
    /// source text instead (ImportExampleSentencePolicy).
    /// </param>
    public sealed record ReadingExample(
        VocabularyWord Word, string TargetSentence, string? NativeSentence, bool RequireTermInSentence = true);

    /// <summary>
    /// The batch form for an import: each sentence gets the same checks as the single form, against the word's
    /// sentences in <paramref name="existingByWordId"/> and the ones added earlier in this batch; then all are inserted
    /// at once. Returns how many were added.
    /// </summary>
    public async Task<int> CreateFromReadingIfNewAsync(
        IReadOnlyList<ReadingExample> examples,
        string? learningResourceId,
        IReadOnlyDictionary<string, IReadOnlyCollection<ExampleSentence>> existingByWordId,
        ExampleSentenceStatus status = ExampleSentenceStatus.Curated,
        SpeechRegister register = SpeechRegister.Unspecified,
        int capPerWordPerResource = 2,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(examples);
        ArgumentNullException.ThrowIfNull(existingByWordId);
        var addedByWordId = new Dictionary<string, List<ExampleSentence>>(StringComparer.Ordinal);
        var added = new List<ExampleSentence>();
        var owners = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var example in examples)
        {
            ct.ThrowIfCancellationRequested();
            var word = example.Word;
            if (ReadingSentence(word, example.TargetSentence, example.RequireTermInSentence) is { } prepared)
            {
                var (trimmedTargetSentence, normalizedTargetSentence) = prepared;

                existingByWordId.TryGetValue(word.Id, out var existingForWord);
                addedByWordId.TryGetValue(word.Id, out var addedForWord);
                var sentencesForChecks = (existingForWord ?? Array.Empty<ExampleSentence>())
                    .Concat(addedForWord ?? Enumerable.Empty<ExampleSentence>());
                if (!HasOrIsCapped(sentencesForChecks, normalizedTargetSentence, learningResourceId, capPerWordPerResource))
                {
                    // An import harvests many sentences per word: look each owner up once.
                    if (!owners.TryGetValue(word.Id, out var owner))
                        owners[word.Id] = owner = await OwnerForNewAsync(word.Id, learningResourceId, ct);

                    if (owner is null)
                    {
                        _logger.LogWarning("CreateFromReadingIfNewAsync skipped a sentence with no proven owner.");
                    }
                    else
                    {
                        var sentence = NewReadingSentence(owner, word.Id, learningResourceId, trimmedTargetSentence,
                            example.NativeSentence, status, register);
                        if (addedForWord is null)
                            addedByWordId[word.Id] = addedForWord = new List<ExampleSentence>();
                        addedForWord.Add(sentence);
                        added.Add(sentence);
                    }
                }
            }
        }

        if (added.Count == 0)
            return 0;
        await _store.BatchInsert(added, cancellationToken: ct);
        _logger.LogInformation("Created {Count} FromReading example sentences for resource {ResourceId}",
            added.Count, learningResourceId);
        return added.Count;
    }

    /// <summary>
    /// The trimmed and normalized form of a harvested sentence, or null when it is blank, too long,
    /// or (when required) does not contain the word.
    /// </summary>
    private static (string Trimmed, string Normalized)? ReadingSentence(
        VocabularyWord? word, string? targetSentence, bool requireTermInSentence)
    {
        if (word == null || string.IsNullOrWhiteSpace(word.Id) || string.IsNullOrWhiteSpace(targetSentence))
            return null;

        var trimmedTargetSentence = targetSentence.Trim();
        if (requireTermInSentence && !SentenceContainsWordTerm(word, trimmedTargetSentence))
            return null;

        // ExampleSentence.TargetSentence is [MaxLength(500)] — enforced as varchar(500) on the
        // Postgres (WebApp/API) provider. An overlong segment (e.g. a long newline-delimited
        // transcript line with no sentence-final punctuation) would throw on insert, aborting a
        // whole harvest run. Such a run-on is a poor example anyway, so skip it rather than truncate.
        if (trimmedTargetSentence.Length > MaxSentenceLength)
            return null;

        var normalizedTargetSentence = NormalizeForDedup(trimmedTargetSentence);
        return string.IsNullOrWhiteSpace(normalizedTargetSentence)
            ? null
            : (trimmedTargetSentence, normalizedTargetSentence);
    }

    /// <summary>The word already has the sentence, or the resource already gave it its cap of reading sentences.</summary>
    private static bool HasOrIsCapped(IEnumerable<ExampleSentence> sentencesForWord,
        string normalizedTargetSentence, string? learningResourceId, int capPerWordPerResource)
    {
        var fromReadingForResource = 0;
        foreach (var existing in sentencesForWord)
        {
            if (NormalizeForDedup(existing.TargetSentence) == normalizedTargetSentence)
                return true;
            if (learningResourceId != null && existing.Source == ExampleSentenceSource.FromReading
                && existing.LearningResourceId == learningResourceId)
                fromReadingForResource++;
        }
        return learningResourceId != null && fromReadingForResource >= capPerWordPerResource;
    }

    private static ExampleSentence NewReadingSentence(string owner, string wordId, string? learningResourceId,
        string trimmedTargetSentence, string? nativeSentence, ExampleSentenceStatus status, SpeechRegister register)
    {
        var now = DateTime.UtcNow;
        return new ExampleSentence
        {
            UserProfileId = owner,
            VocabularyWordId = wordId,
            LearningResourceId = learningResourceId,
            TargetSentence = trimmedTargetSentence,
            NativeSentence = ClampNativeSentence(nativeSentence),
            IsCore = false,
            Source = ExampleSentenceSource.FromReading,
            Status = status,
            Register = register,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    /// <summary>Update an existing example sentence (the stored owner is kept).</summary>
    public async Task<ExampleSentence> UpdateAsync(ExampleSentence sentence)
    {
        var stored = await VisibleByIdAsync(nameof(UpdateAsync), sentence.Id)
            ?? throw new InvalidOperationException($"Example sentence {sentence.Id} not found");
        // The stored owner is kept; a caller cannot move a sentence to another learner.
        sentence.UserProfileId = stored.UserProfileId;
        sentence.UpdatedAt = DateTime.UtcNow;

        await _store.Update(sentence);

        _logger.LogInformation("Updated example sentence {Id}", sentence.Id);

        return sentence;
    }

    /// <summary>Delete an example sentence.</summary>
    public async Task DeleteAsync(string id)
    {
        var sentence = await VisibleByIdAsync(nameof(DeleteAsync), id);
        if (sentence != null)
        {
            await _store.Remove<ExampleSentence>(sentence.Id);
            _logger.LogInformation("Deleted example sentence {Id}", id);
        }
    }

    /// <summary>
    /// Toggle the IsCore flag on an example sentence. Setting a sentence as core demotes any other core example for
    /// the same word (single-core invariant).
    /// </summary>
    public async Task<ExampleSentence> SetCoreAsync(string id, bool isCore)
    {
        var sentence = await VisibleByIdAsync(nameof(SetCoreAsync), id);
        if (sentence == null)
            throw new InvalidOperationException($"Example sentence {id} not found");

        await using var session = _store.OpenSession();
        if (isCore)
            await DemoteOtherCoresAsync(session, sentence.VocabularyWordId, exceptId: id);

        sentence.IsCore = isCore;
        sentence.UpdatedAt = DateTime.UtcNow;
        session.Update(sentence);
        await session.SaveChanges();

        _logger.LogInformation("Set example sentence {Id} IsCore = {IsCore}", id, isCore);

        return sentence;
    }

    private static string? ClampNativeSentence(string? nativeSentence)
    {
        if (string.IsNullOrWhiteSpace(nativeSentence))
            return null;

        var trimmed = nativeSentence.Trim();
        // Drop an over-long translation rather than throw on the varchar(500) column; the target
        // sentence is still worth keeping even without its native gloss.
        return trimmed.Length > MaxSentenceLength ? null : trimmed;
    }

    /// <summary>
    /// How the app decides two sentences are the same: spacing, wrapping quotes and case ignored.
    /// Public so the coach's example-sentence handlers use the same rule.
    /// </summary>
    public static string NormalizeForDedup(string sentence)
    {
        if (string.IsNullOrWhiteSpace(sentence))
            return string.Empty;

        var normalized = Regex.Replace(sentence.Trim(), @"\s+", " ");
        normalized = StripWrappingQuotes(normalized);

        return normalized.ToUpperInvariant();
    }

    private static string StripWrappingQuotes(string value)
    {
        while (value.Length >= 2 && IsWrappingQuotePair(value[0], value[^1]))
        {
            value = value[1..^1].Trim();
        }

        return value;
    }

    private static bool IsWrappingQuotePair(char first, char last)
    {
        return (first == '"' && last == '"') ||
            (first == '\'' && last == '\'') ||
            (first == '“' && last == '”') ||
            (first == '‘' && last == '’') ||
            (first == '「' && last == '」') ||
            (first == '『' && last == '』');
    }

    private static bool SentenceContainsWordTerm(VocabularyWord word, string sentence)
    {
        // A conjugated Korean verb or adjective is found from its dictionary form (먹다 in
        // 먹었어요, 가다 in 갔어요, 모르다 in 몰라요; KoreanPredicateMatcher). A word with no lemma
        // (an imported word) is its own lemma, as a transcript word is.
        return ContainsTerm(sentence, word.TargetLanguageTerm) ||
            ContainsTerm(sentence, word.Lemma) ||
            KoreanPredicateMatcher.Contains(sentence,
                string.IsNullOrWhiteSpace(word.Lemma) ? word.TargetLanguageTerm : word.Lemma);
    }

    private static bool ContainsTerm(string sentence, string? term)
    {
        return !string.IsNullOrWhiteSpace(term) &&
            sentence.Contains(term.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static int? MapCefrToDifficulty(string? targetCefrLevel)
    {
        if (string.IsNullOrWhiteSpace(targetCefrLevel))
            return null;

        return targetCefrLevel.Trim().ToUpperInvariant() switch
        {
            "A1" => 1,
            "A2" => 2,
            "B1" => 3,
            "B2" => 4,
            "C1" or "C2" => 5,
            _ => null
        };
    }

    private static IOrderedEnumerable<QuizHintCandidate> RankQuizHintCandidates(
        IEnumerable<QuizHintCandidate> candidates,
        int? targetDifficulty)
    {
        IOrderedEnumerable<QuizHintCandidate> ranked;
        if (targetDifficulty.HasValue)
        {
            ranked = candidates
                .OrderBy(candidate => IsKnownDifficulty(candidate.DifficultyLevel) ? 0 : 1)
                .ThenBy(candidate => IsKnownDifficulty(candidate.DifficultyLevel)
                    ? Math.Abs(candidate.DifficultyLevel!.Value - targetDifficulty.Value)
                    : int.MaxValue);
        }
        else
        {
            ranked = candidates.OrderBy(_ => 0);
        }

        return ranked
            .ThenByDescending(candidate => candidate.IsCore)
            .ThenByDescending(candidate => candidate.Status == ExampleSentenceStatus.Verified)
            .ThenBy(candidate => candidate.CreatedAt)
            .ThenBy(candidate => candidate.ExampleSentenceId, StringComparer.Ordinal);
    }

    private static bool IsKnownDifficulty(int? difficultyLevel) =>
        difficultyLevel is >= 1 and <= 5;

    private sealed record QuizHintCandidate(
        string ExampleSentenceId,
        string VocabularyWordId,
        string TargetSentence,
        int? DifficultyLevel,
        bool IsCore,
        ExampleSentenceStatus Status,
        DateTime CreatedAt);

    /// <summary>Queues clearing IsCore on all other example sentences of a word so at most one stays core.</summary>
    private async Task DemoteOtherCoresAsync(IDocumentSession session, string vocabularyWordId, string? exceptId)
    {
        var existingCores = (await VisibleAsync(nameof(DemoteOtherCoresAsync), vocabularyWordId))
            .Where(es => es.IsCore && (exceptId == null || es.Id != exceptId))
            .ToList();

        foreach (var core in existingCores)
        {
            core.IsCore = false;
            core.UpdatedAt = DateTime.UtcNow;
            session.Update(core);
        }
    }
}
