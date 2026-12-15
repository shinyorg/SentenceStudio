using System.Globalization;
using Shiny;
using Shiny.AiConversation;

namespace SentenceStudio.Coach;

/// <summary>
/// Makes a "coach" or "sam" session the learning coach: the persona and rules as a system prompt, and the
/// coach's tools (<see cref="CoachToolSet"/>) over the local services. Other profiles are left alone.
/// </summary>
public class CoachInterceptor(IServiceProvider services, CoachPersona persona, CoachWorkspace workspace) : ISessionInterceptor
{
    public async Task OnSessionLoaded(SessionLoadedContext context)
    {
        if (!CoachProfiles.IsCoach(context.Session.Settings.Profile))
            return;

        await persona.RefreshAsync();
        context.SystemPrompts.Add(CoachPrompts.Instructions(persona.DisplayName));

        var tools = new CoachToolSet(services, context.Session.SessionId);
        foreach (var tool in tools.Create())
            context.AddTool(tool);
    }

    public Task OnBeforeTurn(TurnContext context)
    {
        if (!CoachProfiles.IsCoach(context.Session.Settings.Profile))
            return Task.CompletedTask;

        var now = DateTimeOffset.Now;
        var lines = new List<string>
        {
            $"CONTEXT: the learner is studying {persona.StudyLanguage ?? "Korean"}. This message was sent {now.ToString("dddd yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} (learner's local time)."
        };
        lines.Add(String.IsNullOrWhiteSpace(workspace.CurrentScreen)
            ? "ON SCREEN NOW: unknown."
            : "ON SCREEN NOW: " + workspace.CurrentScreen);
        if (workspace.PendingAction != null)
            lines.Add($"A proposal is still waiting for the learner: {workspace.PendingAction.Title} - {workspace.PendingAction.Summary}.");

        context.SystemPrompts.Add(String.Join("\n", lines));
        return Task.CompletedTask;
    }
}

public static class CoachRegistration
{
    /// <summary>
    /// The local coach: its persona, workspace and the interceptor that turns "coach" and "sam" sessions into it.
    /// The app supplies <see cref="ICoachNavigator"/> and (optionally) <see cref="ICoachApprovalFallback"/>.
    /// </summary>
    public static AiConversationOptions AddSentenceStudioCoach(this AiConversationOptions opts)
    {
        opts.AddInterceptor<CoachInterceptor>();
        return opts;
    }
}
