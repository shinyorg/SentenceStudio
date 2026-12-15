using Microsoft.Extensions.Logging;
using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>What the learner chose for a word (docs/known-words-plan.md).</summary>
public enum VocabularyLearnerAction
{
    /// <summary>Mark Known (Learner-led only).</summary>
    MarkKnown,
    /// <summary>Practice again: Learning at typing level, due now.</summary>
    PracticeAgain,
    /// <summary>Start over: from a score of zero.</summary>
    StartOver,
}

/// <summary>How many of the learner's words an action changed, or why none did.</summary>
/// <param name="RefusalKey">The resource key of the reason nothing changed, or null.</param>
public sealed record VocabularyMarkResult(int Changed, string? RefusalKey = null)
{
    public static VocabularyMarkResult Refused(string key) => new(0, key);
}

/// <summary>
/// The learner's marks (docs/known-words-plan.md): Mark Known, Practice again and Start over, for
/// one word or many in one save. Only words recorded to the learner are touched (the one ownership
/// rule); an absent learner writes nothing.
/// </summary>
public partial class VocabularyProgressRepository
{
    /// <summary>The learner's mode, from their own profile.</summary>
    public Task<LearningMode> GetLearningModeAsync(string userId = "", CancellationToken ct = default)
        => _store.GetLearningModeAsync(string.IsNullOrEmpty(userId) ? ActiveUserId : userId, ct);

    /// <summary>
    /// Applies <paramref name="action"/> to each of <paramref name="wordIds"/> that is the
    /// learner's own word, creating its progress row when it has none. Mark Known is refused in
    /// Practice-led, where marks are not read. Practice again changes only words that are Known.
    /// Words that are not the learner's are left out. One atomic write.
    /// </summary>
    public async Task<VocabularyMarkResult> ApplyLearnerActionAsync(
        IReadOnlyCollection<string> wordIds, VocabularyLearnerAction action, string userId = "",
        CancellationToken ct = default)
    {
        var owner = string.IsNullOrEmpty(userId) ? ActiveUserId : userId;
        var ids = wordIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        if (string.IsNullOrEmpty(owner) || ids.Length == 0)
        {
            _logger.LogWarning("ApplyLearnerActionAsync called without a learner or a word; nothing written.");
            return VocabularyMarkResult.Refused("Vocabulary_MarkRefusedNotYours");
        }

        var mode = await _store.GetLearningModeAsync(owner, ct);
        if (action == VocabularyLearnerAction.MarkKnown && mode != LearningMode.LearnerLed)
        {
            _logger.LogWarning("Mark Known refused: the learner is in Practice-led, where marks are not read.");
            return VocabularyMarkResult.Refused("Vocabulary_MarkKnownPracticeLed");
        }

        var owned = (await _store.Query<VocabularyWord>().OwnedBy(owner)
                .Where(word => ids.Contains(word.Id))
                .ToList(ct))
            .Select(word => word.Id)
            .ToList();
        if (owned.Count == 0)
        {
            _logger.LogWarning("ApplyLearnerActionAsync: none of {Count} words is the learner's own; nothing written.", ids.Length);
            return VocabularyMarkResult.Refused("Vocabulary_MarkRefusedNotYours");
        }

        var rows = (await _store.Query<VocabularyProgress>()
                .Where(progress => progress.UserId == owner && owned.Contains(progress.VocabularyWordId))
                .ToList(ct))
            .ToLookup(progress => progress.VocabularyWordId, StringComparer.Ordinal);
        var now = DateTime.UtcNow;

        // Practice again is for a Known word: on any other it would raise or lower a score
        // practice earned (a new word to typing level, a strong one down to it).
        var targets = owned
            .Where(wordId => action != VocabularyLearnerAction.PracticeAgain
                || rows[wordId].Any(progress => VocabularyKnownRule.IsKnown(progress, mode)))
            .ToList();
        if (targets.Count == 0)
        {
            _logger.LogInformation("Practice again asked for {Count} words, none of them Known; nothing written.", ids.Length);
            return VocabularyMarkResult.Refused("Vocabulary_PracticeAgainNotKnown");
        }

        await using var session = _store.OpenSession();
        foreach (var wordId in targets)
        {
            var existing = rows[wordId].ToList();
            if (existing.Count == 0)
            {
                var created = new VocabularyProgress
                {
                    VocabularyWordId = wordId, UserId = owner, FirstSeenAt = now, LastPracticedAt = now,
                    CreatedAt = now, UpdatedAt = now, ReviewInterval = 1, EaseFactor = 2.5f,
                };
                Mark(created, action, now);
                session.Add(created);
            }
            else
            {
                foreach (var progress in existing)
                {
                    Mark(progress, action, now);
                    progress.UpdatedAt = now;
                    session.Update(progress);
                }
            }
        }
        await session.SaveChanges(ct);

        _logger.LogInformation("Learner action {Action} applied to {Count} of {Asked} words.",
            action, targets.Count, ids.Length);
        return new VocabularyMarkResult(targets.Count);
    }

    private static void Mark(VocabularyProgress progress, VocabularyLearnerAction action, DateTime now)
    {
        switch (action)
        {
            case VocabularyLearnerAction.MarkKnown:
                VocabularyKnownMarks.MarkKnown(progress, now);
                break;
            case VocabularyLearnerAction.PracticeAgain:
                VocabularyKnownMarks.PracticeAgain(progress, now);
                break;
            default:
                VocabularyKnownMarks.StartOver(progress, now);
                break;
        }
    }
}
