using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Services.LanguageSegmentation;
using SentenceStudio.Sharing;

namespace SentenceStudio.Registration;

/// <summary>
/// Content: importing and processing content, media, text and speech (the original's ContentImportService,
/// smart resources, YouTube/video import, shared-ingest inbox, transcripts and timing, text helpers, voices).
/// </summary>
public static class ContentServiceRegistration
{
    public static IServiceCollection AddContentServices(this IServiceCollection services)
    {
        // Content import

        // Smart resources (also the data layer's ISmartResourceInitializer, used by UserProfileRepository)
        services.AddSingleton<ISmartResourceInitializer>(static sp => sp.GetRequiredService<SmartResourceService>());

        // YouTube / video (client-side; the server's channel worker is ChannelPollingService)
        services.AddSingleton<IVideoImportPipeline>(static sp => sp.GetRequiredService<VideoImportPipelineService>());

        // Shared ingest (share sheet inbox). A head with a share extension registers its own queue over the app group
        // folder before this runs; otherwise the inbox is AppDataDirectory/share-inbox.
        services.TryAddSingleton<ISharedIngestQueue>(static sp => new FileSystemSharedIngestQueue(
            Path.Combine(sp.GetRequiredService<IFileSystemService>().AppDataDirectory, SharingConstants.QueueDirectoryName)));
        services.AddSingleton<IWebArticleFetcher>(static sp => new WebArticleFetcher(
            new HttpClient(), sp.GetRequiredService<ILogger<WebArticleFetcher>>()));

        // Transcripts and text

        // Voices: IVoiceDiscoveryService (Services/Speech) is implemented and registered by the activities area
        // (LocalVoiceDiscoveryService, over the Shiny.Speech engine picked in Settings).

        // Media
        return services;
    }
}
