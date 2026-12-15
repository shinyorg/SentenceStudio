using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>
/// Whose a <see cref="VocabularyWord"/> is: a word is a learner's only when it is recorded to them
/// (<see cref="VocabularyWord.UserProfileId"/>); a word recorded to no one (null or '') is shown to no one. Example
/// sentences follow the same rule on <see cref="ExampleSentence.UserProfileId"/>.
/// The original's one-time owner backfills (BackfillAsync, StampExampleSentencesAsync, ClaimOwnSentencesOnDeviceAsync)
/// repaired legacy SQLite/PostgreSQL rows and are not ported: every document here is written with its owner.
/// </summary>
public static class VocabularyWordOwnership
{
    /// <summary>The learner's words: those recorded to <paramref name="owner"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="owner"/> is null or blank (fail closed).</exception>
    public static IDocumentQuery<VocabularyWord> OwnedBy(this IDocumentQuery<VocabularyWord> words, string owner)
    {
        RequireOwner(owner);
        return words.Where(word => word.UserProfileId == owner);
    }

    /// <summary>The learner's example sentences: those recorded to <paramref name="owner"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="owner"/> is null or blank (fail closed).</exception>
    public static IDocumentQuery<ExampleSentence> OwnedBy(this IDocumentQuery<ExampleSentence> sentences, string owner)
    {
        RequireOwner(owner);
        return sentences.Where(sentence => sentence.UserProfileId == owner);
    }

    /// <summary>Whether a recorded owner names the learner: false for a null or '' owner on either side.</summary>
    public static bool IsLearners(string? recordedOwner, string? owner) =>
        !string.IsNullOrWhiteSpace(owner)
        && string.Equals(recordedOwner, owner, StringComparison.Ordinal);

    /// <summary>A recorded owner that names no one: null, '' or blank.</summary>
    public static bool IsOwnerless(string? recordedOwner) => string.IsNullOrWhiteSpace(recordedOwner);

    /// <summary>The learner's words among <paramref name="ids"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="owner"/> is null or blank (fail closed).</exception>
    public static async Task<HashSet<string>> OwnedByAsync(
        IDocumentStore store, IReadOnlyCollection<string> ids, string owner,
        CancellationToken cancellationToken = default)
    {
        RequireOwner(owner);
        if (ids.Count == 0)
            return new HashSet<string>(StringComparer.Ordinal);
        var wanted = ids.Distinct(StringComparer.Ordinal).ToArray();
        return (await store.Query<VocabularyWord>().OwnedBy(owner)
                .Where(word => wanted.Contains(word.Id))
                .ToList(cancellationToken))
            .Select(word => word.Id)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Words a learner may see, link or reuse: only their own.</summary>
    /// <exception cref="ArgumentException"><paramref name="userId"/> is null or blank (fail closed).</exception>
    public static IDocumentQuery<VocabularyWord> AvailableTo(IDocumentStore store, string userId) =>
        store.Query<VocabularyWord>().OwnedBy(userId);

    private static void RequireOwner(string? owner)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("An owner is required to decide whose words these are.",
                nameof(owner));
    }
}
