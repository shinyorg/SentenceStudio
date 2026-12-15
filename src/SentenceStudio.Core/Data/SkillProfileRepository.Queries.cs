using Microsoft.Extensions.Logging;
using SentenceStudio.Application.Skills;

namespace SentenceStudio.Data;

public partial class SkillProfileRepository
{
    public async Task<int> CountActiveSkillsAsync(
        string userProfileId,
        CancellationToken cancellationToken = default)
    {
        if (!HasSkillOwner(userProfileId, nameof(CountActiveSkillsAsync)))
        {
            return 0;
        }

        return await _store.Query<SkillProfile>()
            .Where(s => s.UserProfileId == userProfileId && !s.IsArchived)
            .CountAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<SkillProfileSummary>> GetRecentActiveSkillsAsync(
        string userProfileId,
        int maxResults,
        CancellationToken cancellationToken = default)
    {
        if (!HasSkillOwner(userProfileId, nameof(GetRecentActiveSkillsAsync)) || maxResults <= 0)
        {
            return [];
        }

        var skills = await _store.Query<SkillProfile>()
            .Where(s => s.UserProfileId == userProfileId && !s.IsArchived)
            .OrderByDescending(s => s.UpdatedAt)
            .Paginate(0, maxResults)
            .ToList(cancellationToken);
        return skills
            .Select(s => new SkillProfileSummary(s.Id, s.Title, s.Description, s.Language))
            .ToList();
    }

    public async Task<SkillProfileDetailFacts?> GetActiveSkillDetailAsync(
        string userProfileId,
        string skillId,
        CancellationToken cancellationToken = default)
    {
        if (!HasSkillOwner(userProfileId, nameof(GetActiveSkillDetailAsync)) || string.IsNullOrWhiteSpace(skillId))
        {
            return null;
        }

        var s = await _store.Get<SkillProfile>(skillId, cancellationToken: cancellationToken);
        return s is not null && s.UserProfileId == userProfileId && !s.IsArchived
            ? new SkillProfileDetailFacts(s.Id, s.Title, s.Description, s.Language, s.CreatedAt)
            : null;
    }

    private bool HasSkillOwner(string userProfileId, string method)
    {
        if (!string.IsNullOrWhiteSpace(userProfileId))
        {
            return true;
        }

        _logger.LogWarning(
            "SkillProfileRepository.{Method} called without an owner — returning empty to prevent cross-tenant data leak.",
            method);
        return false;
    }
}
