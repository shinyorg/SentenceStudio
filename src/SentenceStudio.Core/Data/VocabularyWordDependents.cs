using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>
/// Which of a learner's words another learner's rows still use (a resource, progress, example sentence, minimal pair
/// or phrase), or a minimal-pair answer names, so a delete or merge never breaks them. With one local learner these
/// sets are almost always empty, but the rules are kept as in the original.
/// </summary>
public static class VocabularyWordDependents
{
    public static async Task<HashSet<string>> OthersUseAsync(
        IDocumentStore store, string[] ids, string owner, CancellationToken ct)
    {
        RequireOwner(owner);
        var used = new HashSet<string>(StringComparer.Ordinal);
        if (ids.Length == 0)
            return used;

        var mappings = await store.Query<ResourceVocabularyMapping>()
            .Where(mapping => ids.Contains(mapping.VocabularyWordId))
            .ToList(ct);
        if (mappings.Count > 0)
        {
            var resourceIds = mappings.Select(mapping => mapping.ResourceId).Distinct(StringComparer.Ordinal).ToArray();
            var ownersResources = (await store.Query<LearningResource>()
                    .Where(resource => resourceIds.Contains(resource.Id) && resource.UserProfileId == owner)
                    .ToList(ct))
                .Select(resource => resource.Id)
                .ToHashSet(StringComparer.Ordinal);
            // a missing resource (resource == null in the original's left join) is not the owner's either
            used.UnionWith(mappings
                .Where(mapping => !ownersResources.Contains(mapping.ResourceId))
                .Select(mapping => mapping.VocabularyWordId));
        }

        used.UnionWith((await store.Query<VocabularyProgress>()
                .Where(progress => ids.Contains(progress.VocabularyWordId) && progress.UserId != owner)
                .ToList(ct))
            .Select(progress => progress.VocabularyWordId));

        // a sentence recorded to no one (null or '') differs from the owner
        used.UnionWith((await store.Query<ExampleSentence>()
                .Where(example => ids.Contains(example.VocabularyWordId) && example.UserProfileId != owner)
                .ToList(ct))
            .Select(example => example.VocabularyWordId));

        used.IntersectWith(ids);
        return used;
    }

    public static async Task<HashSet<string>> OthersDependOnAsync(
        IDocumentStore store, string[] ids, string owner, CancellationToken ct)
    {
        var used = await OthersUseAsync(store, ids, owner, ct);
        used.UnionWith(await OthersPairsOrPhrasesUseAsync(store, ids, owner, ct));
        return used;
    }

    public static async Task<HashSet<string>> OthersPairsOrPhrasesUseAsync(
        IDocumentStore store, string[] ids, string owner, CancellationToken ct)
    {
        RequireOwner(owner);
        var used = new HashSet<string>(StringComparer.Ordinal);
        if (ids.Length == 0)
            return used;

        var pairs = await store.Query<MinimalPair>()
            .Where(pair => (ids.Contains(pair.VocabularyWordAId) || ids.Contains(pair.VocabularyWordBId))
                && pair.UserId != owner)
            .ToList(ct);
        used.UnionWith(pairs.SelectMany(pair => new[] { pair.VocabularyWordAId, pair.VocabularyWordBId }));

        // a phrase whose phrase word is missing or not the owner's counts as someone else's use (fail closed)
        var phrases = await store.Query<PhraseConstituent>()
            .Where(phrase => phrase.ConstituentWordId != null && ids.Contains(phrase.ConstituentWordId))
            .ToList(ct);
        if (phrases.Count > 0)
        {
            var phraseWordIds = phrases.Select(phrase => phrase.PhraseWordId).Distinct(StringComparer.Ordinal).ToArray();
            var ownersPhraseWords = (await store.Query<VocabularyWord>()
                    .Where(word => phraseWordIds.Contains(word.Id) && word.UserProfileId == owner)
                    .ToList(ct))
                .Select(word => word.Id)
                .ToHashSet(StringComparer.Ordinal);
            used.UnionWith(phrases
                .Where(phrase => !ownersPhraseWords.Contains(phrase.PhraseWordId))
                .Select(phrase => phrase.ConstituentWordId!));
        }

        // the pair query returns both words of a pair; only the asked-for ones count
        used.IntersectWith(ids);
        return used;
    }

    /// <summary>
    /// Words among <paramref name="ids"/> that a minimal-pair answer still names, leaving out answers (and answers of
    /// pairs or sessions) listed in <paramref name="deleted"/> by type name ("MinimalPairAttempt", "MinimalPair",
    /// "MinimalPairSession") to ids.
    /// </summary>
    public static async Task<HashSet<string>> AnswersStillUseAsync(
        IDocumentStore store, string[] ids,
        IReadOnlyDictionary<string, HashSet<string>> deleted, CancellationToken ct)
    {
        var answers = await store.Query<MinimalPairAttempt>()
            .Where(answer => ids.Contains(answer.PromptWordId) || ids.Contains(answer.SelectedWordId))
            .ToList(ct);
        bool Removed(string table, string id) =>
            deleted.TryGetValue(table, out var removed) && removed.Contains(id);
        var used = answers
            .Where(answer => !Removed("MinimalPairAttempt", answer.Id)
                && !Removed("MinimalPair", answer.PairId)
                && !Removed("MinimalPairSession", answer.SessionId))
            .SelectMany(answer => new[] { answer.PromptWordId, answer.SelectedWordId })
            .ToHashSet(StringComparer.Ordinal);
        used.IntersectWith(ids);
        return used;
    }

    public static Task<HashSet<string>> AnswersStillUseAsync(
        IDocumentStore store, string[] ids, CancellationToken ct) =>
        AnswersStillUseAsync(store, ids, NothingDeleted, ct);

    private static void RequireOwner(string owner)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("An owner is required to decide whose rows use a word.",
                nameof(owner));
    }

    private static readonly IReadOnlyDictionary<string, HashSet<string>> NothingDeleted =
        new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
}
