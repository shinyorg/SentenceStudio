namespace SentenceStudio.Speech;

public enum SpeechEngine
{
    /// <summary>The operating system's engine (iOS/macOS, Android, Windows, the browser's Web Speech API).</summary>
    Native,
    Azure,
    ElevenLabs,
    OpenAI,
    /// <summary>Text to speech only.</summary>
    Typecast,
    /// <summary>Speech to text only, on the device (whisper.cpp).</summary>
    Whisper
}

public enum SpeechDirection { SpeechToText, TextToSpeech }

/// <summary>One engine this head can use, for the Settings pickers.</summary>
public record SpeechEngineOption(SpeechEngine Engine, SpeechDirection Direction, string Name, bool NeedsKey)
{
    public override string ToString() => this.Name;
}
