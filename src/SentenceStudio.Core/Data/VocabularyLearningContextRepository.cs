using Shiny;
using Microsoft.Extensions.Logging;
using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>
/// The individual answers behind a word's progress. <see cref="VocabularyLearningContext.VocabularyProgress"/> (with its
/// word) and <see cref="VocabularyLearningContext.LearningResource"/> are loaded wherever the original included them.
/// </summary>
[Singleton(AsSelf = true)]
public class VocabularyLearningContextRepository
{
    private readonly IDocumentStore _store;
    private readonly ILogger<VocabularyLearningContextRepository> _logger;

    public VocabularyLearningContextRepository(IDocumentStore store, ILogger<VocabularyLearningContextRepository> logger)
    {
        _store = store;
        _logger = logger;
    }

    public async Task<List<VocabularyLearningContext>> ListAsync()
    {
        var contexts = await _store.Query<VocabularyLearningContext>().ToListAsync();
        await FillAsync(contexts, includeProgress: true);
        return contexts;
    }

    public async Task<List<VocabularyLearningContext>> GetByProgressIdAsync(string vocabularyProgressId)
    {
        var contexts = (await _store.Query<VocabularyLearningContext>()
                .Where(vlc => vlc.VocabularyProgressId == vocabularyProgressId)
                .ToList())
            .OrderByDescending(vlc => vlc.LearnedAt)
            .ToList();
        await FillAsync(contexts, includeProgress: false);
        return contexts;
    }

    public async Task<List<VocabularyLearningContext>> GetRecentAttemptsAsync(string vocabularyProgressId, int count)
        => (await _store.Query<VocabularyLearningContext>()
                .Where(vlc => vlc.VocabularyProgressId == vocabularyProgressId)
                .ToList())
            .OrderByDescending(vlc => vlc.LearnedAt)
            .Take(count)
            .ToList();

    /// <summary>
    /// True when a quiz answer on one of the round's words was scored for the learner since the
    /// run started (<see cref="QuizRoundScoring"/>).
    /// </summary>
    public async Task<bool> QuizRoundWasScoredAsync(
        string userId, IEnumerable<string> roundWordIds, DateTime runStartedAt,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("QuizRoundWasScoredAsync called without a user; reporting no scored answer.");
            return false;
        }

        return await QuizRoundScoring.WasScoredSinceAsync(
            _store, userId, roundWordIds, runStartedAt, cancellationToken);
    }

    public async Task<List<VocabularyLearningContext>> GetByActivityAsync(string activity)
    {
        var contexts = (await _store.Query<VocabularyLearningContext>()
                .Where(vlc => vlc.Activity == activity)
                .ToList())
            .OrderByDescending(vlc => vlc.LearnedAt)
            .ToList();
        await FillAsync(contexts, includeProgress: true);
        return contexts;
    }

    /// <summary>Inserts or replaces the context (its navigation properties are never stored).</summary>
    public async Task<VocabularyLearningContext> SaveAsync(VocabularyLearningContext item)
    {
        try
        {
            item.UpdatedAt = DateTime.UtcNow;
            if (string.IsNullOrEmpty(item.Id))
                item.Id = Guid.NewGuid().ToString();

            var exists = await _store.Exists<VocabularyLearningContext>(item.Id);
            if (exists)
            {
                await _store.Update(item);
            }
            else
            {
                item.CreatedAt = DateTime.UtcNow;
                await _store.Insert(item);
            }

            return item;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in SaveAsync");
            throw;
        }
    }

    public async Task<int> DeleteAsync(VocabularyLearningContext item)
    {
        try
        {
            return await _store.Remove<VocabularyLearningContext>(item.Id) ? 1 : 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in DeleteAsync");
            return -1;
        }
    }

    /// <summary>Loads each context's resource and, when asked, its progress row with that row's word.</summary>
    private async Task FillAsync(List<VocabularyLearningContext> contexts, bool includeProgress)
    {
        if (contexts.Count == 0)
            return;

        var resourceIds = contexts
            .Where(c => !string.IsNullOrEmpty(c.LearningResourceId))
            .Select(c => c.LearningResourceId!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var resources = resourceIds.Length == 0
            ? new Dictionary<string, LearningResource>(StringComparer.Ordinal)
            : (await _store.Query<LearningResource>().Where(r => resourceIds.Contains(r.Id)).ToList())
                .ToDictionary(r => r.Id, StringComparer.Ordinal);

        var progress = new Dictionary<string, VocabularyProgress>(StringComparer.Ordinal);
        var words = new Dictionary<string, VocabularyWord>(StringComparer.Ordinal);
        if (includeProgress)
        {
            var progressIds = contexts.Select(c => c.VocabularyProgressId).Distinct(StringComparer.Ordinal).ToArray();
            progress = (await _store.Query<VocabularyProgress>().Where(p => progressIds.Contains(p.Id)).ToList())
                .ToDictionary(p => p.Id, StringComparer.Ordinal);
            var wordIds = progress.Values.Select(p => p.VocabularyWordId).Distinct(StringComparer.Ordinal).ToArray();
            if (wordIds.Length > 0)
            {
                words = (await _store.Query<VocabularyWord>().Where(w => wordIds.Contains(w.Id)).ToList())
                    .ToDictionary(w => w.Id, StringComparer.Ordinal);
            }
        }

        foreach (var context in contexts)
        {
            if (context.LearningResourceId is { } resourceId && resources.TryGetValue(resourceId, out var resource))
                context.LearningResource = resource;
            if (progress.TryGetValue(context.VocabularyProgressId, out var row))
            {
                if (words.TryGetValue(row.VocabularyWordId, out var word))
                    row.VocabularyWord = word;
                context.VocabularyProgress = row;
            }
        }
    }
}
