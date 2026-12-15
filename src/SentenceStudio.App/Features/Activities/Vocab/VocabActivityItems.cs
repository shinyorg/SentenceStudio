using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Activities.Vocab;

/// <summary>How a multiple-choice option (quiz or cloze) is drawn.</summary>
public enum ChoiceState { Normal, Selected, Correct, Wrong }

/// <summary>One multiple-choice option in the vocabulary quiz.</summary>
public partial class QuizChoiceItem : ObservableObject
{
    public QuizChoiceItem(int index, string text, string audioText, string audioLanguage)
    {
        this.Index = index;
        this.Text = text;
        this.AudioText = audioText;
        this.AudioLanguage = audioLanguage;
        this.Letter = ((char)('A' + index)).ToString();
    }

    public int Index { get; }
    public string Text { get; }
    public string AudioText { get; }
    public string AudioLanguage { get; }
    public string Letter { get; }
    public string AutomationId => $"quiz-option-{(char)('a' + this.Index)}";
    public System.Windows.Input.ICommand? SelectCommand { get; init; }
    public System.Windows.Input.ICommand? PlayCommand { get; init; }

    /// <summary>The button text: the option itself, or "Option A" when the options are heard rather than read.</summary>
    [ObservableProperty] public partial string DisplayText { get; set; } = "";
    [ObservableProperty] public partial string PlayLabel { get; set; } = "";
    [ObservableProperty] public partial ChoiceState State { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLocked))]
    public partial bool IsEnabled { get; set; } = true;

    /// <summary>
    /// A graded choice ignores taps but keeps its colours: a disabled Button would wash the green/red answer out
    /// (the original's CSS keeps them bold), so the buttons go input-transparent instead.
    /// </summary>
    public bool IsLocked => !this.IsEnabled;
    [ObservableProperty] public partial bool ShowAudio { get; set; }
    [ObservableProperty] public partial bool CanPlay { get; set; } = true;
    [ObservableProperty] public partial double Blur { get; set; } = 1;
}

/// <summary>One word in a round summary.</summary>
public record QuizSummaryRow(string Icon, string Status, bool IsGood, string Target, string Native);

/// <summary>One graded sentence of the quiz's "Use in a sentence".</summary>
public record SentenceResultRow(
    string Sentence,
    bool GradeUnavailable,
    bool UsageCorrect,
    string BadgeText,
    string ScoresText,
    string UsageExplanation,
    string RecommendedSentence,
    string AccuracyExplanation,
    string FluencyExplanation,
    string GrammarNotes)
{
    public bool IsGraded => !this.GradeUnavailable;
    public bool HasRecommendation => !string.IsNullOrWhiteSpace(this.RecommendedSentence);
    public bool HasAccuracyExplanation => !string.IsNullOrWhiteSpace(this.AccuracyExplanation);
    public bool HasFluencyExplanation => !string.IsNullOrWhiteSpace(this.FluencyExplanation);
    public bool HasGrammarNotes => !string.IsNullOrWhiteSpace(this.GrammarNotes);
    public bool HasDetails => this.HasAccuracyExplanation || this.HasFluencyExplanation || this.HasGrammarNotes;
    public string StatusIcon => this.UsageCorrect ? Fonts.MaterialSymbolsFont.Check_circle : Fonts.MaterialSymbolsFont.Error;
}

/// <summary>A label/value pair in the quiz's Learning Details panel.</summary>
public record InfoStat(string Label, string Value, bool Highlight = false);

/// <summary>Text and toast helpers the vocabulary activities share.</summary>
static class VocabText
{
    /// <summary>A string whose key is computed at runtime; use LocalizationManager.Strings for a known key.</summary>
    public static string L(string key) => LocalizationManager.Instance[key];

    public static void Info(this IToaster toaster, string message) => _ = toaster.InfoAsync(message);
    public static void Success(this IToaster toaster, string message) => _ = toaster.SuccessAsync(message);
    public static void Warning(this IToaster toaster, string message) => _ = toaster.WarningAsync(message);
    public static void Error(this IToaster toaster, string message) => _ = toaster.DangerAsync(message);

    /// <summary>AI calls throw AiNotConfiguredException with no key in Settings: say so, with a way there.</summary>
    public static void AiNotConfigured(this IToaster toaster, Shiny.INavigator navigator) => _ = AiNotConfiguredAsync(toaster, navigator);

    static async Task AiNotConfiguredAsync(IToaster toaster, Shiny.INavigator navigator)
    {
        var result = await toaster.SnackbarAsync(new AiNotConfiguredException().Message, LocalizationManager.Strings.Nav_Settings);
        if (result == SnackbarResult.ActionInvoked)
            await navigator.NavigateTo("//Settings");
    }
}
