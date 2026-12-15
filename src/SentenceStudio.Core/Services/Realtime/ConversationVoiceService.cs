using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Scriban;
using SentenceStudio.Abstractions;
using Shiny;
using Shiny.AiConversation;
using Shiny.AiConversation.Voice;
using Shiny.AiConversation.Voice.Infrastructure;
using Shiny.Audio;
using Shiny.Speech;

namespace SentenceStudio.Services.Realtime;

/// <summary>What voice mode needs to open a session: the same scenario, language, recent turns and vocabulary as the text chat.</summary>
public sealed record ConversationVoiceRequest(
    ConversationScenario? Scenario,
    string TargetLanguage,
    IReadOnlyList<ConversationChunk> RecentTurns,
    IReadOnlyList<VocabularyWord> Vocabulary,
    ConversationVoicePace? Pace = null);

/// <summary>Opens voice conversations for the Conversation activity.</summary>
public interface IConversationVoiceService
{
    /// <summary>
    /// The microphone permission (speech recognition) for voice mode. Pages call this before
    /// <see cref="StartAsync"/>; it can show the OS prompt.
    /// </summary>
    Task<AccessState> RequestAccessAsync();

    /// <summary>Opens a voice session. Call <see cref="IConversationVoiceSession.BeginAsync"/> once the page has wired its events.</summary>
    Task<IConversationVoiceSession> StartAsync(ConversationVoiceRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Voice mode on Shiny.AiConversation: a short-lived <see cref="IAiSession"/> (profile <see cref="Profile"/>, kept out
/// of conversation search, deleted when the voice session closes) driven by its own <see cref="VoiceConversation"/>
/// over the Settings-routed Shiny.Speech engines. Replaces the original's realtime websocket and API-minted secret.
/// </summary>
[Singleton(Type = typeof(IConversationVoiceService))]
public sealed class ConversationVoiceService(
    IServiceProvider services,
    IAiSessionManager sessions,
    ISpeechToTextService speechToText,
    ITextToSpeechService textToSpeech,
    IFileSystemService fileSystem,
    ConversationVoiceInterceptor interceptor,
    ILoggerFactory loggers) : IConversationVoiceService
{
    /// <summary>The AI session profile of voice conversations (the interceptor keys off it).</summary>
    public const string Profile = "conversation-voice";

    /// <summary>Turns of the thread the partner sees when voice starts.</summary>
    public const int RecentTurnLimit = 8;

    /// <summary>The persona of a conversation without a scenario (as ConversationService).</summary>
    public const string DefaultPersonaName = "김철수";

    public Task<AccessState> RequestAccessAsync() => speechToText.RequestAccess();

    public async Task<IConversationVoiceSession> StartAsync(ConversationVoiceRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var instructions = await this.InstructionsAsync(request).ConfigureAwait(false);

        var session = await sessions.Start(new AiSessionSettings
        {
            Profile = Profile,
            ExcludeFromSearch = true,
            Tags = [Profile]
        }, cancellationToken).ConfigureAwait(false);

        // each voice session gets its own voice conversation, so disposing it never ends a shared singleton
        var voice = new VoiceConversation(
            speechToText,
            textToSpeech,
            services.GetRequiredService<ISoundProvider>(),
            services.GetService<TimeProvider>() ?? TimeProvider.System,
            services.GetService<IAudioPlayer>(),
            services.GetService<IWakeWordDetector>(),
            loggers.CreateLogger<VoiceConversation>()
        );

        var voiceSession = new ConversationVoiceSession(
            session,
            voice,
            textToSpeech,
            instructions,
            request.TargetLanguage,
            request.Vocabulary,
            request.Pace ?? ConversationVoicePace.Default,
            this.ReleaseAsync,
            loggers.CreateLogger<ConversationVoiceSession>()
        );
        interceptor.Register(voiceSession);

        try
        {
            await voiceSession.AttachAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await voiceSession.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return voiceSession;
    }

    /// <summary>Forgets the session: the interceptor drops it and the stored conversation is deleted.</summary>
    async Task ReleaseAsync(string sessionId)
    {
        interceptor.Unregister(sessionId);
        try
        {
            await sessions.Delete(sessionId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            loggers.CreateLogger<ConversationVoiceService>().LogDebug(ex, "Conversation voice could not delete its AI session");
        }
    }

    /// <summary>Renders Conversation.voice.scriban-txt as the original's native voice service did.</summary>
    internal async Task<string> InstructionsAsync(ConversationVoiceRequest request)
    {
        var scenario = request.Scenario;
        var persona = String.IsNullOrWhiteSpace(scenario?.PersonaName) ? DefaultPersonaName : scenario.PersonaName;
        var recentTurns = String.Join("\n", request.RecentTurns
            .Where(turn => !String.IsNullOrWhiteSpace(turn.Text))
            .TakeLast(RecentTurnLimit)
            .Select(turn => $"{(turn.Role == ConversationRole.User ? "Learner" : persona)}: {turn.Text}"));

        string source;
        await using (var stream = await fileSystem.OpenAppPackageFileAsync("Conversation.voice.scriban-txt").ConfigureAwait(false))
        using (var reader = new StreamReader(stream))
            source = await reader.ReadToEndAsync().ConfigureAwait(false);

        var template = Template.Parse(source);
        return await template.RenderAsync(new
        {
            scenario = new
            {
                persona_name = persona,
                persona_description = scenario?.PersonaDescription ?? "a friendly conversation partner",
                situation_description = scenario?.SituationDescription ?? "A casual conversation to practise speaking.",
                conversation_type = (scenario?.ConversationType ?? ConversationType.OpenEnded).ToString(),
                question_bank = ConversationScenarioPrompts.QuestionBankFor(scenario?.QuestionBank, request.TargetLanguage)
            },
            target_language = request.TargetLanguage,
            // Scriban treats "" as true, so no turns must be null to leave the section out
            recent_turns = recentTurns.Length == 0 ? null : recentTurns
        }).ConfigureAwait(false);
    }
}

/// <summary>
/// Adds a voice session's instructions and its read-only vocabulary tool to every turn of its AI session
/// (tools and prompts are never persisted, so they are supplied per turn from the live voice session).
/// </summary>
[Singleton(AsSelf = true)]
public sealed class ConversationVoiceInterceptor : ISessionInterceptor
{
    readonly ConcurrentDictionary<string, ConversationVoiceSession> active = new(StringComparer.Ordinal);

    internal void Register(ConversationVoiceSession session) => this.active[session.Session.SessionId] = session;

    internal void Unregister(string sessionId) => this.active.TryRemove(sessionId, out _);

    public Task OnBeforeTurn(TurnContext context)
    {
        var isVoice = context.Session.Settings.Profile == ConversationVoiceService.Profile;
        if (isVoice && this.active.TryGetValue(context.Session.SessionId, out var voice))
        {
            context.SystemPrompts.Add(voice.Instructions);
            context.AddTool(AIFunctionFactory.Create(
                (string term) => voice.LookUp(term),
                ConversationVoiceSession.ToolName,
                "Look up a word or phrase in the learner's own saved vocabulary list. "
                + "Returns the saved meaning when the learner is studying it, or says it is not in their list."
            ), AiToolFlags.None);
        }
        return Task.CompletedTask;
    }
}

public static class ConversationVoiceRegistration
{
    /// <summary>
    /// Voice mode: <see cref="IConversationVoiceService"/>, its interceptor, and Shiny.AiConversation.Voice's defaults
    /// (sound provider). Needs AddShinyAiConversation (the App) and the Shiny.Speech engines (AddSentenceStudioSpeech).
    /// </summary>
    public static IServiceCollection AddConversationVoice(this IServiceCollection services)
    {
        // ConversationVoiceService and ConversationVoiceInterceptor are [Singleton] (generated registrations)
        services.AddShinyAiConversationVoice();
        services.AddSingleton<ISessionInterceptor>(static sp => sp.GetRequiredService<ConversationVoiceInterceptor>());
        return services;
    }
}
