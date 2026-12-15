using Microsoft.Extensions.AI;
using SentenceStudio.Abstractions;
using SentenceStudio.Settings;

using SentenceStudio.Registration;

namespace SentenceStudio;

public static class CoreRegistration
{
    /// <summary>
    /// Settings, the AI clients and services, and the local implementations of the platform abstractions.
    /// The head supplies the IDocumentStore; the app adds speech (AddSentenceStudioSpeech) and its UI.
    /// </summary>
    public static IServiceCollection AddSentenceStudioCore(this IServiceCollection services)
    {
        // strings: Microsoft.Extensions.Localization + the AppResourcesLocalized generated from AppResources.resx
        services.AddLocalization();
        services.AddStronglyTypedLocalizations();

        // AI: one client per tier, each built from the key in Settings
        services.AddKeyedSingleton<IChatClient>(AiTierExtensions.FastKey, static (sp, _) => new AppChatClient(sp.GetRequiredService<ISettingsService>(), AiTier.Fast));
        services.AddKeyedSingleton<IChatClient>(AiTierExtensions.ReasoningKey, static (sp, _) => new AppChatClient(sp.GetRequiredService<ISettingsService>(), AiTier.Reasoning));
        services.AddSingleton<IChatClient>(static sp => sp.GetRequiredKeyedService<IChatClient>(AiTierExtensions.FastKey));

        services.AddSingleton<IPreferencesService>(static sp => sp.GetRequiredService<DocumentPreferencesService>());

        // every [Singleton]/[Transient]/[Scoped] class in Core (Shiny.Extensions.DependencyInjection source generator);
        // registrations below are only the ones an attribute can't express (factories, keyed, forwarders)
        services.AddSentenceStudioCoreServices();
        services.AddSentenceStudioData();
        services.AddLearningServices();
        services.AddContentServices();
        services.AddActivitiesServices();
        return services;
    }

    /// <summary>Loads everything the app reads synchronously (settings, preferences). Await before the first page uses them.</summary>
    public static async Task InitializeSentenceStudio(this IServiceProvider services)
    {
        await services.GetRequiredService<ISettingsService>().EnsureLoaded();
        await services.GetRequiredService<DocumentPreferencesService>().Load();
        // one local learner, no sign-in: make sure the profile exists and active_profile_id names it
        await services.GetRequiredService<SentenceStudio.Services.LocalProfileBootstrapper>().EnsureLocalProfileAsync();
        await services.SeedSentenceStudioData();
    }
}
