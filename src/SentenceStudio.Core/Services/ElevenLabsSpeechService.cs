using Shiny;
#nullable enable
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Models;
using SentenceStudio.Settings;
using SentenceStudio.Speech;
using Shiny.Speech;

namespace SentenceStudio.Services;

/// <summary>
/// Default ElevenLabs voice IDs. They are only meaningful while the ElevenLabs engine is picked in Settings;
/// any other engine ignores them and speaks with its own (Settings) voice.
/// </summary>
public static class Voices
{
    // Korean voices
    public const string HyunBin = "s07IwTCOrCDCaETjUVjx";
    public const string DoHyeon = "FQ3MuLxZh0jHcZmA5vW1";
    public const string YohanKoo = "4JJwo477JUAx3HV0T7n7";
    public const string Jina = "sSoVF9lUgTGJz0Xz3J9y";
    public const string JiYoung = "AW5wrnG1jVizOYY7R1Oo";
    public const string Jennie = "z6Kj0hecH20CdetSElRT";
    public const string Yuna = "xi3rF0t7dg7uN2M0WUhr";

    // English voices
    public const string Rachel = "21m00Tcm4TlvDq8ikWAM";
    public const string Antoni = "ED0k6LqFEfpMua5GXpMG";
    public const string Elli = "jsCqWAovK2LkecY7zXl4";
    public const string Adam = "kgG8YXSrynzpPIncHKrx";
    public const string Dorothy = "5Q0t7uMcjvnagumLfvZi";

    /// <summary>Multilingual Adam, the original's default for German, French and Spanish.</summary>
    public const string MultilingualAdam = "pNInz6obpgDQGcFmaJgB";
}

/// <summary>
/// Text to speech for the activity pages, kept under the original name and API. There is no speech API any more:
/// clips come from Shiny.Speech's <see cref="ITextToSpeechService"/>, i.e. whichever engine is picked in Settings
/// (ElevenLabs, Azure, OpenAI, Typecast or the device). Voice IDs the pages pass are used when the active engine knows
/// them (an ElevenLabs ID while ElevenLabs is picked, or one of the engine's own voice IDs); otherwise the engine's
/// Settings voice is used.
/// </summary>
/// <remarks>
/// Failures are thrown, never returned as an empty stream. An engine that cannot synthesize to a stream (most device
/// engines) throws <see cref="NotSupportedException"/> from <see cref="TextToSpeechAsync"/>: use <see cref="SpeakAsync"/>
/// to just say something, which works on every engine.
/// </remarks>
[Singleton(AsSelf = true)]
public class ElevenLabsSpeechService(
    ITextToSpeechService tts,
    ISettingsService settings,
    IFileSystemService fileSystem,
    ILogger<ElevenLabsSpeechService> logger)
{
    /// <summary>Largest clip accepted (a long Reading transcript runs to several MB).</summary>
    internal const int MaxAudioBytes = 32 * 1024 * 1024;

    const string ElevenLabsModel = "eleven_multilingual_v2";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    /// <summary>True when the active engine can return audio (for caching or a custom player).</summary>
    public bool CanSynthesizeToStream => tts.CanSynthesizeToStream;

    /// <summary>The engine picked in Settings.</summary>
    public SpeechEngine Engine => (tts as RoutedTextToSpeech)?.Engine ?? SpeechEngine.Native;

    /// <summary>
    /// Speaks <paramref name="text"/> with the active engine and returns the audio (MP3 for the cloud engines).
    /// Stability and similarity only apply to the direct ElevenLabs path; speed maps to the speech rate.
    /// </summary>
    public async Task<Stream> TextToSpeechAsync(
        string text,
        string voiceId = "echo",
        float stability = 0.75f,
        float similarityBoost = 0.75f,
        float speed = 1.0f,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        if (!tts.CanSynthesizeToStream)
            throw new NotSupportedException($"The {this.Engine} speech engine cannot return audio. Pick a cloud voice in Settings, or use SpeakAsync.");

        var options = await this.BuildOptionsAsync(voiceId, speed, cancellationToken);
        var stream = await tts.SynthesizeToStreamAsync(text, options, cancellationToken);
        logger.LogDebug("TextToSpeech: {Engine} clip for voice {VoiceId}", this.Engine, options.Voice?.Id ?? "(engine default)");
        return stream;
    }

    /// <summary>Speaks <paramref name="text"/> through the active engine (works on every engine, including the device's).</summary>
    public async Task SpeakAsync(string text, string? voiceId = null, float speed = 1.0f, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var options = await this.BuildOptionsAsync(voiceId, speed, cancellationToken);
        await tts.SpeakAsync(text, options, cancellationToken);
    }

    /// <summary>Stops <see cref="SpeakAsync"/>.</summary>
    public Task StopAsync() => tts.StopAsync();

    /// <summary>
    /// Audio for a learning resource's transcript with character-level timings. With an ElevenLabs key in Settings the
    /// timings are ElevenLabs' own (its with-timestamps endpoint, as the server did); otherwise the active engine makes
    /// the clip and the timings are spread over its estimated length in proportion to the characters. Results are kept
    /// in the app data folder under the original names, keyed to the transcript's fingerprint.
    /// </summary>
    public async Task<TimestampedAudioResult> GenerateTimestampedAudioAsync(
        LearningResource resource,
        string voiceId = "jiyoung",
        float stability = 0.5f,
        float similarityBoost = 0.75f,
        float speed = 1.0f,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(resource.Transcript))
            throw new InvalidOperationException("This resource has no transcript to read aloud.");

        var transcript = resource.Transcript;
        var transcriptSha256 = TranscriptSha256(transcript);
        var cacheKey = $"timestamped_{resource.Id}_{voiceId}_{speed:F1}";
        var cacheFilePath = Path.Combine(fileSystem.AppDataDirectory, $"{cacheKey}.mp3");
        var cacheMetaPath = Path.Combine(fileSystem.AppDataDirectory, $"{cacheKey}.json");

        var cached = await this.TryLoadCachedAsync(cacheFilePath, cacheMetaPath, transcriptSha256, cancellationToken);
        if (cached != null)
            return cached;

        TimestampedAudioResult result;
        var key = settings.Current.ElevenLabsApiKey;
        if (!String.IsNullOrWhiteSpace(key))
        {
            var slug = Slugs.TryGetValue(voiceId, out var mapped) ? mapped : voiceId;
            var elevenVoice = LooksLikeElevenLabsVoiceId(slug) ? slug : (settings.Current.ElevenLabsVoiceId ?? Voices.JiYoung);
            result = await SynthesizeElevenLabsTimestampedAsync(key, transcript, elevenVoice, stability, similarityBoost, speed, cancellationToken);
        }
        else
        {
            using var stream = await this.TextToSpeechAsync(transcript, voiceId, stability, similarityBoost, speed, cancellationToken);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, cancellationToken);
            var audio = ms.ToArray();
            var duration = EstimateMp3Duration(audio.Length, transcript.Length, speed);
            result = new TimestampedAudioResult
            {
                AudioData = audio,
                Characters = EstimateCharacterTimings(transcript, duration),
                Duration = duration
            };
        }

        if (result.AudioData.Length == 0)
            throw new InvalidOperationException("The speech engine returned empty audio.");
        if (result.AudioData.Length > MaxAudioBytes)
            throw new InvalidOperationException("The speech engine returned more audio than this app accepts.");

        result.CacheFilePath = cacheFilePath;
        try
        {
            await File.WriteAllBytesAsync(cacheFilePath, result.AudioData.ToArray(), cancellationToken);
            var meta = new ReadingAudioMeta
            {
                Characters = result.Characters,
                Duration = result.Duration,
                TranscriptSha256 = transcriptSha256
            };
            await File.WriteAllTextAsync(cacheMetaPath, JsonSerializer.Serialize(meta, SpeechServiceJsonContext.Default.ReadingAudioMeta), cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Failed to cache timestamped audio");
        }
        return result;
    }

    async Task<TimestampedAudioResult?> TryLoadCachedAsync(string audioPath, string metaPath, string transcriptSha256, CancellationToken ct)
    {
        if (!File.Exists(audioPath) || !File.Exists(metaPath))
            return null;

        try
        {
            var meta = JsonSerializer.Deserialize(await File.ReadAllTextAsync(metaPath, ct), SpeechServiceJsonContext.Default.ReadingAudioMeta);
            if (meta is null || !String.Equals(meta.TranscriptSha256, transcriptSha256, StringComparison.Ordinal))
                return null;

            var audio = await File.ReadAllBytesAsync(audioPath, ct);
            if (audio.Length == 0)
                return null;

            return new TimestampedAudioResult
            {
                AudioData = audio,
                Characters = meta.Characters ?? [],
                Duration = meta.Duration,
                CacheFilePath = audioPath
            };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Failed to load cached audio; generating again.");
            return null;
        }
    }

    async Task<TextToSpeechOptions> BuildOptionsAsync(string? voiceId, float speed, CancellationToken ct)
    {
        var rate = (float)(settings.Current.SpeechRate * speed);
        var voice = await this.ResolveVoiceAsync(voiceId, ct);
        return new TextToSpeechOptions { Voice = voice, SpeechRate = rate };
    }

    /// <summary>The voice when the active engine knows <paramref name="voiceId"/>; null lets the engine use its Settings voice.</summary>
    async Task<VoiceInfo?> ResolveVoiceAsync(string? voiceId, CancellationToken ct)
    {
        if (String.IsNullOrWhiteSpace(voiceId))
            return null;

        if (this.Engine == SpeechEngine.ElevenLabs)
        {
            // the original's slugs ("jiyoung") name built-in voices
            var id = Slugs.TryGetValue(voiceId, out var mapped) ? mapped : voiceId;
            if (LooksLikeElevenLabsVoiceId(id))
                return new VoiceInfo(id, id, CultureInfo.InvariantCulture);
        }

        try
        {
            var voices = await tts.GetVoicesAsync(null, ct);
            return voices.FirstOrDefault(v => String.Equals(v.Id, voiceId, StringComparison.OrdinalIgnoreCase)
                                              || String.Equals(v.Name, voiceId, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Could not list the {Engine} voices; using its default voice", this.Engine);
            return null;
        }
    }

    static readonly Dictionary<string, string> Slugs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["jiyoung"] = Voices.JiYoung,
        ["jina"] = Voices.Jina,
        ["jennie"] = Voices.Jennie,
        ["yuna"] = Voices.Yuna,
        ["hyunbin"] = Voices.HyunBin,
        ["dohyeon"] = Voices.DoHyeon,
        ["yohankoo"] = Voices.YohanKoo,
        ["rachel"] = Voices.Rachel,
        ["antoni"] = Voices.Antoni,
        ["elli"] = Voices.Elli,
        ["adam"] = Voices.Adam,
        ["dorothy"] = Voices.Dorothy
    };

    /// <summary>ElevenLabs voice IDs are 20 letters and digits.</summary>
    public static bool LooksLikeElevenLabsVoiceId(string? voiceId)
        => voiceId is { Length: 20 } && voiceId.All(char.IsAsciiLetterOrDigit);

    static async Task<TimestampedAudioResult> SynthesizeElevenLabsTimestampedAsync(
        string apiKey, string text, string voiceId, float stability, float similarityBoost, float speed, CancellationToken ct)
    {
        var body = new ElevenLabsTimestampsRequest
        {
            Text = text,
            ModelId = ElevenLabsModel,
            VoiceSettings = new ElevenLabsVoiceSettings
            {
                Stability = stability,
                SimilarityBoost = similarityBoost,
                Speed = Math.Clamp(speed, 0.7f, 1.2f)
            }
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.elevenlabs.io/v1/text-to-speech/{Uri.EscapeDataString(voiceId)}/with-timestamps")
        {
            Content = JsonContent.Create(body, SpeechServiceJsonContext.Default.ElevenLabsTimestampsRequest)
        };
        request.Headers.Add("xi-api-key", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await Http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync(SpeechServiceJsonContext.Default.ElevenLabsTimestampsResponse, ct)
                    ?? throw new InvalidOperationException("ElevenLabs returned no audio.");
        if (String.IsNullOrEmpty(reply.AudioBase64))
            throw new InvalidOperationException("ElevenLabs returned no audio.");

        byte[] audio;
        try
        {
            audio = Convert.FromBase64String(reply.AudioBase64);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException("ElevenLabs returned unreadable audio.", ex);
        }

        var alignment = reply.Alignment;
        var characters = alignment?.Characters ?? [];
        var starts = alignment?.CharacterStartTimesSeconds ?? [];
        var ends = alignment?.CharacterEndTimesSeconds ?? [];
        var count = Math.Min(characters.Count, Math.Min(starts.Count, ends.Count));
        var timings = Enumerable.Range(0, count)
            .Select(i => new TimestampedTranscriptCharacter { Character = characters[i], StartTime = starts[i], EndTime = ends[i] })
            .ToArray();

        return new TimestampedAudioResult
        {
            AudioData = audio,
            Characters = timings,
            Duration = TimeSpan.FromSeconds(timings.Length == 0 ? 0 : timings[^1].EndTime)
        };
    }

    /// <summary>The cloud engines return ~128 kbps MP3; fall back to a speaking-rate estimate when that gives nothing sensible.</summary>
    static TimeSpan EstimateMp3Duration(int bytes, int characters, float speed)
    {
        var fromBytes = bytes * 8d / 128_000d;
        var fromText = characters / (12d * Math.Max(0.5, speed));
        return TimeSpan.FromSeconds(fromBytes > 0.5 ? fromBytes : fromText);
    }

    /// <summary>Spreads <paramref name="duration"/> over the characters; spaces take a third and punctuation two of a letter's share.</summary>
    static TimestampedTranscriptCharacter[] EstimateCharacterTimings(string transcript, TimeSpan duration)
    {
        static double Weight(char c) => char.IsWhiteSpace(c) ? 0.33 : char.IsPunctuation(c) ? 2.0 : 1.0;

        var total = transcript.Sum(Weight);
        var perUnit = total <= 0 ? 0 : duration.TotalSeconds / total;
        var result = new TimestampedTranscriptCharacter[transcript.Length];
        var t = 0d;
        for (var i = 0; i < transcript.Length; i++)
        {
            var end = t + Weight(transcript[i]) * perUnit;
            result[i] = new TimestampedTranscriptCharacter { Character = transcript[i].ToString(), StartTime = t, EndTime = end };
            t = end;
        }
        return result;
    }

    /// <summary>Lowercase hex SHA-256 of the UTF-8 transcript (the original's TimestampedSpeech.TranscriptSha256).</summary>
    public static string TranscriptSha256(string transcript)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(transcript)));
}

/// <summary>The app data metadata kept beside a cached Reading clip.</summary>
public sealed class ReadingAudioMeta
{
    public TimestampedTranscriptCharacter[]? Characters { get; set; }
    public TimeSpan Duration { get; set; }
    public string? TranscriptSha256 { get; set; }
}

public sealed class ElevenLabsTimestampsRequest
{
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("model_id")] public string ModelId { get; set; } = "";
    [JsonPropertyName("voice_settings")] public ElevenLabsVoiceSettings? VoiceSettings { get; set; }
}

public sealed class ElevenLabsVoiceSettings
{
    [JsonPropertyName("stability")] public float Stability { get; set; }
    [JsonPropertyName("similarity_boost")] public float SimilarityBoost { get; set; }
    [JsonPropertyName("speed")] public float Speed { get; set; } = 1f;
}

public sealed class ElevenLabsTimestampsResponse
{
    [JsonPropertyName("audio_base64")] public string? AudioBase64 { get; set; }
    [JsonPropertyName("alignment")] public ElevenLabsAlignment? Alignment { get; set; }
}

public sealed class ElevenLabsAlignment
{
    [JsonPropertyName("characters")] public List<string>? Characters { get; set; }
    [JsonPropertyName("character_start_times_seconds")] public List<double>? CharacterStartTimesSeconds { get; set; }
    [JsonPropertyName("character_end_times_seconds")] public List<double>? CharacterEndTimesSeconds { get; set; }
}

[JsonSerializable(typeof(ReadingAudioMeta))]
[JsonSerializable(typeof(ElevenLabsTimestampsRequest))]
[JsonSerializable(typeof(ElevenLabsTimestampsResponse))]
internal partial class SpeechServiceJsonContext : JsonSerializerContext;
