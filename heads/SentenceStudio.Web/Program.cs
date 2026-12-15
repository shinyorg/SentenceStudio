using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Maui.Essentials.Web;
using Microsoft.Maui.Hosting;
using Microsoft.Maui.Platform.Skia.Web;
using SentenceStudio.Speech;
using Shiny;
using Shiny.DocumentDb;
using Shiny.DocumentDb.IndexedDb;
using Shiny.Speech;

namespace SentenceStudio.Web;

/// <summary>
/// Sentence Studio in the browser. Documents live in IndexedDB; speech uses the Web Speech API (recognition and
/// voices) and the browser's microphone/audio for the cloud engines. AI conversations stay in memory: the
/// conversation stores' mapping (MapAiConversation) is written for the SQL providers' options only.
/// </summary>
public class SentenceStudioWebApp : WebSkiaApplication
{
    protected override MauiApp CreateMauiApp() => MauiApp
        .CreateBuilder()
        .UseMauiAppSkiaWeb(static sp => sp.GetRequiredService<App>())
        .UseWebEssentials()
        .UseSentenceStudio(new SentenceStudioHost
        {
            AddDocumentStore = static (services, configure) =>
            {
                var options = new IndexedDbDocumentStoreOptions
                {
                    DatabaseName = "sentencestudio",
                    UseReflectionFallback = false
                };
                configure(options);
                services.AddSingleton(options);
                services.AddSingleton<IDocumentStore>(sp => new IndexedDbDocumentStore(options, sp));
                services.TryAddSingleton<IDocumentSessionFactory>(sp => new DocumentSessionFactory(sp, sp.GetRequiredService<IServiceScopeFactory>()));
            },
            AddConversationStores = static _ => { },
            AddPlatformSpeech = static services => services
                .AddAudioSource()
                .AddAudioPlayer()
                .AddNativeSpeechToText<BrowserSpeechToTextService>("Browser")
                .AddNativeTextToSpeech<BrowserTextToSpeechService>("Browser")
        })
        .Build();

    protected override void OnStarted()
    {
        base.OnStarted();
        // The dev hooks read environment variables, which a browser doesn't have; quitting closes nothing.
        DevHooks.Run(Microsoft.Maui.Controls.Application.Current!, static () => { });
    }
}

public static class Program
{
    public static async Task Main()
    {
        try
        {
            await new SentenceStudioWebApp().RunAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
        }
    }
}
