namespace SentenceStudio.Features.Profile;

/// <summary>
/// The original's SentenceStudio.Contracts.Profiles.LearnerProfileOptions: the one definition of the language,
/// session-length and CEFR choices that Profile and Onboarding offer.
/// </summary>
public static class LearnerProfileOptions
{
    /// <summary>Native- and target-language choices, in the Profile page's order.</summary>
    public static IReadOnlyList<string> Languages { get; } = ["English", "Korean", "French", "German", "Spanish", "Japanese", "Chinese"];

    /// <summary>The same languages, Korean first, for onboarding's target-language picker.</summary>
    public static IReadOnlyList<string> TargetLanguages { get; } = ["Korean", .. Languages.Where(language => language != "Korean")];

    /// <summary>App display languages.</summary>
    public static IReadOnlyList<string> DisplayLanguages { get; } = ["English", "Korean"];

    /// <summary>Preferred session lengths, in minutes.</summary>
    public static IReadOnlyList<int> SessionMinutes { get; } = [5, 10, 15, 20, 30, 45];

    /// <summary>Target CEFR levels.</summary>
    public static IReadOnlyList<string> CefrLevels { get; } = ["A1", "A2", "B1", "B2", "C1", "C2"];
}
