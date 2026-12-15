namespace SentenceStudio;

public static class AppTheme
{
    public static void Apply(string? theme)
    {
        if (Microsoft.Maui.Controls.Application.Current is not { } app)
            return;
        app.UserAppTheme = theme switch
        {
            "Light" => Microsoft.Maui.ApplicationModel.AppTheme.Light,
            "Dark" => Microsoft.Maui.ApplicationModel.AppTheme.Dark,
            _ => Microsoft.Maui.ApplicationModel.AppTheme.Unspecified
        };
    }
}
