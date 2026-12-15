using Shiny;
using Microsoft.Extensions.Logging;
using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>
/// Vocabulary encoding reads (tags, lemmas, example counts). As in the original, these read every word in the store,
/// not only the active learner's (there is one local learner). The original's SQLite <c>LIKE</c> matches are
/// case-insensitive substring matches done in memory, and its ordering is the ordinal (binary) one.
/// </summary>
[Singleton(AsSelf = true)]
public class VocabularyEncodingRepository
{
    private readonly IDocumentStore _store;
    private readonly ILogger<VocabularyEncodingRepository> _logger;

    public VocabularyEncodingRepository(IDocumentStore store, ILogger<VocabularyEncodingRepository> logger)
    {
        _store = store;
        _logger = logger;
    }

    /// <summary>Vocabulary words whose tags contain <paramref name="tag"/>, by target term.</summary>
    public async Task<List<VocabularyWord>> FilterByTagAsync(string tag)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var results = (await TaggedWordsAsync())
            .Where(w => w.Tags!.Contains(tag, StringComparison.OrdinalIgnoreCase))
            .OrderBy(w => w.TargetLanguageTerm, StringComparer.Ordinal)
            .ToList();

        stopwatch.Stop();
        _logger.LogDebug("Filtered {Count} words by tag '{Tag}' in {Ms}ms",
            results.Count, tag, stopwatch.ElapsedMilliseconds);

        return results;
    }

    /// <summary>
    /// Vocabulary words with their example sentence count in <see cref="VocabularyWord.EncodingStrength"/>
    /// (the input to EncodingStrengthCalculator), paged by target term.
    /// </summary>
    public async Task<List<VocabularyWord>> GetWithEncodingStrengthAsync(
        string? tagFilter = null,
        bool sortByEncodingStrength = false,
        int skip = 0,
        int take = 50)
    {
        IEnumerable<VocabularyWord> query = string.IsNullOrWhiteSpace(tagFilter)
            ? await _store.Query<VocabularyWord>().ToList()
            : (await TaggedWordsAsync()).Where(w => w.Tags!.Contains(tagFilter, StringComparison.OrdinalIgnoreCase));

        var words = query
            .OrderBy(w => w.TargetLanguageTerm, StringComparer.Ordinal)
            .Skip(skip)
            .Take(take)
            .ToList();

        var wordIds = words.Select(w => w.Id).ToArray();
        var sentenceCounts = wordIds.Length == 0
            ? new Dictionary<string, int>(StringComparer.Ordinal)
            : (await _store.Query<ExampleSentence>().Where(es => wordIds.Contains(es.VocabularyWordId)).ToList())
                .GroupBy(es => es.VocabularyWordId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        foreach (var word in words)
        {
            // Counts will be used by EncodingStrengthCalculator
            word.EncodingStrength = sentenceCounts.GetValueOrDefault(word.Id, 0);
        }

        _logger.LogDebug("Loaded {Count} words with encoding data", words.Count);

        return words;
    }

    /// <summary>Vocabulary words with this lemma (dictionary form), by target term.</summary>
    public async Task<List<VocabularyWord>> SearchByLemmaAsync(string lemma)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var results = (await _store.Query<VocabularyWord>()
                .Where(w => w.Lemma == lemma)
                .ToList())
            .OrderBy(w => w.TargetLanguageTerm, StringComparer.Ordinal)
            .ToList();

        stopwatch.Stop();
        _logger.LogDebug("Found {Count} words for lemma '{Lemma}' in {Ms}ms",
            results.Count, lemma, stopwatch.ElapsedMilliseconds);

        return results;
    }

    /// <summary>[T045] Every distinct lemma (for filter UI autocomplete).</summary>
    public async Task<List<string>> GetAllLemmasAsync()
    {
        var lemmas = (await LemmaWordsAsync())
            .Select(w => w.Lemma!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(l => l, StringComparer.Ordinal)
            .ToList();

        _logger.LogDebug("Found {Count} unique lemmas", lemmas.Count);

        return lemmas;
    }

    /// <summary>[T045] Lemmas that start with <paramref name="partialValue"/> (for autocomplete suggestions).</summary>
    public async Task<List<string>> GetLemmasByPartialAsync(string partialValue, int maxResults = 20)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var lemmas = (await LemmaWordsAsync())
            .Select(w => w.Lemma!)
            .Where(l => l.StartsWith(partialValue, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(l => l, StringComparer.Ordinal)
            .Take(maxResults)
            .ToList();

        stopwatch.Stop();
        _logger.LogDebug("Found {Count} lemmas matching '{Partial}' in {Ms}ms",
            lemmas.Count, partialValue, stopwatch.ElapsedMilliseconds);

        return lemmas;
    }

    /// <summary>Every distinct tag of the vocabulary words (for filter UI).</summary>
    public async Task<List<string>> GetAllTagsAsync()
    {
        var allTags = (await TaggedWordsAsync())
            .SelectMany(w => w.Tags!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct()
            .OrderBy(tag => tag)
            .ToList();

        _logger.LogDebug("Found {Count} unique tags", allTags.Count);

        return allTags;
    }

    /// <summary>
    /// [T038] Vocabulary words linked to any of the resources (OR), by target term.
    /// </summary>
    public async Task<List<VocabularyWord>> FilterByResourcesAsync(IEnumerable<string> resourceIds)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var resourceIdList = resourceIds.Distinct(StringComparer.Ordinal).ToList();

        if (resourceIdList.Count == 0)
        {
            _logger.LogDebug("No resource IDs provided, returning empty list");
            return new List<VocabularyWord>();
        }

        var wordIds = (await _store.Query<ResourceVocabularyMapping>()
                .Where(rvm => resourceIdList.Contains(rvm.ResourceId))
                .ToList())
            .Select(rvm => rvm.VocabularyWordId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var results = wordIds.Length == 0
            ? new List<VocabularyWord>()
            : (await _store.Query<VocabularyWord>().Where(w => wordIds.Contains(w.Id)).ToList())
                .OrderBy(w => w.TargetLanguageTerm, StringComparer.Ordinal)
                .ToList();

        stopwatch.Stop();
        _logger.LogDebug("Filtered {Count} words by {ResourceCount} resources in {Ms}ms",
            results.Count, resourceIdList.Count, stopwatch.ElapsedMilliseconds);

        return results;
    }

    /// <summary>
    /// [T038] Vocabulary words of the resources whose title contains any of the names (case-insensitive).
    /// </summary>
    public async Task<List<VocabularyWord>> FilterByResourceNamesAsync(IEnumerable<string> resourceNames)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var names = resourceNames.ToList();

        if (names.Count == 0)
        {
            _logger.LogDebug("No resource names provided, returning empty list");
            return new List<VocabularyWord>();
        }

        var matchingResourceIds = (await _store.Query<LearningResource>().ToList())
            .Where(r => r.Title != null && names.Any(name => r.Title.Contains(name, StringComparison.OrdinalIgnoreCase)))
            .Select(r => r.Id)
            .ToList();

        if (matchingResourceIds.Count == 0)
        {
            _logger.LogDebug("No resources found matching names: {Names}", string.Join(", ", names));
            return new List<VocabularyWord>();
        }

        var results = await FilterByResourcesAsync(matchingResourceIds);

        stopwatch.Stop();
        _logger.LogDebug("Filtered {Count} words by resource names '{Names}' in {Ms}ms",
            results.Count, string.Join(", ", names), stopwatch.ElapsedMilliseconds);

        return results;
    }

    /// <summary>Inserts or replaces the vocabulary word.</summary>
    public async Task<VocabularyWord> SaveAsync(VocabularyWord word)
    {
        word.UpdatedAt = DateTime.UtcNow;

        var exists = await _store.Exists<VocabularyWord>(word.Id);
        if (!exists)
        {
            word.CreatedAt = DateTime.UtcNow;
            await _store.Insert(word);
        }
        else
        {
            await _store.Update(word);
        }

        _logger.LogInformation("Saved vocabulary word {Id} with encoding metadata", word.Id);

        return word;
    }

    private Task<IReadOnlyList<VocabularyWord>> TaggedWordsAsync() =>
        _store.Query<VocabularyWord>().Where(w => w.Tags != null && w.Tags != "").ToList();

    private Task<IReadOnlyList<VocabularyWord>> LemmaWordsAsync() =>
        _store.Query<VocabularyWord>().Where(w => w.Lemma != null && w.Lemma != "").ToList();
}
