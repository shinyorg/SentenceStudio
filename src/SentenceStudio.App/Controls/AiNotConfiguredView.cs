using SentenceStudio.Fonts;
using Shiny;
using Shiny.Maui.Controls;

namespace SentenceStudio.Controls;

/// <summary>
/// The friendly state an AI-driven activity shows while no AI key is set: what is missing and a button to Settings.
/// Show it when <c>ISettingsService.Current.HasAi</c> is false or a call threw <see cref="AiNotConfiguredException"/>.
/// </summary>
public class AiNotConfiguredView : ContentView
{
    public AiNotConfiguredView()
    {
        var icon = new Label
        {
            Text = MaterialSymbolsFont.Smart_toy,
            FontFamily = MaterialSymbolsFont.FontFamily,
            FontSize = 56,
            HorizontalOptions = LayoutOptions.Center
        };
        icon.SetAppThemeColor(Label.TextColorProperty, AppColor("Primary"), AppColor("PrimaryDark"));

        var title = new Label
        {
            Text = "AI isn't set up yet",
            Style = AppStyle("Title3"),
            HorizontalTextAlignment = TextAlignment.Center
        };
        var message = new Label
        {
            Text = Detail(),
            Style = AppStyle("Body2"),
            HorizontalTextAlignment = TextAlignment.Center
        };

        var settings = new ShinyButton { LeftMotionIcon = "settings", HorizontalOptions = LayoutOptions.Center };
        settings.SetBinding(ShinyButton.TextProperty, new Binding($"[{nameof(SentenceStudio.Resources.Strings.AppResourcesLocalized.Nav_Settings)}]", source: LocalizationManager.Instance));
        settings.Clicked += async (_, _) =>
        {
            var navigator = this.Handler?.MauiContext?.Services.GetService<INavigator>();
            if (navigator != null)
                await navigator.NavigateTo("//Settings");
        };

        var card = new Border
        {
            Style = AppStyle("Card"),
            Padding = new Thickness(24),
            MaximumWidthRequest = 520,
            Content = new VerticalStackLayout { Spacing = 12, Children = { icon, title, message, settings } }
        };
        this.Content = new Grid { Padding = new Thickness(16, 40), Children = { card } };
    }

    // the exception's message starts with the title; the card shows only what to do about it
    static string Detail()
    {
        const string title = "AI isn't set up yet.";
        var message = new AiNotConfiguredException().Message;
        return message.StartsWith(title, StringComparison.Ordinal) ? message[title.Length..].Trim() : message;
    }

    static Style? AppStyle(string key)
        => Microsoft.Maui.Controls.Application.Current?.Resources.TryGetValue(key, out var value) == true ? value as Style : null;

    static Color AppColor(string key)
        => Microsoft.Maui.Controls.Application.Current?.Resources.TryGetValue(key, out var value) == true && value is Color c ? c : Colors.Gray;
}
