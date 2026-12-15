using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using SentenceStudio.Data;
using SentenceStudio.Services;
using SentenceStudio.Settings;
using SentenceStudio.Speech;
using Microsoft.Maui.Platform.Drawn.Skia;
using Shiny;
using Shiny.AiConversation;

namespace SentenceStudio;

public static class MauiProgram
{
    /// <summary>What every head adds after its UseMauiAppSkia...(sp => sp.GetRequiredService&lt;App&gt;()) call.</summary>
    public static MauiAppBuilder UseSentenceStudio(this MauiAppBuilder builder, SentenceStudioHost host)
    {
        builder
            .UseShinyControls()
            // before UseShinyControlsDrawn: the drawn key source for keyboard shortcuts must be the last one set
            .UseSentenceStudioDesktop(host)
            .UseDrawnSkia()
            .UseShinyControlsDrawn()
            .UseShinyShell(x => x
                .AddGeneratedMaps()
                .UseShinyDialogs()
            )
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("PretendardVariable.ttf", "Pretendard");
                fonts.AddFont("Manrope-Regular.ttf", "Manrope");
                fonts.AddFont("Manrope-SemiBold.ttf", "ManropeSemiBold");
                fonts.AddFont("MaterialSymbols.ttf", Fonts.MaterialSymbolsFont.FontFamily);
            });

        var services = builder.Services;
        host.AddDocumentStore(services, opts =>
        {
            opts.SerializerOptions = AppJsonContext.Default.Options;
            AppDocuments.Configure(opts);
        });

        services.AddSentenceStudioCore();
        services.AddShinyAiConversation(opts =>
        {
            opts.SetChatClientProvider<AppChatClientProvider>();
            host.AddConversationStores(opts);
            opts.AddSessionTitles();
            opts.AddInterceptor<Features.Conversations.ConversationScenarioInterceptor>();
            Features.Coach.CoachAppRegistration.AddCoach(opts);
        });

        // the app's [Singleton]/[Transient] classes (Shiny.Extensions.DependencyInjection source generator)
        services.AddSentenceStudioAppServices();

        // Speech: the platform's engines, then the cloud ones and the Settings-driven routers
        host.AddPlatformSpeech(services);
        services.AddSentenceStudioSpeech(host.CloudSpeech);

        return builder;
    }

    /// <summary>The app's private data folder, resolved without MAUI Essentials (not wired yet while the app is built).</summary>
    public static string AppDataDirectory
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SentenceStudio");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string DatabasePath => Path.Combine(AppDataDirectory, "sentencestudio.db");
    public static string ConversationDatabasePath => Path.Combine(AppDataDirectory, "conversations.db");
}
