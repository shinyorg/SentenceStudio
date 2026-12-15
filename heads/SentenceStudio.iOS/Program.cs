using Microsoft.Maui.Hosting;
using Microsoft.Maui.Platform.Skia.iOS;
using SentenceStudio.Speech;
using Shiny;
using Shiny.DocumentDb;
using Shiny.DocumentDb.Sqlite;
using Shiny.Speech;

namespace SentenceStudio.iOS;

/// <summary>
/// Sentence Studio on iOS. The dev hooks (<see cref="DevHooks"/>) read environment variables, passed to the simulator
/// with the SIMCTL_CHILD_ prefix, e.g. <c>SIMCTL_CHILD_SS_ROUTE=Settings xcrun simctl launch booted com.simplyprofound.sentencestudio</c>.
/// </summary>
public class SentenceStudioIosApp : IosSkiaApplication
{
    protected override MauiApp CreateMauiApp() => MauiApp
        .CreateBuilder()
        .UseMauiAppSkiaIos(static sp => sp.GetRequiredService<App>())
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
                .AddNativeSpeechToText<SpeechToTextImpl>("iOS")
                .AddNativeTextToSpeech<TextToSpeechImpl>("iOS")
        })
        .Build();

    protected override void OnStarted()
        => DevHooks.Run(Microsoft.Maui.Controls.Application.Current!, static () => Environment.Exit(0));
}

public static class Program
{
    public static void Main(string[] args) => IosSkiaApplication.Run<SentenceStudioIosApp>(args);
}
