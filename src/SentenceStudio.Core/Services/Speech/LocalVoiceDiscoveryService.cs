using Shiny;
using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using SentenceStudio.Speech;
using Shiny.Speech;

namespace SentenceStudio.Services.Speech;

/// <summary>
/// Voice lists for Settings and How Do You Say, from the text to speech engine picked in Settings (it replaces the
/// API's voice list). The same five languages as the original; a list is kept per engine and language for 24 hours.
/// While ElevenLabs is the engine and it lists nothing for a language (no key yet, or offline), the original's
/// built-in ElevenLabs voices are offered.
/// </summary>
[Singleton(Type = typeof(IVoiceDiscoveryService))]
public sealed class LocalVoiceDiscoveryService(
    ITextToSpeechService tts,
    ILogger<LocalVoiceDiscoveryService> logger) : IVoiceDiscoveryService
{
    static readonly TimeSpan CacheDuration = TimeSpan.FromHours(24);

    static readonly Dictionary<string, string> LanguageCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        { "English", "en" },
        { "French", "fr" },
        { "German", "de" },
        { "Korean", "ko" },
        { "Spanish", "es" }
    };

    static readonly VoiceInfo[] BuiltInElevenLabs =
    [
        new() { VoiceId = Voices.JiYoung, Name = "Ji-Young", Language = "Korean", Gender = "Female", Accent = "Warm" },
        new() { VoiceId = Voices.Jina, Name = "Jina", Language = "Korean", Gender = "Female", Accent = "News" },
        new() { VoiceId = Voices.Jennie, Name = "Jennie", Language = "Korean", Gender = "Female", Accent = "Youthful" },
        new() { VoiceId = Voices.Yuna, Name = "Yuna", Language = "Korean", Gender = "Female", Accent = "Storytelling" },
        new() { VoiceId = Voices.HyunBin, Name = "Hyun-Bin", Language = "Korean", Gender = "Male", Accent = "Professional" },
        new() { VoiceId = Voices.DoHyeon, Name = "Do-Hyeon", Language = "Korean", Gender = "Male", Accent = "Older" },
        new() { VoiceId = Voices.YohanKoo, Name = "Yohan Koo", Language = "Korean", Gender = "Male", Accent = "Conversational" },
        new() { VoiceId = Voices.Rachel, Name = "Rachel", Language = "English", Gender = "Female", Accent = "American" },
        new() { VoiceId = Voices.Elli, Name = "Elli", Language = "English", Gender = "Female", Accent = "American" },
        new() { VoiceId = Voices.Dorothy, Name = "Dorothy", Language = "English", Gender = "Female", Accent = "British" },
        new() { VoiceId = Voices.Antoni, Name = "Antoni", Language = "English", Gender = "Male", Accent = "American" },
        new() { VoiceId = Voices.Adam, Name = "Adam", Language = "English", Gender = "Male", Accent = "American" },
        new() { VoiceId = Voices.MultilingualAdam, Name = "Adam (multilingual)", Language = "German", Gender = "Male" },
        new() { VoiceId = Voices.MultilingualAdam, Name = "Adam (multilingual)", Language = "French", Gender = "Male" },
        new() { VoiceId = Voices.MultilingualAdam, Name = "Adam (multilingual)", Language = "Spanish", Gender = "Male" }
    ];

    readonly ConcurrentDictionary<string, (List<VoiceInfo> Voices, DateTime FetchedUtc)> cache = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> SupportedLanguages { get; } = LanguageCodes.Keys.ToList().AsReadOnly();

    public string? GetLanguageCode(string language)
        => LanguageCodes.TryGetValue(language, out var code) ? code : null;

    SpeechEngine Engine => (tts as RoutedTextToSpeech)?.Engine ?? SpeechEngine.Native;

    public async Task<List<VoiceInfo>> GetVoicesForLanguageAsync(string language, bool forceRefresh = false)
    {
        var code = this.GetLanguageCode(language);
        if (code is null)
        {
            logger.LogWarning("Unsupported language for voice discovery: {Language}", language);
            return [];
        }

        var engine = this.Engine;
        var key = $"{engine}:{language}";
        if (!forceRefresh && this.cache.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.FetchedUtc < CacheDuration)
            return cached.Voices;

        List<VoiceInfo> voices;
        try
        {
            var culture = new CultureInfo(code);
            var listed = await tts.GetVoicesAsync(culture);
            voices = listed
                .Where(v => v.Culture is null
                            || v.Culture.Equals(CultureInfo.InvariantCulture)
                            || v.Culture.TwoLetterISOLanguageName.Equals(code, StringComparison.OrdinalIgnoreCase))
                .Select(v => new VoiceInfo
                {
                    VoiceId = v.Id,
                    Name = v.Name,
                    Language = language
                })
                .ToList();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The {Engine} engine could not list voices for {Language}", engine, language);
            voices = [];
        }

        if (voices.Count == 0 && engine == SpeechEngine.ElevenLabs)
        {
            voices = BuiltInElevenLabs
                .Where(v => v.Language.Equals(language, StringComparison.OrdinalIgnoreCase))
                .Select(v => new VoiceInfo { VoiceId = v.VoiceId, Name = v.Name, Language = v.Language, Gender = v.Gender, Accent = v.Accent })
                .ToList();
        }

        if (voices.Count > 0)
            this.cache[key] = (voices, DateTime.UtcNow);

        logger.LogInformation("Found {Count} {Engine} voices for {Language}", voices.Count, engine, language);
        return voices;
    }

    public void ClearCache()
    {
        this.cache.Clear();
        logger.LogInformation("Voice cache cleared");
    }
}
