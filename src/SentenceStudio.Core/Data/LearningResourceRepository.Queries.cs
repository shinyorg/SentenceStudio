using Microsoft.Extensions.Logging;
using SentenceStudio.Application.Resources;

namespace SentenceStudio.Data;

/// <summary>
/// The metadata-only read side of the resource shelf.
/// </summary>
/// <remarks>
/// The document store returns whole documents, so the summaries are made in memory here and the
/// transcript and translation never leave this class: a caller gets only whether there is a
/// transcript, the guarantee the coach read tools depend on.
/// </remarks>
public partial class LearningResourceRepository
{
    public async Task<int> CountResourcesAsync(
        string userProfileId,
        CancellationToken cancellationToken = default)
    {
        if (!HasResourceOwner(userProfileId, nameof(CountResourcesAsync)))
        {
            return 0;
        }

        return await _store.Query<LearningResource>()
            .Where(r => r.UserProfileId == userProfileId)
            .CountAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<LearningResourceSummary>> GetResourceSummariesAsync(
        string userProfileId,
        CancellationToken cancellationToken = default)
    {
        if (!HasResourceOwner(userProfileId, nameof(GetResourceSummariesAsync)))
        {
            return [];
        }

        var resources = await _store.Query<LearningResource>()
            .Where(r => r.UserProfileId == userProfileId)
            .ToListAsync(cancellationToken);
        return await ProjectSummariesAsync(resources, userProfileId, cancellationToken);
    }

    public async Task<IReadOnlyList<LearningResourceSummary>> GetRecentResourceSummariesAsync(
        string userProfileId,
        int maxResults,
        CancellationToken cancellationToken = default)
    {
        if (!HasResourceOwner(userProfileId, nameof(GetRecentResourceSummariesAsync)) || maxResults <= 0)
        {
            return [];
        }

        var resources = (await _store.Query<LearningResource>()
                .Where(r => r.UserProfileId == userProfileId)
                .ToListAsync(cancellationToken))
            .OrderByDescending(r => r.UpdatedAt)
            .Take(maxResults)
            .ToList();
        return await ProjectSummariesAsync(resources, userProfileId, cancellationToken);
    }

    public async Task<LearningResourceSummary?> GetResourceSummaryAsync(
        string userProfileId,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        if (!HasResourceOwner(userProfileId, nameof(GetResourceSummaryAsync)) || string.IsNullOrWhiteSpace(resourceId))
        {
            return null;
        }

        var resources = await _store.Query<LearningResource>()
            .Where(r => r.Id == resourceId && r.UserProfileId == userProfileId)
            .ToListAsync(cancellationToken);
        return (await ProjectSummariesAsync(resources, userProfileId, cancellationToken)).FirstOrDefault();
    }

    /// <summary>
    /// The one projection every summary query shares, so "what a resource summary contains" is
    /// decided once instead of once per caller. Only the owner's own words count (the one
    /// ownership rule).
    /// </summary>
    private async Task<IReadOnlyList<LearningResourceSummary>> ProjectSummariesAsync(
        IReadOnlyList<LearningResource> resources, string owner, CancellationToken cancellationToken)
    {
        if (resources.Count == 0)
            return [];
        var resourceIds = resources.Select(r => r.Id).ToArray();
        var mappings = await _store.Query<ResourceVocabularyMapping>()
            .Where(m => resourceIds.Contains(m.ResourceId))
            .ToListAsync(cancellationToken);
        var owned = await VocabularyWordOwnership.OwnedByAsync(_store,
            mappings.Select(m => m.VocabularyWordId).Distinct(StringComparer.Ordinal).ToArray(),
            owner, cancellationToken);
        var counts = mappings
            .Where(m => owned.Contains(m.VocabularyWordId))
            .GroupBy(m => m.ResourceId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        return resources.Select(r => new LearningResourceSummary(
                r.Id,
                r.Title,
                r.MediaType,
                r.Language,
                r.MediaUrl,
                r.Transcript != null && r.Transcript != string.Empty,
                r.Tags,
                r.IsSmartResource,
                counts.GetValueOrDefault(r.Id)))
            .ToList();
    }

    private bool HasResourceOwner(string userProfileId, string method)
    {
        if (!string.IsNullOrWhiteSpace(userProfileId))
        {
            return true;
        }

        _logger.LogWarning(
            "LearningResourceRepository.{Method} called without an owner — returning empty to prevent cross-tenant data leak.",
            method);
        return false;
    }
}
