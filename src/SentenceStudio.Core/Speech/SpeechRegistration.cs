using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Shiny;
using Shiny.Audio;
using Shiny.Speech;
using Shiny.Speech.Azure;
using Shiny.Speech.Cloud;
using Shiny.Speech.ElevenLabs;
using Shiny.Speech.OpenAI;
using Shiny.Speech.Typecast;

namespace SentenceStudio.Speech;

/// <summary>
/// Every engine is registered keyed by <see cref="SpeechEngine"/>; <see cref="ISpeechToTextService"/> and
/// <see cref="ITextToSpeechService"/> are routers that follow the engine chosen in Settings. Pages inject the plain
/// Shiny.Speech interfaces and never know which engine is behind them.
/// </summary>
public static class SpeechRegistration
{
    /// <summary>
    /// The cloud engines, plus the routers. Call after the head has registered <see cref="IAudioSource"/>,
    /// <see cref="IAudioPlayer"/> (AddAudioSource/AddAudioPlayer, or AddLinuxAudio) and any native engine.
    /// </summary>
    public static IServiceCollection AddSentenceStudioSpeech(this IServiceCollection services, bool cloud = true)
    {
        services.TryAddSingleton<SpeechKeys>();
        if (cloud)
        {
            // the configs are mutable singletons: SpeechKeys writes the Settings values into them
            services.TryAddSingleton(new AzureSpeechConfig { SubscriptionKey = "", Region = "" });
            services.TryAddSingleton(new ElevenLabsConfig { ApiKey = "" });
            services.TryAddSingleton(new OpenAiSpeechConfig { ApiKey = "" });
            services.TryAddSingleton(new TypecastConfig { ApiKey = "" });

            services.TryAddSingleton<AzureSpeechToTextProvider>();
            services.TryAddSingleton<AzureTextToSpeechProvider>();
            services.TryAddSingleton<ElevenLabsSpeechToTextProvider>();
            services.TryAddSingleton<ElevenLabsTextToSpeechProvider>();
            services.TryAddSingleton<OpenAiSpeechToTextProvider>();
            services.TryAddSingleton<OpenAiTextToSpeechProvider>();
            services.TryAddSingleton<TypecastTextToSpeechProvider>();

            services.AddCloudSpeechToTextEngine<AzureSpeechToTextProvider>(SpeechEngine.Azure, "Azure AI Speech");
            services.AddCloudSpeechToTextEngine<ElevenLabsSpeechToTextProvider>(SpeechEngine.ElevenLabs, "ElevenLabs Scribe");
            services.AddCloudSpeechToTextEngine<OpenAiSpeechToTextProvider>(SpeechEngine.OpenAI, "OpenAI");

            services.AddCloudTextToSpeechEngine<AzureTextToSpeechProvider>(SpeechEngine.Azure, "Azure AI Speech");
            services.AddCloudTextToSpeechEngine<ElevenLabsTextToSpeechProvider>(SpeechEngine.ElevenLabs, "ElevenLabs");
            services.AddCloudTextToSpeechEngine<OpenAiTextToSpeechProvider>(SpeechEngine.OpenAI, "OpenAI");
            services.AddCloudTextToSpeechEngine<TypecastTextToSpeechProvider>(SpeechEngine.Typecast, "Typecast");
        }

        services.TryAddSingleton<RoutedSpeechToText>();
        services.TryAddSingleton<RoutedTextToSpeech>();
        services.AddSingleton<ISpeechToTextService>(static sp => sp.GetRequiredService<RoutedSpeechToText>());
        services.AddSingleton<ITextToSpeechService>(static sp => sp.GetRequiredService<RoutedTextToSpeech>());
        return services;
    }

    /// <summary>The operating system's recognizer (a head adds it with its platform type).</summary>
    public static IServiceCollection AddNativeSpeechToText<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] TImpl>(this IServiceCollection services, string name = "Device")
        where TImpl : class, ISpeechToTextService
    {
        services.AddKeyedSingleton<ISpeechToTextService, TImpl>(SpeechEngine.Native);
        services.AddSingleton(new SpeechEngineOption(SpeechEngine.Native, SpeechDirection.SpeechToText, name, false));
        return services;
    }

    /// <summary>The operating system's voices (a head adds it with its platform type).</summary>
    public static IServiceCollection AddNativeTextToSpeech<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicConstructors)] TImpl>(this IServiceCollection services, string name = "Device")
        where TImpl : class, ITextToSpeechService
    {
        services.AddKeyedSingleton<ITextToSpeechService, TImpl>(SpeechEngine.Native);
        services.AddSingleton(new SpeechEngineOption(SpeechEngine.Native, SpeechDirection.TextToSpeech, name, false));
        return services;
    }

    /// <summary>Any <see cref="ISpeechToTextProvider"/> as a selectable engine, recognized through the head's audio source.</summary>
    public static IServiceCollection AddCloudSpeechToTextEngine<TProvider>(this IServiceCollection services, SpeechEngine engine, string name, bool needsKey = true)
        where TProvider : class, ISpeechToTextProvider
    {
        services.AddKeyedSingleton<ISpeechToTextService>(engine, static (sp, _) => new CloudSpeechToText(
            sp.GetRequiredService<TProvider>(),
            sp.GetRequiredService<IAudioSource>(),
            sp.GetRequiredService<ILogger<CloudSpeechToText>>()
        ));
        services.AddSingleton(new SpeechEngineOption(engine, SpeechDirection.SpeechToText, name, needsKey));
        return services;
    }

    /// <summary>Any <see cref="ITextToSpeechProvider"/> as a selectable engine, played through the head's audio player.</summary>
    public static IServiceCollection AddCloudTextToSpeechEngine<TProvider>(this IServiceCollection services, SpeechEngine engine, string name, bool needsKey = true)
        where TProvider : class, ITextToSpeechProvider
    {
        services.AddKeyedSingleton<ITextToSpeechService>(engine, static (sp, _) => new CloudTextToSpeech(
            sp.GetRequiredService<TProvider>(),
            sp.GetRequiredService<IAudioPlayer>(),
            sp.GetRequiredService<ILogger<CloudTextToSpeech>>()
        ));
        services.AddSingleton(new SpeechEngineOption(engine, SpeechDirection.TextToSpeech, name, needsKey));
        return services;
    }
}
