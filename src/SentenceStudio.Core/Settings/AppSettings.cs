using SentenceStudio.Speech;

namespace SentenceStudio.Settings;

/// <summary>
/// The one settings document. There is no backend, so every key the app uses is entered here by the user
/// and kept on the device.
/// </summary>
public class AppSettings
{
    public const string DocumentId = "app";
    public string Id { get; set; } = DocumentId;

    // AI (any OpenAI-compatible endpoint: OpenAI, Azure OpenAI v1, Ollama, LM Studio ...)
    public string? OpenAiApiKey { get; set; }
    public string? OpenAiEndpoint { get; set; }
    public string FastModel { get; set; } = "gpt-4.1-mini";
    public string ReasoningModel { get; set; } = "gpt-4.1";

    // Speech
    public SpeechEngine SpeechToText { get; set; } = SpeechEngine.Native;
    public SpeechEngine TextToSpeech { get; set; } = SpeechEngine.Native;
    public string? AzureSpeechKey { get; set; }
    public string? AzureSpeechRegion { get; set; }
    public string? ElevenLabsApiKey { get; set; }
    public string? ElevenLabsVoiceId { get; set; }
    public string? OpenAiVoice { get; set; }
    public string? TypecastApiKey { get; set; }
    public string? TypecastVoiceId { get; set; }
    public string? NativeVoiceId { get; set; }
    public double SpeechRate { get; set; } = 1.0;

    // App
    public string? DisplayLanguage { get; set; }
    public string Theme { get; set; } = "System";
    public bool ShowQuizHints { get; set; } = true;

    public bool HasAi => !String.IsNullOrWhiteSpace(this.OpenAiApiKey) || !String.IsNullOrWhiteSpace(this.OpenAiEndpoint);
}
