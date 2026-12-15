using System.Text;
using Microsoft.Extensions.Logging;
using SentenceStudio.Settings;
using Shiny;
using Shiny.DocumentDb;

namespace SentenceStudio.Services;

/// <summary>Where a video's translations come from, in order of preference.</summary>
public enum SubtitleTranslationPlan
{
    /// <summary>YouTube has a caption track in the learner's language (or English): use it.</summary>
    YouTubeTrack,

    /// <summary>No such track, and an AI is set up: translate the lines in batches, once.</summary>
    Ai,

    /// <summary>No track and no AI: target-language subtitles only.</summary>
    None
}

/// <summary>
/// Timed captions for video resources: fetches YouTube's caption tracks (captions only, never the video or audio
/// streams), lines up a native-language track with the target one, translates what is left with the AI, and stores
/// the result as one <see cref="VideoSubtitles"/> document per resource.
/// </summary>
[Singleton(AsSelf = true)]
public class VideoSubtitleService(
    IDocumentStore store,
    IYouTubeImportService youtube,
    IAiService ai,
    ISettingsService settings,
    ILogger<VideoSubtitleService> logger
)
{
    /// <summary>Lines sent to the AI per request.</summary>
    public const int TranslationBatchSize = 40;

    public Task<VideoSubtitles?> GetAsync(string resourceId, CancellationToken ct = default)
        => store.Get<VideoSubtitles>(resourceId, cancellationToken: ct);

    public async Task SaveAsync(VideoSubtitles subtitles, CancellationToken ct = default)
    {
        subtitles.UpdatedAt = DateTime.UtcNow;
        if (subtitles.CreatedAt == default)
            subtitles.CreatedAt = subtitles.UpdatedAt;
        // a full replace: Upsert merges, which would keep a translation (or source) this save clears
        var existing = await store.Get<VideoSubtitles>(subtitles.Id, cancellationToken: ct);
        if (existing is null)
            await store.Insert(subtitles, cancellationToken: ct);
        else
            await store.Update(subtitles, cancellationToken: ct);
    }

    /// <summary>
    /// The resource's stored captions, fetched from YouTube and stored the first time (videos imported before captions
    /// were kept). Null when the fetch failed (offline, rate limited): nothing is stored, so the next open tries again.
    /// A video without captions is stored with <see cref="VideoSubtitles.HasCaptions"/> false and not fetched again.
    /// </summary>
    public async Task<VideoSubtitles?> EnsureAsync(LearningResource resource, CancellationToken ct = default)
    {
        var existing = await this.GetAsync(resource.Id, ct);
        if (existing is not null)
            return existing;

        if (String.IsNullOrWhiteSpace(resource.MediaUrl))
            return null;

        var nativeLanguage = await this.NativeLanguageFor(resource.UserProfileId, ct);
        return await this.FetchAndSaveAsync(resource.Id, resource.MediaUrl, resource.Language, nativeLanguage, null, ct);
    }

    /// <summary>Fetches the captions for a video and stores them for the resource; null (and nothing stored) on failure.</summary>
    public async Task<VideoSubtitles?> FetchAndSaveAsync(
        string resourceId,
        string videoUrl,
        string? language,
        string? nativeLanguage,
        IReadOnlyList<TranscriptTrack>? knownTracks = null,
        CancellationToken ct = default)
    {
        try
        {
            var subtitles = await this.FetchAsync(videoUrl, language, nativeLanguage, knownTracks, ct);
            subtitles.Id = resourceId;
            await this.SaveAsync(subtitles, ct);
            logger.LogInformation("Stored {Count} caption lines for resource {ResourceId} (translations: {Source})",
                subtitles.Segments.Count, resourceId, subtitles.TranslationSource ?? "none");
            return subtitles;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not fetch captions for resource {ResourceId}", resourceId);
            return null;
        }
    }

    /// <summary>Downloads the target-language track and, when there is one, the learner's-language track (not stored).</summary>
    public async Task<VideoSubtitles> FetchAsync(
        string videoUrl,
        string? language,
        string? nativeLanguage,
        IReadOnlyList<TranscriptTrack>? knownTracks = null,
        CancellationToken ct = default)
    {
        var tracks = knownTracks ?? await youtube.GetAvailableTranscriptsAsync(videoUrl, ct);
        var subtitles = new VideoSubtitles
        {
            VideoId = TryVideoId(videoUrl),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var target = PickTargetTrack(tracks, language);
        if (target is null)
            return subtitles;

        var segments = SubtitleTimeline.Normalize(await youtube.DownloadCaptionSegmentsAsync(target, ct));
        subtitles.HasCaptions = segments.Count > 0;
        subtitles.LanguageCode = target.LanguageCode;
        subtitles.IsAutoGenerated = target.IsAutoGenerated;
        subtitles.Segments = segments;

        var native = PickNativeTrack(tracks, nativeLanguage, target.LanguageCode);
        if (native is not null && segments.Count > 0)
        {
            try
            {
                var nativeSegments = await youtube.DownloadCaptionSegmentsAsync(native, ct);
                SubtitleTimeline.AlignTranslations(segments, nativeSegments);
                subtitles.TranslationLanguageCode = native.LanguageCode;
                subtitles.TranslationSource = SubtitleTranslationSource.YouTube;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // the translations are a nicety: the target captions still stand, and the AI can fill them in
                logger.LogWarning(ex, "Could not download the {Language} caption track", native.LanguageCode);
            }
        }
        return subtitles;
    }

    /// <summary>Whether the app's AI client is set up (translations can be generated).</summary>
    public bool HasAi => settings.Current.HasAi;

    /// <summary>
    /// Translates the lines that have no translation yet with the AI, <see cref="TranslationBatchSize"/> at a time,
    /// saving after every batch (a closed page keeps what was done). Reports progress from 0 to 1.
    /// Throws <see cref="AiNotConfiguredException"/> when no AI is set up.
    /// </summary>
    public async Task<int> TranslateMissingAsync(
        VideoSubtitles subtitles,
        string? targetLanguage,
        string? nativeLanguage,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (!this.HasAi)
            throw new AiNotConfiguredException();

        var missing = Enumerable.Range(0, subtitles.Segments.Count)
            .Where(i => String.IsNullOrWhiteSpace(subtitles.Segments[i].Translation))
            .ToList();
        if (missing.Count == 0)
        {
            progress?.Report(1);
            return 0;
        }

        var native = String.IsNullOrWhiteSpace(nativeLanguage) ? "English" : nativeLanguage;
        var target = String.IsNullOrWhiteSpace(targetLanguage) ? "Korean" : targetLanguage;
        var translated = 0;
        var batches = missing.Chunk(TranslationBatchSize).ToList();
        for (var b = 0; b < batches.Count; b++)
        {
            ct.ThrowIfCancellationRequested();
            var batch = batches[b];
            var prompt = BuildTranslationPrompt(subtitles.Segments, batch, target, native);
            var reply = await ai.SendPrompt<SubtitleTranslationBatch>(prompt);
            var byIndex = (reply?.Lines ?? [])
                .Where(x => !String.IsNullOrWhiteSpace(x.Translation))
                .GroupBy(x => x.Index)
                .ToDictionary(x => x.Key, x => x.First().Translation.Trim());

            foreach (var index in batch.Where(byIndex.ContainsKey))
            {
                subtitles.Segments[index].Translation = byIndex[index];
                translated++;
            }

            subtitles.TranslationLanguageCode ??= SubtitleTimeline.LanguageCode(native);
            subtitles.TranslationSource ??= SubtitleTranslationSource.Ai;
            await this.SaveAsync(subtitles, ct);
            progress?.Report((b + 1) / (double)batches.Count);
        }
        return translated;
    }

    static string BuildTranslationPrompt(IReadOnlyList<SubtitleSegment> segments, IReadOnlyList<int> batch, string target, string native)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"These are consecutive {target} subtitle lines from one video, numbered.");
        sb.AppendLine($"Translate each line into natural, concise {native} for a language learner.");
        sb.AppendLine("Use the neighbouring lines for context, but translate each line on its own; never merge or skip lines.");
        sb.AppendLine("Return one entry per line with the same index.");
        sb.AppendLine();
        foreach (var index in batch)
            sb.AppendLine($"{index}: {segments[index].Text.Replace('\n', ' ')}");
        return sb.ToString();
    }

    /// <summary>
    /// The order translations are found in: YouTube's track in the learner's language (or English), then the AI,
    /// then none (target-language subtitles only).
    /// </summary>
    public static SubtitleTranslationPlan ChooseTranslation(bool hasNativeTrack, bool hasAi)
        => hasNativeTrack ? SubtitleTranslationPlan.YouTubeTrack
            : hasAi ? SubtitleTranslationPlan.Ai
            : SubtitleTranslationPlan.None;

    /// <summary>The target language's track: a manual one first, then auto-generated; null when there is neither.</summary>
    public static TranscriptTrack? PickTargetTrack(IReadOnlyList<TranscriptTrack> tracks, string? language)
    {
        var code = SubtitleTimeline.LanguageCode(String.IsNullOrWhiteSpace(language) ? "Korean" : language);
        var matching = tracks.Where(t => MatchesLanguage(t, language, code)).ToList();
        return matching.FirstOrDefault(t => !t.IsAutoGenerated) ?? matching.FirstOrDefault();
    }

    /// <summary>
    /// The track to take translations from: the learner's language (manual, then auto-generated), then English the
    /// same way; never the target language itself. Null when YouTube has none.
    /// </summary>
    public static TranscriptTrack? PickNativeTrack(IReadOnlyList<TranscriptTrack> tracks, string? nativeLanguage, string? targetCode)
    {
        var candidates = tracks
            .Where(t => String.IsNullOrEmpty(targetCode) || !t.LanguageCode.StartsWith(targetCode, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var native = String.IsNullOrWhiteSpace(nativeLanguage) ? "English" : nativeLanguage;
        var languages = new[] { native, "English" }.Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var language in languages)
        {
            var code = SubtitleTimeline.LanguageCode(language);
            var matching = candidates.Where(t => MatchesLanguage(t, language, code)).ToList();
            var pick = matching.FirstOrDefault(t => !t.IsAutoGenerated) ?? matching.FirstOrDefault();
            if (pick is not null)
                return pick;
        }
        return null;
    }

    static bool MatchesLanguage(TranscriptTrack track, string? language, string code)
        => track.LanguageCode.StartsWith(code, StringComparison.OrdinalIgnoreCase)
           || (!String.IsNullOrWhiteSpace(language) && track.LanguageName.Contains(language, StringComparison.OrdinalIgnoreCase));

    async Task<string> NativeLanguageFor(string? userProfileId, CancellationToken ct)
    {
        if (String.IsNullOrWhiteSpace(userProfileId))
            return "English";
        var profile = await store.Get<UserProfile>(userProfileId, cancellationToken: ct);
        return String.IsNullOrWhiteSpace(profile?.NativeLanguage) ? "English" : profile.NativeLanguage;
    }

    static string? TryVideoId(string videoUrl)
    {
        try
        {
            return YoutubeExplode.Videos.VideoId.Parse(videoUrl).Value;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>Pure helpers over a list of caption lines: cleanup, position lookup, aligning a second language.</summary>
public static class SubtitleTimeline
{
    /// <summary>
    /// Sorted by start, empty lines dropped, repeated lines merged, and each line ended no later than the next one
    /// starts (auto-generated tracks overlap as they roll).
    /// </summary>
    public static List<SubtitleSegment> Normalize(IEnumerable<SubtitleSegment> segments)
    {
        var sorted = segments
            .Where(x => !String.IsNullOrWhiteSpace(x.Text))
            .Select(x => new SubtitleSegment
            {
                Start = Math.Max(0, x.Start),
                Duration = Math.Max(0, x.Duration),
                Text = x.Text.Replace('\n', ' ').Trim(),
                Translation = x.Translation
            })
            .OrderBy(x => x.Start)
            .ToList();

        var result = new List<SubtitleSegment>();
        foreach (var segment in sorted)
        {
            var previous = result.Count > 0 ? result[^1] : null;
            if (previous is not null && previous.Text == segment.Text)
                previous.Duration = Math.Max(previous.Duration, segment.End - previous.Start);
            else
                result.Add(segment);
        }

        for (var i = 0; i < result.Count - 1; i++)
        {
            var next = result[i + 1].Start;
            if (next > result[i].Start && result[i].End > next)
                result[i].Duration = next - result[i].Start;
        }
        return result;
    }

    /// <summary>
    /// The line playing at <paramref name="position"/> seconds: the last one started by then (a line stays up through
    /// a gap until the next starts). -1 before the first line.
    /// </summary>
    public static int IndexAt(IReadOnlyList<SubtitleSegment> segments, double position)
    {
        var lo = 0;
        var hi = segments.Count - 1;
        var found = -1;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (segments[mid].Start <= position + 0.05)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return found;
    }

    /// <summary>
    /// Fills each target line's <see cref="SubtitleSegment.Translation"/> from a second track with its own timings:
    /// every native line goes to the target line its midpoint falls in; a target line left without one takes the
    /// native line it overlaps most.
    /// </summary>
    public static void AlignTranslations(IReadOnlyList<SubtitleSegment> target, IReadOnlyList<SubtitleSegment> native)
    {
        if (target.Count == 0)
            return;

        var assigned = new List<string>[target.Count];
        for (var i = 0; i < assigned.Length; i++)
            assigned[i] = [];

        var usable = native.Where(x => !String.IsNullOrWhiteSpace(x.Text)).OrderBy(x => x.Start).ToList();
        foreach (var line in usable)
        {
            var index = IndexAt(target, line.Start + line.Duration / 2);
            assigned[Math.Max(0, index)].Add(line.Text.Replace('\n', ' ').Trim());
        }

        for (var i = 0; i < target.Count; i++)
        {
            var segment = target[i];
            if (assigned[i].Count > 0)
            {
                segment.Translation = String.Join(" ", assigned[i]);
            }
            else
            {
                var best = usable
                    .Select(x => (Line: x, Overlap: Math.Min(x.End, segment.End) - Math.Max(x.Start, segment.Start)))
                    .Where(x => x.Overlap > 0)
                    .OrderByDescending(x => x.Overlap)
                    .FirstOrDefault();
                segment.Translation = best.Line?.Text.Replace('\n', ' ').Trim();
            }
        }
    }

    /// <summary>A language name ("Korean") or tag ("ko-KR") as a two-letter code.</summary>
    public static string LanguageCode(string language)
    {
        var trimmed = language.Trim();
        if (trimmed.Length == 2 || (trimmed.Length > 2 && (trimmed[2] == '-' || trimmed[2] == '_')))
            return trimmed[..2].ToLowerInvariant();

        return trimmed.ToLowerInvariant() switch
        {
            "korean" => "ko",
            "english" => "en",
            "japanese" => "ja",
            "spanish" => "es",
            "chinese" => "zh",
            "french" => "fr",
            "german" => "de",
            "italian" => "it",
            "portuguese" => "pt",
            "russian" => "ru",
            "vietnamese" => "vi",
            "thai" => "th",
            _ => trimmed.Length >= 2 ? trimmed[..2].ToLowerInvariant() : trimmed.ToLowerInvariant()
        };
    }
}
