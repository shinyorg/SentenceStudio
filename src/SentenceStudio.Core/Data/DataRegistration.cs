using Microsoft.Extensions.DependencyInjection.Extensions;
using Shiny.DocumentDb;
using SentenceStudio.Application;
using SentenceStudio.Repositories;
using SentenceStudio.Services.Numbers;
using SentenceStudio.Services.Progress;

namespace SentenceStudio.Data;

public static class DataRegistration
{
    /// <summary>
    /// The repositories (singletons over the singleton <see cref="IDocumentStore"/> each head registers) and the
    /// document seeders. Seeders run from <see cref="SeedSentenceStudioData"/> at startup: MAUI does not run hosted
    /// services, so <c>AddDocumentSeeder</c>'s hosted runner is not used.
    /// </summary>
    public static IServiceCollection AddSentenceStudioData(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);


        services.AddSingleton<IConversationOwnerDataService>(static sp => sp.GetRequiredService<ConversationRepository>());

        // the typed read contracts (ILearnerProfileQueries, IVocabularyQueries...) over the same instances
        services.AddApplicationQueries();

        return services;
    }

    static readonly SemaphoreSlim SeedLock = new(1, 1);

    /// <summary>Runs every registered <see cref="IDocumentSeeder"/> whose version has not run yet (once at a time).</summary>
    public static async Task SeedSentenceStudioData(this IServiceProvider services, CancellationToken ct = default)
    {
        await SeedLock.WaitAsync(ct);
        try
        {
            var store = services.GetRequiredService<IDocumentStore>();
            var seeders = services.GetServices<IDocumentSeeder>();
            await DocumentSeedRunner.RunAsync(store, seeders, AppJsonContext.Default.DocumentSeedMarker, ct);
        }
        finally
        {
            SeedLock.Release();
        }
    }
}
