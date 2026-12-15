using Shiny;
using SentenceStudio.Abstractions;
using SentenceStudio.Services.Plans;

namespace SentenceStudio.Services;

/// <summary>
/// The plan services' user scope. The original tracked sign-in, readiness leases and owner switches; the port has one
/// local learner, so the scope is the <c>active_profile_id</c> preference that <see cref="LocalProfileBootstrapper"/>
/// sets at startup.
/// </summary>
[Singleton(AsSelf = true)]
public sealed class DeviceUserScopeProvider(IPreferencesService preferences) : IUserScopeProvider
{
    /// <summary>Raised when <see cref="SetActiveUser"/> changes the active learner.</summary>
    public event Action? ScopeChanged;

    public string UserProfileId
    {
        get
        {
            if (this.TryGetUserProfileId(out var id))
                return id;

            throw new UnauthorizedAccessException("No active user profile is set on the device.");
        }
    }

    public bool TryGetUserProfileId(out string userProfileId)
    {
        userProfileId = preferences.Get(ActiveOwner.PreferenceKey, string.Empty) ?? string.Empty;
        return !string.IsNullOrWhiteSpace(userProfileId);
    }

    /// <summary>Selects the active learner (writes the <c>active_profile_id</c> preference).</summary>
    public void SetActiveUser(string? userProfileId)
    {
        var current = preferences.Get(ActiveOwner.PreferenceKey, string.Empty) ?? string.Empty;
        var next = userProfileId ?? string.Empty;
        if (string.Equals(current, next, StringComparison.Ordinal))
            return;

        if (string.IsNullOrEmpty(next))
            preferences.Remove(ActiveOwner.PreferenceKey);
        else
            preferences.Set(ActiveOwner.PreferenceKey, next);

        this.ScopeChanged?.Invoke();
    }
}
