using SentenceStudio.Abstractions;

namespace SentenceStudio.Services;

/// <summary>
/// Says a phrase with whichever speech engine is picked in Settings. An engine that returns audio goes through the
/// owner's <see cref="UiSpeechClipCache"/> (synthesized once, then played from AudioCache) and plays in
/// <paramref name="session"/>; an engine that cannot (the device's own voice) speaks through
/// <see cref="ElevenLabsSpeechService.SpeakAsync"/>, which also works offline.
/// </summary>
public static class UiSpeechPlayback
{
    /// <summary>
    /// Plays <paramref name="text"/>. Returns once a clip has started (cache path) or once the device has finished
    /// speaking (native path). <see cref="UiSpeechClipStatus.Offline"/> / <see cref="UiSpeechClipStatus.Failed"/> come
    /// from the cache path only. A clip still being made when <paramref name="playback"/> is cancelled is finished and
    /// cached (it runs for <paramref name="lifetime"/>), but not played.
    /// </summary>
    public static async Task<UiSpeechClipStatus> PlayAsync(
        UiSpeechClipCache cache,
        ElevenLabsSpeechService speech,
        IAudioPlayerFactory players,
        UiAudioPlayerSession session,
        string text,
        string voiceId,
        float speed,
        bool isOnline,
        string filePrefix,
        CancellationToken lifetime,
        CancellationToken playback)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (!speech.CanSynthesizeToStream)
        {
            session.Stop();
            await speech.SpeakAsync(text, voiceId, speed, playback);
            return UiSpeechClipStatus.Ready;
        }

        var clip = await cache.GetOrCreateAsync(
            text,
            voiceId,
            isOnline,
            filePrefix,
            (voice, token) => speech.TextToSpeechAsync(text, voice, 0.5f, 0.75f, speed, cancellationToken: token),
            lifetime);
        playback.ThrowIfCancellationRequested();
        if (clip.Status != UiSpeechClipStatus.Ready)
            return clip.Status;

        session.CreatePlayer(players, new MemoryStream(clip.Audio!)).Play();
        return UiSpeechClipStatus.Ready;
    }

    /// <summary>True when <paramref name="text"/> can be heard now: the device's voice, a connection, or a cached clip.</summary>
    public static async Task<bool> CanPlayAsync(
        ElevenLabsSpeechService speech,
        StreamHistoryRepository history,
        IFileSystemService files,
        bool isOnline,
        string text,
        string voiceId)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        if (!speech.CanSynthesizeToStream || isOnline)
            return true;

        var cached = await history.GetStreamHistoryByPhraseAndVoiceAsync(text, voiceId);
        return UiSpeechClipCache.ResolveEntry(files.AppDataDirectory, cached) is not null;
    }

    /// <summary>Stops a clip in <paramref name="session"/> and anything the device is saying.</summary>
    public static async Task StopAsync(ElevenLabsSpeechService speech, UiAudioPlayerSession session)
    {
        try
        {
            session.Stop();
        }
        finally
        {
            if (!speech.CanSynthesizeToStream)
                await speech.StopAsync();
        }
    }
}
