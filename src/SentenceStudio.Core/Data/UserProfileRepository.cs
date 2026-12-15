using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>
/// The learner profiles. The port has one local learner and no accounts: the active profile is the one named by the
/// <see cref="ActiveProfileIdKey"/> preference, as on the original's devices. The original's legacy multi-user
/// backfills and EF migration fixes are gone (every document is written with its owner).
/// </summary>
[Singleton(AsSelf = true)]
public partial class UserProfileRepository : SentenceStudio.Application.Learners.ILearnerProfileQueries
{
    private readonly IDocumentStore _store;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<UserProfileRepository> _logger;
    private readonly IPreferencesService? _preferences;
    // The system clock unless the host registers another.
    private readonly TimeProvider _clock;

    /// <summary>Preference key storing the active profile's ID (set during login).</summary>
    public const string ActiveProfileIdKey = "active_profile_id";

    public UserProfileRepository(
        IDocumentStore store,
        IServiceProvider serviceProvider,
        ILogger<UserProfileRepository> logger,
        IPreferencesService preferences,
        TimeProvider? clock = null)
    {
        _store = store;
        _serviceProvider = serviceProvider;
        _logger = logger;
        _preferences = preferences;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<List<UserProfile>> ListAsync()
        => await _store.Query<UserProfile>().ToListAsync();

    /// <summary>Returns the <see cref="UserProfile"/> with the given id, or <c>null</c> when none exists.</summary>
    public async Task<UserProfile?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(id)) return null;
        return await _store.Get<UserProfile>(id, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// The original backfilled UserProfileId on rows that predated multi-user support. Every document here is written
    /// with its owner, so there is nothing to do; kept so callers port unchanged.
    /// </summary>
    public Task EnsureMultiUserBackfillAsync() => Task.CompletedTask;

    // When each profile's smart resources were last ensured in this process (see EnsureSmartResourcesAsync).
    internal static readonly TimeSpan SmartResourcesRefreshInterval = TimeSpan.FromMinutes(15);
    private static readonly Dictionary<string, DateTime> _smartResourcesEnsured = new(StringComparer.Ordinal);
    private static readonly object _smartResourcesLock = new();

    /// <summary>
    /// Ensures smart resources (Daily Review, New Words, Struggling Words, Phrases, Sentences) are seeded for the
    /// given profile and hold what the learner's progress now says, at most once per
    /// <see cref="SmartResourcesRefreshInterval"/> per profile in this process. Failures are swallowed with a
    /// warning so profile load is never blocked.
    /// </summary>
    public async Task EnsureSmartResourcesAsync(UserProfile profile)
    {
        if (profile == null || string.IsNullOrEmpty(profile.Id)) return;

        lock (_smartResourcesLock)
        {
            if (_smartResourcesEnsured.TryGetValue(profile.Id, out var ensuredAt)
                && _clock.GetUtcNow().UtcDateTime - ensuredAt < SmartResourcesRefreshInterval)
            {
                return;
            }
        }

        try
        {
            var smartResources = _serviceProvider.GetService<ISmartResourceInitializer>();
            if (smartResources == null)
            {
                _logger.LogDebug("No ISmartResourceInitializer registered; skipping smart-resource ensure for profile {ProfileId}", profile.Id);
            }
            else
            {
                var targetLanguage = string.IsNullOrWhiteSpace(profile.TargetLanguage) ? "Korean" : profile.TargetLanguage;
                await smartResources.InitializeSmartResourcesAsync(targetLanguage, profile.Id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Smart resource ensure failed for profile {ProfileId} (non-fatal)", profile.Id);
        }
        finally
        {
            lock (_smartResourcesLock)
            {
                _smartResourcesEnsured[profile.Id] = _clock.GetUtcNow().UtcDateTime;
            }
        }
    }

    /// <summary>The active profile (named by the <see cref="ActiveProfileIdKey"/> preference), or null.</summary>
    public async Task<UserProfile> GetAsync()
    {
        UserProfile? profile = null;
        var activeId = _preferences?.Get(ActiveProfileIdKey, string.Empty) ?? string.Empty;
        if (!string.IsNullOrEmpty(activeId))
        {
            profile = await _store.Get<UserProfile>(activeId);
            if (profile is null)
                _logger.LogWarning("GetAsync: active_profile_id '{ActiveId}' not found in UserProfiles — returning null", activeId);
        }
        else
        {
            _logger.LogWarning("GetAsync: no active_profile_id set — returning null");
        }

        // Ensure DisplayLanguage is never null or empty for existing profiles
        if (profile != null && string.IsNullOrEmpty(profile.DisplayLanguage))
        {
            profile.DisplayLanguage = "English";
        }

        if (profile != null)
        {
            await EnsureSmartResourcesAsync(profile);
        }

        return profile!; // null when no profile exists, as the original
    }

    public async Task<UserProfile> GetOrCreateDefaultAsync()
    {
        var profile = await GetAsync();

        // Provide defaults for a new or invalid profile
        if (profile == null)
        {
            profile = new UserProfile
            {
                Name = string.Empty,
                Email = string.Empty,
                NativeLanguage = "English",
                TargetLanguage = "Korean",
                DisplayLanguage = "English",
                OpenAI_APIKey = string.Empty
            };
        }

        return profile;
    }

    /// <summary>Inserts or replaces the profile. Returns 1 when written, -1 on failure.</summary>
    public async Task<int> SaveAsync(UserProfile item)
    {
        if (item.CreatedAt == default)
            item.CreatedAt = DateTime.UtcNow;

        try
        {
            if (string.IsNullOrEmpty(item.Id))
                item.Id = Guid.NewGuid().ToString();

            await _store.Save(item, item.Id);
            return 1;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in SaveAsync");
            return -1;
        }
    }

    /// <summary>
    /// Updates only onboarding fields on the owner's profile, or creates that profile. Returns 1 when written (0 when
    /// nothing changed) and -1 for an absent owner or invalid input.
    /// </summary>
    public async Task<int> SaveOnboardingProfileForOwnerAsync(
        string owner, string name, string nativeLanguage, string targetLanguage,
        int preferredSessionMinutes, string targetCefrLevel, string? email,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
        {
            _logger.LogWarning("SaveOnboardingProfileForOwnerAsync refused an absent owner.");
            return -1;
        }
        if (string.IsNullOrWhiteSpace(name)
            || string.IsNullOrWhiteSpace(nativeLanguage)
            || string.IsNullOrWhiteSpace(targetLanguage)
            || preferredSessionMinutes <= 0)
            return -1;

        var profile = await _store.Get<UserProfile>(owner, cancellationToken: cancellationToken);
        var isNew = profile is null;
        profile ??= new UserProfile { Id = owner, Email = email, CreatedAt = DateTime.UtcNow };

        var unchanged = !isNew
            && profile.Name == name
            && profile.NativeLanguage == nativeLanguage
            && profile.TargetLanguage == targetLanguage
            && profile.DisplayLanguage == "English"
            && profile.PreferredSessionMinutes == preferredSessionMinutes
            && profile.TargetCEFRLevel == targetCefrLevel;
        if (unchanged)
            return 0;

        profile.Name = name;
        profile.NativeLanguage = nativeLanguage;
        profile.TargetLanguage = targetLanguage;
        profile.DisplayLanguage = "English";
        profile.PreferredSessionMinutes = preferredSessionMinutes;
        profile.TargetCEFRLevel = targetCefrLevel;
        if (isNew)
            await _store.Insert(profile, cancellationToken: cancellationToken);
        else
            await _store.Update(profile, cancellationToken: cancellationToken);
        return 1;
    }

    /// <summary>Returned by <see cref="SaveEditableProfileForOwnerAsync"/> when the owner has no profile.</summary>
    public const int EditableProfileSaveMissing = -2;

    /// <summary>
    /// Updates only the learner-editable profile fields on the owner's existing profile. Never creates one. Returns 1
    /// when written (0 when nothing changed), <see cref="EditableProfileSaveMissing"/> when the owner has no profile,
    /// and -1 for an absent owner or invalid input.
    /// </summary>
    public async Task<int> SaveEditableProfileForOwnerAsync(
        string owner, string name, string nativeLanguage, string targetLanguage,
        string displayLanguage, int preferredSessionMinutes, string targetCefrLevel,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
        {
            _logger.LogWarning("SaveEditableProfileForOwnerAsync refused an absent owner.");
            return -1;
        }
        if (string.IsNullOrWhiteSpace(name)
            || string.IsNullOrWhiteSpace(nativeLanguage)
            || string.IsNullOrWhiteSpace(targetLanguage)
            || string.IsNullOrWhiteSpace(displayLanguage)
            || string.IsNullOrWhiteSpace(targetCefrLevel)
            || preferredSessionMinutes <= 0)
        {
            _logger.LogWarning("SaveEditableProfileForOwnerAsync refused incomplete fields.");
            return -1;
        }

        var profile = await _store.Get<UserProfile>(owner, cancellationToken: cancellationToken);
        if (profile is null)
            return EditableProfileSaveMissing;

        var unchanged = profile.Name == name
            && profile.NativeLanguage == nativeLanguage
            && profile.TargetLanguage == targetLanguage
            && profile.DisplayLanguage == displayLanguage
            && profile.PreferredSessionMinutes == preferredSessionMinutes
            && profile.TargetCEFRLevel == targetCefrLevel;
        if (unchanged)
            return 0;

        profile.Name = name;
        profile.NativeLanguage = nativeLanguage;
        profile.TargetLanguage = targetLanguage;
        profile.DisplayLanguage = displayLanguage;
        profile.PreferredSessionMinutes = preferredSessionMinutes;
        profile.TargetCEFRLevel = targetCefrLevel;
        await _store.Update(profile, cancellationToken: cancellationToken);
        return 1;
    }

    /// <summary>Saves the preferred session length alone (a single-property update).</summary>
    public async Task<bool> SavePreferredSessionMinutesAsync(string userId, int minutes, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("SavePreferredSessionMinutesAsync called with no userId — returning false");
            return false;
        }

        try
        {
            var profile = await _store.Get<UserProfile>(userId, cancellationToken: ct);
            if (profile is null)
            {
                _logger.LogWarning("SavePreferredSessionMinutesAsync: no UserProfile found for the user");
                return false;
            }

            if (profile.PreferredSessionMinutes == minutes)
                return true;

            return await _store.SetProperty<UserProfile>(userId, p => p.PreferredSessionMinutes, minutes, cancellationToken: ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SavePreferredSessionMinutesAsync: persistence failure");
            return false;
        }
    }

    /// <summary>
    /// Persists only <see cref="UserProfile.VocabQuizShowTextWithPhoto"/> for the given user (a single-property
    /// update). True when the value is stored (also when it already was).
    /// </summary>
    public async Task<bool> SaveVocabQuizShowTextWithPhotoAsync(string userId, bool showTextWithPhoto)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("SaveVocabQuizShowTextWithPhotoAsync called with no userId — returning false");
            return false;
        }

        try
        {
            var profile = await _store.Get<UserProfile>(userId);
            if (profile is null)
            {
                _logger.LogWarning("SaveVocabQuizShowTextWithPhotoAsync: no UserProfile found for userId '{UserId}'", userId);
                return false;
            }

            if (profile.VocabQuizShowTextWithPhoto == showTextWithPhoto)
                return true;

            return await _store.SetProperty<UserProfile>(userId, p => p.VocabQuizShowTextWithPhoto, showTextWithPhoto);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SaveVocabQuizShowTextWithPhotoAsync: persistence failure for userId '{UserId}'", userId);
            return false;
        }
    }

    /// <summary>Saves only the learner's Learning mode. True when stored (also when it already was).</summary>
    public async Task<bool> SaveLearningModeAsync(string userId, LearningMode mode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId) || !Enum.IsDefined(mode))
        {
            _logger.LogWarning("SaveLearningModeAsync called with no learner or an unknown mode; nothing saved.");
            return false;
        }

        try
        {
            var profile = await _store.Get<UserProfile>(userId, cancellationToken: ct);
            if (profile is null)
            {
                _logger.LogWarning("SaveLearningModeAsync: no profile for the learner; nothing saved.");
                return false;
            }
            if (profile.LearningMode == mode)
                return true;
            await _store.SetProperty<UserProfile>(userId, p => p.LearningMode, mode, cancellationToken: ct);
            _logger.LogInformation("Learning mode set to {Mode}.", mode);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SaveLearningModeAsync: the mode was not saved.");
            return false;
        }
    }

    /// <summary>Deletes every profile. Returns how many were removed, -1 on failure.</summary>
    public async Task<int> DeleteAsync()
    {
        try
        {
            return await _store.Clear<UserProfile>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in DeleteAsync");
            return -1;
        }
    }

    public async Task<int> DeleteAsync(UserProfile item)
    {
        try
        {
            return await _store.Remove<UserProfile>(item.Id) ? 1 : 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in DeleteAsync");
            return -1;
        }
    }
}
