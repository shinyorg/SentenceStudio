using Microsoft.Extensions.DependencyInjection;
using SentenceStudio.Coach;
using SentenceStudio.Features.Sam;
using Shiny;

namespace SentenceStudio.Features.Coach;

public static class CoachAppRegistration
{
    /// <summary>The local coach (Core) plus the app's side of it: navigation, the dialog fallback and Sam's host.</summary>
    public static AiConversationOptions AddCoach(this AiConversationOptions opts)
    {
        opts.AddSentenceStudioCoach();
        return opts;
    }
}

/// <summary>Opens the activity the coach launched (the original's CoachActivityRoutes, as Shell routes).</summary>
[Singleton(Type = typeof(ICoachNavigator))]
public class CoachNavigator(INavigator navigator) : ICoachNavigator
{
    public static string Route(CoachActivity activity) => activity switch
    {
        CoachActivity.VocabularyQuiz => "VocabQuiz",
        CoachActivity.VocabularyMatching => "VocabMatching",
        CoachActivity.Conversation => "Conversation",
        CoachActivity.Cloze => "Cloze",
        CoachActivity.Translation => "Translation",
        CoachActivity.NumberDrill => "NumberDrill",
        CoachActivity.Writing => "Writing",
        CoachActivity.Reading => "Reading",
        CoachActivity.Shadowing => "Shadowing",
        CoachActivity.HowDoYouSay => "HowDoYouSay",
        CoachActivity.WordAssociation => "WordAssociation",
        CoachActivity.Diary => "Diary",
        CoachActivity.Flashcards => "Flashcards",
        CoachActivity.Scene => "Scene",
        CoachActivity.MinimalPairs => "MinimalPairs",
        CoachActivity.VideoWatching => "VideoWatching",
        _ => "VocabQuiz"
    };

    public Task<bool> LaunchActivityAsync(CoachActivityLaunch launch)
    {
        // the activity pages' [ShellProperty] names, as each page spells them
        var (resourceKey, resourceIdsKey, skillKey) = launch.Activity switch
        {
            CoachActivity.VocabularyQuiz => (null, "resourceIds", "skillId"),
            CoachActivity.VocabularyMatching => (null, "resourceIds", null),
            CoachActivity.Cloze => ("resourceId", null, "skillId"),
            CoachActivity.WordAssociation => ("ResourceId", "ResourceIds", "SkillId"),
            CoachActivity.Flashcards or CoachActivity.Diary or CoachActivity.MinimalPairs or CoachActivity.HowDoYouSay or CoachActivity.NumberDrill => ((string?)null, (string?)null, (string?)null),
            _ => ("ResourceId", null, "SkillId")
        };

        var args = new List<(string, object)>();
        if (launch.ResourceIds.Count > 0 && resourceIdsKey != null)
            args.Add((resourceIdsKey, String.Join(",", launch.ResourceIds)));
        else if (launch.ResourceIds.Count > 0 && resourceKey != null)
            args.Add((resourceKey, launch.ResourceIds[0]));
        if (!String.IsNullOrWhiteSpace(launch.SkillId) && skillKey != null)
            args.Add((skillKey, launch.SkillId));
        if (launch.Activity == CoachActivity.Conversation && !String.IsNullOrWhiteSpace(launch.ScenarioId))
            args.Add(("ScenarioId", launch.ScenarioId));
        if (launch.FocusVocabularyIds is { Count: > 0 } && launch.Activity is CoachActivity.VocabularyQuiz or CoachActivity.Cloze or CoachActivity.Translation or CoachActivity.Writing or CoachActivity.Reading)
            args.Add(("FocusVocabularyIds", String.Join(",", launch.FocusVocabularyIds)));

        return MainThread.InvokeOnMainThreadAsync(() => navigator.NavigateTo(Route(launch.Activity), args: args));
    }
}

/// <summary>Used when the coach asks for approval and no card is on screen to answer it.</summary>
[Singleton(Type = typeof(ICoachApprovalFallback))]
public class CoachDialogApproval(IDialogs dialogs) : ICoachApprovalFallback
{
    public Task<bool> ApproveAsync(CoachPendingAction action, CancellationToken ct)
    {
        var body = String.Join("\n", new[] { action.Summary }.Concat(action.Lines).Append(action.Notice ?? "").Where(x => !String.IsNullOrWhiteSpace(x)));
        return MainThread.InvokeOnMainThreadAsync(() => dialogs.Confirm(
            action.Title,
            body,
            action.AcceptText ?? LocalizationManager.Strings.Coach_WriteAccept,
            action.DeclineText ?? LocalizationManager.Strings.Coach_WriteDecline
        ));
    }
}
