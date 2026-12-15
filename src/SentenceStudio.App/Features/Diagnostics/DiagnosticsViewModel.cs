using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Features.Feedback;
using SentenceStudio.Settings;
using SentenceStudio.Shared.Models.Numbers;
using SentenceStudio.Speech;
using Shiny;
using Shiny.DocumentDb;
using Shiny.Speech;

namespace SentenceStudio.Features.Diagnostics;

/// <summary>One name/value row of the diagnostics table.</summary>
public sealed record DiagnosticRow(string Name, string Value, string? Detail = null)
{
    public string Description => this.Detail ?? "";
}

/// <summary>
/// The original DebugHealth page, local: document counts per type and where the database is, the speech engines
/// and whether they can run, whether AI is configured, the learner's profile, and the app's version and platform.
/// The server health, API and sync checks are gone with the server.
/// </summary>
[ShellMap<DiagnosticsPage>("Diagnostics")]
public partial class DiagnosticsViewModel(
    IDocumentStore store,
    ISettingsService settings,
    IEnumerable<SpeechEngineOption> engines,
    ISpeechToTextService stt,
    ITextToSpeechService tts,
    IPreferencesService preferences,
    LocalProfileBootstrapper bootstrapper,
    ILogger<DiagnosticsViewModel> logger
) : ObservableObject, IPageLifecycleAware
{
    // every type the app stores in its own table, plus preferences in the default one
    static readonly (string Name, Func<IDocumentStore, Task<long>> Count)[] DocumentTypes =
    [
        (nameof(UserProfile), Count<UserProfile>),
        (nameof(LearningResource), Count<LearningResource>),
        (nameof(VocabularyWord), Count<VocabularyWord>),
        (nameof(ResourceVocabularyMapping), Count<ResourceVocabularyMapping>),
        (nameof(VocabularyProgress), Count<VocabularyProgress>),
        (nameof(VocabularyLearningContext), Count<VocabularyLearningContext>),
        (nameof(VocabularyList), Count<VocabularyList>),
        (nameof(VocabularyLookup), Count<VocabularyLookup>),
        (nameof(VocabularyDuplicateDecision), Count<VocabularyDuplicateDecision>),
        (nameof(PhraseConstituent), Count<PhraseConstituent>),
        (nameof(ExampleSentence), Count<ExampleSentence>),
        (nameof(SkillProfile), Count<SkillProfile>),
        (nameof(DailyPlan), Count<DailyPlan>),
        (nameof(DailyPlanCompletion), Count<DailyPlanCompletion>),
        (nameof(ActivitySession), Count<ActivitySession>),
        (nameof(UserActivity), Count<UserActivity>),
        (nameof(DiaryEntry), Count<DiaryEntry>),
        (nameof(Story), Count<Story>),
        (nameof(Challenge), Count<Challenge>),
        (nameof(GradeResponse), Count<GradeResponse>),
        (nameof(SceneImage), Count<SceneImage>),
        (nameof(Conversation), Count<SentenceStudio.Shared.Models.Conversation>),
        (nameof(ConversationChunk), Count<ConversationChunk>),
        (nameof(ConversationScenario), Count<ConversationScenario>),
        (nameof(ConversationMemoryState), Count<ConversationMemoryState>),
        (nameof(MinimalPair), Count<MinimalPair>),
        (nameof(MinimalPairSession), Count<MinimalPairSession>),
        (nameof(MinimalPairAttempt), Count<MinimalPairAttempt>),
        (nameof(WordAssociationScore), Count<WordAssociationScore>),
        (nameof(StreamHistory), Count<StreamHistory>),
        (nameof(MonitoredChannel), Count<MonitoredChannel>),
        (nameof(VideoImport), Count<VideoImport>),
        (nameof(NumberContext), Count<NumberContext>),
        (nameof(NumberSubMode), Count<NumberSubMode>),
        (nameof(NumberCounter), Count<NumberCounter>),
        (nameof(NumberAttempt), Count<NumberAttempt>),
        (nameof(NumberMasteryProgress), Count<NumberMasteryProgress>),
        (nameof(PreferenceEntry), Count<PreferenceEntry>),
    ];

    static async Task<long> Count<T>(IDocumentStore store) where T : class => await store.Query<T>().Count();

    public ObservableCollection<DiagnosticRow> Storage { get; } = [];
    public ObservableCollection<DiagnosticRow> Documents { get; } = [];
    public ObservableCollection<DiagnosticRow> Speech { get; } = [];
    public ObservableCollection<DiagnosticRow> Ai { get; } = [];
    public ObservableCollection<DiagnosticRow> Profile { get; } = [];
    public ObservableCollection<DiagnosticRow> App { get; } = [];

    [ObservableProperty] public partial string State { get; set; } = "Loading";

    public async void OnAppearing() => await this.Load();

    public void OnDisappearing() { }

    [RelayCommand]
    async Task Load()
    {
        this.State = "Loading";
        var loc = LocalizationManager.Strings;
        string YesNo(bool value) => value ? loc.DebugHealth_Yes : loc.DebugHealth_No;

        try
        {
            await settings.EnsureLoaded();
            var s = settings.Current;

            // ---- storage ----
            this.Storage.Clear();
            if (OperatingSystem.IsBrowser())
            {
                this.Storage.Add(new(loc.DebugHealth_Provider, "IndexedDB"));
            }
            else
            {
                this.Storage.Add(new(loc.DebugHealth_Provider, "SQLite"));
                this.Storage.Add(new("Database", Path.GetFileName(MauiProgram.DatabasePath), MauiProgram.DatabasePath));
                this.Storage.Add(new("Size", FileSize(MauiProgram.DatabasePath), "Including the write-ahead log"));
                this.Storage.Add(new("Conversations", Path.GetFileName(MauiProgram.ConversationDatabasePath), MauiProgram.ConversationDatabasePath));
            }

            // ---- documents ----
            this.Documents.Clear();
            long total = 0;
            var counted = new List<DiagnosticRow>();
            foreach (var (name, count) in DocumentTypes)
            {
                var value = await this.SafeCount(name, count);
                total += Math.Max(value, 0);
                counted.Add(new(name, value < 0 ? "—" : value.ToString("N0")));
            }
            this.Documents.Add(new("Total", total.ToString("N0")));
            foreach (var row in counted.Where(x => x.Value != "0"))
                this.Documents.Add(row);
            foreach (var row in counted.Where(x => x.Value == "0"))
                this.Documents.Add(row);

            // ---- speech ----
            this.Speech.Clear();
            var options = engines.ToList();
            var sttName = options.FirstOrDefault(x => x.Direction == SpeechDirection.SpeechToText && x.Engine == s.SpeechToText)?.Name ?? s.SpeechToText.ToString();
            var ttsName = options.FirstOrDefault(x => x.Direction == SpeechDirection.TextToSpeech && x.Engine == s.TextToSpeech)?.Name ?? s.TextToSpeech.ToString();
            this.Speech.Add(new("Speech to text", sttName, $"Available: {YesNo(stt.IsSupported)}"));
            this.Speech.Add(new("Text to speech", ttsName, $"Available: {YesNo(tts.IsSupported)}"));
            foreach (var option in options)
            {
                var direction = option.Direction == SpeechDirection.SpeechToText ? "STT" : "TTS";
                var configured = !option.NeedsKey || HasKey(s, option.Engine);
                this.Speech.Add(new($"{option.Name} ({direction})", configured ? "Ready" : "Needs a key"));
            }

            // ---- AI ----
            this.Ai.Clear();
            this.Ai.Add(new("Configured", YesNo(s.HasAi)));
            this.Ai.Add(new("Endpoint", String.IsNullOrWhiteSpace(s.OpenAiEndpoint) ? "OpenAI" : s.OpenAiEndpoint));
            this.Ai.Add(new("Fast model", s.FastModel));
            this.Ai.Add(new("Reasoning model", s.ReasoningModel));

            // ---- profile ----
            this.Profile.Clear();
            var activeId = preferences.Get(UserProfileRepository.ActiveProfileIdKey, "—");
            var profiles = await store.Query<UserProfile>().ToListAsync();
            var active = profiles.FirstOrDefault(p => p.Id == activeId);
            this.Profile.Add(new(loc.DebugHealth_ActiveProfileID, activeId ?? "—"));
            this.Profile.Add(new(loc.DebugHealth_UserName, String.IsNullOrWhiteSpace(active?.Name) ? "—" : active.Name));
            this.Profile.Add(new(loc.DebugHealth_ProfileCount, profiles.Count.ToString()));
            this.Profile.Add(new("Onboarded", YesNo(!bootstrapper.NeedsOnboarding)));
            this.Profile.Add(new("Languages", active is null ? "—" : $"{active.NativeLanguage} → {active.TargetLanguage}"));

            // ---- app ----
            this.App.Clear();
            this.App.Add(new("Version", AppInfoText.Version));
            this.App.Add(new("Platform", AppInfoText.Platform));
            this.App.Add(new("OS", AppInfoText.OsDescription));
            this.App.Add(new(".NET", AppInfoText.Runtime));
#if DEBUG
            this.App.Add(new("Build", "Debug"));
#else
            this.App.Add(new("Build", "Release"));
#endif
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Health check failed");
            this.App.Add(new("Error", ex.Message));
        }
        finally
        {
            this.State = "Content";
        }
    }

    async Task<long> SafeCount(string name, Func<IDocumentStore, Task<long>> count)
    {
        try
        {
            return await count(store);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Counting {Type} failed", name);
            return -1;
        }
    }

    static bool HasKey(AppSettings s, SpeechEngine engine) => engine switch
    {
        SpeechEngine.Azure => !String.IsNullOrWhiteSpace(s.AzureSpeechKey) && !String.IsNullOrWhiteSpace(s.AzureSpeechRegion),
        SpeechEngine.ElevenLabs => !String.IsNullOrWhiteSpace(s.ElevenLabsApiKey),
        SpeechEngine.Typecast => !String.IsNullOrWhiteSpace(s.TypecastApiKey),
        SpeechEngine.OpenAI => s.HasAi,
        _ => true
    };

    // the database file plus its write-ahead log, where SQLite keeps recent writes until a checkpoint
    static string FileSize(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            return "—";

        var wal = new FileInfo(path + "-wal");
        var bytes = info.Length + (wal.Exists ? wal.Length : 0);
        return bytes switch
        {
            >= 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:F1} MB",
            >= 1024 => $"{bytes / 1024.0:F0} KB",
            _ => $"{bytes} B"
        };
    }
}
