using Android.App;
using Android.Content.PM;
using Android.OS;
using Microsoft.Maui.Hosting;
using Microsoft.Maui.Platform.Skia.Android;
using SentenceStudio.Speech;
using Shiny;
using Shiny.DocumentDb;
using Shiny.DocumentDb.Sqlite;
using Shiny.Infrastructure;
using Shiny.Speech;

namespace SentenceStudio.Android;

/// <summary>
/// Sentence Studio on Android. The dev hooks (<see cref="DevHooks"/>) take their settings as intent extras, e.g.
/// <c>adb shell am start -n com.simplyprofound.sentencestudio/sentencestudio.MainActivity -e SS_ROUTE Settings</c>.
/// </summary>
/// <remarks>
/// Shiny.Speech's recognizer and Shiny.Audio's microphone take Shiny.Core's <see cref="AndroidPlatform"/>, which a
/// MAUI app gets from UseShiny() (Shiny.Hosting.Maui). That hooks MAUI's native Android lifecycle events, which the
/// Skia host does not raise, so this head registers Shiny's core services itself (AddShinyCoreServices) and hands the
/// activity's permission results to AndroidPlatform directly.
/// </remarks>
[Activity(Label = "Sentence Studio", MainLauncher = true, Exported = true, Name = "sentencestudio.MainActivity",
    ConfigurationChanges = HandledConfigurationChanges)]
public class MainActivity : SkiaActivity
{
    static readonly string[] HookNames = ["SS_ROUTE", "SS_SNAPSHOT", "SS_SNAPSHOT_DELAY", "SS_SELFTEST", "SS_QUIT_AFTER"];

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        foreach (var name in HookNames.Where(n => this.Intent?.GetStringExtra(n) is { Length: > 0 }))
            System.Environment.SetEnvironmentVariable(name, this.Intent!.GetStringExtra(name));
        base.OnCreate(savedInstanceState);
    }

    protected override MauiApp CreateMauiApp() => MauiApp
        .CreateBuilder()
        .UseMauiAppSkiaAndroid(static sp => sp.GetRequiredService<App>())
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
                .AddShinyCoreServices() // AndroidPlatform, for the recognizer and the microphone
                .AddAudioSource()
                .AddAudioPlayer()
                .AddNativeSpeechToText<SpeechToTextImpl>("Android")
                .AddNativeTextToSpeech<TextToSpeechImpl>("Android")
        })
        .Build();

    protected override void OnMauiStarted()
    {
        // Created now, inside the first activity's OnCreate, so its activity tracking sees this activity resume.
        _ = this.Platform;
        DevHooks.Run(Microsoft.Maui.Controls.Application.Current!, () => this.FinishAndRemoveTask());
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        this.Platform?.Handle(this, requestCode, permissions, grantResults);
    }

    AndroidPlatform? Platform => IPlatformApplication.Current?.Services.GetService<AndroidPlatform>();
}
