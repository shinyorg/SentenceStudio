using System.Globalization;

namespace SentenceStudio.Features.Activities.Language;

/// <summary>A graded answer as Translation and Writing show it: the text, the scores and the explanations.</summary>
public record GradedItem(
    string Text,
    string? Suggested,
    double Accuracy,
    double Fluency,
    string? AccuracyExplanation,
    string? FluencyExplanation,
    string? Notes
)
{
    public bool HasSuggested => !String.IsNullOrWhiteSpace(this.Suggested);
    public bool HasAccuracy => this.Accuracy > 0;
    public bool HasFluency => this.Fluency > 0;
    public string AccuracyText => $"{(int)this.Accuracy}%";
    public string FluencyText => $"{(int)this.Fluency}%";
    public bool HasAccuracyExplanation => !String.IsNullOrEmpty(this.AccuracyExplanation);
    public bool HasFluencyExplanation => !String.IsNullOrEmpty(this.FluencyExplanation);
    public bool HasNotes => !String.IsNullOrEmpty(this.Notes);
    public bool HasDetails => this.HasAccuracyExplanation || this.HasFluencyExplanation || this.HasNotes;

    public static GradedItem From(string text, GradeResponse grade, string? suggested) => new(
        text,
        suggested,
        grade.Accuracy,
        grade.Fluency,
        grade.AccuracyExplanation,
        grade.FluencyExplanation,
        grade.GrammarNotes?.Explanation
    );
}

/// <summary>A score (0-100) as the original coloured it: Success from 80, Warning from 50, Danger below.</summary>
public class ScoreColorConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var score = value is double d ? d : 0;
        return ScoreColors.For(score);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
