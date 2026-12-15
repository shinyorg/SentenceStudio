using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>The learner's <see cref="LearningMode"/>, read from their profile (LearnerLed when there is none).</summary>
public static class LearningModeQueries
{
    public static async Task<LearningMode> GetLearningModeAsync(
        this IDocumentStore store, string? userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return LearningMode.LearnerLed;
        var profile = await store.Get<UserProfile>(userId, cancellationToken: ct);
        return profile?.LearningMode ?? LearningMode.LearnerLed;
    }
}
