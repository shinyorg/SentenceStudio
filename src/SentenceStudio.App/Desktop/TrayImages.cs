namespace SentenceStudio.Desktop;

/// <summary>
/// The tray icon's images, embedded in the App assembly: the app icon (64 px) and a flat black-on-transparent
/// silhouette of it (44 px, 22 pt at 2x) that macOS tints for the menu bar. A fresh stream per call: the tray re-reads
/// the image for a scale or theme change.
/// </summary>
static class TrayImages
{
    public static Stream AppIcon() => Open("TrayIcon.png");

    public static Stream Template() => Open("TrayTemplate.png");

    static Stream Open(string name) =>
        typeof(TrayImages).Assembly.GetManifestResourceStream($"SentenceStudio.Desktop.{name}")
        ?? throw new InvalidOperationException($"Missing embedded tray image {name}");
}
