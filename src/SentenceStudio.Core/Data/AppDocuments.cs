using Shiny.DocumentDb;
using SentenceStudio.Shared.Models.Numbers;

namespace SentenceStudio.Data;

/// <summary>
/// Per-type document configuration (tables, unique indexes), shared by every head's store.
/// Each aggregate the original kept in its own EF table gets its own table here, named after the type; the unique
/// indexes are the ones the EF model declared (<c>HasIndex(...).IsUnique()</c>), filters included.
/// Settings and preferences stay in the store's default table.
/// </summary>
public static class AppDocuments
{
    public static void Configure(IDocumentStoreOptions opts)
    {
        Table<LearningResource>(opts);
        Table<VocabularyWord>(opts);
        Table<VocabularyList>(opts);
        Table<SkillProfile>(opts);
        Table<UserProfile>(opts);
        Table<StreamHistory>(opts);
        Table<Challenge>(opts);
        Table<Story>(opts);
        Table<GradeResponse>(opts);
        Table<UserActivity>(opts);
        Table<SceneImage>(opts);
        Table<Conversation>(opts);
        Table<ConversationChunk>(opts);
        Table<ConversationScenario>(opts);
        Table<ResourceVocabularyMapping>(opts);
        Table<VocabularyLearningContext>(opts);
        Table<ExampleSentence>(opts);
        Table<MinimalPairSession>(opts);
        Table<MinimalPairAttempt>(opts);
        Table<WordAssociationScore>(opts);
        Table<MonitoredChannel>(opts);
        Table<VideoImport>(opts);
        Table<VideoSubtitles>(opts);
        Table<NumberCounter>(opts);
        Table<NumberAttempt>(opts);
        Table<VocabularyLookup>(opts);
        Table<VocabularyDuplicateDecision>(opts);

        // only one active row per (user, local day, plan item); archived rows keep their ids and progress
        opts.ConfigureDocument<DailyPlanCompletion>(cfg =>
        {
            cfg.Table = cfg.TypeName;
            cfg.MapUniqueIndex(x => new { x.UserProfileId, x.Date, x.PlanItemId }, filter: x => !x.IsArchived);
        });

        // one plan per (user, local day)
        opts.ConfigureDocument<DailyPlan>(cfg =>
        {
            cfg.Table = cfg.TypeName;
            cfg.MapUniqueIndex(x => new { x.UserProfileId, x.Date });
        });

        // one diary entry per (user, day, language)
        opts.ConfigureDocument<DiaryEntry>(cfg =>
        {
            cfg.Table = cfg.TypeName;
            cfg.MapUniqueIndex(x => new { x.UserProfileId, x.EntryDate, x.Language });
        });

        // one run in progress per (user, activity, launch context)
        opts.ConfigureDocument<ActivitySession>(cfg =>
        {
            cfg.Table = cfg.TypeName;
            cfg.MapUniqueIndex(
                x => new { x.UserId, x.ActivityType, x.LaunchContextKey },
                filter: x => x.Status == ActivitySessionStatus.InProgress);
        });

        // one memory state per conversation
        opts.ConfigureDocument<ConversationMemoryState>(cfg =>
        {
            cfg.Table = cfg.TypeName;
            cfg.MapUniqueIndex(x => x.ConversationId);
        });

        // one progress record per (word, user)
        opts.ConfigureDocument<VocabularyProgress>(cfg =>
        {
            cfg.Table = cfg.TypeName;
            cfg.MapUniqueIndex(x => new { x.VocabularyWordId, x.UserId });
        });

        // no duplicate pairs (the repository normalizes the word order)
        opts.ConfigureDocument<MinimalPair>(cfg =>
        {
            cfg.Table = cfg.TypeName;
            cfg.MapUniqueIndex(x => new { x.UserId, x.VocabularyWordAId, x.VocabularyWordBId });
        });

        // one link per (phrase, constituent)
        opts.ConfigureDocument<PhraseConstituent>(cfg =>
        {
            cfg.Table = cfg.TypeName;
            cfg.MapUniqueIndex(x => new { x.PhraseWordId, x.ConstituentWordId });
        });

        opts.ConfigureDocument<NumberContext>(cfg =>
        {
            cfg.Table = cfg.TypeName;
            cfg.MapUniqueIndex(x => x.Code);
        });

        opts.ConfigureDocument<NumberSubMode>(cfg =>
        {
            cfg.Table = cfg.TypeName;
            cfg.MapUniqueIndex(x => x.Code);
        });

        opts.ConfigureDocument<NumberMasteryProgress>(cfg =>
        {
            cfg.Table = cfg.TypeName;
            cfg.MapUniqueIndex(x => new { x.UserProfileId, x.LanguageCode, x.ContextCode, x.CounterId, x.System, x.Bucket });
        });
    }

    static void Table<T>(IDocumentStoreOptions opts) where T : class
        => opts.ConfigureDocument<T>(static cfg => cfg.Table = cfg.TypeName);
}
