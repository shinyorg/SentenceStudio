using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using Shiny.DocumentDb;

namespace SentenceStudio.Services;

/// <summary>
/// Replaces the original's sign-in flow (DeviceUserScopeProvider, PostLoginRouter, the login pages): the port has one
/// local learner. At startup it makes sure a <see cref="UserProfile"/> exists and that the
/// <see cref="ActiveOwner.PreferenceKey"/> preference names it, so every repository has an owner.
/// </summary>
/// <remarks>
/// A profile created here holds only defaults (English to Korean, no name, no starter content), so a fresh install
/// still goes through Onboarding: the app checks <see cref="NeedsOnboarding"/> and opens the Onboarding page, which
/// updates this profile (it finds it through <c>UserProfileRepository.GetAsync</c>) and calls
/// <see cref="MarkOnboarded"/> (the original's <c>is_onboarded</c> preference) when it finishes.
/// </remarks>
[Singleton(AsSelf = true)]
public sealed class LocalProfileBootstrapper(
    IDocumentStore store,
    IPreferencesService preferences,
    ILogger<LocalProfileBootstrapper> logger)
{
    /// <summary>The original's preference: true once the learner finished (or skipped) onboarding.</summary>
    public const string OnboardedPreferenceKey = "is_onboarded";

    /// <summary>True while the learner has not finished onboarding (pick languages, name, starter content).</summary>
    public bool NeedsOnboarding => !preferences.Get(OnboardedPreferenceKey, false);

    /// <summary>Records that onboarding is done (the Onboarding page calls it at the end, as the original did).</summary>
    public void MarkOnboarded() => preferences.Set(OnboardedPreferenceKey, true);

    /// <summary>
    /// Ensures the local profile exists and is the active one; returns it. Run after preferences load.
    /// When the preference already names a stored profile, nothing changes. Otherwise the oldest stored profile is
    /// adopted (an install whose preference was lost, or data imported from elsewhere: treated as onboarded), or a new
    /// default profile is created (a fresh install: onboarding still needed). Extra profiles are never deleted.
    /// </summary>
    public async Task<UserProfile> EnsureLocalProfileAsync(CancellationToken ct = default)
    {
        var activeId = preferences.Get(ActiveOwner.PreferenceKey, string.Empty) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(activeId))
        {
            var active = await store.Get<UserProfile>(activeId, cancellationToken: ct);
            if (active is not null)
                return active;

            logger.LogWarning("active_profile_id '{ActiveId}' names no stored profile; choosing another", activeId);
        }

        var profiles = await store.Query<UserProfile>().ToListAsync(ct);
        var existing = profiles
            .OrderBy(p => p.CreatedAt)
            .ThenBy(p => p.Id, StringComparer.Ordinal)
            .FirstOrDefault();

        if (existing is not null)
        {
            if (profiles.Count > 1)
                logger.LogWarning("{Count} local profiles found; using the oldest ({ProfileId})", profiles.Count, existing.Id);

            preferences.Set(ActiveOwner.PreferenceKey, existing.Id);
            if (string.IsNullOrWhiteSpace(activeId))
                this.MarkOnboarded();

            logger.LogInformation("Adopted local profile {ProfileId}", existing.Id);
            return existing;
        }

        var profile = new UserProfile
        {
            Name = string.Empty,
            Email = string.Empty,
            NativeLanguage = "English",
            TargetLanguage = "Korean",
            DisplayLanguage = "English",
            OpenAI_APIKey = string.Empty,
            IanaTimeZoneId = TimeZoneInfo.Local.HasIanaId ? TimeZoneInfo.Local.Id : null,
            CreatedAt = DateTime.UtcNow
        };
        await store.Insert(profile, cancellationToken: ct);
        preferences.Set(ActiveOwner.PreferenceKey, profile.Id);
        preferences.Set(OnboardedPreferenceKey, false);

        logger.LogInformation("Created local profile {ProfileId}", profile.Id);
        return profile;
    }
}
