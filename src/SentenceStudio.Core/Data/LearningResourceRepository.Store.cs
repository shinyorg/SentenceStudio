using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>
/// What the EF model did for the original without being asked: the navigation lists Include
/// loaded, the joins its queries made, the cascades of its foreign keys, and the trimmed terms
/// its SaveChanges hook stored.
/// </summary>
public partial class LearningResourceRepository
{
    /// <summary>Stores a word's two terms trimmed, as the original's SaveChanges hook did (issue 357).</summary>
    private static void TrimTerms(VocabularyWord word)
    {
        if (word.TargetLanguageTerm is { } target && target.Trim().Length != target.Length)
            word.TargetLanguageTerm = target.Trim();
        if (word.NativeLanguageTerm is { } native && native.Trim().Length != native.Length)
            word.NativeLanguageTerm = native.Trim();
    }

    private static bool MatchesSearch(VocabularyWord word, string searchTerm) =>
        (word.TargetLanguageTerm != null && word.TargetLanguageTerm.ToLower().Contains(searchTerm, StringComparison.Ordinal))
        || (word.NativeLanguageTerm != null && word.NativeLanguageTerm.ToLower().Contains(searchTerm, StringComparison.Ordinal));

    /// <summary>The IDs of <paramref name="userId"/>'s resources.</summary>
    private static async Task<IReadOnlySet<string>> OwnedResourceIdsAsync(
        IDocumentStore store, string userId, CancellationToken ct = default) =>
        (await store.Query<LearningResource>()
                .Where(resource => resource.UserProfileId == userId)
                .ToListAsync(ct))
            .Select(resource => resource.Id)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The word IDs (among <paramref name="wordIds"/>, or all when null) that one of
    /// <paramref name="userId"/>'s resources links.
    /// </summary>
    private async Task<HashSet<string>> WordIdsOnOwnedResourcesAsync(
        string userId, IReadOnlyCollection<string>? wordIds, CancellationToken ct = default)
    {
        var resourceIds = (await OwnedResourceIdsAsync(_store, userId, ct)).ToArray();
        if (resourceIds.Length == 0)
            return new HashSet<string>(StringComparer.Ordinal);
        var mappings = _store.Query<ResourceVocabularyMapping>()
            .Where(mapping => resourceIds.Contains(mapping.ResourceId));
        if (wordIds is not null)
        {
            var ids = wordIds.ToArray();
            mappings = mappings.Where(mapping => ids.Contains(mapping.VocabularyWordId));
        }
        return (await mappings.ToListAsync(ct))
            .Select(mapping => mapping.VocabularyWordId)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Fills each resource's <see cref="LearningResource.Vocabulary"/> (and its mappings) with
    /// <paramref name="userId"/>'s own words, as the original's filtered Include did.
    /// </summary>
    private async Task FillVocabularyAsync(IReadOnlyCollection<LearningResource> resources, string userId,
        CancellationToken ct = default)
    {
        if (resources.Count == 0)
            return;
        var resourceIds = resources.Select(resource => resource.Id).ToArray();
        var mappings = await _store.Query<ResourceVocabularyMapping>()
            .Where(mapping => resourceIds.Contains(mapping.ResourceId))
            .ToListAsync(ct);
        var wordIds = mappings.Select(mapping => mapping.VocabularyWordId).Distinct(StringComparer.Ordinal).ToArray();
        var words = wordIds.Length == 0
            ? new Dictionary<string, VocabularyWord>(StringComparer.Ordinal)
            : (await _store.Query<VocabularyWord>().OwnedBy(userId)
                    .Where(word => wordIds.Contains(word.Id))
                    .ToListAsync(ct))
                .ToDictionary(word => word.Id, StringComparer.Ordinal);
        var byResource = mappings
            .Where(mapping => words.ContainsKey(mapping.VocabularyWordId))
            .ToLookup(mapping => mapping.ResourceId, StringComparer.Ordinal);
        foreach (var resource in resources)
        {
            var links = byResource[resource.Id]
                .GroupBy(mapping => mapping.VocabularyWordId, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToList();
            resource.VocabularyMappings = links;
            resource.Vocabulary = links.Select(mapping => words[mapping.VocabularyWordId]).ToList();
        }
    }

    /// <summary>
    /// Fills each word's <see cref="VocabularyWord.LearningResources"/> (and its mappings) with
    /// <paramref name="userId"/>'s own resources, as the original's filtered Include did.
    /// </summary>
    private async Task FillLearningResourcesAsync(IReadOnlyCollection<VocabularyWord> words, string userId,
        CancellationToken ct = default)
    {
        if (words.Count == 0)
            return;
        var resources = (await _store.Query<LearningResource>()
                .Where(resource => resource.UserProfileId == userId)
                .ToListAsync(ct))
            .ToDictionary(resource => resource.Id, StringComparer.Ordinal);
        var resourceIds = resources.Keys.ToArray();
        var wordIds = words.Select(word => word.Id).ToArray();
        var mappings = resourceIds.Length == 0
            ? new List<ResourceVocabularyMapping>()
            : await _store.Query<ResourceVocabularyMapping>()
                .Where(mapping => resourceIds.Contains(mapping.ResourceId) && wordIds.Contains(mapping.VocabularyWordId))
                .ToListAsync(ct);
        var byWord = mappings.ToLookup(mapping => mapping.VocabularyWordId, StringComparer.Ordinal);
        foreach (var word in words)
        {
            var links = byWord[word.Id]
                .GroupBy(mapping => mapping.ResourceId, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToList();
            word.ResourceMappings = links;
            word.LearningResources = links.Select(mapping => resources[mapping.ResourceId]).ToList();
        }
    }

    /// <summary>
    /// <paramref name="userId"/>'s words in <paramref name="language"/> not yet in the resource,
    /// matching <paramref name="query"/>: those that start with it first, then by target term.
    /// </summary>
    private async Task<List<VocabularyWord>> SearchWordsOutsideResourceAsync(
        string? query, string language, string resourceId, string userId, int limit, CancellationToken ct)
    {
        var searchTerm = query?.ToLower().Trim() ?? string.Empty;
        var attached = (await _store.Query<ResourceVocabularyMapping>()
                .Where(mapping => mapping.ResourceId == resourceId)
                .ToListAsync(ct))
            .Select(mapping => mapping.VocabularyWordId)
            .ToHashSet(StringComparer.Ordinal);

        var words = (await _store.Query<VocabularyWord>().OwnedBy(userId)
                .Where(word => word.Language == language)
                .ToListAsync(ct))
            .Where(word => !attached.Contains(word.Id));
        if (searchTerm.Length > 0)
            words = words.Where(word => MatchesSearch(word, searchTerm));

        return words
            .OrderBy(word => word.TargetLanguageTerm == null
                || !word.TargetLanguageTerm.ToLower().StartsWith(searchTerm, StringComparison.Ordinal))
            .ThenBy(word => word.TargetLanguageTerm, StringComparer.Ordinal)
            .Take(limit)
            .ToList();
    }

    /// <summary>
    /// Removes the resources and replays the original's foreign keys: their vocabulary links go
    /// with them, and a learning context, example sentence or video import that named one keeps
    /// its row with no resource. Returns how many resources are removed.
    /// </summary>
    private async Task<int> QueueResourceRemovalAsync(PendingWrites work, IReadOnlyCollection<string> resourceIds,
        CancellationToken ct)
    {
        var ids = resourceIds.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0)
            return 0;

        foreach (var mapping in work.Live(await _store.Query<ResourceVocabularyMapping>()
                         .Where(mapping => ids.Contains(mapping.ResourceId))
                         .ToListAsync(ct), mapping => mapping.Id)
                     .Where(mapping => ids.Contains(mapping.ResourceId)))
            work.Remove<ResourceVocabularyMapping>(mapping.Id);

        foreach (var context in work.Live(await _store.Query<VocabularyLearningContext>()
                         .Where(context => context.LearningResourceId != null && ids.Contains(context.LearningResourceId))
                         .ToListAsync(ct), context => context.Id)
                     .Where(context => context.LearningResourceId != null && ids.Contains(context.LearningResourceId)))
        {
            context.LearningResourceId = null;
            work.Update(context, context.Id);
        }

        foreach (var sentence in work.Live(await _store.Query<ExampleSentence>()
                         .Where(sentence => sentence.LearningResourceId != null && ids.Contains(sentence.LearningResourceId))
                         .ToListAsync(ct), sentence => sentence.Id)
                     .Where(sentence => sentence.LearningResourceId != null && ids.Contains(sentence.LearningResourceId)))
        {
            sentence.LearningResourceId = null;
            work.Update(sentence, sentence.Id);
        }

        foreach (var import in work.Live(await _store.Query<VideoImport>()
                         .Where(import => import.LearningResourceId != null && ids.Contains(import.LearningResourceId))
                         .ToListAsync(ct), import => import.Id)
                     .Where(import => import.LearningResourceId != null && ids.Contains(import.LearningResourceId)))
        {
            import.LearningResourceId = null;
            work.Update(import, import.Id);
        }

        foreach (var id in ids)
            work.Remove<LearningResource>(id);
        return ids.Length;
    }

    /// <summary>
    /// Removes the words and replays the original's foreign keys on what still points at them (as
    /// <paramref name="work"/> has left it): their progress (and its learning contexts), example
    /// sentences, resource links, minimal pairs (and their attempts) and the phrase links they are
    /// the phrase of go with them; a phrase link they are a part of keeps its row with no part.
    /// </summary>
    private async Task QueueWordRemovalAsync(PendingWrites work, IReadOnlyCollection<string> wordIds,
        CancellationToken ct)
    {
        var ids = wordIds.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0)
            return;
        bool Gone(string? id) => id is not null && ids.Contains(id);

        var progress = work.Live(await _store.Query<VocabularyProgress>()
                    .Where(row => ids.Contains(row.VocabularyWordId))
                    .ToListAsync(ct), row => row.Id)
            .Where(row => Gone(row.VocabularyWordId))
            .Select(row => row.Id)
            .ToArray();
        if (progress.Length > 0)
        {
            foreach (var context in work.Live(await _store.Query<VocabularyLearningContext>()
                             .Where(row => progress.Contains(row.VocabularyProgressId))
                             .ToListAsync(ct), row => row.Id)
                         .Where(row => progress.Contains(row.VocabularyProgressId)))
                work.Remove<VocabularyLearningContext>(context.Id);
            foreach (var id in progress)
                work.Remove<VocabularyProgress>(id);
        }

        foreach (var sentence in work.Live(await _store.Query<ExampleSentence>()
                         .Where(row => ids.Contains(row.VocabularyWordId))
                         .ToListAsync(ct), row => row.Id)
                     .Where(row => Gone(row.VocabularyWordId)))
            work.Remove<ExampleSentence>(sentence.Id);

        foreach (var mapping in work.Live(await _store.Query<ResourceVocabularyMapping>()
                         .Where(row => ids.Contains(row.VocabularyWordId))
                         .ToListAsync(ct), row => row.Id)
                     .Where(row => Gone(row.VocabularyWordId)))
            work.Remove<ResourceVocabularyMapping>(mapping.Id);

        var pairs = work.Live(await _store.Query<MinimalPair>()
                    .Where(row => ids.Contains(row.VocabularyWordAId) || ids.Contains(row.VocabularyWordBId))
                    .ToListAsync(ct), row => row.Id)
            .Where(row => Gone(row.VocabularyWordAId) || Gone(row.VocabularyWordBId))
            .Select(row => row.Id)
            .ToArray();
        if (pairs.Length > 0)
        {
            foreach (var attempt in work.Live(await _store.Query<MinimalPairAttempt>()
                             .Where(row => pairs.Contains(row.PairId))
                             .ToListAsync(ct), row => row.Id)
                         .Where(row => pairs.Contains(row.PairId)))
                work.Remove<MinimalPairAttempt>(attempt.Id);
            foreach (var id in pairs)
                work.Remove<MinimalPair>(id);
        }

        var links = work.Live(await _store.Query<PhraseConstituent>()
                .Where(row => ids.Contains(row.PhraseWordId)
                    || (row.ConstituentWordId != null && ids.Contains(row.ConstituentWordId)))
                .ToListAsync(ct), row => row.Id);
        foreach (var link in links.Where(row => Gone(row.PhraseWordId)))
            work.Remove<PhraseConstituent>(link.Id);
        foreach (var link in links.Where(row => !Gone(row.PhraseWordId) && Gone(row.ConstituentWordId)))
        {
            link.ConstituentWordId = null;
            work.Update(link, link.Id);
        }

        foreach (var id in ids)
            work.Remove<VocabularyWord>(id);
    }
}
