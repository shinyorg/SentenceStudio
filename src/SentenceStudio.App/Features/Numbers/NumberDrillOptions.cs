using CommunityToolkit.Mvvm.ComponentModel;
using SentenceStudio.Fonts;

namespace SentenceStudio.Features.Numbers;

/// <summary>A context chip on the setup card. A null code is the "any context" pseudo-context.</summary>
public record NumberContextOption(string? Code, string DisplayName, string Icon)
{
    public override string ToString() => this.DisplayName;
}

/// <summary>A sub-mode chip on the setup card.</summary>
public record NumberSubModeOption(string Code, string DisplayName)
{
    public override string ToString() => this.DisplayName;
}

/// <summary>A tappable counter chip (TapTheCounter) or time card (ListenAndPlace), coloured once graded.</summary>
public partial class NumberChoiceOption(string text) : ObservableObject
{
    public string Text { get; } = text;

    /// <summary>"" before grading, then "correct" or "incorrect" for the chips that matter.</summary>
    [ObservableProperty] public partial string Result { get; set; } = "";
}

/// <summary>One error class and its count on the summary.</summary>
public record NumberPatternRow(string ErrorClass, string Count);

static class NumberDrillIcons
{
    /// <summary>The original's Bootstrap icons per context, as Material Symbols.</summary>
    public static string ForContext(string? contextCode) => contextCode switch
    {
        "Counting" => MaterialSymbolsFont.Local_cafe,
        "Time" => MaterialSymbolsFont.Schedule,
        "Age" => MaterialSymbolsFont.Cake,
        "Money" => MaterialSymbolsFont.Attach_money,
        "Date" => MaterialSymbolsFont.Calendar_today,
        "Ordinal" => MaterialSymbolsFont.Trophy,
        null => MaterialSymbolsFont.Asterisk,
        _ => MaterialSymbolsFont.Numbers
    };
}
