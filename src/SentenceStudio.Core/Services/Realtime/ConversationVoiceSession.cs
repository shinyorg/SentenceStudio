using System.Globalization;
using Microsoft.Extensions.Logging;
using Shiny.AiConversation;
using Shiny.AiConversation.Voice;
using Shiny.Speech;

namespace SentenceStudio.Services.Realtime;

/// <summary>
/// How fast the partner speaks, and how long the learner may pause before the partner answers
/// (the silence that ends the learner's turn).
/// </summary>
public sealed record ConversationVoicePace(float Speed, TimeSpan PauseBeforeReply)
{
    /// <summary>Normal speed, half a second of silence.</summary>
    public static ConversationVoicePace Default { get; } = new(1f, TimeSpan.FromMilliseconds(500));

    /// <summary>The speech rate handed to text to speech (0.25 to 1.5).</summary>
    internal float ProviderSpeed => float.IsFinite(this.Speed) ? Math.Clamp(this.Speed, 0.25f, 1.5f) : 1f;

    /// <summary>The recognizer's silence timeout (0.2 to 5 seconds).</summary>
    internal TimeSpan ProviderPause => this.PauseBeforeReply < TimeSpan.FromMilliseconds(200)
        ? TimeSpan.FromMilliseconds(200)
        : this.PauseBeforeReply > TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : this.PauseBeforeReply;
}

/// <summary>
/// A live voice conversation: the learner speaks, the partner answers aloud, transcripts come out as events.
/// The session owns the microphone and the speaker (Shiny.Speech through Shiny.AiConversation.Voice), so the
/// page no longer pumps audio in or plays audio out.
/// </summary>
public interface IConversationVoiceSession : IAsyncDisposable
{
    /// <summary>The learner started speaking (the first partial transcript of an utterance).</summary>
    event Action? SpeechStarted;

    /// <summary>A learner turn was committed. Argument: item (message) id.</summary>
    event Action<string>? UserTurnStarted;

    /// <summary>A learner turn was transcribed. Arguments: item id, transcript.</summary>
    event Action<string, string>? UserTranscriptCompleted;

    /// <summary>Partial partner transcript. Arguments: item id, text delta.</summary>
    event Action<string, string>? AssistantTranscriptDelta;

    /// <summary>Final partner transcript. Arguments: item id, full text.</summary>
    event Action<string, string>? AssistantTranscriptCompleted;

    /// <summary>
    /// The vocabulary tool ran. Arguments: the term, and the matching saved words as
    /// "target = native" (empty when the term is not in the learner's list).
    /// </summary>
    event Action<string, IReadOnlyList<string>>? ToolInvoked;

    /// <summary>Speech, recognition or the model failed. Argument: message.</summary>
    event Action<string>? Failed;

    /// <summary>The session is gone (its event streams ended) before it was disposed.</summary>
    event Action? Ended;

    /// <summary>The microphone/speaker state changed (Listening, Thinking, Speaking, Off...).</summary>
    event Action<VoiceState>? StateChanged;

    /// <summary>The current microphone/speaker state.</summary>
    VoiceState State { get; }

    /// <summary>
    /// Starts the conversation. With <paramref name="readAloud"/>, the partner first says that line (its own last
    /// message) word for word; no transcript is raised for it, since the page already shows it. Without it, the
    /// partner speaks first in its own words. Then the session listens hands-free.
    /// </summary>
    Task BeginAsync(string? readAloud = null);

    /// <summary>Changes the partner's speaking speed and the pause before it answers; applies from its next turn.</summary>
    Task SetPaceAsync(ConversationVoicePace pace);

    /// <summary>Listens now; while the partner speaks, stops it (recording what was heard) and listens.</summary>
    Task PushToTalkAsync();

    /// <summary>Stops the partner's current reply.</summary>
    Task StopSpeakingAsync();

    /// <summary>Releases the microphone and speaker until <see cref="ResumeAsync"/>.</summary>
    Task PauseAsync();

    /// <summary>Resumes after <see cref="PauseAsync"/> and listens again.</summary>
    Task ResumeAsync();
}

/// <summary>
/// One live voice conversation for the Conversation activity: an <see cref="IAiSession"/> (profile
/// <see cref="ConversationVoiceService.Profile"/>) driven by its own <see cref="IVoiceConversation"/>.
/// Instructions and the read-only vocabulary tool are added to every turn by <see cref="ConversationVoiceInterceptor"/>.
/// It never writes learner data; the page decides what to show and keep. Created by
/// <see cref="IConversationVoiceService.StartAsync"/>.
/// </summary>
public sealed class ConversationVoiceSession : IConversationVoiceSession
{
    /// <summary>The tool the instructions tell the partner to call.</summary>
    public const string ToolName = "lookup_my_vocabulary";

    /// <summary>The hidden prompt that makes the partner open the conversation.</summary>
    const string OpeningPrompt = "(The learner has joined the voice conversation. Open it now with one short, friendly line.)";

    readonly IAiSession session;
    readonly IVoiceConversation voice;
    readonly ITextToSpeechService textToSpeech;
    readonly Func<string, Task> release;
    readonly ILogger logger;
    readonly CancellationTokenSource cts = new();
    readonly object gate = new();
    readonly CultureInfo? culture;

    VoiceOptions options;
    ConversationVoicePace pace;
    ConversationVoicePace? pendingPace;
    bool began;
    bool handsFree;
    bool paused;
    bool reattaching;
    bool inUtterance;
    string? assistantItemId;
    int disposed;
    Task? voiceLoop;
    Task? sessionLoop;

    internal ConversationVoiceSession(
        IAiSession session,
        IVoiceConversation voice,
        ITextToSpeechService textToSpeech,
        string instructions,
        string targetLanguage,
        IReadOnlyList<VocabularyWord> vocabulary,
        ConversationVoicePace pace,
        Func<string, Task> release,
        ILogger logger)
    {
        this.session = session;
        this.voice = voice;
        this.textToSpeech = textToSpeech;
        this.Instructions = instructions;
        this.TargetLanguage = targetLanguage;
        this.Vocabulary = vocabulary;
        this.pace = pace;
        this.release = release;
        this.logger = logger;
        this.culture = ToCulture(targetLanguage);
        this.options = this.BuildOptions(pace);
    }

    public event Action? SpeechStarted;
    public event Action<string>? UserTurnStarted;
    public event Action<string, string>? UserTranscriptCompleted;
    public event Action<string, string>? AssistantTranscriptDelta;
    public event Action<string, string>? AssistantTranscriptCompleted;
    public event Action<string, IReadOnlyList<string>>? ToolInvoked;
    public event Action<string>? Failed;
    public event Action? Ended;
    public event Action<VoiceState>? StateChanged;

    /// <summary>The AI session behind this conversation (its id, history paging).</summary>
    public IAiSession Session => this.session;

    /// <summary>The system instructions rendered from Conversation.voice.scriban-txt.</summary>
    public string Instructions { get; }

    public string TargetLanguage { get; }

    /// <summary>The learner's saved words the vocabulary tool searches.</summary>
    public IReadOnlyList<VocabularyWord> Vocabulary { get; }

    public VoiceState State { get; private set; } = VoiceState.Off;

    /// <summary>Attaches the voice conversation and starts the event loops (called once by the service).</summary>
    internal async Task AttachAsync(CancellationToken cancellationToken)
    {
        await this.voice.Attach(this.session, this.options, cancellationToken).ConfigureAwait(false);
        var token = this.cts.Token;
        this.voiceLoop = Task.Run(() => this.VoiceLoopAsync(token), CancellationToken.None);
        this.sessionLoop = Task.Run(() => this.SessionLoopAsync(token), CancellationToken.None);
    }

    public async Task BeginAsync(string? readAloud = null)
    {
        lock (this.gate)
        {
            if (this.disposed != 0 || this.began)
                return;
            this.began = true;
        }

        var token = this.cts.Token;
        try
        {
            if (String.IsNullOrWhiteSpace(readAloud))
                await this.OpenWithPartnerLineAsync(token).ConfigureAwait(false);
            else
                await this.SpeakAsync(readAloud.Trim(), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Conversation voice could not open the conversation");
            this.Failed?.Invoke(ex.Message);
        }

        lock (this.gate)
            this.handsFree = this.disposed == 0;

        if (this.handsFree && !this.paused)
            await this.ListenAsync().ConfigureAwait(false);
    }

    public Task SetPaceAsync(ConversationVoicePace pace)
    {
        ArgumentNullException.ThrowIfNull(pace);
        lock (this.gate)
        {
            if (this.disposed != 0)
                return Task.CompletedTask;

            // speed applies to the next sentence spoken
            this.voice.TextToSpeech = this.SpeechOptions(pace);
            if (pace.ProviderPause != this.pace.ProviderPause)
                this.pendingPace = pace;   // the recognizer's silence is fixed per attach: re-attached at the next idle moment
            this.pace = pace;
        }
        return Task.CompletedTask;
    }

    public Task PushToTalkAsync() => this.ListenAsync();

    public Task StopSpeakingAsync()
    {
        if (Volatile.Read(ref this.disposed) != 0)
            return Task.CompletedTask;
        _ = this.textToSpeech.StopAsync();
        return this.voice.StopSpeaking();
    }

    public async Task PauseAsync()
    {
        lock (this.gate)
        {
            if (this.disposed != 0)
                return;
            this.paused = true;
        }
        await this.voice.Pause().ConfigureAwait(false);
    }

    public async Task ResumeAsync()
    {
        lock (this.gate)
        {
            if (this.disposed != 0)
                return;
            this.paused = false;
        }
        await this.voice.Resume().ConfigureAwait(false);
        if (this.handsFree)
            await this.ListenAsync().ConfigureAwait(false);
    }

    async Task ListenAsync()
    {
        if (Volatile.Read(ref this.disposed) != 0)
            return;
        try
        {
            await this.voice.PushToTalk(this.cts.Token).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            // detached between the check and the call (closing or re-attaching)
            this.logger.LogDebug(ex, "Conversation voice could not listen");
        }
    }

    /// <summary>The partner opens in its own words: one hidden turn whose reply is spoken.</summary>
    async Task OpenWithPartnerLineAsync(CancellationToken token)
    {
        var turn = this.session.Send(AiInput.Text(OpeningPrompt, MessageSource.Interceptor), token);
        var result = await turn.Completion.ConfigureAwait(false);
        if (result.Outcome == AiTurnOutcome.Failed)
            throw result.Error ?? new InvalidOperationException("The partner could not open the conversation.");

        var line = result.Reply?.Text;
        if (!String.IsNullOrWhiteSpace(line))
            await this.SpeakAsync(line, token).ConfigureAwait(false);
    }

    async Task SpeakAsync(string text, CancellationToken token)
    {
        this.SetState(VoiceState.Speaking);
        try
        {
            await this.textToSpeech.SpeakAsync(text, this.SpeechOptions(this.pace), token).ConfigureAwait(false);
        }
        finally
        {
            this.SetState(this.voice.State);
        }
    }

    async Task VoiceLoopAsync(CancellationToken token)
    {
        try
        {
            await foreach (var e in this.voice.GetEvents(token).ConfigureAwait(false))
                await this.OnVoiceEventAsync(e).ConfigureAwait(false);

            this.OnStreamEnded(token, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            this.OnStreamEnded(token, ex);
        }
    }

    async Task OnVoiceEventAsync(VoiceEvent e)
    {
        switch (e)
        {
            case VoiceStateChanged changed:
                this.SetState(changed.State);
                if (changed.State == VoiceState.Off)
                    await this.OnIdleAsync().ConfigureAwait(false);
                break;

            case InterimTranscript when !this.inUtterance:
                this.inUtterance = true;
                this.SpeechStarted?.Invoke();
                break;

            case FinalTranscript:
                this.inUtterance = false;
                break;

            case VoiceError error:
                this.logger.LogWarning(error.Error, "Conversation voice reported an error");
                this.Failed?.Invoke(error.Error.Message);
                break;
        }
    }

    /// <summary>
    /// The voice loop went idle (push-to-talk mode, nothing heard or a reply finished): apply a new pause and,
    /// hands-free, listen again, as the realtime partner did.
    /// </summary>
    async Task OnIdleAsync()
    {
        this.inUtterance = false;
        ConversationVoicePace? next;
        lock (this.gate)
        {
            if (this.disposed != 0 || this.reattaching || !this.handsFree || this.paused)
                return;
            next = this.pendingPace;
            this.pendingPace = null;
            this.reattaching = next != null;
        }

        if (next != null)
        {
            try
            {
                await this.voice.Detach().ConfigureAwait(false);
                this.options = this.BuildOptions(next);
                await this.voice.Attach(this.session, this.options, this.cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                this.logger.LogWarning(ex, "Conversation voice could not change the pause before replies");
            }
            finally
            {
                lock (this.gate)
                    this.reattaching = false;
            }
        }
        await this.ListenAsync().ConfigureAwait(false);
    }

    async Task SessionLoopAsync(CancellationToken token)
    {
        try
        {
            await foreach (var e in this.session.GetEvents(token).ConfigureAwait(false))
                this.OnSessionEvent(e);

            this.OnStreamEnded(token, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            this.OnStreamEnded(token, ex);
        }
    }

    void OnSessionEvent(AiSessionEvent e)
    {
        switch (e)
        {
            // only what the learner said aloud; the hidden opening prompt is not a learner turn
            case MessageAdded { Message: { Role: MessageRole.User, Source: MessageSource.Voice or MessageSource.ChoiceAnswer } message }:
                this.UserTurnStarted?.Invoke(message.MessageId);
                this.UserTranscriptCompleted?.Invoke(message.MessageId, message.Text?.Trim() ?? "");
                break;

            case MessageAdded { Message: { Role: MessageRole.Assistant } message }:
                this.assistantItemId = message.MessageId;
                break;

            case TurnEventOccurred { Event: TextDelta delta } when this.assistantItemId != null:
                this.AssistantTranscriptDelta?.Invoke(this.assistantItemId, delta.Text);
                break;

            case MessageUpdated { Message: { Role: MessageRole.Assistant, Status: not MessageStatus.Streaming and not MessageStatus.Failed } message }:
                // an interrupted reply reports what the learner actually heard
                var text = message.Status == MessageStatus.Interrupted && !String.IsNullOrWhiteSpace(message.SpokenText)
                    ? message.SpokenText
                    : message.Text;
                this.AssistantTranscriptCompleted?.Invoke(message.MessageId, text?.Trim() ?? "");
                if (this.assistantItemId == message.MessageId)
                    this.assistantItemId = null;
                break;

            case SessionError error:
                this.logger.LogWarning(error.Error, "Conversation voice session error");
                this.Failed?.Invoke(error.Error.Message);
                break;
        }
    }

    void OnStreamEnded(CancellationToken token, Exception? ex)
    {
        if (token.IsCancellationRequested)
            return;

        if (ex != null)
        {
            this.logger.LogError(ex, "Conversation voice session ended unexpectedly");
            this.Failed?.Invoke(ex.Message);
        }
        else
        {
            this.logger.LogInformation("Conversation voice session closed");
        }
        this.Ended?.Invoke();
    }

    void SetState(VoiceState state)
    {
        if (this.State == state)
            return;
        this.State = state;
        this.StateChanged?.Invoke(state);
    }

    /// <summary>Runs the vocabulary tool (called by <see cref="ConversationVoiceInterceptor"/>).</summary>
    internal string LookUp(string term)
    {
        var needle = (term ?? "").Trim();
        if (needle.Length == 0)
            return "No word was given.";

        var matches = this.Vocabulary
            .Where(w => Matches(w.TargetLanguageTerm, needle) || Matches(w.Lemma, needle) || Matches(w.NativeLanguageTerm, needle))
            .OrderByDescending(w => String.Equals(w.TargetLanguageTerm, needle, StringComparison.OrdinalIgnoreCase))
            .Take(3)
            .Select(w => $"{w.TargetLanguageTerm} = {w.NativeLanguageTerm}")
            .ToList();

        var result = matches.Count == 0
            ? $"'{needle}' is not in the learner's saved vocabulary."
            : $"In the learner's saved vocabulary: {String.Join("; ", matches)}";

        this.logger.LogInformation("Voice tool {Tool} looked up a term: {Count} match(es)", ToolName, matches.Count);
        this.ToolInvoked?.Invoke(needle, matches);
        return result;
    }

    static bool Matches(string? candidate, string needle) =>
        !String.IsNullOrWhiteSpace(candidate)
        && (candidate.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || (needle.Length >= 2 && needle.Contains(candidate.Trim(), StringComparison.OrdinalIgnoreCase)));

    VoiceOptions BuildOptions(ConversationVoicePace voicePace) => new()
    {
        WakeWord = null,                             // hands-free through push-to-talk after each reply
        Interruption = InterruptionMode.QuietWords,  // the learner can say "stop"; echo cancellation on
        Acknowledgement = AiAcknowledgement.Full,
        ToolAcknowledgement = null,                  // an English "One moment." has no place in a Korean conversation
        FollowUpTimeout = TimeSpan.FromSeconds(30),
        SpeechToText = new SpeechRecognitionOptions
        {
            Culture = this.culture,
            SilenceTimeout = voicePace.ProviderPause
        },
        TextToSpeech = this.SpeechOptions(voicePace)
    };

    TextToSpeechOptions SpeechOptions(ConversationVoicePace voicePace) => new()
    {
        Culture = this.culture,
        SpeechRate = voicePace.ProviderSpeed
    };

    static CultureInfo? ToCulture(string language)
    {
        var iso = ToIsoLanguage(language);
        if (iso == null)
            return null;
        try
        {
            return CultureInfo.GetCultureInfo(iso);
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Maps the app's language names to ISO 639-1 codes for recognition. Unknown names auto-detect.</summary>
    public static string? ToIsoLanguage(string language) => language?.Trim().ToLowerInvariant() switch
    {
        "korean" => "ko",
        "japanese" => "ja",
        "chinese" or "mandarin" => "zh",
        "spanish" => "es",
        "french" => "fr",
        "german" => "de",
        "italian" => "it",
        "portuguese" => "pt",
        "english" => "en",
        "vietnamese" => "vi",
        _ => null,
    };

    public async ValueTask DisposeAsync()
    {
        lock (this.gate)
        {
            if (this.disposed != 0)
                return;
            this.disposed = 1;
        }

        this.cts.Cancel();
        try
        {
            await this.textToSpeech.StopAsync().ConfigureAwait(false);
            await this.voice.DisposeAsync().ConfigureAwait(false);   // this session's own voice conversation
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "Conversation voice did not stop cleanly");
        }

        foreach (var loop in new[] { this.voiceLoop, this.sessionLoop }.Where(x => x != null))
        {
            try
            {
                await loop!.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.logger.LogDebug(ex, "Conversation voice event loop ended with an error while closing");
            }
        }

        try
        {
            await this.session.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await this.release(this.session.SessionId).ConfigureAwait(false);
            this.cts.Dispose();
        }
    }
}
