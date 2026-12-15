using System.Text;
using Microsoft.Extensions.Logging;
using Shiny;
using Shiny.Controls.Keyboard;
using Shiny.Maui.Controls;

namespace SentenceStudio.Desktop;

/// <summary>
/// App-wide keyboard shortcuts, on every head with a keyboard: Primary+1…9 for the flyout's areas in order, Primary+,
/// for Settings, and Primary+/ or ? for the cheat sheet (every shortcut live on the current page).
/// </summary>
[Singleton(AsSelf = true)]
public sealed class AppShortcuts(
    IKeyboardShortcutService shortcuts,
    INavigator navigator,
    IDialogs dialogs,
    ILogger<AppShortcuts> logger
) : IDisposable
{
    public const string CategoryNavigation = "Shortcuts_CategoryNavigation";
    public const string CategoryGeneral = "Shortcuts_CategoryGeneral";

    /// <summary>The flyout's areas in order (AppShell.xaml): title key and route.</summary>
    static readonly (string TitleKey, string Route)[] Areas =
    [
        ("Nav_Dashboard", "//Dashboard"),
        ("Nav_Activity", "//ActivityLogTab"),
        ("Nav_LearningResources", "//ResourcesTab"),
        ("Nav_Vocabulary", "//VocabularyTab"),
        ("Nav_MinimalPairs", "//MinimalPairsTab"),
        ("Nav_Skills", "//SkillsTab"),
        ("Nav_ImportContent", "//ImportContentTab"),
        ("Nav_MediaImport", "//MediaImportTab"),
        ("Coach_Title", "//CoachTab")
    ];

    readonly List<IDisposable> registrations = [];
    bool showingSheet;

    public void Start()
    {
        if (this.registrations.Count > 0)
            return;

        for (var i = 0; i < Areas.Length; i++)
        {
            var (titleKey, route) = Areas[i];
            this.Add($"Primary+{i + 1}", () => this.Go(route), titleKey, CategoryNavigation);
        }
        this.Add("Primary+,", () => this.Go("//Settings"), "Nav_Settings", CategoryNavigation);
        this.Add("Primary+/", () => _ = this.ShowCheatSheet(), "Shortcuts_ShowShortcuts", CategoryGeneral);
        this.Add("?", () => _ = this.ShowCheatSheet(), "Shortcuts_ShowShortcuts", CategoryGeneral);
    }

    void Add(string gesture, Action pressed, string descriptionKey, string categoryKey)
        => this.registrations.Add(shortcuts.Register(gesture, _ => pressed(), b =>
        {
            // keys: the cheat sheet resolves them in the language the app is in when it opens
            b.Description = descriptionKey;
            b.Category = categoryKey;
        }));

    void Go(string route) => _ = this.Navigate(route);

    async Task Navigate(string route)
    {
        try
        {
            await navigator.NavigateTo(route);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Shortcut navigation to {Route} failed", route);
        }
    }

    /// <summary>A dialog listing every shortcut live now, grouped by category, the ones in front first.</summary>
    public async Task ShowCheatSheet()
    {
        if (this.showingSheet)
            return;

        this.showingSheet = true;
        try
        {
            await dialogs.Alert(Text("Shortcuts_Title"), this.CheatSheet());
        }
        finally
        {
            this.showingSheet = false;
        }
    }

    /// <summary>The cheat sheet's text: one line per shortcut, under its category.</summary>
    public string CheatSheet()
    {
        var active = shortcuts.GetActiveShortcuts()
            .Where(x => !x.IsShadowed)
            .Where(x => x.Binding.IsEnabled)
            .Where(x => !String.IsNullOrWhiteSpace(x.Binding.Description))
            .ToList();

        if (active.Count == 0)
            return Text("Shortcuts_None");

        var sb = new StringBuilder();
        // the page's own shortcuts come first (highest precedence first), the app-wide ones last
        var groups = active.GroupBy(x => Text(x.Binding.Category ?? CategoryGeneral));
        foreach (var group in groups)
        {
            if (sb.Length > 0)
                sb.AppendLine();
            sb.AppendLine(group.Key);
            // a key pressed two ways (Primary+/ and ?) is one line
            var lines = group
                .GroupBy(x => Text(x.Binding.Description!))
                .Select(x => $"{String.Join("  ", x.Select(s => shortcuts.Format(s.Binding.Gesture)))}   {x.Key}");
            foreach (var line in lines)
                sb.AppendLine(line);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>A resource key in the current language, or the text itself (XAML descriptions are already localized).</summary>
    static string Text(string keyOrText) => LocalizationManager.Instance.HasKey(keyOrText)
        ? LocalizationManager.Instance.GetString(keyOrText)
        : keyOrText;

    public void Dispose()
    {
        foreach (var registration in this.registrations)
            registration.Dispose();
        this.registrations.Clear();
    }
}
