using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;

namespace SentenceStudio.Data;

/// <summary>
/// The learner a repository acts for. The original read it from a trusted scope (API claims, WebApp circuit) or, on
/// devices, from the login-selected <c>active_profile_id</c> preference. The port has one local learner and no
/// accounts, so it is always the preference: the profile the app selected (see <see cref="UserProfileRepository"/>).
/// A missing preference resolves to nobody, so callers return no data and write nothing, as before.
/// </summary>
public static class ActiveOwner
{
    public const string PreferenceKey = "active_profile_id";

    public static bool TryResolve(IServiceProvider services, ILogger logger, string operation, out string userId)
        => TryResolve(services.GetService<IPreferencesService>(), logger, operation, out userId);

    public static bool TryResolve(IPreferencesService? preferences, ILogger logger, string operation, out string userId)
    {
        userId = preferences?.Get(PreferenceKey, string.Empty) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(userId))
            return true;

        logger.LogWarning("{Operation} called without an active user; refusing access.", operation);
        userId = string.Empty;
        return false;
    }

    /// <summary>
    /// Rows saved before their table had an owner (a null owner) stayed visible on the device that held them. The
    /// port is always the device, so they are always shown.
    /// </summary>
    public static bool ShowsUnownedRows() => true;
}
