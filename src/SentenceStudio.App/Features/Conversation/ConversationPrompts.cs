using Scriban;
using SentenceStudio.Abstractions;

namespace SentenceStudio.Features.Conversations;

/// <summary>
/// The original ConversationService prompts (the same Scriban templates), split for an AI session: the persona as
/// the session's system prompt, the "start the conversation" prompt as a hidden first turn.
/// </summary>
public class ConversationPrompts(IFileSystemService fileSystem)
{
    /// <summary>The persona of a conversation without a scenario (as ConversationService).</summary>
    public const string DefaultPersonaName = "김철수";

    /// <summary>The session's persona prompt: Conversation.scenario (or Conversation.system without a scenario).</summary>
    public async Task<string> SystemPromptAsync(ConversationScenario? scenario, string targetLanguage)
    {
        string prompt;
        if (scenario is null)
        {
            prompt = await this.RenderAsync("Conversation.system.scriban-txt", new
            {
                name = DefaultPersonaName,
                target_language = targetLanguage
            });
        }
        else
        {
            prompt = await this.RenderAsync("Conversation.scenario.scriban-txt", new
            {
                scenario = Describe(scenario, targetLanguage),
                target_language = targetLanguage
            });
        }

        // the chat is plain dialogue; grading runs separately (ConversationService.ContinueConversation)
        return prompt + "\n\nReply with your in-character dialogue only, as plain text: no JSON, no field names, no notes.";
    }

    /// <summary>The hidden first turn that makes the persona open: StartConversation(.scenario).</summary>
    public Task<string> OpeningPromptAsync(ConversationScenario? scenario, string targetLanguage)
        => scenario is null
            ? this.RenderAsync("StartConversation.scriban-txt", new { target_language = targetLanguage })
            : this.RenderAsync("StartConversation.scenario.scriban-txt", new
            {
                scenario = Describe(scenario, targetLanguage),
                target_language = targetLanguage
            });

    static object Describe(ConversationScenario scenario, string targetLanguage) => new
    {
        persona_name = scenario.PersonaName,
        persona_description = scenario.PersonaDescription,
        situation_description = scenario.SituationDescription,
        conversation_type = scenario.ConversationType.ToString(),
        question_bank = ConversationScenarioPrompts.QuestionBankFor(scenario.QuestionBank, targetLanguage)
    };

    async Task<string> RenderAsync(string file, object model)
    {
        string source;
        await using (var stream = await fileSystem.OpenAppPackageFileAsync(file))
        using (var reader = new StreamReader(stream))
            source = await reader.ReadToEndAsync();

        return await Template.Parse(source).RenderAsync(model);
    }
}
