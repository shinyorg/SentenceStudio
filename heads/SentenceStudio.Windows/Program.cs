using Microsoft.Maui.Essentials.Skia.Windows;
using Microsoft.Maui.Hosting;
using Microsoft.Maui.Platform.Skia.Windows;
using SentenceStudio.Speech;
using Shiny;
using Shiny.DocumentDb;
using Shiny.DocumentDb.Sqlite;
using Shiny.Speech;

namespace SentenceStudio.Windows;

/// <summary>Sentence Studio on the Win32 Skia host. The dev hooks (<see cref="DevHooks"/>) read SS_* environment variables.</summary>
public class SentenceStudioWindowsApp : WindowsSkiaApplication
{
    protected override MauiApp CreateMauiApp() => MauiApp
        .CreateBuilder()
        .UseMauiAppSkiaWindows(static sp => sp.GetRequiredService<App>())
        .UseSkiaWindowsEssentials()
        .UseSentenceStudio(new SentenceStudioHost
        {
            AddDocumentStore = static (services, configure) => services.AddDocumentStore(opts =>
            {
                opts.DatabaseProvider = new SqliteDatabaseProvider($"Data Source={MauiProgram.DatabasePath}");
                opts.UseReflectionFallback = false;
                configure(opts);
            }),
            AddConversationStores = static opts => opts.SetSqliteDocDbStores(MauiProgram.ConversationDatabasePath),
            AddPlatformSpeech = static services => services
                .AddAudioSource()
                .AddAudioPlayer()
                .AddNativeSpeechToText<SpeechToTextImpl>("Windows")
                .AddNativeTextToSpeech<TextToSpeechImpl>("Windows"),
            ActivateMainWindow = NativeWindow.Activate
        })
        .Build();

    protected override void OnStarted()
        => DevHooks.Run(Microsoft.Maui.Controls.Application.Current!, static () => Environment.Exit(0));
}

/// <summary>Brings the main window forward (the tray icon and the quick lookup hot key).</summary>
static class NativeWindow
{
    const int SW_RESTORE = 9;

    public static void Activate()
    {
        var hwnd = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
        if (hwnd == 0)
            return;
        if (IsIconic(hwnd))
            ShowWindow(hwnd, SW_RESTORE);
        SetForegroundWindow(hwnd);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool IsIconic(nint hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool ShowWindow(nint hwnd, int command);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool SetForegroundWindow(nint hwnd);
}

public static class Program
{
    [STAThread]
    public static int Main(string[] args) => WindowsSkiaApplication.Run<SentenceStudioWindowsApp>(args);
}
