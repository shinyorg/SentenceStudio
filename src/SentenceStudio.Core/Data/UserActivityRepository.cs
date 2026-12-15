using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using Shiny.DocumentDb;

namespace SentenceStudio.Data;

[Singleton(AsSelf = true)]

public class UserActivityRepository
{
    private readonly IDocumentStore _store;
    private readonly SentenceStudio.Services.Progress.ProgressCacheService? _cacheService;
    private readonly ILogger<UserActivityRepository> _logger;
    private readonly IPreferencesService? _preferences;

    public UserActivityRepository(
        IDocumentStore store,
        ILogger<UserActivityRepository> logger,
        IPreferencesService preferences,
        SentenceStudio.Services.Progress.ProgressCacheService? cacheService = null)
    {
        _store = store;
        _logger = logger;
        _preferences = preferences;
        _cacheService = cacheService;
    }

    private string ActiveUserId => _preferences?.Get("active_profile_id", string.Empty) ?? string.Empty;

    public async Task<List<UserActivity>> ListAsync()
    {
        var userId = ActiveUserId;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("UserActivityRepository.ListAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<UserActivity>();
        }

        return await _store.Query<UserActivity>().Where(a => a.UserProfileId == userId).ToListAsync();
    }

    public async Task<List<UserActivity>> GetAsync(SentenceStudio.Shared.Models.Activity activity)
    {
        var userId = ActiveUserId;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("UserActivityRepository.GetAsync(Activity) called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<UserActivity>();
        }

        var name = activity.ToString();
        return await _store.Query<UserActivity>()
            .Where(a => a.Activity == name && a.UserProfileId == userId)
            .ToListAsync();
    }

    public async Task<List<UserActivity>> GetByDateRangeAsync(DateTime fromUtc, DateTime toUtc)
    {
        var userId = ActiveUserId;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("UserActivityRepository.GetByDateRangeAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<UserActivity>();
        }

        // compared in memory: stored DateTimes are ISO strings, and a caller's DateTimeKind may differ from the stored one
        return (await _store.Query<UserActivity>().Where(a => a.UserProfileId == userId).ToList())
            .Where(a => a.CreatedAt >= fromUtc && a.CreatedAt <= toUtc)
            .ToList();
    }

    /// <summary>Inserts or replaces the activity for the active user. Returns 1 when written, -1 when refused or failed.</summary>
    public async Task<int> SaveAsync(UserActivity item)
    {
        try
        {
            if (string.IsNullOrEmpty(item.UserProfileId) && !string.IsNullOrEmpty(ActiveUserId))
                item.UserProfileId = ActiveUserId;
            // No owner, no write: an unowned row is invisible to every learner.
            if (string.IsNullOrEmpty(item.UserProfileId))
            {
                _logger.LogWarning("UserActivity save refused: no owner on the item and no active profile.");
                return -1;
            }

            if (string.IsNullOrEmpty(item.Id))
                item.Id = Guid.NewGuid().ToString();
            await _store.Save(item, item.Id);

            // User activities affect vocab summary and practice heat, but not the plan structure
            _cacheService?.InvalidateVocabSummary();
            _cacheService?.InvalidatePracticeHeat();

            return 1;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in SaveAsync");
            return -1;
        }
    }

    public async Task<int> DeleteAsync(UserActivity item)
    {
        try
        {
            return await _store.Remove<UserActivity>(item.Id) ? 1 : 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in DeleteAsync");
            return -1;
        }
    }
}
