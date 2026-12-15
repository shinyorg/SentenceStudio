using Microsoft.Extensions.DependencyInjection.Extensions;
using SentenceStudio.Abstractions;
using SentenceStudio.Services.Numbers;
using SentenceStudio.Services.Realtime;
using SentenceStudio.Services.Speech;
using SentenceStudio.Services.Theme;

namespace SentenceStudio.Registration;

public static class ActivitiesServiceRegistration
{
    public static IServiceCollection AddActivitiesServices(this IServiceCollection services)
    {
        // Prompt templates (embedded in Core) and the app data folder; a head may register its own first
        // The activity services take the concrete AiService, as the original did
        services.TryAddSingleton(static sp => (AiService)sp.GetRequiredService<IAiService>());

        // Activity services

        // Speech: Shiny.Speech behind the original ElevenLabsSpeechService API, voice lists from the Settings engine

        // Conversation voice practice (Shiny.AiConversation.Voice over an IAiSession)
        services.AddConversationVoice();

        // Number Drill

        // Reading: sentence timings and a player with position/seek (a head may register a native one first)

        // App state and appearance (the App applies the theme on ThemeService.ThemeChanged)

        return services;
    }
}
