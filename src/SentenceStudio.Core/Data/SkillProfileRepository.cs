using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using Shiny.DocumentDb;

namespace SentenceStudio.Data;

[Singleton(AsSelf = true)]

public partial class SkillProfileRepository : SentenceStudio.Application.Skills.ISkillProfileQueries
{
    private readonly IDocumentStore _store;
    private readonly ILogger<SkillProfileRepository> _logger;
    private readonly IPreferencesService? _preferences;

    public SkillProfileRepository(IDocumentStore store, ILogger<SkillProfileRepository> logger, IPreferencesService preferences)
    {
        _store = store;
        _logger = logger;
        _preferences = preferences;
    }

    private string ActiveUserId => _preferences?.Get("active_profile_id", string.Empty) ?? string.Empty;

    private string ResolveUserId(string? userProfileId) =>
        !string.IsNullOrEmpty(userProfileId) ? userProfileId : ActiveUserId;

    public async Task<List<SkillProfile>> ListAsync(string? userProfileId = null, bool includeArchived = false)
    {
        var userId = !string.IsNullOrEmpty(userProfileId) ? userProfileId : ActiveUserId;
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("SkillProfileRepository.ListAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<SkillProfile>();
        }

        var query = _store.Query<SkillProfile>().Where(s => s.UserProfileId == userId);
        if (!includeArchived)
        {
            query = query.Where(s => !s.IsArchived);
        }

        return await query.ToListAsync();
    }

    public async Task<List<SkillProfile>> GetSkillsByLanguageAsync(string language)
    {
        var userId = ActiveUserId;
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("SkillProfileRepository.GetSkillsByLanguageAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<SkillProfile>();
        }

        return await _store.Query<SkillProfile>()
            .Where(s => s.Language == language && s.UserProfileId == userId && !s.IsArchived)
            .ToListAsync();
    }

    public async Task<int> SetArchivedAsync(string skillId, bool isArchived, string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("SkillProfileRepository.SetArchivedAsync called without an active user — refusing write to prevent cross-tenant data changes.");
            return 0;
        }

        try
        {
            var owned = await GetOwnedAsync(skillId, userId);
            if (owned is null)
            {
                _logger.LogWarning("SkillProfileRepository.SetArchivedAsync refused a missing or unowned skill profile.");
                return 0;
            }

            if (owned.IsArchived == isArchived)
            {
                return 0;
            }

            owned.IsArchived = isArchived;
            owned.UpdatedAt = DateTime.UtcNow;
            await _store.Update(owned);
            return 1;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in SetArchivedAsync");
            return -1;
        }
    }

    /// <summary>
    /// Inserts or replaces the skill profile for the learner and returns its id (empty when refused or failed).
    /// <paramref name="triggerSync"/> is kept for callers; there is no sync.
    /// </summary>
    public async Task<string> SaveAsync(
        SkillProfile item, string? userProfileId = null, bool triggerSync = true)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("SkillProfileRepository.SaveAsync called without an active user — refusing write to prevent cross-tenant data changes.");
            return string.Empty;
        }

        try
        {
            if (item.CreatedAt == default)
                item.CreatedAt = DateTime.UtcNow;

            item.UpdatedAt = DateTime.UtcNow;
            if (string.IsNullOrEmpty(item.Id))
                item.Id = Guid.NewGuid().ToString();

            var existing = await _store.Get<SkillProfile>(item.Id);
            if (existing is not null && existing.UserProfileId != userId)
            {
                _logger.LogWarning("SkillProfileRepository.SaveAsync refused an unowned skill profile.");
                return string.Empty;
            }

            item.UserProfileId = userId;
            if (existing is not null)
                await _store.Update(item);
            else
                await _store.Insert(item);

            return item.Id;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in SaveAsync");
            return string.Empty;
        }
    }

    public async Task<int> DeleteAsync(SkillProfile item, string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("SkillProfileRepository.DeleteAsync called without an active user — refusing delete to prevent cross-tenant data changes.");
            return 0;
        }

        try
        {
            var owned = await GetOwnedAsync(item.Id, userId);
            if (owned is null)
            {
                _logger.LogWarning("SkillProfileRepository.DeleteAsync refused a missing or unowned skill profile.");
                return 0;
            }

            return await _store.Remove<SkillProfile>(owned.Id) ? 1 : 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in DeleteAsync");
            return -1;
        }
    }

    public async Task<SkillProfile?> GetSkillProfileAsync(
        string skillID, string? userProfileId = null, bool includeArchived = false)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("SkillProfileRepository.GetSkillProfileAsync called without an active user — returning null to prevent cross-tenant data leak.");
            return null;
        }

        var skill = await GetOwnedAsync(skillID, userId);
        if (skill is not null && !includeArchived && skill.IsArchived)
            skill = null;
        if (skill is null)
        {
            _logger.LogWarning("SkillProfileRepository.GetSkillProfileAsync refused a missing, unowned, or archived skill profile.");
        }

        return skill;
    }

    public async Task<SkillProfile?> GetAsync(
        string skillId, string? userProfileId = null, bool includeArchived = false)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("SkillProfileRepository.GetAsync called without an active user — returning null to prevent cross-tenant data leak.");
            return null;
        }

        var skill = await GetOwnedAsync(skillId, userId);
        if (skill is not null && !includeArchived && skill.IsArchived)
            skill = null;
        if (skill is null)
        {
            _logger.LogWarning("SkillProfileRepository.GetAsync refused a missing, unowned, or archived skill profile.");
        }

        return skill;
    }

    private async Task<SkillProfile?> GetOwnedAsync(string? skillId, string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(skillId))
            return null;
        var skill = await _store.Get<SkillProfile>(skillId, cancellationToken: ct);
        return skill is not null && skill.UserProfileId == userId ? skill : null;
    }
}
