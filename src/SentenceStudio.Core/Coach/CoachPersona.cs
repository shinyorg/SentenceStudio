using Shiny;
using System.Globalization;

namespace SentenceStudio.Coach;

/// <summary>The Shiny.AiConversation profiles the coach answers on.</summary>
public static class CoachProfiles
{
    /// <summary>The full-screen Coach page's conversations.</summary>
    public const string Coach = "coach";

    /// <summary>The floating assistant's conversation.</summary>
    public const string Sam = "sam";

    public static bool IsCoach(string? profile) => profile is Coach or Sam;
}

/// <summary>
/// The coach's display name. It follows the language the learner is studying, not the interface language
/// (a Korean learner talks to "쌤" even in an English UI), so every surface reads it from here.
/// </summary>
[Singleton(AsSelf = true)]
public class CoachPersona(UserProfileRepository profiles)
{
    public const string NameResourceKey = "Coach_RoleCoach";
    static readonly CultureInfo Fallback = new("en");
    static readonly Dictionary<string, string> PersonaCultureByStudyLanguage = new(StringComparer.OrdinalIgnoreCase)
    {
        ["korean"] = "ko",
        ["ko"] = "ko",
        ["kor"] = "ko",
        ["한국어"] = "ko"
    };

    CultureInfo culture = Fallback;

    public event Action? Changed;

    /// <summary>The learner's primary study language, once read.</summary>
    public string? StudyLanguage { get; private set; }

    public string DisplayName
    {
        get
        {
            var name = LocalizationManager.Instance.GetString(NameResourceKey, this.culture);
            return String.IsNullOrWhiteSpace(name) || name == NameResourceKey
                ? LocalizationManager.Instance.GetString(NameResourceKey, Fallback)
                : name;
        }
    }

    /// <summary>Re-reads the study language; never throws (a failed read keeps the current name).</summary>
    public async Task RefreshAsync()
    {
        try
        {
            var profile = await profiles.GetAsync().ConfigureAwait(false);
            var language = profile?.TargetLanguagesList.FirstOrDefault() ?? profile?.TargetLanguage;
            var next = ResolvePersonaCulture(language);
            var changed = next.Name != this.culture.Name;
            this.StudyLanguage = language;
            this.culture = next;
            if (changed)
                this.Changed?.Invoke();
        }
        catch
        {
            // keep the previous name
        }
    }

    public static CultureInfo ResolvePersonaCulture(string? studyLanguage)
    {
        if (String.IsNullOrWhiteSpace(studyLanguage))
            return Fallback;

        var comma = studyLanguage.IndexOf(',');
        var primary = (comma >= 0 ? studyLanguage[..comma] : studyLanguage).Trim();
        if (PersonaCultureByStudyLanguage.TryGetValue(primary, out var exact))
            return new CultureInfo(exact);

        var separator = primary.IndexOfAny(['-', '_']);
        if (separator > 0 && PersonaCultureByStudyLanguage.TryGetValue(primary[..separator], out var subtag))
            return new CultureInfo(subtag);

        return Fallback;
    }
}
