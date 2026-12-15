using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Services.Progress;
using SentenceStudio.Services.Realtime;
using SentenceStudio.Services.Timer;
using Shiny;
using Shiny.AiConversation;
using Shiny.AiConversation.Voice;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Conversations;

/// <summary>One line of a voice conversation's transcript.</summary>
public partial class VoiceLine(string id, bool isUser, string speaker, string text) : ObservableObject
{
    public string Id { get; } = id;
    public bool IsUser { get; } = isUser;
    public string Speaker { get; } = speaker;
    [ObservableProperty] public partial string Text { get; set; } = text;
}

/// <summary>
/// The original Conversation page: role-play with a scenario's persona. The chat is a Shiny.AiConversation session
/// (profile per scenario; <see cref="ConversationScenarioInterceptor"/> supplies the persona) shown by AiChatView.
/// Each learner message is graded as before by <see cref="ConversationService.ContinueConversation"/> (grammar
/// corrections, comprehension, vocabulary scoring). Voice mode runs on <see cref="IConversationVoiceService"/>.
/// </summary>
[ShellMap<ConversationPage>("Conversation")]
public partial class ConversationViewModel(
    IAiSessionManager sessions,
    IScenarioService scenarioService,
    ConversationService conversationService,
    IConversationVoiceService voiceService,
    UserProfileRepository profiles,
    LearningResourceRepository resources,
    VocabularyProgressService progress,
    ProgressCacheService cache,
    IPreferencesService preferences,
    SpeechVoicePreferences voicePreferences,
    ElevenLabsSpeechService speech,
    IActivityTimerService activityTimer,
    IFileSystemService fileSystem,
    INavigator navigator,
    IDialogs dialogs,
    IToaster toaster,
    ILogger<ConversationViewModel> logger
) : ObservableObject, IPageLifecycleAware, IQueryAttributable, IDisposable
{
    static string T(string key) => LocalizationManager.Instance[key];

    // ---- query parameters (the original's names) ----

    [ShellProperty(required: false)] public string? ScenarioId { get; set; }
    /// <summary>A language to practise other than the profile's; anything not a listed language is ignored.</summary>
    [ShellProperty(required: false)] public string? Language { get; set; }
    [ShellProperty(required: false)] public bool FromPlan { get; set; }
    [ShellProperty(required: false)] public int? TargetMinutes { get; set; }
    [ShellProperty(required: false)] public string? PlanItemId { get; set; }
    [ShellProperty(required: false)] public string? ResourceId { get; set; }
    [ShellProperty(required: false)] public string? SkillId { get; set; }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        foreach (var (key, value) in query)
        {
            var text = Convert.ToString(value, CultureInfo.InvariantCulture);
            switch (key.ToLowerInvariant())
            {
                case "scenarioid": this.ScenarioId = text; break;
                case "language": this.Language = text; break;
                case "fromplan": this.FromPlan = value is bool b ? b : String.Equals(text, "true", StringComparison.OrdinalIgnoreCase); break;
                case "targetminutes": this.TargetMinutes = Int32.TryParse(text, out var minutes) ? minutes : null; break;
                case "planitemid": this.PlanItemId = text; break;
                case "resourceid": this.ResourceId = text; break;
                case "skillid": this.SkillId = text; break;
            }
        }
    }

    // ---- state ----

    /// <summary>Helper phrases in Korean, as the original.</summary>
    public IReadOnlyList<string> QuickPhrases { get; } =
    [
        "이게 뭐예요?",
        "더 자세히 설명해 주세요.",
        "이해해요.",
        "다시 말해 주세요.",
        "조금만 할 수 있어요.",
        "도와줘서 감사합니다.",
        "천천히 말해 주세요.",
        "그게 무슨 뜻이에요?",
    ];

    [ObservableProperty] public partial IAiSession? Session { get; set; }
    [ObservableProperty] public partial IReadOnlyList<ConversationScenario> Scenarios { get; set; } = [];
    [ObservableProperty] public partial bool HasScenarios { get; set; }
    [ObservableProperty] public partial ConversationScenario? SelectedScenario { get; set; }
    [ObservableProperty] public partial string TargetLanguage { get; set; } = "Korean";
    [ObservableProperty] public partial string PersonaName { get; set; } = ConversationPrompts.DefaultPersonaName;
    /// <summary>Starting, Chat, NotConfigured or Failed (the StateView branch).</summary>
    [ObservableProperty] public partial string ChatState { get; set; } = "Starting";
    [ObservableProperty] public partial bool ShowTimer { get; set; }
    [ObservableProperty] public partial int TimerMinutes { get; set; } = 15;
    [ObservableProperty] public partial bool NotConfigured { get; set; }
    [ObservableProperty] public partial string NotConfiguredText { get; set; } = "";
    [ObservableProperty] public partial bool IsPlayingAudio { get; set; }

    // feedback on the learner's latest message (the original's corrections under the learner's bubble)
    public ObservableCollection<GrammarCorrectionDto> Corrections { get; } = [];
    [ObservableProperty] public partial bool HasFeedback { get; set; }
    [ObservableProperty] public partial bool IsGrading { get; set; }
    [ObservableProperty] public partial string FeedbackFor { get; set; } = "";
    [ObservableProperty] public partial string ComprehensionText { get; set; } = "";
    [ObservableProperty] public partial bool HasComprehension { get; set; }

    // voice mode
    public ObservableCollection<VoiceLine> VoiceTranscript { get; } = [];
    [ObservableProperty] public partial bool IsVoiceActive { get; set; }
    [ObservableProperty] public partial bool IsVoiceConnecting { get; set; }
    [ObservableProperty] public partial string VoiceStatus { get; set; } = "";

    readonly ConversationPrompts prompts = new(fileSystem);
    List<VocabularyWord> userVocabulary = [];
    ActivityTimerLease? timerLease;
    CancellationTokenSource? sessionEvents;
    CancellationTokenSource? audio;
    IConversationVoiceSession? voice;
    string owner = "";
    string voiceId = "";
    long generation;
    bool loaded;
    bool switching;
    bool disposed;
    IDispatcher? dispatcher;

    void OnMain(Action action)
    {
        if (this.dispatcher is null)
            action();
        else
            this.dispatcher.Dispatch(action);
    }

    // ---- lifecycle ----

    public async void OnAppearing()
    {
        if (this.loaded)
            return;
        this.loaded = true;
        this.dispatcher = Dispatcher.GetForCurrentThread();

        logger.LogInformation("Conversation initialized — planItemId={PlanItemId}, resourceId={ResourceId}, skillId={SkillId}",
            this.PlanItemId ?? "(none)", this.ResourceId ?? "(none)", this.SkillId ?? "(none)");
        this.timerLease = activityTimer.StartSession("Conversation", this.PlanItemId, this.ResourceId, this.SkillId);
        this.ShowTimer = this.FromPlan;
        this.TimerMinutes = this.TargetMinutes ?? 15;

        this.owner = preferences.Get("active_profile_id", String.Empty);
        if (String.IsNullOrWhiteSpace(this.owner))
        {
            logger.LogWarning("Conversation opened without an active profile; nothing is loaded.");
            this.ChatState = "Failed";
            await toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
            return;
        }

        try
        {
            var profile = await profiles.GetByIdAsync(this.owner);
            var language = profile?.TargetLanguage ?? "Korean";
            var asked = SentenceStudio.Common.Constants.Languages.FirstOrDefault(l => String.Equals(l, this.Language?.Trim(), StringComparison.OrdinalIgnoreCase));
            this.TargetLanguage = asked ?? language;
            this.voiceId = voicePreferences.GetVoiceForLanguage(this.TargetLanguage);

            var scenarios = await scenarioService.GetAllScenariosAsync() ?? [];
            if (!scenarios.Any(s => s.IsPredefined))
            {
                // best effort: without the built-ins the conversation still starts with the default persona
                try
                {
                    await scenarioService.SeedPredefinedScenariosAsync();
                    scenarios = await scenarioService.GetAllScenariosAsync() ?? scenarios;
                }
                catch (Exception seedFailure)
                {
                    logger.LogWarning(seedFailure, "The built-in conversation scenarios could not be added.");
                }
            }

            var active = String.IsNullOrWhiteSpace(this.ScenarioId) ? null : scenarios.FirstOrDefault(s => s.Id == this.ScenarioId);
            this.switching = true;
            this.Scenarios = scenarios;
            this.HasScenarios = scenarios.Count > 0;
            this.SelectedScenario = active ?? scenarios.FirstOrDefault();
            this.switching = false;

            this.userVocabulary = await resources.GetAllVocabularyWordsWithResourcesAsync(this.owner) ?? [];
            await this.StartConversation();
        }
        catch (Exception ex)
        {
            this.switching = false;
            this.ChatState = "Failed";
            logger.LogError(ex, "Failed to initialize conversation");
            await toaster.DangerAsync(LocalizationManager.Strings.NativeConversation_LoadFailed);
        }
    }

    public void OnDisappearing() => _ = this.StopAudio();

    partial void OnSelectedScenarioChanged(ConversationScenario? value)
    {
        this.PersonaName = String.IsNullOrWhiteSpace(value?.PersonaName) ? ConversationPrompts.DefaultPersonaName : value.PersonaName;
        if (this.loaded && !this.switching)
            _ = this.StartConversation();
    }

    // ---- the conversation ----

    async Task StartConversation()
    {
        await this.StopAudio();
        await this.EndVoice();
        if (this.disposed)
            return;

        var current = ++this.generation;
        this.ChatState = "Starting";
        this.NotConfigured = false;
        this.ClearFeedback();
        await this.ReleaseSession();

        var scenario = this.SelectedScenario;
        var language = this.TargetLanguage;
        IAiSession? started = null;
        try
        {
            if (scenario is not null)
                logger.LogInformation("Starting conversation with scenario: {Name}", scenario.Name);

            started = await sessions.Start(ConversationScenarioInterceptor.SettingsFor(scenario, language));
            var opening = await this.prompts.OpeningPromptAsync(scenario, language);

            // the start prompt is the model's alone: a ModelOnly part has no displayed text, so no bubble
            var turn = started.Send(new AiInput([new TextPart(opening, Audience.ModelOnly)], MessageSource.Interceptor));
            var result = await turn.Completion;

            if (this.disposed || current != this.generation)
            {
                await Discard(started, sessions);
                return;
            }

            if (result.Outcome == AiTurnOutcome.Failed)
            {
                await Discard(started, sessions);
                await this.ShowFailure(result.Error, "NativeConversation_StartFailed");
                return;
            }
            if (String.IsNullOrWhiteSpace(result.Reply?.Text))
                logger.LogWarning("Conversation opening line was empty.");

            var bound = started;
            started = null;
            this.Session = bound;
            this.ChatState = "Chat";
            this.ListenForLearnerTurns(bound);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to start conversation");
            if (started is not null)
                await Discard(started, sessions);
            if (!this.disposed && current == this.generation)
                await this.ShowFailure(ex, "NativeConversation_StartFailed");
        }
    }

    async Task ShowFailure(Exception? error, string messageKey)
    {
        var notConfigured = FindNotConfigured(error);
        if (notConfigured is not null)
        {
            this.NotConfigured = true;
            this.NotConfiguredText = notConfigured.Message;
            this.ChatState = "NotConfigured";
            return;
        }
        this.ChatState = "Failed";
        if (error is not null)
            logger.LogError(error, "Conversation AI call failed");
        await toaster.DangerAsync(T(messageKey));
    }

    static AiNotConfiguredException? FindNotConfigured(Exception? error)
    {
        var current = error;
        while (current is not null && current is not AiNotConfiguredException)
            current = current.InnerException;
        return current as AiNotConfiguredException;
    }

    static async Task Discard(IAiSession session, IAiSessionManager manager)
    {
        var id = session.SessionId;
        await session.DisposeAsync();
        try
        {
            await manager.Delete(id);
        }
        catch
        {
            // a leftover session is harmless; it is excluded from search
        }
    }

    /// <summary>The chat shown is unbound first, then its session is disposed and deleted (the original kept no history).</summary>
    async Task ReleaseSession()
    {
        this.sessionEvents?.Cancel();
        this.sessionEvents = null;
        var old = this.Session;
        this.Session = null;
        if (old is not null)
            await Discard(old, sessions);
    }

    /// <summary>Grades every learner message as it is stored, as the original did after each send.</summary>
    void ListenForLearnerTurns(IAiSession session)
    {
        var cts = new CancellationTokenSource();
        this.sessionEvents = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                var learnerTurns = session.GetEvents(cts.Token)
                    .OfType<MessageAdded>()
                    .Where(m => m.Message.Role == MessageRole.User
                        && m.Message.Source is MessageSource.Typed or MessageSource.Voice or MessageSource.ChoiceAnswer
                        && !String.IsNullOrWhiteSpace(m.Message.Text));

                await foreach (var added in learnerTurns.WithCancellation(cts.Token))
                    _ = this.Grade(session, added.Message.Text!.Trim(), cts.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Conversation stopped following its session");
            }
        });
    }

    async Task Grade(IAiSession session, string message, CancellationToken cancelToken)
    {
        var scenario = this.SelectedScenario;
        var language = this.TargetLanguage;
        var current = this.generation;
        this.OnMain(() =>
        {
            this.ClearFeedback();
            this.FeedbackFor = message;
            this.IsGrading = true;
        });

        try
        {
            var chunks = await this.Transcript(session, cancelToken);
            if (!chunks.Any(c => c.Role == ConversationRole.User && c.Text == message))
                chunks.Add(new ConversationChunk { Text = message, Author = "Me", Role = ConversationRole.User, SentTime = DateTime.UtcNow });

            var reply = await conversationService.ContinueConversation(chunks, scenario, language);
            if (cancelToken.IsCancellationRequested || current != this.generation || reply is null)
                return;

            var comprehension = Reply.NormalizeComprehension(reply.Comprehension);
            this.OnMain(() =>
            {
                foreach (var correction in reply.GrammarCorrections ?? [])
                    this.Corrections.Add(correction);
                this.HasComprehension = comprehension > 0;
                this.ComprehensionText = LocalizationManager.Strings.Conversation_ComprehensionFormat((int)comprehension);
                this.HasFeedback = this.Corrections.Count > 0 || this.HasComprehension;
            });

            // vocabulary progress for the owner's words only, and only while they are still the active learner
            if (this.userVocabulary.Count > 0 && this.OwnerStillActive())
            {
                try
                {
                    await progress.ExtractAndScoreVocabularyAsync(
                        reply.VocabularyAnalysis, this.userVocabulary, this.owner,
                        activity: "Conversation", difficultyWeight: 1.2f, penaltyOverride: 0.8f);
                    cache.InvalidateVocabSummary();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Conversation could not score vocabulary for a reply.");
                    this.OnMain(() => _ = toaster.DangerAsync(LocalizationManager.Strings.NativeCommon_SaveFailed));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // the reply itself comes from the session; a grading failure only loses the feedback
            logger.LogWarning(ex, "Conversation could not grade a message");
        }
        finally
        {
            this.OnMain(() => this.IsGrading = false);
        }
    }

    /// <summary>The session's visible lines as the original's chunks (oldest first).</summary>
    async Task<List<ConversationChunk>> Transcript(IAiSession session, CancellationToken cancelToken)
    {
        var page = await session.GetMessages(null, 40, cancelToken);
        var persona = this.PersonaName;
        return page.Messages
            .Where(m => m.Role is MessageRole.User or MessageRole.Assistant && !String.IsNullOrWhiteSpace(m.Text))
            .OrderBy(m => m.Sequence)
            .Select(m => new ConversationChunk
            {
                Text = m.Text!.Trim(),
                Author = m.Role == MessageRole.User ? "Me" : persona,
                Role = m.Role == MessageRole.User ? ConversationRole.User : ConversationRole.Assistant,
                SentTime = m.Timestamp.UtcDateTime
            })
            .ToList();
    }

    bool OwnerStillActive() =>
        !String.IsNullOrWhiteSpace(this.owner)
        && String.Equals(this.owner, preferences.Get("active_profile_id", String.Empty), StringComparison.Ordinal);

    void ClearFeedback()
    {
        this.Corrections.Clear();
        this.HasFeedback = false;
        this.HasComprehension = false;
        this.ComprehensionText = "";
        this.FeedbackFor = "";
    }

    [RelayCommand]
    void DismissFeedback() => this.ClearFeedback();

    [RelayCommand]
    async Task ChangeLanguage()
    {
        var choice = await dialogs.ActionSheet(LocalizationManager.Strings.NativeConversation_ChangeLanguage, LocalizationManager.Strings.Common_Cancel, null, SentenceStudio.Common.Constants.Languages);
        if (SentenceStudio.Common.Constants.Languages.Contains(choice) && choice != this.TargetLanguage)
        {
            this.TargetLanguage = choice;
            this.voiceId = voicePreferences.GetVoiceForLanguage(choice);
            await this.StartConversation();
        }
    }

    [RelayCommand]
    Task OpenSettings() => navigator.NavigateTo("//Settings");

    [RelayCommand]
    Task Retry() => this.StartConversation();

    // ---- listening to a line ----

    [RelayCommand]
    async Task Listen(string? text)
    {
        if (String.IsNullOrWhiteSpace(text) || this.disposed)
            return;

        await this.StopAudio();
        var request = new CancellationTokenSource();
        this.audio = request;
        this.IsPlayingAudio = true;
        try
        {
            await speech.SpeakAsync(text, String.IsNullOrEmpty(this.voiceId) ? null : this.voiceId, 1.0f, request.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to play audio");
            if (!this.disposed)
                await toaster.DangerAsync(LocalizationManager.Strings.NativeConversation_AudioFailed);
        }
        finally
        {
            if (ReferenceEquals(this.audio, request))
            {
                this.audio = null;
                this.IsPlayingAudio = false;
            }
            request.Dispose();
        }
    }

    [RelayCommand]
    Task StopAudio()
    {
        var request = this.audio;
        this.audio = null;
        this.IsPlayingAudio = false;
        if (request is null)
            return Task.CompletedTask;

        request.Cancel();
        return speech.StopAsync();
    }

    // ---- voice mode ----

    /// <summary>The mic button. Permission is asked here, from the learner's tap, and nowhere else.</summary>
    [RelayCommand]
    async Task ToggleVoice()
    {
        if (this.voice is not null)
        {
            await this.EndVoice();
            return;
        }
        if (this.IsVoiceConnecting)
            return;

        this.IsVoiceConnecting = true;
        this.VoiceStatus = LocalizationManager.Strings.Conversation_VoiceConnecting;
        try
        {
            await this.StopAudio();
            var access = await voiceService.RequestAccessAsync();
            if (access != AccessState.Available)
            {
                await toaster.DangerAsync(LocalizationManager.Strings.Conversation_VoiceMicDenied);
                return;
            }

            List<ConversationChunk> turns = this.Session is null ? [] : await this.Transcript(this.Session, CancellationToken.None);
            var session = await voiceService.StartAsync(new ConversationVoiceRequest(this.SelectedScenario, this.TargetLanguage, turns, this.userVocabulary));
            this.voice = session;
            this.VoiceTranscript.Clear();
            this.Wire(session);
            this.IsVoiceActive = true;

            // the partner first reads its own last line aloud, then listens hands-free
            var lastLine = turns.LastOrDefault(t => t.Role == ConversationRole.Assistant)?.Text;
            _ = session.BeginAsync(lastLine);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Voice mode could not start");
            await this.EndVoice();
            var notConfigured = FindNotConfigured(ex);
            await toaster.DangerAsync(notConfigured?.Message ?? LocalizationManager.Strings.Conversation_VoiceUnavailable);
        }
        finally
        {
            this.IsVoiceConnecting = false;
        }
    }

    void Wire(IConversationVoiceSession session)
    {
        void OnVoice(Action action) => this.OnMain(() =>
        {
            if (ReferenceEquals(this.voice, session))
                action();
        });

        session.StateChanged += state => OnVoice(() => this.VoiceStatus = this.DescribeVoice(state));
        session.UserTranscriptCompleted += (id, text) => OnVoice(() => this.VoiceTranscript.Add(new VoiceLine(id, true, "Me", text)));
        session.AssistantTranscriptDelta += (id, delta) => OnVoice(() =>
        {
            var line = this.VoiceTranscript.FirstOrDefault(x => x.Id == id);
            if (line is null)
                this.VoiceTranscript.Add(new VoiceLine(id, false, this.PersonaName, delta));
            else
                line.Text += delta;
        });
        session.AssistantTranscriptCompleted += (id, text) => OnVoice(() =>
        {
            var line = this.VoiceTranscript.FirstOrDefault(x => x.Id == id);
            if (line is null)
                this.VoiceTranscript.Add(new VoiceLine(id, false, this.PersonaName, text));
            else
                line.Text = text;
        });
        session.ToolInvoked += (term, matches) => OnVoice(() =>
        {
            var found = matches.Count == 0 ? LocalizationManager.Strings.NativeConversation_VoiceToolNotFoundFormat(term) : String.Join("; ", matches);
            this.VoiceTranscript.Add(new VoiceLine(Guid.NewGuid().ToString("N"), false, "", LocalizationManager.Strings.Conversation_VoiceToolNoteFormat(found)));
        });
        session.Failed += message => OnVoice(() => _ = toaster.DangerAsync(message));
        session.Ended += () => OnVoice(() => _ = this.EndVoice());
    }

    string DescribeVoice(VoiceState state) => state switch
    {
        VoiceState.Listening or VoiceState.FollowUp => LocalizationManager.Strings.Conversation_VoiceListening,
        VoiceState.Speaking => LocalizationManager.Strings.Conversation_VoiceSpeakingFormat(this.PersonaName),
        VoiceState.Thinking => LocalizationManager.Strings.Conversation_VoiceTranscribing,
        _ => ""
    };

    [RelayCommand]
    Task PushToTalk() => this.voice?.PushToTalkAsync() ?? Task.CompletedTask;

    [RelayCommand]
    Task StopSpeaking() => this.voice?.StopSpeakingAsync() ?? Task.CompletedTask;

    async Task EndVoice()
    {
        var session = this.voice;
        this.voice = null;
        this.IsVoiceActive = false;
        this.VoiceStatus = "";
        if (session is not null)
        {
            try
            {
                await session.DisposeAsync();
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Voice mode did not close cleanly");
            }
        }
    }

    public void Dispose()
    {
        if (this.disposed)
            return;
        this.disposed = true;
        this.generation++;
        activityTimer.PauseAndStopOwnedSession(this.timerLease);
        _ = this.StopAudio();
        _ = this.EndVoice();
        _ = this.ReleaseSession();
    }
}
