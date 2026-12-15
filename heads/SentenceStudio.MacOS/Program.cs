using Microsoft.Maui.Essentials.Skia.MacOS;
using Microsoft.Maui.Hosting;
using Microsoft.Maui.Platform.Skia.MacOS;
using SentenceStudio.Speech;
using Shiny;
using Shiny.DocumentDb;
using Shiny.DocumentDb.Sqlite;
using Shiny.Speech;

namespace SentenceStudio.MacOS;

public class SentenceStudioMacApp : MacSkiaApplication
{
    protected override MauiApp CreateMauiApp() => MauiApp
        .CreateBuilder()
        .UseMauiAppSkiaMacOS(static sp => sp.GetRequiredService<App>())
        .UseSkiaMacOSEssentials()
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
                .AddNativeSpeechToText<SpeechToTextImpl>("macOS")
                .AddNativeTextToSpeech<TextToSpeechImpl>("macOS"),
            ActivateMainWindow = static () =>
            {
                var app = AppKit.NSApplication.SharedApplication;
                app.Activate();
                var window = app.MainWindow ?? app.DangerousWindows.ToArray().FirstOrDefault(static w => w.CanBecomeMainWindow);
                if (window is null)
                    return;
                if (window.IsMiniaturized)
                    window.Deminiaturize(null);
                window.MakeKeyAndOrderFront(null);
            }
        })
        .Build();

    protected override void OnStarted()
        => DevHooks.Run(Microsoft.Maui.Controls.Application.Current!, static () => AppKit.NSApplication.SharedApplication.Terminate(AppKit.NSApplication.SharedApplication));

    public static void Main(string[] args) => MacSkiaApplication.Run<SentenceStudioMacApp>(args);
}
