namespace SentenceStudio.Features.Activities.Language;

/// <summary>The original's score colours: success from 80, warning from 50, danger below (theme resources).</summary>
public static class ScoreColors
{
    public static Color For(double score) => Resource(score switch
    {
        >= 80 => "Success",
        >= 50 => "Warning",
        _ => "Danger"
    });

    static Color Resource(string key)
        => Microsoft.Maui.Controls.Application.Current?.Resources.TryGetValue(key, out var value) == true && value is Color c ? c : Colors.Gray;
}
