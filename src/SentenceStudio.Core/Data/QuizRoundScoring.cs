using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>
/// Whether a vocabulary quiz round was already scored: a quiz answer recorded for one of the round's words since the
/// run started (less <see cref="ClientClockDrift"/>), so a resumed or replayed round never scores twice.
/// </summary>
public static class QuizRoundScoring
{
    public const string Activity = "VocabularyQuiz";

    public static readonly TimeSpan ClientClockDrift = TimeSpan.FromMinutes(5);

    public static async Task<bool> WasScoredSinceAsync(
        IDocumentStore store, string userId, IEnumerable<string> roundWordIds,
        DateTime runStartedAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var words = roundWordIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (string.IsNullOrWhiteSpace(userId) || words.Length == 0)
            return false;

        var progressIds = (await store.Query<VocabularyProgress>()
                .Where(progress => progress.UserId == userId && words.Contains(progress.VocabularyWordId))
                .ToList(cancellationToken))
            .Select(progress => progress.Id)
            .ToArray();
        if (progressIds.Length == 0)
            return false;

        var since = AsUtc(runStartedAt) - ClientClockDrift;
        return await store.Query<VocabularyLearningContext>()
            .Where(context => context.Activity == Activity
                && context.LearnedAt >= since
                && progressIds.Contains(context.VocabularyProgressId))
            .Any(cancellationToken);
    }

    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value
    };
}
