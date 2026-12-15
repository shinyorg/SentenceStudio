using SentenceStudio.Fonts;
using SentenceStudio.Services.Progress;

namespace SentenceStudio.Features.Shared.Plan;

/// <summary>
/// Single source of truth for how a plan activity is presented: Material Symbol glyph, localized label,
/// input/output category and colour, and the Shell route that starts the activity.
/// </summary>
/// <remarks>
/// The original kept this in one place so the dashboard, the activity log and the coach plan canvas could not drift
/// apart (and none of them regress to a hardcoded English label). Labels are resolved at call time, never cached,
/// so a culture change re-renders correctly.
/// </remarks>
public static class PlanActivityPresentation
{
    /// <summary>Material Symbol glyph for an activity type. Icons only, never emoji.</summary>
    public static string Icon(PlanActivityType type) => type switch
    {
        PlanActivityType.VocabularyReview => MaterialSymbolsFont.Checklist,
        PlanActivityType.Reading => MaterialSymbolsFont.Book,
        PlanActivityType.Listening => MaterialSymbolsFont.Headphones,
        PlanActivityType.Shadowing => MaterialSymbolsFont.Graphic_eq,
        PlanActivityType.Cloze => MaterialSymbolsFont.Extension,
        PlanActivityType.Translation => MaterialSymbolsFont.Translate,
        PlanActivityType.Writing => MaterialSymbolsFont.Edit_note,
        PlanActivityType.SceneDescription => MaterialSymbolsFont.Image,
        PlanActivityType.Conversation => MaterialSymbolsFont.Chat,
        PlanActivityType.VocabularyGame => MaterialSymbolsFont.Grid_view,
        PlanActivityType.VideoWatching => MaterialSymbolsFont.Play_circle,
        PlanActivityType.NumberDrill => MaterialSymbolsFont.Pin,
        _ => MaterialSymbolsFont.Check_circle
    };

    /// <summary>Localized display label for an activity type.</summary>
    public static string Label(PlanActivityType type) => type switch
    {
        PlanActivityType.VocabularyReview => LocalizationManager.Strings.Activity_VocabularyReview,
        PlanActivityType.Reading => LocalizationManager.Strings.Activity_Reading,
        PlanActivityType.Listening => LocalizationManager.Strings.Activity_Listening,
        PlanActivityType.Shadowing => LocalizationManager.Strings.Activity_Shadowing,
        PlanActivityType.Cloze => LocalizationManager.Strings.Activity_ClozeExercise,
        PlanActivityType.Translation => LocalizationManager.Strings.Activity_Translate,
        PlanActivityType.Writing => LocalizationManager.Strings.Activity_Writing,
        PlanActivityType.SceneDescription => LocalizationManager.Strings.Activity_DescribeScene,
        PlanActivityType.Conversation => LocalizationManager.Strings.Activity_Conversation,
        PlanActivityType.VocabularyGame => LocalizationManager.Strings.Activity_VocabMatching,
        PlanActivityType.VideoWatching => LocalizationManager.Strings.Activity_VideoWatching,
        PlanActivityType.NumberDrill => LocalizationManager.Strings.Activity_NumberDrill,
        _ => LocalizationManager.Strings.Activity_Generic
    };

    /// <summary>Input/output classification, delegated to the shared domain mapper.</summary>
    public static ActivityCategory Category(PlanActivityType type) => ActivityCategoryMapper.Categorize(type);

    /// <summary>
    /// The colour of the activity dot for a category (the original's <c>activity-dot-input</c> / <c>-output</c>):
    /// input is the theme's info colour (Primary in Seoul Pop), output its warning colour.
    /// </summary>
    public static Color DotColor(ActivityCategory category) => category == ActivityCategory.Input
        ? ThemeColor("Primary")
        : ThemeColor("Warning");

    /// <summary>
    /// The Shell route that starts the activity. Listening has no page of its own and shares Shadowing, as in the
    /// original.
    /// </summary>
    public static string Route(PlanActivityType type) => type switch
    {
        PlanActivityType.VocabularyReview => "VocabQuiz",
        PlanActivityType.Reading => "Reading",
        PlanActivityType.Listening => "Shadowing",
        PlanActivityType.Shadowing => "Shadowing",
        PlanActivityType.Cloze => "Cloze",
        PlanActivityType.Translation => "Translation",
        PlanActivityType.Writing => "Writing",
        PlanActivityType.SceneDescription => "Scene",
        PlanActivityType.Conversation => "Conversation",
        PlanActivityType.VocabularyGame => "VocabMatching",
        PlanActivityType.VideoWatching => "VideoWatching",
        PlanActivityType.NumberDrill => "NumberDrill",
        _ => "VocabQuiz"
    };

    /// <summary>A colour from AppStyles, its Dark variant when the app is dark and one exists.</summary>
    public static Color ThemeColor(string key)
    {
        var app = Microsoft.Maui.Controls.Application.Current;
        if (app is null)
            return Colors.Gray;

        var dark = app.RequestedTheme == Microsoft.Maui.ApplicationModel.AppTheme.Dark;
        if (dark && app.Resources.TryGetValue(key + "Dark", out var darkValue) && darkValue is Color darkColor)
            return darkColor;

        return app.Resources.TryGetValue(key, out var value) && value is Color color ? color : Colors.Gray;
    }
}
