using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Maui.Essentials.Skia.Linux;
using Microsoft.Maui.Hosting;
using Microsoft.Maui.Platform.Skia.Linux;
using SentenceStudio.Speech;
using Shiny;
using Shiny.DocumentDb;
using Shiny.DocumentDb.Sqlite;
using Shiny.Speech.Whisper;

namespace SentenceStudio.Linux;

/// <summary>
/// Sentence Studio on Linux (GTK 4). There is no OS recognizer or voice: speech to text is Whisper on the device
/// (the model downloads on first use), and text to speech is one of the cloud engines picked in Settings.
/// </summary>
public class SentenceStudioLinuxApp : LinuxSkiaApplication
{
    protected override MauiApp CreateMauiApp() => MauiApp
        .CreateBuilder()
        .UseMauiAppSkiaLinux(static sp => sp.GetRequiredService<App>())
        .UseSkiaLinuxEssentials()
        .UseSentenceStudio(new SentenceStudioHost
        {
            AddDocumentStore = static (services, configure) => services.AddDocumentStore(opts =>
            {
                opts.DatabaseProvider = new SqliteDatabaseProvider($"Data Source={MauiProgram.DatabasePath}");
                opts.UseReflectionFallback = false;
                configure(opts);
            }),
            AddConversationStores = static opts => opts.SetSqliteDocDbStores(MauiProgram.ConversationDatabasePath),
            AddPlatformSpeech = static services =>
            {
                services.AddLinuxAudio();
                services.AddWhisperTranscriber(new WhisperConfig
                {
                    ModelDirectory = Path.Combine(MauiProgram.AppDataDirectory, "whisper")
                });
                services.TryAddSingleton<WhisperSpeechToTextProvider>();
                services.AddCloudSpeechToTextEngine<WhisperSpeechToTextProvider>(SpeechEngine.Whisper, "Whisper (on device)", needsKey: false);
            }
        })
        .Build();

    protected override void OnStarted()
        => DevHooks.Run(Microsoft.Maui.Controls.Application.Current!, () => this.GtkApplication.Quit());

    public static void Main(string[] args) => LinuxSkiaApplication.Run<SentenceStudioLinuxApp>(args);
}
