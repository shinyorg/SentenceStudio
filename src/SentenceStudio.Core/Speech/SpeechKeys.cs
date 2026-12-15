using SentenceStudio.Settings;
using Shiny.Speech.Azure;
using Shiny.Speech.ElevenLabs;
using Shiny.Speech.OpenAI;
using Shiny.Speech.Typecast;

namespace SentenceStudio.Speech;

/// <summary>Copies the keys from Settings into the cloud engines' (mutable) configs whenever Settings change.</summary>
public class SpeechKeys(IServiceProvider services)
{
    public void Apply(AppSettings s)
    {
        if (services.GetService(typeof(AzureSpeechConfig)) is AzureSpeechConfig azure)
        {
            azure.SubscriptionKey = s.AzureSpeechKey ?? "";
            azure.Region = s.AzureSpeechRegion ?? "";
        }
        if (services.GetService(typeof(ElevenLabsConfig)) is ElevenLabsConfig eleven)
        {
            eleven.ApiKey = s.ElevenLabsApiKey ?? "";
            if (!String.IsNullOrWhiteSpace(s.ElevenLabsVoiceId))
                eleven.DefaultVoiceId = s.ElevenLabsVoiceId;
        }
        if (services.GetService(typeof(OpenAiSpeechConfig)) is OpenAiSpeechConfig openAi)
        {
            openAi.ApiKey = s.OpenAiApiKey ?? "";
            if (!String.IsNullOrWhiteSpace(s.OpenAiVoice))
                openAi.DefaultVoice = s.OpenAiVoice;
        }
        if (services.GetService(typeof(TypecastConfig)) is TypecastConfig typecast)
        {
            typecast.ApiKey = s.TypecastApiKey ?? "";
            typecast.DefaultVoiceId = s.TypecastVoiceId ?? "";
        }
    }
}
