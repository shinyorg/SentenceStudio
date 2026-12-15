using Shiny;

namespace SentenceStudio;

/// <summary>
/// Development hooks every head runs once its window is up, so a page can be checked without touching the screen:
/// SS_ROUTE=Route opens a route, SS_SNAPSHOT=/path.png writes the window (as Skia drew it) to a PNG,
/// SS_QUIT_AFTER=seconds quits, SS_SEED=1 adds sample data on startup (see DevSeed).
/// </summary>
public static class DevHooks
{
    public static void Run(Microsoft.Maui.Controls.Application app, Action quit)
    {
        var dispatcher = Microsoft.Maui.Dispatching.Dispatcher.GetForCurrentThread()!;
        var route = Environment.GetEnvironmentVariable("SS_ROUTE");
        if (!String.IsNullOrWhiteSpace(route))
            dispatcher.DispatchDelayed(TimeSpan.FromSeconds(1), () => _ = Navigate(app, route));

        if (Environment.GetEnvironmentVariable("SS_SELFTEST") == "1")
            dispatcher.DispatchDelayed(TimeSpan.FromSeconds(1), () => _ = SelfTest(app));

        var snapshot = Environment.GetEnvironmentVariable("SS_SNAPSHOT");
        if (!String.IsNullOrWhiteSpace(snapshot))
        {
            var delay = String.IsNullOrWhiteSpace(route) ? 2 : 4;
            if (double.TryParse(Environment.GetEnvironmentVariable("SS_SNAPSHOT_DELAY"), System.Globalization.CultureInfo.InvariantCulture, out var custom))
                delay = (int)custom;
            dispatcher.DispatchDelayed(TimeSpan.FromSeconds(delay), () => WriteSnapshot(app, snapshot));
        }

        if (double.TryParse(Environment.GetEnvironmentVariable("SS_QUIT_AFTER"), System.Globalization.CultureInfo.InvariantCulture, out var seconds))
            dispatcher.DispatchDelayed(TimeSpan.FromSeconds(seconds), quit);
    }

    static async Task Navigate(Microsoft.Maui.Controls.Application app, string route)
    {
        try
        {
            await App.Ready;
            var navigator = app.Handler!.MauiContext!.Services.GetRequiredService<INavigator>();
            await navigator.NavigateTo(route);
            Console.Error.WriteLine($"[dev] navigated to {route}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[dev] navigate {route} failed: {ex}");
        }
    }

    static async Task SelfTest(Microsoft.Maui.Controls.Application app)
    {
        var services = app.Handler!.MauiContext!.Services;
        await services.InitializeSentenceStudio();
        await Step("documentdb", async () =>
        {
            var store = services.GetRequiredService<Shiny.DocumentDb.IDocumentStore>();
            await store.Insert(new SentenceStudio.Abstractions.PreferenceEntry { Id = Guid.NewGuid().ToString() });
            return $"count={await store.Query<SentenceStudio.Abstractions.PreferenceEntry>().Count()}";
        });
        await Step("vocabulary", async () =>
        {
            // insert, query and remove one word through its repository (proves the AppJsonContext registrations
            // with reflection fallback off); an explicit owner, so the active profile is left alone
            var words = services.GetRequiredService<SentenceStudio.Data.LearningResourceRepository>();
            const string owner = "selftest-owner";
            var word = new SentenceStudio.Shared.Models.VocabularyWord
            {
                TargetLanguageTerm = "시험",
                NativeLanguageTerm = "test",
                Language = "Korean"
            };
            var saved = await words.SaveWordAsync(word, owner);
            var found = await words.GetVocabularyWordByIdAsync(word.Id, owner);
            var deleted = await words.DeleteVocabularyWordAsync(word.Id, owner);
            var gone = await words.GetVocabularyWordByIdAsync(word.Id, owner) is null;
            var ok = saved > 0 && found?.TargetLanguageTerm == "시험" && deleted == SentenceStudio.Data.VocabularyWordDeleteResult.Deleted && gone;
            if (!ok)
                throw new InvalidOperationException($"saved={saved} found={found?.TargetLanguageTerm} deleted={deleted} gone={gone}");
            return "insert, query, remove ok";
        });
        await Step("repositories", () =>
        {
            // every repository and query contract resolves (constructor dependencies are registered)
            var types = new[]
            {
                typeof(SentenceStudio.Data.UserProfileRepository), typeof(SentenceStudio.Data.SkillProfileRepository),
                typeof(SentenceStudio.Data.UserActivityRepository), typeof(SentenceStudio.Data.StoryRepository),
                typeof(SentenceStudio.Data.StreamHistoryRepository), typeof(SentenceStudio.Data.DiaryEntryRepository),
                typeof(SentenceStudio.Data.VocabularyProgressRepository), typeof(SentenceStudio.Data.VocabularyLearningContextRepository),
                typeof(SentenceStudio.Data.VocabularyEncodingRepository), typeof(SentenceStudio.Data.VocabularyLookupRepository),
                typeof(SentenceStudio.Data.ExampleSentenceRepository), typeof(SentenceStudio.Data.ScenarioRepository),
                typeof(SentenceStudio.Data.ConversationRepository), typeof(SentenceStudio.Data.IConversationOwnerDataService),
                typeof(SentenceStudio.Repositories.MinimalPairRepository), typeof(SentenceStudio.Repositories.MinimalPairSessionRepository),
                typeof(SentenceStudio.Application.Practice.IPracticeHistoryQueries), typeof(SentenceStudio.Application.Vocabulary.IVocabularyQueries),
                typeof(SentenceStudio.Application.Resources.ILearningResourceQueries), typeof(SentenceStudio.Application.Learners.ILearnerProfileQueries),
                typeof(SentenceStudio.Application.Skills.ISkillProfileQueries)
            };
            foreach (var type in types)
                services.GetRequiredService(type);
            return Task.FromResult($"{types.Length} resolved");
        });
        await Step("numbers", async () =>
        {
            var store = services.GetRequiredService<Shiny.DocumentDb.IDocumentStore>();
            return $"contexts={await store.Query<SentenceStudio.Shared.Models.Numbers.NumberContext>().Count()} counters={await store.Query<SentenceStudio.Shared.Models.Numbers.NumberCounter>().Count()}";
        });
        await Step("tts", async () =>
        {
            var tts = services.GetRequiredService<Shiny.Speech.ITextToSpeechService>();
            var voices = await tts.GetVoicesAsync();
            await tts.SpeakAsync("Sentence Studio self test");
            return $"{tts.GetType().Name} voices={voices.Count()}";
        });
        await Step("stt", () =>
        {
            // never RequestAccess here: that puts a permission prompt on the user's screen
            var stt = services.GetRequiredService<Shiny.Speech.ISpeechToTextService>();
            return Task.FromResult($"{stt.GetType().Name} supported={stt.IsSupported}");
        });
        await Step("engines", () => Task.FromResult(String.Join(", ",
            services.GetServices<SentenceStudio.Speech.SpeechEngineOption>().Select(x => $"{x.Direction}:{x.Engine}")
        )));
        await Step("ai", async () =>
        {
            var chat = services.GetRequiredService<Microsoft.Extensions.AI.IChatClient>();
            try
            {
                await Microsoft.Extensions.AI.ChatClientExtensions.GetResponseAsync(chat, "ping");
                return "configured";
            }
            catch (SentenceStudio.Services.AiNotConfiguredException ex)
            {
                return "not configured (expected): " + ex.Message;
            }
        });
        await Step("conversation", async () =>
        {
            var manager = services.GetRequiredService<Shiny.AiConversation.IAiSessionManager>();
            await using var session = await manager.Start();
            return $"session {session.State}";
        });
        await Step("activities", async () =>
        {
            // resolve the activity services and check the embedded prompt templates load
            _ = services.GetRequiredService<SentenceStudio.Services.TeacherService>();
            _ = services.GetRequiredService<SentenceStudio.Services.ConversationService>();
            _ = services.GetRequiredService<SentenceStudio.Services.DiaryService>();
            _ = services.GetRequiredService<SentenceStudio.Services.ClozureService>();
            _ = services.GetRequiredService<SentenceStudio.Services.WordAssociationService>();
            _ = services.GetRequiredService<SentenceStudio.Services.StorytellerService>();
            _ = services.GetRequiredService<SentenceStudio.Services.TranslationService>();
            _ = services.GetRequiredService<SentenceStudio.Services.ShadowingService>();
            _ = services.GetRequiredService<SentenceStudio.Services.VocabularyQuizPreferences>();
            _ = services.GetRequiredService<SentenceStudio.Services.ElevenLabsSpeechService>();
            _ = services.GetRequiredService<SentenceStudio.Abstractions.IAudioPlayerFactory>();
            _ = services.GetRequiredService<SentenceStudio.Services.Numbers.NumberSessionService>();
            _ = services.GetRequiredService<SentenceStudio.Services.Numbers.INumberAudioCache>();
            _ = services.GetRequiredService<SentenceStudio.Services.Realtime.IConversationVoiceService>();
            var theme = services.GetRequiredService<SentenceStudio.Services.ThemeService>();
            var scenarios = services.GetRequiredService<SentenceStudio.Services.IScenarioService>();
            var fs = services.GetRequiredService<SentenceStudio.Abstractions.IFileSystemService>();
            await using var template = await fs.OpenAppPackageFileAsync("GetClozuresV2.scriban-txt");
            var voices = await services.GetRequiredService<SentenceStudio.Services.Speech.IVoiceDiscoveryService>().GetVoicesForLanguageAsync("Korean");
            var defaultScenario = await scenarios.GetDefaultScenarioAsync();
            return $"ok template={template.Length}b voices(ko)={voices.Count} scenario={defaultScenario?.Name} theme={theme.CurrentTheme}";
        });
        await Step("learning", async () =>
        {
            // the local profile, the learning services, and a locally generated daily plan
            var bootstrap = services.GetRequiredService<SentenceStudio.Services.LocalProfileBootstrapper>();
            var profile = await bootstrap.EnsureLocalProfileAsync();
            var scope = services.GetRequiredService<SentenceStudio.Services.Plans.IUserScopeProvider>();
            _ = services.GetRequiredService<SentenceStudio.Services.IVocabularyProgressService>();
            _ = services.GetRequiredService<SentenceStudio.Services.IActivitySessionService>();
            _ = services.GetRequiredService<SentenceStudio.Services.VocabQuizLaunchValidator>();
            _ = services.GetRequiredService<SentenceStudio.Services.VocabularyFilterService>();
            _ = services.GetRequiredService<SentenceStudio.Services.VocabularyExampleGenerationService>();
            _ = services.GetRequiredService<SentenceStudio.Services.VocabularyClassificationBackfillService>();
            _ = services.GetRequiredService<SentenceStudio.Services.Timer.IActivityTimerService>();
            _ = services.GetRequiredService<SentenceStudio.Services.Progress.ResourceStudySummaryService>();
            _ = services.GetRequiredService<SentenceStudio.Services.Plans.IPlanService>();
            _ = SentenceStudio.Services.PlanGeneration.LlmPlanGenerationService.PromptTemplate;
            var progress = services.GetRequiredService<SentenceStudio.Services.Progress.IProgressService>();
            var plan = await progress.GenerateTodaysPlanAsync();
            var summary = await progress.GetVocabSummaryAsync(DateTime.UtcNow.AddDays(-7));
            return $"profile={profile.Id} scoped={scope.UserProfileId == profile.Id} onboarding={bootstrap.NeedsOnboarding} plan items={plan.Items.Count} vocab new={summary.New}";
        });
        await Step("content", async () =>
        {
            // the content/import services, the smart-resource seed and the shared-ingest inbox
            var import = services.GetRequiredService<SentenceStudio.Services.IContentImportService>();
            _ = services.GetRequiredService<SentenceStudio.Services.ITranscriptSentenceHarvestService>();
            _ = services.GetRequiredService<SentenceStudio.Services.VideoImportPipelineService>();
            _ = services.GetRequiredService<SentenceStudio.Services.ChannelMonitorService>();
            _ = services.GetRequiredService<SentenceStudio.Services.ChannelPollingService>();
            _ = services.GetRequiredService<SentenceStudio.Services.VideoWatchingService>();
            _ = services.GetRequiredService<SentenceStudio.Services.TranscriptFormattingService>();
            _ = services.GetRequiredService<SentenceStudio.Services.LanguageSegmentation.LanguageSegmenterFactory>();
            _ = services.GetRequiredService<SentenceStudio.Services.SentenceTimingCalculator>();
            _ = services.GetRequiredService<SentenceStudio.Services.AudioAnalyzer>();
            _ = services.GetRequiredService<SentenceStudio.Services.NameGenerationService>();
            _ = services.GetRequiredService<SentenceStudio.Services.ISearchQueryParser>();
            _ = services.GetRequiredService<SentenceStudio.Services.IWebArticleFetcher>();
            var scenes = services.GetRequiredService<SentenceStudio.Services.SceneImageService>();
            var smart = services.GetRequiredService<SentenceStudio.Data.ISmartResourceInitializer>();
            var drain = await services.GetRequiredService<SentenceStudio.Services.ISharedIngestProcessor>().DrainAsync();
            var preview = await import.ParseContentAsync(new SentenceStudio.Services.ContentImportRequest
            {
                RawText = "사과,apple\n바나나,banana",
                ContentType = SentenceStudio.Services.ContentType.Vocabulary,
                DelimiterOverride = ','
            });
            await import.EnrichPreviewWithDuplicateInfoAsync(preview);
            var prefs = services.GetRequiredService<SentenceStudio.Abstractions.IPreferencesService>();
            var owner = prefs.Get(SentenceStudio.Data.ActiveOwner.PreferenceKey, string.Empty);
            if (!string.IsNullOrEmpty(owner))
                await smart.InitializeSmartResourcesAsync("Korean", owner);
            var lists = await services.GetRequiredService<SentenceStudio.Data.LearningResourceRepository>().GetSmartResourcesAsync(owner);
            var images = await scenes.ListAsync();
            return $"preview rows={preview.Rows.Count} dup={preview.Rows.Count(r => r.IsDuplicate)} smart lists={lists.Count} scenes={images.Count} inbox deferred={drain.Deferred} processed={drain.ProcessedCount}";
        });
        await Step("subtitles", async () =>
        {
            // timed captions: cleanup and storage, position -> line, aligning a second track, the translation order
            var subtitleSvc = services.GetRequiredService<SentenceStudio.Services.VideoSubtitleService>();
            var raw = new List<SentenceStudio.Shared.Models.SubtitleSegment>
            {
                new() { Start = 4.0, Duration = 3.0, Text = "커피 한 잔 주세요." },
                new() { Start = 0.5, Duration = 4.0, Text = "안녕하세요!" },        // out of order, overlaps the next line
                new() { Start = 7.5, Duration = 2.0, Text = "  " },                 // empty: dropped
                new() { Start = 8.0, Duration = 1.0, Text = "얼마예요?" },
                new() { Start = 9.0, Duration = 1.5, Text = "얼마예요?" }           // repeated: merged
            };
            var lines = SentenceStudio.Services.SubtitleTimeline.Normalize(raw);
            Expect(lines.Count == 3, $"normalize count={lines.Count}");
            Expect(lines[0].Text == "안녕하세요!" && Math.Abs(lines[0].End - 4.0) < 0.001, $"overlap trimmed end={lines[0].End}");
            Expect(Math.Abs(lines[2].End - 10.5) < 0.001, $"merged end={lines[2].End}");

            var id = "selftest-subtitles";
            await subtitleSvc.SaveAsync(new SentenceStudio.Shared.Models.VideoSubtitles { Id = id, VideoId = "abcdefghijk", HasCaptions = true, LanguageCode = "ko", Segments = lines });
            var stored = await subtitleSvc.GetAsync(id);
            var store = services.GetRequiredService<Shiny.DocumentDb.IDocumentStore>();
            await store.Remove<SentenceStudio.Shared.Models.VideoSubtitles>(id);
            Expect(stored is { HasCaptions: true } && stored.Segments.Count == 3 && stored.Segments[1].Text == "커피 한 잔 주세요." && Math.Abs(stored.Segments[1].Start - 4.0) < 0.001,
                "stored segments differ");

            int At(double seconds) => SentenceStudio.Services.SubtitleTimeline.IndexAt(lines, seconds);
            Expect(At(0.1) == -1 && At(0.5) == 0 && At(3.9) == 0 && At(4.0) == 1 && At(7.9) == 1 && At(8.2) == 2 && At(600) == 2,
                $"lookup {At(0.1)},{At(0.5)},{At(3.9)},{At(4.0)},{At(7.9)},{At(8.2)},{At(600)}");

            var english = new List<SentenceStudio.Shared.Models.SubtitleSegment>
            {
                new() { Start = 0.6, Duration = 3.2, Text = "Hello!" },
                new() { Start = 4.1, Duration = 1.4, Text = "One coffee," },
                new() { Start = 5.5, Duration = 1.4, Text = "please." },
                new() { Start = 8.3, Duration = 2.0, Text = "How much is it?" }
            };
            SentenceStudio.Services.SubtitleTimeline.AlignTranslations(lines, english);
            Expect(lines[0].Translation == "Hello!" && lines[1].Translation == "One coffee, please." && lines[2].Translation == "How much is it?",
                $"aligned '{lines[0].Translation}' / '{lines[1].Translation}' / '{lines[2].Translation}'");

            static SentenceStudio.Services.TranscriptTrack Track(string code, bool auto) => new() { LanguageCode = code, LanguageName = code, IsAutoGenerated = auto };
            var tracks = new List<SentenceStudio.Services.TranscriptTrack> { Track("ko", true), Track("ko", false), Track("en", true), Track("es", false) };
            var target = SentenceStudio.Services.VideoSubtitleService.PickTargetTrack(tracks, "Korean");
            var nativeEs = SentenceStudio.Services.VideoSubtitleService.PickNativeTrack(tracks, "Spanish", "ko");
            var nativeFr = SentenceStudio.Services.VideoSubtitleService.PickNativeTrack(tracks, "French", "ko");
            var none = SentenceStudio.Services.VideoSubtitleService.PickNativeTrack([Track("ko", false)], "English", "ko");
            Expect(target is { LanguageCode: "ko", IsAutoGenerated: false }, "target track should be the manual Korean one");
            Expect(nativeEs?.LanguageCode == "es" && nativeFr?.LanguageCode == "en" && none is null, "native track order: learner's language, then English, never the target");

            var order = String.Join(",",
                SentenceStudio.Services.VideoSubtitleService.ChooseTranslation(true, true),
                SentenceStudio.Services.VideoSubtitleService.ChooseTranslation(true, false),
                SentenceStudio.Services.VideoSubtitleService.ChooseTranslation(false, true),
                SentenceStudio.Services.VideoSubtitleService.ChooseTranslation(false, false));
            Expect(order == "YouTubeTrack,YouTubeTrack,Ai,None", order);

            var parsed = SentenceStudio.Features.Channels.YouTubePlayerBridge.Parse("\"12.34|1|1.25\"");
            var failed = SentenceStudio.Features.Channels.YouTubePlayerBridge.Parse("error:153");
            Expect(parsed is { IsReady: true, IsPlaying: true } && Math.Abs(parsed.Position - 12.34) < 0.001 && Math.Abs(parsed.Rate - 1.25) < 0.001 && failed.Error == "153",
                "player state parse");
            return $"normalize, store, lookup, align, fallback order ({order}) ok; ai={subtitleSvc.HasAi}";
        });
        await Step("localization", () =>
        {
            // every {loc:Translate} key in XAML resolves, and the Korean satellite assembly loads on this head
            var loc = LocalizationManager.Instance;
            var strings = services.GetRequiredService<SentenceStudio.Resources.Strings.AppResourcesLocalized>();
            var missing = SentenceStudio.Localization.XamlTranslateKeys.All.Where(x => !loc.HasKey(x)).ToList();
            if (missing.Count > 0)
                throw new InvalidOperationException($"{missing.Count} XAML keys missing: {String.Join(", ", missing.Take(10))}");

            var original = System.Globalization.CultureInfo.CurrentUICulture;
            var korean = new System.Globalization.CultureInfo("ko");
            var english = new System.Globalization.CultureInfo("en");
            try
            {
                loc.SetCulture(english);
                var en = strings.Nav_Settings;
                var enFormat = strings.Settings_TextSizeLabelFormat(100);
                loc.SetCulture(korean);
                var ko = strings.Nav_Settings;
                var koStatic = LocalizationManager.Strings.Nav_Settings;
                var koIndexer = loc["Nav_Settings"];
                var koFormat = strings.Settings_TextSizeLabelFormat(100);
                var translated = SentenceStudio.Localization.XamlTranslateKeys.All.Count(x => loc.GetString(x, korean) != loc.GetString(x, english));
                var ok = en != ko && ko == koStatic && ko == koIndexer && ko.Any(c => c >= '가' && c <= '힣') && enFormat != koFormat;
                if (!ok)
                    throw new InvalidOperationException($"culture switch failed: en='{en}' ko='{ko}' static='{koStatic}' indexer='{koIndexer}'");

                return Task.FromResult($"xaml keys={SentenceStudio.Localization.XamlTranslateKeys.All.Length} ko translated={translated} en='{en}'/'{enFormat}' ko='{ko}'/'{koFormat}'");
            }
            finally
            {
                loc.SetCulture(original);
            }
        });
    }

    static void Expect(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    static async Task Step(string name, Func<Task<string>> run)
    {
        try
        {
            Console.Error.WriteLine($"[selftest] {name}: {await run()}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[selftest] {name} FAILED: {ex}");
        }
    }

    static void WriteSnapshot(Microsoft.Maui.Controls.Application app, string path)
    {
        if (app.Windows.FirstOrDefault()?.Handler?.PlatformView is not Microsoft.Maui.Platform.Skia.SkiaRoot root)
        {
            Console.Error.WriteLine("[dev] no Skia window to snapshot");
            return;
        }
        using var image = root.Snapshot();
        using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        Console.Error.WriteLine($"[dev] snapshot written to {path}");
    }
}
