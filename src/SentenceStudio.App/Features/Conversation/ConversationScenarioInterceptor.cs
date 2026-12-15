using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using Shiny.AiConversation;

namespace SentenceStudio.Features.Conversations;

/// <summary>
/// Gives a Conversation activity session its persona: the scenario's system prompt, rendered from the original
/// templates. The session's <see cref="AiSessionSettings.Profile"/> names the scenario
/// (<c>conversation:&lt;scenario id&gt;</c>, or <c>conversation:default</c>) and its metadata the target language.
/// Prompts are never persisted, so this runs on Start and on every Get.
/// </summary>
public class ConversationScenarioInterceptor(
    IScenarioService scenarios,
    IFileSystemService fileSystem,
    ILogger<ConversationScenarioInterceptor> logger
) : ISessionInterceptor
{
    public const string ProfilePrefix = "conversation:";
    public const string DefaultScenario = "default";
    public const string LanguageKey = "language";

    readonly ConversationPrompts prompts = new(fileSystem);

    public static string ProfileFor(ConversationScenario? scenario) => ProfilePrefix + (scenario?.Id ?? DefaultScenario);

    public static AiSessionSettings SettingsFor(ConversationScenario? scenario, string targetLanguage) => new()
    {
        Profile = ProfileFor(scenario),
        ExcludeFromSearch = true,
        Tags = ["conversation"],
        Metadata = new Dictionary<string, string> { [LanguageKey] = targetLanguage }
    };

    public async Task OnSessionLoaded(SessionLoadedContext context)
    {
        var profile = context.Session.Settings.Profile ?? "";
        if (profile.StartsWith(ProfilePrefix, StringComparison.Ordinal))
        {
            var scenarioId = profile[ProfilePrefix.Length..];
            var language = context.Session.Settings.Metadata?.GetValueOrDefault(LanguageKey) ?? "Korean";
            try
            {
                var scenario = scenarioId == DefaultScenario ? null : await scenarios.GetScenarioAsync(scenarioId);
                context.SystemPrompts.Add(await this.prompts.SystemPromptAsync(scenario, language));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The conversation persona prompt could not be built for {Profile}", profile);
            }
        }
    }
}
