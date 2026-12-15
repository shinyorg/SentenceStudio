using System.ComponentModel;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SentenceStudio.Application.Learners;
using SentenceStudio.Application.Practice;
using SentenceStudio.Application.Resources;
using SentenceStudio.Application.Skills;
using SentenceStudio.Application.Vocabulary;
using SentenceStudio.Services.Plans;
using SentenceStudio.Services.Progress;

namespace SentenceStudio.Coach;

/// <summary>
/// The coach's tools for one session, over the local services (the server's coach tools, without the server).
/// Read tools answer from the learner's own data. Every tool that changes data first asks the learner through
/// <see cref="CoachWorkspace.RequestApprovalAsync"/> and changes nothing when they decline.
/// Results are plain text written for the model.
/// </summary>
public class CoachToolSet(IServiceProvider services, string sessionId)
{
    const int MaxListResults = 50;

    readonly CoachWorkspace workspace = services.GetRequiredService<CoachWorkspace>();
    readonly IUserScopeProvider scope = services.GetRequiredService<IUserScopeProvider>();
    readonly ILogger logger = services.GetRequiredService<ILogger<CoachToolSet>>();

    T Get<T>() where T : notnull => services.GetRequiredService<T>();
    string UserId => this.scope.TryGetUserProfileId(out var id) ? id : String.Empty;
    static string L(string key) => LocalizationManager.Instance[key];
    static string Stamp => DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    const string NoLearner = "No learner profile is set up on this device yet.";
    const string Declined = "The learner declined. Nothing was changed. Do not offer the same change again unless they ask.";

    void Evidence(string kind, string title, string detail)
        => this.workspace.AddEvidence(sessionId, new CoachEvidence(kind, title, detail, DateTimeOffset.Now));

    public IEnumerable<AITool> Create()
    {
        // reads
        yield return AIFunctionFactory.Create(this.GetLearnerProfileSummary, "get_learner_profile_summary",
            "Reads the learner's languages, display language, preferred session length and level, plus how many words, skills and resources they have (the dashboard's numbers). 'How many words do I have' is the total words number here.");
        yield return AIFunctionFactory.Create(this.GetPracticeBalance, "get_practice_balance",
            "Minutes of practice the learner logged per activity type, and input vs output, over the last 7, 14 or 30 days.");
        yield return AIFunctionFactory.Create(this.GetPracticeHistorySummary, "get_practice_history_summary",
            "The date of the learner's last recorded practice and how many days ago it was. Call it for 'when did I last practise'.");
        yield return AIFunctionFactory.Create(this.GetVocabularyDueSummary, "get_vocabulary_due_summary",
            "Counts of the learner's words by learning status (new, learning, familiar, review, known), the 7 day success rate, and the category tags of words due for review. Never the words themselves.");
        yield return AIFunctionFactory.Create(this.ListUserVocabularies, "list_user_vocabularies",
            "Searches the learner's own vocabulary, strongest mastery first. Use it to find or count words, or to get a word's id for the other tools.");
        yield return AIFunctionFactory.Create(this.GetVocabularyWordDetail, "get_vocabulary_word_detail",
            "One of the learner's words: terms, tags, mastery and attempts.");
        yield return AIFunctionFactory.Create(this.GetVocabularyExampleSentences, "get_vocabulary_example_sentences",
            "The example sentences saved with one of the learner's words (with their ids).");
        yield return AIFunctionFactory.Create(this.GetSkillList, "get_skill_list", "The learner's active skills, with ids.");
        yield return AIFunctionFactory.Create(this.GetSkillDetail, "get_skill_detail", "One of the learner's skills.");
        yield return AIFunctionFactory.Create(this.GetResourceCatalog, "get_resource_catalog",
            "The learner's learning resources (titles, types, tags, word counts, when last used, ids) and the tags on their words. Call it before focusing on a topic or opening a resource.");
        yield return AIFunctionFactory.Create(this.GetLearningResourceDetail, "get_learning_resource_detail", "One of the learner's learning resources.");
        yield return AIFunctionFactory.Create(this.GetCurrentPlanSummary, "get_current_plan_summary",
            "Today's Plan: each activity with its minutes, resource, skill and whether it is done, plus the constraints and focus in force.");
        yield return AIFunctionFactory.Create(this.GetPlanVocabulary, "get_plan_vocabulary",
            "The words in Today's Plan, in plan order or weakest first.");
        yield return AIFunctionFactory.Create(this.PreviewPracticePlan, "preview_practice_plan",
            "Read-only: works out what Today's Plan would become under these constraints, without changing anything. Use it to check a change is possible.");
        yield return AIFunctionFactory.Create(this.GetCurrentScreen, "get_current_screen",
            "The screen of the app the learner had open when they opened this conversation.");

        // changes (each one asks the learner first)
        yield return AIFunctionFactory.Create(this.ChangeTodaysPlan, "change_todays_plan",
            "Changes Today's Plan: completed and started activities are kept, the rest is rebuilt under the constraints. Set only the fields the learner asked to change. The learner sees the new plan and approves or declines it; nothing changes until they approve. Only when they explicitly asked about Today's Plan.");
        yield return AIFunctionFactory.Create(this.UndoLastPlanChange, "undo_last_plan_change",
            "Restores Today's Plan to how it was before the last change made here. Completed work and logged minutes are kept. Asks the learner first.");
        yield return AIFunctionFactory.Create(this.ProposePlanRegeneration, "propose_plan_regeneration",
            "Makes a brand new Today's Plan, replacing the current one (like Regenerate Plan on the dashboard). For 'a new plan' with no conditions. Asks the learner first.");
        yield return AIFunctionFactory.Create(this.ProposeVocabularyEntry, "propose_vocabulary_entry",
            "Adds a word to the learner's vocabulary, optionally in one of their resources. Asks the learner first.");
        yield return AIFunctionFactory.Create(this.ProposeVocabularyEdit, "propose_vocabulary_edit",
            "Changes one of the learner's words. Pass only the fields to change. Asks the learner first.");
        yield return AIFunctionFactory.Create(this.ProposeVocabularyLink, "propose_vocabulary_link",
            "Adds one of the learner's existing words to one of their resources. Asks the learner first.");
        yield return AIFunctionFactory.Create(this.ProposeVocabularyRemoval, "propose_vocabulary_removal",
            "Deletes one of the learner's words and its progress. Cannot be undone. Asks the learner first.");
        yield return AIFunctionFactory.Create(this.ProposeExampleSentenceEntry, "propose_example_sentence_entry",
            "Saves an example sentence with one of the learner's words. Asks the learner first.");
        yield return AIFunctionFactory.Create(this.ProposeExampleSentenceRemoval, "propose_example_sentence_removal",
            "Deletes an example sentence saved with a word. Cannot be undone. Asks the learner first.");
        yield return AIFunctionFactory.Create(this.ProposeSkillEntry, "propose_skill_entry", "Creates a skill. Asks the learner first.");
        yield return AIFunctionFactory.Create(this.ProposeSkillEdit, "propose_skill_edit", "Changes a skill's title or description. Asks the learner first.");
        yield return AIFunctionFactory.Create(this.ProposeSkillArchive, "propose_skill_archive", "Archives (hides) a skill. Asks the learner first.");
        yield return AIFunctionFactory.Create(this.ProposeResourceEntry, "propose_resource_entry", "Creates a learning resource. Asks the learner first.");
        yield return AIFunctionFactory.Create(this.ProposeResourceEdit, "propose_resource_edit", "Changes a resource's title, description or tags. Asks the learner first.");
        yield return AIFunctionFactory.Create(this.ProposeResourceRemoval, "propose_resource_removal", "Deletes a learning resource. Cannot be undone. Asks the learner first.");
        yield return AIFunctionFactory.Create(this.ProposePreferenceChange, "propose_preference_change",
            "Changes the learner's preferred session length (5, 10, 15, 20, 30 or 45 minutes); Today's Plan is resized to match. Asks the learner first.");
        yield return AIFunctionFactory.Create(this.ProposeVocabularySet, "propose_vocabulary_set",
            "For a topical vocabulary review ('start a vocabulary review with words about food'): write exactly ten useful target/native pairs for the topic and pass them here. The learner sees the list; when they approve, it is saved as a new vocabulary list and the review opens.");
        yield return AIFunctionFactory.Create(this.LaunchActivity, "launch_activity",
            "Opens a practice activity for the learner, after a short countdown they can cancel. Use ids only from a tool result.");
    }

    #region reads

    async Task<string> GetLearnerProfileSummary(CancellationToken ct)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var profile = await this.Get<ILearnerProfileQueries>().GetProfileFactsAsync(user, ct);
        var counts = await this.Get<IVocabularyQueries>().GetVocabularyCountsAsync(user, ct);
        var skills = await this.Get<ISkillProfileQueries>().CountActiveSkillsAsync(user, ct);
        var resources = await this.Get<ILearningResourceQueries>().CountResourcesAsync(user, ct);

        var sb = new StringBuilder();
        if (profile != null)
        {
            sb.AppendLine($"Studying: {profile.TargetLanguages ?? profile.TargetLanguage}");
            sb.AppendLine($"Native language: {profile.NativeLanguage}");
            sb.AppendLine($"Display language: {profile.DisplayLanguage ?? "default"}");
            sb.AppendLine($"Preferred session length: {profile.PreferredSessionMinutes} min");
            if (!String.IsNullOrWhiteSpace(profile.TargetCefrLevel))
                sb.AppendLine($"Target level: {profile.TargetCefrLevel}");
        }
        sb.AppendLine($"Total words: {counts.DashboardTotal}");
        sb.AppendLine($"Skills: {skills}");
        sb.AppendLine($"Learning resources: {resources}");
        sb.AppendLine($"As of {Stamp}");
        this.Evidence("LearnerProfile", LocalizationManager.Strings.Coach_EvidenceKind_LearnerProfile, LocalizationManager.Strings.Coach_EvidenceDefinition_LearnerOverviewSummary);
        return sb.ToString();
    }

    async Task<string> GetPracticeBalance(
        [Description("The window in days: 7, 14 or 30")] int days,
        CancellationToken ct)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        days = days switch { <= 7 => 7, <= 14 => 14, _ => 30 };
        var to = DateTime.UtcNow;
        var from = to.Date.AddDays(-(days - 1));
        var rows = await this.Get<IPracticeHistoryQueries>().GetCompletionsInRangeAsync(user, from, to.AddMinutes(1), ct);
        var byType = rows
            .Where(x => x.MinutesSpent > 0)
            .GroupBy(x => x.ActivityType ?? "Other")
            .Select(g => (Type: g.Key, Minutes: g.Sum(x => x.MinutesSpent), Completed: g.Count(x => x.IsCompleted)))
            .OrderByDescending(x => x.Minutes)
            .ToList();

        var balance = await this.workspace.ReadPracticeBalanceAsync(days, ct);
        this.Evidence("PracticeBalance", LocalizationManager.Strings.Coach_EvidenceKind_PracticeBalance, LocalizationManager.Strings.Coach_EvidenceDefinition_PracticeWindowBalance + $" ({days} days)");

        if (byType.Count == 0)
            return $"No practice was logged in the last {days} days ({from:yyyy-MM-dd} to {to:yyyy-MM-dd}).";

        var sb = new StringBuilder($"Practice logged in the last {days} days ({from:yyyy-MM-dd} to {to:yyyy-MM-dd}):\n");
        foreach (var t in byType)
            sb.AppendLine($"- {t.Type}: {t.Minutes} min, {t.Completed} completed");
        if (balance != null)
            sb.AppendLine($"Input (reading, listening, reviews): {balance.InputMinutes} min. Output (speaking, writing): {balance.OutputMinutes} min.");
        return sb.ToString();
    }

    async Task<string> GetPracticeHistorySummary(CancellationToken ct)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var last = await this.Get<IPracticeHistoryQueries>().GetLastPracticeUtcAsync(user, ct);
        this.Evidence("PracticeHistory", LocalizationManager.Strings.Coach_EvidenceKind_PracticeBalance, LocalizationManager.Strings.Coach_EvidenceDefinition_LatestPracticeSummary);
        if (last == null)
            return "No practice has been recorded yet.";

        var local = last.Value.ToLocalTime();
        var days = (DateTime.Now.Date - local.Date).Days;
        return $"Last practice: {local:yyyy-MM-dd} ({days} days ago). Today is {DateTime.Now:yyyy-MM-dd}.";
    }

    async Task<string> GetVocabularyDueSummary(CancellationToken ct)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var summary = await this.Get<IProgressService>().GetVocabSummaryAsync(DateTime.UtcNow.AddDays(-7), ct);
        var tags = await this.Get<IVocabularyQueries>().GetDueWordTagsAsync(user, DateTime.UtcNow, ct);
        var topTags = tags
            .Where(x => !String.IsNullOrWhiteSpace(x))
            .SelectMany(x => x!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .GroupBy(x => x, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Take(10)
            .Select(g => $"{g.Key} ({g.Count()})");

        this.Evidence("VocabularyDue", LocalizationManager.Strings.Coach_EvidenceKind_VocabularyDue, LocalizationManager.Strings.Coach_EvidenceDefinition_TrackedVocabularyDueSummary);
        return $"""
            New: {summary.New}, learning: {summary.Learning}, familiar: {summary.Familiar}, review: {summary.Review}, known: {summary.Known}.
            Success rate over the last 7 days: {summary.SuccessRate7d:P0}.
            Due words: {tags.Count}. Their most common tags: {String.Join(", ", topTags)}.
            As of {Stamp}.
            """;
    }

    async Task<string> ListUserVocabularies(
        [Description("Text to search the target or native term for; empty for all")] string? query = null,
        [Description("Only words with this tag")] string? tag = null,
        [Description("Only words in this resource (id)")] string? resourceId = null,
        [Description("Only words with this status: new, learning, familiar, review or known")] string? status = null,
        [Description("How many words to return, 1 to 50 (default 10)")] int? maxResults = null,
        CancellationToken ct = default)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        VocabularySearchStatus? parsed = Enum.TryParse<VocabularySearchStatus>(status, true, out var s) ? s : null;
        var filter = new VocabularySearchFilter(
            String.IsNullOrWhiteSpace(query) ? null : query.Trim(),
            String.IsNullOrWhiteSpace(tag) ? null : tag.Trim(),
            String.IsNullOrWhiteSpace(resourceId) ? null : resourceId.Trim(),
            parsed,
            IncludeNeverPracticed: true
        );
        var take = Math.Clamp(maxResults ?? 10, 1, MaxListResults);
        var page = await this.Get<IVocabularyQueries>().SearchOwnedWordsAsync(user, filter, take, DateTime.UtcNow, ct);
        this.Evidence("VocabularySearch", LocalizationManager.Strings.Coach_EvidenceKind_VocabularyDue, LocalizationManager.Strings.Coach_EvidenceDefinition_UndueVocabularySearch);

        if (page.Words.Count == 0)
            return $"No matching words. The learner has {page.TotalCount} words in total.";

        var sb = new StringBuilder($"{page.MatchedCount} of {page.TotalCount} words match; showing {page.Words.Count}:\n");
        foreach (var w in page.Words)
            sb.AppendLine($"- id {w.WordId}: {w.TargetLanguageTerm} = {w.NativeLanguageTerm}; mastery {w.MasteryScore:P0}{(w.LastPracticedAt == null ? ", never practised" : "")}{(String.IsNullOrWhiteSpace(w.Tags) ? "" : "; tags " + w.Tags)}");
        return sb.ToString();
    }

    async Task<string> GetVocabularyWordDetail([Description("The word's id")] string wordId, CancellationToken ct)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var w = await this.Get<IVocabularyQueries>().GetTrackedWordAsync(user, wordId, ct);
        if (w == null)
            return "No word of the learner's has that id. Search with list_user_vocabularies.";

        this.Evidence("VocabularyDetail", w.TargetLanguageTerm ?? LocalizationManager.Strings.Coach_EvidenceKind_VocabularyDue, LocalizationManager.Strings.Coach_EvidenceDefinition_TrackedVocabularyDetail);
        return $"""
            id {w.WordId}: {w.TargetLanguageTerm} = {w.NativeLanguageTerm}
            Lemma: {w.Lemma ?? "-"}; language: {w.Language ?? "-"}; tags: {w.Tags ?? "-"}
            Mastery {w.MasteryScore:P0}; {w.CorrectAttempts} of {w.TotalAttempts} attempts correct; last practised {(w.LastPracticedAt?.ToLocalTime().ToString("yyyy-MM-dd") ?? "never")}.
            The learner can open it from Vocabulary.
            """;
    }

    async Task<string> GetVocabularyExampleSentences(
        [Description("The word's id")] string wordId,
        [Description("How many sentences, 1 to 20 (default 5)")] int? maxResults = null,
        CancellationToken ct = default)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var page = await this.Get<IVocabularyQueries>().GetWordExampleSentencesAsync(user, wordId, Math.Clamp(maxResults ?? 5, 1, 20), DateTime.UtcNow, ct);
        if (page == null)
            return "No word of the learner's has that id.";
        if (page.Sentences.Count == 0)
            return $"{page.TargetLanguageTerm} has no saved example sentences.";

        var sb = new StringBuilder($"{page.TotalCount} sentences saved with {page.TargetLanguageTerm}:\n");
        foreach (var s in page.Sentences)
            sb.AppendLine($"- id {s.SentenceId}: {s.TargetSentence}{(String.IsNullOrWhiteSpace(s.NativeSentence) ? "" : " = " + s.NativeSentence)}{(s.IsCore ? " (core)" : "")}");
        return sb.ToString();
    }

    async Task<string> GetSkillList([Description("How many, 1 to 50 (default 20)")] int? maxResults = null, CancellationToken ct = default)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var queries = this.Get<ISkillProfileQueries>();
        var total = await queries.CountActiveSkillsAsync(user, ct);
        var skills = await queries.GetRecentActiveSkillsAsync(user, Math.Clamp(maxResults ?? 20, 1, MaxListResults), ct);
        this.Evidence("Skills", LocalizationManager.Strings.Nav_Skills, LocalizationManager.Strings.Coach_EvidenceDefinition_ActiveSkillList);
        if (skills.Count == 0)
            return "The learner has no active skills.";

        var sb = new StringBuilder($"{total} active skills:\n");
        foreach (var s in skills)
            sb.AppendLine($"- id {s.SkillId}: {s.Title} ({s.Language}){(String.IsNullOrWhiteSpace(s.Description) ? "" : " - " + s.Description)}");
        return sb.ToString();
    }

    async Task<string> GetSkillDetail([Description("The skill's id")] string skillId, CancellationToken ct)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var s = await this.Get<ISkillProfileQueries>().GetActiveSkillDetailAsync(user, skillId, ct);
        if (s == null)
            return "No active skill of the learner's has that id.";

        this.Evidence("Skill", s.Title ?? LocalizationManager.Strings.Nav_Skills, LocalizationManager.Strings.Coach_EvidenceDefinition_ActiveSkillDetail);
        return $"id {s.SkillId}: {s.Title} ({s.Language}), created {s.CreatedAt:yyyy-MM-dd}\n{s.Description}";
    }

    async Task<string> GetResourceCatalog([Description("How many resources, 1 to 50 (default 20)")] int? maxResults = null, CancellationToken ct = default)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var queries = this.Get<ILearningResourceQueries>();
        var total = await queries.CountResourcesAsync(user, ct);
        var list = await queries.GetRecentResourceSummariesAsync(user, Math.Clamp(maxResults ?? 20, 1, MaxListResults), ct);
        var lastUsed = await this.Get<IPracticeHistoryQueries>().GetResourceLastUsedAsync(user, ct);
        var words = await this.Get<LearningResourceRepository>().GetAllVocabularyWordsAsync();
        var wordTags = words
            .Where(x => !String.IsNullOrWhiteSpace(x.Tags))
            .SelectMany(x => x.Tags!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .GroupBy(x => x, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Take(40)
            .Select(g => g.Key);

        this.Evidence("ResourceCatalog", LocalizationManager.Strings.Coach_EvidenceKind_ResourceCatalog, LocalizationManager.Strings.Coach_EvidenceDefinition_OwnedResourceCatalog);
        var sb = new StringBuilder($"{total} resources; showing {list.Count}:\n");
        foreach (var r in list)
        {
            var used = lastUsed.TryGetValue(r.ResourceId, out var at) ? at.ToLocalTime().ToString("yyyy-MM-dd") : "never";
            sb.AppendLine($"- id {r.ResourceId}: \"{r.Title}\" ({r.MediaType ?? "resource"}, {r.Language}), {r.VocabularyCount} words, tags {r.Tags ?? "-"}, last used {used}{(r.IsSmartResource ? ", smart list" : "")}");
        }
        sb.AppendLine("WordTags: " + String.Join(", ", wordTags));
        return sb.ToString();
    }

    async Task<string> GetLearningResourceDetail([Description("The resource's id")] string resourceId, CancellationToken ct)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var r = await this.Get<ILearningResourceQueries>().GetResourceSummaryAsync(user, resourceId, ct);
        if (r == null)
            return "No resource of the learner's has that id.";

        var used = await this.Get<IPracticeHistoryQueries>().GetResourceLastUsedAsync(user, resourceId, ct);
        this.Evidence("Resource", r.Title ?? LocalizationManager.Strings.Coach_EvidenceKind_ResourceCatalog, LocalizationManager.Strings.Coach_EvidenceDefinition_OwnedResourceDetail);
        return $"id {r.ResourceId}: \"{r.Title}\" ({r.MediaType}, {r.Language}), {r.VocabularyCount} words, tags {r.Tags ?? "-"}, transcript {(r.HasTranscript ? "yes" : "no")}, last used {used?.ToLocalTime().ToString("yyyy-MM-dd") ?? "never"}.";
    }

    async Task<string> GetCurrentPlanSummary(CancellationToken ct)
    {
        await this.workspace.RefreshAsync(ct);
        var plan = this.workspace.Plan;
        this.Evidence("PlanDay", LocalizationManager.Strings.Coach_EvidenceKind_PlanPreview, LocalizationManager.Strings.Coach_EvidenceDefinition_PlanDaySummary);
        if (plan == null)
            return "There is no plan for today. The learner can make one with Regenerate Plan, or you can offer propose_plan_regeneration.";

        var sb = new StringBuilder($"Today's Plan for {plan.GeneratedForDate:yyyy-MM-dd}: {plan.CompletedCount} of {plan.TotalCount} done, {plan.EstimatedTotalMinutes} min planned.\n");
        foreach (var item in plan.Items.OrderBy(x => x.Priority))
        {
            sb.Append($"- {CoachWorkspace.ActivityLabel(item.ActivityType)}: {item.EstimatedMinutes} min");
            if (!String.IsNullOrWhiteSpace(item.ResourceTitle))
                sb.Append($", resource \"{item.ResourceTitle}\" (id {item.ResourceId})");
            if (!String.IsNullOrWhiteSpace(item.SkillName))
                sb.Append($", skill {item.SkillName}");
            if (item.FocusVocabularyIds.Count > 0)
                sb.Append($", {item.FocusVocabularyIds.Count} words");
            sb.AppendLine(item.IsCompleted ? ", done" : item.MinutesSpent > 0 ? $", started ({item.MinutesSpent} min)" : "");
        }
        sb.AppendLine("Constraints in force: " + CoachWorkspace.DescribeConstraints(this.workspace.ActiveConstraints, this.workspace.ActiveFocusDescription));
        return sb.ToString();
    }

    async Task<string> GetPlanVocabulary(
        [Description("plan (plan order) or weakest (weakest first)")] string? order = null,
        [Description("How many words, 1 to 40 (default 20)")] int? maxResults = null,
        CancellationToken ct = default)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        await this.workspace.RefreshAsync(ct);
        var plan = this.workspace.Plan;
        if (plan == null)
            return "There is no plan for today.";

        var ids = plan.FocusVocabularyIds.Concat(plan.Items.SelectMany(x => x.FocusVocabularyIds)).Distinct().ToList();
        if (ids.Count == 0)
            return "Today's Plan has no words of its own.";

        var words = await this.Get<IVocabularyQueries>().GetOwnedWordsAsync(user, ids, ct);
        var ordered = String.Equals(order, "weakest", StringComparison.OrdinalIgnoreCase)
            ? words.OrderBy(x => x.MasteryScore).ToList()
            : words.OrderBy(x => ids.IndexOf(x.WordId)).ToList();

        this.Evidence("PlanVocabulary", LocalizationManager.Strings.Coach_WordList_Plan, LocalizationManager.Strings.Coach_EvidenceDefinition_PlanVocabulary);
        var sb = new StringBuilder($"{ids.Count} words in Today's Plan:\n");
        foreach (var w in ordered.Take(Math.Clamp(maxResults ?? 20, 1, 40)))
            sb.AppendLine($"- id {w.WordId}: {w.TargetLanguageTerm} = {w.NativeLanguageTerm}; {(w.HasProgress ? $"mastery {w.MasteryScore:P0}" : LocalizationManager.Strings.Coach_WordList_NotPractised)}");
        return sb.ToString();
    }

    async Task<string> PreviewPracticePlan(
        [Description("Minutes available today, 3 to 90")] int? availableMinutes = null,
        [Description("false when the learner cannot listen to audio")] bool? audioAllowed = null,
        [Description("false when the learner cannot speak")] bool? speechAllowed = null,
        [Description("false when the learner cannot type")] bool? typingAllowed = null,
        [Description("Listening, Speaking, Reading, Writing or Vocabulary")] string? skillEmphasis = null,
        [Description("Normal or Low")] string? energyLevel = null,
        CancellationToken ct = default)
    {
        var constraints = this.BuildConstraints(availableMinutes, audioAllowed, speechAllowed, typingAllowed, skillEmphasis, energyLevel);
        var (suggestion, problem) = await this.workspace.PreviewAsync(constraints, null, null, ct);
        this.Evidence("PlanPreview", LocalizationManager.Strings.Coach_EvidenceKind_PlanPreview, LocalizationManager.Strings.Coach_EvidenceDefinition_DeterministicPlanPreview);
        if (suggestion == null)
            return problem ?? "No plan could be previewed.";

        return "Preview only, nothing was changed:\n" + DescribeSuggestion(suggestion);
    }

    Task<string> GetCurrentScreen(CancellationToken ct)
        => Task.FromResult(String.IsNullOrWhiteSpace(this.workspace.CurrentScreen)
            ? "Unknown: no screen was reported."
            : "The learner had this screen open: " + this.workspace.CurrentScreen);

    #endregion

    #region plan changes

    async Task<string> ChangeTodaysPlan(
        [Description("Minutes available today, 3 to 90")] int? availableMinutes = null,
        [Description("false when the learner cannot listen to audio")] bool? audioAllowed = null,
        [Description("false when the learner cannot speak")] bool? speechAllowed = null,
        [Description("false when the learner cannot type")] bool? typingAllowed = null,
        [Description("Listening, Speaking, Reading, Writing or Vocabulary")] string? skillEmphasis = null,
        [Description("Normal or Low")] string? energyLevel = null,
        [Description("The learner's own words for a vocabulary focus ('active verbs', 'food'), at most eight words; empty for none")] string? vocabularyFocusDescription = null,
        [Description("For a focus on a kind of word: Noun, Verb, Adjective, Adverb, Expression, Counter or Particle")] string? vocabularyFocusPartOfSpeech = null,
        [Description("For a topic focus: up to five WordTags or resource titles from get_resource_catalog that fit the topic, copied exactly")] string[]? vocabularyFocusTopics = null,
        CancellationToken ct = default)
    {
        var constraints = this.BuildConstraints(availableMinutes, audioAllowed, speechAllowed, typingAllowed, skillEmphasis, energyLevel);
        IReadOnlyList<string>? focusIds = null;
        var focusNote = "";
        var wantsFocus = !String.IsNullOrWhiteSpace(vocabularyFocusPartOfSpeech) || vocabularyFocusTopics is { Length: > 0 };
        if (wantsFocus)
        {
            var (ids, note) = await this.ResolveFocusAsync(vocabularyFocusDescription, vocabularyFocusPartOfSpeech, vocabularyFocusTopics, ct);
            if (ids == null)
                return note;
            focusIds = ids;
            focusNote = note;
        }

        var (suggestion, problem) = await this.workspace.PreviewAsync(constraints, focusIds, vocabularyFocusDescription, ct);
        if (suggestion == null)
            return (problem ?? "No plan could be built.") + " Nothing was changed.";

        this.workspace.ShowSuggestion(suggestion);
        var lines = suggestion.Items
            .Where(x => x.Change != CoachPlanChangeKind.None)
            .Select(x => $"{ChangeLabel(x.Change)}: {x.Title}{(x.ResourceTitle == null ? "" : " · " + x.ResourceTitle)} ({x.EstimatedMinutes} min)")
            .ToList();
        lines.Add(LocalizationManager.Strings.Coach_PlanTotalMinutesFormat(suggestion.TotalMinutes));

        var approved = await this.workspace.RequestApprovalAsync(new CoachPendingAction
        {
            Kind = CoachActionKind.Plan,
            Title = LocalizationManager.Strings.Coach_SuggestionLabel,
            Summary = CoachWorkspace.DescribeConstraints(constraints, vocabularyFocusDescription),
            Lines = lines,
            Notice = LocalizationManager.Strings.Coach_WriteReversibleNotice,
            AcceptText = LocalizationManager.Strings.Coach_Accept,
            DeclineText = LocalizationManager.Strings.Coach_Reject
        }, ct);

        if (!approved)
        {
            this.workspace.ShowSuggestion(null);
            return Declined + " Today's Plan is unchanged.";
        }

        var result = await this.workspace.ApplyAsync(constraints, focusIds, vocabularyFocusDescription, suggestion.Before.Version, CancellationToken.None);
        return result.Outcome switch
        {
            PlanRevisionOutcome.Applied => $"Applied. Today's Plan was updated: {result.AddedItemCount + result.ReplacedItemCount + result.AdjustedItemCount + result.RemovedItemCount} remaining items changed; {result.PreservedCompletedCount} completed items and {result.PreservedMinutesSpent} logged minutes kept. {focusNote} It can be undone with undo_last_plan_change.",
            PlanRevisionOutcome.NoChange => "The plan already matched; nothing changed.",
            PlanRevisionOutcome.StalePlanVersion => "Today's Plan changed while the learner was deciding, so nothing was applied. Offer to try again.",
            _ => $"Today's Plan could not be updated ({result.Outcome}). Nothing changed."
        };
    }

    async Task<(IReadOnlyList<string>? Ids, string Note)> ResolveFocusAsync(string? description, string? partOfSpeech, string[]? topics, CancellationToken ct)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return (null, NoLearner);

        var topicList = (topics ?? []).Where(x => !String.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Take(5).ToList();
        var resourceIds = new List<string>();
        var tags = new List<string>();
        if (topicList.Count > 0)
        {
            var resources = await this.Get<ILearningResourceQueries>().GetResourceSummariesAsync(user, ct);
            foreach (var topic in topicList)
            {
                var match = resources.FirstOrDefault(x => String.Equals(x.Title?.Trim(), topic, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                    resourceIds.Add(match.ResourceId);
                else
                    tags.Add(topic);
            }
        }

        var request = new VocabularyFocusRequest
        {
            DisplayDescription = description,
            PartOfSpeech = Enum.TryParse<VocabularyPartOfSpeech>(partOfSpeech, true, out var pos) ? pos : null,
            CategoryTags = tags,
            ResourceIds = resourceIds
        };
        var result = await this.Get<IVocabularyFocusResolver>().ResolveAsync(request, ct);
        return result.Outcome switch
        {
            VocabularyFocusOutcome.Success => (result.Items.Select(x => x.VocabularyWordId).ToList(), $"The focus selected {result.MatchedCount} of the learner's words."),
            VocabularyFocusOutcome.NoMatches => (null, "None of the learner's words match that focus. Nothing was changed. Say so, and suggest a topic from get_resource_catalog."),
            VocabularyFocusOutcome.InsufficientMatches => (null, $"Only {result.MatchedCount} of the learner's words match that focus, too few for a focus. Nothing was changed."),
            VocabularyFocusOutcome.MetadataUnavailable => (null, "Too few of the learner's words are classified for that kind of focus. Nothing was changed. A topic focus may work instead."),
            _ => (null, "That focus could not be used: " + String.Join(" ", result.ValidationErrors) + " Nothing was changed.")
        };
    }

    async Task<string> UndoLastPlanChange(CancellationToken ct)
    {
        var last = this.workspace.LastUndoable;
        if (last == null)
            return "There is no change to Today's Plan made here that can be undone.";

        var approved = await this.workspace.RequestApprovalAsync(new CoachPendingAction
        {
            Kind = CoachActionKind.Plan,
            Title = LocalizationManager.Strings.Coach_Undo,
            Summary = last.Summary,
            Lines = [LocalizationManager.Strings.Coach_ReceiptUndone],
            AcceptText = LocalizationManager.Strings.Coach_Undo,
            DeclineText = LocalizationManager.Strings.Coach_Cancel
        }, ct);
        if (!approved)
            return Declined;

        var result = await this.workspace.UndoLastAsync(CancellationToken.None);
        return result?.IsSuccessful == true
            ? "Undone: the previous remaining items are back. Completed work and logged minutes are unchanged."
            : $"The change could not be undone ({result?.Outcome}). Today's Plan is as it was.";
    }

    async Task<string> ProposePlanRegeneration(CancellationToken ct)
    {
        var approved = await this.workspace.RequestApprovalAsync(new CoachPendingAction
        {
            Kind = CoachActionKind.Plan,
            Title = LocalizationManager.Strings.Coach_WriteKindPlanRegenerate,
            Summary = LocalizationManager.Strings.Coach_WriteKindPlanRegenerate,
            Notice = LocalizationManager.Strings.Coach_WriteIrreversibleNotice,
            AcceptText = LocalizationManager.Strings.Coach_WriteAccept,
            DeclineText = LocalizationManager.Strings.Coach_WriteDecline
        }, ct);
        if (!approved)
            return Declined;

        var plan = await this.workspace.RegenerateAsync(CancellationToken.None);
        return plan == null
            ? "No plan could be made: a plan needs a learning resource or some vocabulary to draw on. Nothing changed."
            : $"A new Today's Plan was made: {plan.TotalCount} activities, {plan.EstimatedTotalMinutes} min.";
    }

    PlanConstraints? BuildConstraints(int? minutes, bool? audio, bool? speech, bool? typing, string? emphasis, string? energy)
    {
        var current = this.workspace.ActiveConstraints ?? new PlanConstraints();
        var anything = minutes != null || audio != null || speech != null || typing != null || emphasis != null || energy != null;
        if (!anything)
            return this.workspace.ActiveConstraints;

        return current with
        {
            AvailableMinutes = minutes ?? current.AvailableMinutes,
            AudioAllowed = audio ?? current.AudioAllowed,
            SpeechAllowed = speech ?? current.SpeechAllowed,
            TypingAllowed = typing ?? current.TypingAllowed,
            SkillEmphasis = Enum.TryParse<PlanSkillEmphasis>(emphasis, true, out var e) ? e : current.SkillEmphasis,
            EnergyLevel = Enum.TryParse<PlanEnergyLevel>(energy, true, out var en) ? en : current.EnergyLevel
        };
    }

    static string ChangeLabel(CoachPlanChangeKind kind) => kind switch
    {
        CoachPlanChangeKind.Added => LocalizationManager.Strings.Coach_ChangeAdded,
        CoachPlanChangeKind.Removed => LocalizationManager.Strings.Coach_ChangeRemoved,
        CoachPlanChangeKind.Adjusted => LocalizationManager.Strings.Coach_ChangeAdjusted,
        CoachPlanChangeKind.Kept => LocalizationManager.Strings.Coach_ChangeKept,
        _ => ""
    };

    static string DescribeSuggestion(CoachPlanSuggestion s)
    {
        var sb = new StringBuilder();
        foreach (var item in s.Items)
            sb.AppendLine($"- {item.Title}{(item.ResourceTitle == null ? "" : " · " + item.ResourceTitle)}: {item.EstimatedMinutes} min{(item.Change == CoachPlanChangeKind.None ? "" : " (" + item.Change + ")")}");
        sb.AppendLine($"Total: {s.TotalMinutes} min.");
        return sb.ToString();
    }

    #endregion

    #region data changes

    Task<bool> Ask(string kindKey, string summary, IReadOnlyList<string> lines, bool reversible, CancellationToken ct, bool destructive = false)
        => this.workspace.RequestApprovalAsync(new CoachPendingAction
        {
            Kind = CoachActionKind.Write,
            Title = L(kindKey),
            Summary = summary,
            Lines = lines,
            Notice = reversible ? LocalizationManager.Strings.Coach_WriteReversibleNotice : LocalizationManager.Strings.Coach_WriteIrreversibleNotice,
            AcceptText = destructive ? LocalizationManager.Strings.Coach_WriteConfirm : LocalizationManager.Strings.Coach_WriteAccept,
            DeclineText = LocalizationManager.Strings.Coach_WriteDecline,
            IsDestructive = destructive
        }, ct);

    async Task<string> ProposeVocabularyEntry(
        [Description("The word in the language being studied")] string targetTerm,
        [Description("Its meaning in the learner's native language")] string nativeTerm,
        [Description("Resource id to add it to, from get_resource_catalog; empty for none")] string? resourceId = null,
        [Description("Comma-separated tags")] string? tags = null,
        CancellationToken ct = default)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;
        if (String.IsNullOrWhiteSpace(targetTerm) || String.IsNullOrWhiteSpace(nativeTerm))
            return "Both the target term and the native term are needed.";

        var repo = this.Get<LearningResourceRepository>();
        var duplicate = await repo.FindDuplicateVocabularyWordAsync(targetTerm.Trim(), nativeTerm.Trim(), ct);
        if (duplicate != null)
            return $"The learner already has this word (id {duplicate.Id}). Nothing was changed.";

        var resourceTitle = (string?)null;
        if (!String.IsNullOrWhiteSpace(resourceId))
        {
            var resource = await this.Get<ILearningResourceQueries>().GetResourceSummaryAsync(user, resourceId, ct);
            if (resource == null)
                return "No resource of the learner's has that id. Nothing was changed.";
            resourceTitle = resource.Title;
        }

        var lines = new List<string> { $"{targetTerm.Trim()} = {nativeTerm.Trim()}" };
        if (resourceTitle != null)
            lines.Add("→ " + resourceTitle);
        if (!String.IsNullOrWhiteSpace(tags))
            lines.Add(tags);

        if (!await this.Ask("Coach_WriteKindVocabularyAdd", targetTerm.Trim(), lines, true, ct))
            return Declined;

        var language = (await this.Get<ILearnerProfileQueries>().GetProfileFactsAsync(user, CancellationToken.None))?.TargetLanguage ?? "Korean";
        var word = new VocabularyWord
        {
            TargetLanguageTerm = targetTerm.Trim(),
            NativeLanguageTerm = nativeTerm.Trim(),
            Language = language,
            Tags = String.IsNullOrWhiteSpace(tags) ? null : tags.Trim()
        };

        if (resourceId != null && resourceTitle != null)
        {
            var status = await repo.CreateAndAttachOwnedVocabularyAsync(resourceId, word, language, user, CancellationToken.None);
            return status == ResourceVocabularyWriteStatus.Success
                ? $"Added {word.TargetLanguageTerm} to \"{resourceTitle}\" (word id {word.Id})."
                : $"The word could not be added ({status}). Nothing was changed.";
        }

        var saved = await repo.SaveWordAsync(word, user);
        return saved > 0 ? $"Added {word.TargetLanguageTerm} to the learner's vocabulary (word id {word.Id})." : "The word could not be saved. Nothing was changed.";
    }

    async Task<string> ProposeVocabularyEdit(
        [Description("The word's id")] string wordId,
        [Description("New target term, or empty to keep")] string? targetTerm = null,
        [Description("New native term, or empty to keep")] string? nativeTerm = null,
        [Description("New comma-separated tags, or empty to keep")] string? tags = null,
        [Description("New mnemonic, or empty to keep")] string? mnemonic = null,
        CancellationToken ct = default)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var repo = this.Get<LearningResourceRepository>();
        var word = await repo.GetVocabularyWordByIdAsync(wordId, user);
        if (word == null)
            return "No word of the learner's has that id. Nothing was changed.";

        var lines = new List<string>();
        if (!String.IsNullOrWhiteSpace(targetTerm)) lines.Add($"{word.TargetLanguageTerm} → {targetTerm.Trim()}");
        if (!String.IsNullOrWhiteSpace(nativeTerm)) lines.Add($"{word.NativeLanguageTerm} → {nativeTerm.Trim()}");
        if (!String.IsNullOrWhiteSpace(tags)) lines.Add($"{word.Tags ?? "-"} → {tags.Trim()}");
        if (!String.IsNullOrWhiteSpace(mnemonic)) lines.Add($"→ {mnemonic.Trim()}");
        if (lines.Count == 0)
            return "Nothing to change was given.";

        if (!await this.Ask("Coach_WriteKindVocabularyEdit", word.TargetLanguageTerm ?? "", lines, true, ct))
            return Declined;

        if (!String.IsNullOrWhiteSpace(targetTerm)) word.TargetLanguageTerm = targetTerm.Trim();
        if (!String.IsNullOrWhiteSpace(nativeTerm)) word.NativeLanguageTerm = nativeTerm.Trim();
        if (!String.IsNullOrWhiteSpace(tags)) word.Tags = tags.Trim();
        if (!String.IsNullOrWhiteSpace(mnemonic)) word.MnemonicText = mnemonic.Trim();
        var ok = await repo.UpdateVocabularyWordAsync(word, user);
        return ok ? $"Updated {word.TargetLanguageTerm}." : "The word could not be updated. Nothing was changed.";
    }

    async Task<string> ProposeVocabularyLink(
        [Description("The word's id")] string wordId,
        [Description("The resource's id")] string resourceId,
        CancellationToken ct)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var repo = this.Get<LearningResourceRepository>();
        var word = await repo.GetVocabularyWordByIdAsync(wordId, user);
        var resource = await this.Get<ILearningResourceQueries>().GetResourceSummaryAsync(user, resourceId, ct);
        if (word == null || resource == null)
            return "That word or resource is not the learner's. Nothing was changed.";

        if (!await this.Ask("Coach_WriteKindVocabularyLink", word.TargetLanguageTerm ?? "", [$"{word.TargetLanguageTerm} → {resource.Title}"], true, ct))
            return Declined;

        var status = await repo.AttachOwnedVocabularyAsync(resourceId, wordId, word.Language ?? "", user, CancellationToken.None);
        return status switch
        {
            ResourceVocabularyWriteStatus.Success => $"Added {word.TargetLanguageTerm} to \"{resource.Title}\".",
            ResourceVocabularyWriteStatus.AlreadyPresent => $"{word.TargetLanguageTerm} was already in \"{resource.Title}\".",
            _ => $"It could not be linked ({status}). Nothing was changed."
        };
    }

    async Task<string> ProposeVocabularyRemoval([Description("The word's id")] string wordId, CancellationToken ct)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var repo = this.Get<LearningResourceRepository>();
        var word = await repo.GetVocabularyWordByIdAsync(wordId, user);
        if (word == null)
            return "No word of the learner's has that id. Nothing was changed.";

        if (!await this.Ask("Coach_WriteKindVocabularyRemove", word.TargetLanguageTerm ?? "", [$"{word.TargetLanguageTerm} = {word.NativeLanguageTerm}"], false, ct, destructive: true))
            return Declined;

        var result = await repo.DeleteVocabularyWordAsync(wordId, user, CancellationToken.None);
        return result == VocabularyWordDeleteResult.Deleted ? $"Deleted {word.TargetLanguageTerm}." : $"The word was not deleted ({result}).";
    }

    async Task<string> ProposeExampleSentenceEntry(
        [Description("The word's id")] string wordId,
        [Description("The sentence in the language being studied")] string targetSentence,
        [Description("Its translation")] string? nativeSentence = null,
        [Description("true when the learner wrote the sentence")] bool writtenByLearner = false,
        CancellationToken ct = default)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var word = await this.Get<LearningResourceRepository>().GetVocabularyWordByIdAsync(wordId, user);
        if (word == null)
            return "No word of the learner's has that id. Nothing was changed.";
        if (String.IsNullOrWhiteSpace(targetSentence))
            return "The sentence is empty.";

        var lines = new List<string> { targetSentence.Trim() };
        if (!String.IsNullOrWhiteSpace(nativeSentence))
            lines.Add(nativeSentence.Trim());
        if (!await this.Ask("Coach_WriteKindExampleSentenceAdd", word.TargetLanguageTerm ?? "", lines, true, ct))
            return Declined;

        var saved = await this.Get<ExampleSentenceRepository>().CreateAsync(new ExampleSentence
        {
            UserProfileId = user,
            VocabularyWordId = wordId,
            TargetSentence = targetSentence.Trim(),
            NativeSentence = String.IsNullOrWhiteSpace(nativeSentence) ? null : nativeSentence.Trim(),
            Source = writtenByLearner ? ExampleSentenceSource.UserAuthored : ExampleSentenceSource.AiGenerated
        });
        return $"Saved the sentence with {word.TargetLanguageTerm} (sentence id {saved.Id}).";
    }

    async Task<string> ProposeExampleSentenceRemoval([Description("The sentence's id")] string sentenceId, CancellationToken ct)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var store = this.Get<Shiny.DocumentDb.IDocumentStore>();
        var sentence = await store.Get<ExampleSentence>(sentenceId);
        if (sentence == null || (sentence.UserProfileId != null && sentence.UserProfileId != user))
            return "No sentence of the learner's has that id. Nothing was changed.";

        if (!await this.Ask("Coach_WriteKindExampleSentenceRemove", sentence.TargetSentence, [sentence.TargetSentence], false, ct, destructive: true))
            return Declined;

        await this.Get<ExampleSentenceRepository>().DeleteAsync(sentenceId);
        return "Deleted the sentence.";
    }

    async Task<string> ProposeSkillEntry(
        [Description("The skill's title")] string title,
        [Description("What the skill is about")] string description,
        [Description("Its language; empty for the language being studied")] string? language = null,
        CancellationToken ct = default)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;
        if (String.IsNullOrWhiteSpace(title))
            return "A skill needs a title.";

        if (!await this.Ask("Coach_WriteKindSkillAdd", title.Trim(), [title.Trim(), description], true, ct))
            return Declined;

        var lang = language ?? (await this.Get<ILearnerProfileQueries>().GetProfileFactsAsync(user, CancellationToken.None))?.TargetLanguage ?? "Korean";
        var skill = new SkillProfile { Title = title.Trim(), Description = description, Language = lang, UserProfileId = user };
        var id = await this.Get<SkillProfileRepository>().SaveAsync(skill, user);
        return String.IsNullOrEmpty(id) ? "The skill could not be saved." : $"Created the skill \"{skill.Title}\" (id {id}).";
    }

    async Task<string> ProposeSkillEdit(
        [Description("The skill's id")] string skillId,
        [Description("New title, or empty to keep")] string? title = null,
        [Description("New description, or empty to keep")] string? description = null,
        CancellationToken ct = default)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var repo = this.Get<SkillProfileRepository>();
        var skill = await repo.GetSkillProfileAsync(skillId, user);
        if (skill == null)
            return "No skill of the learner's has that id. Nothing was changed.";

        var lines = new List<string>();
        if (!String.IsNullOrWhiteSpace(title)) lines.Add($"{skill.Title} → {title.Trim()}");
        if (!String.IsNullOrWhiteSpace(description)) lines.Add(description.Trim());
        if (lines.Count == 0)
            return "Nothing to change was given.";

        if (!await this.Ask("Coach_WriteKindSkillEdit", skill.Title ?? "", lines, true, ct))
            return Declined;

        if (!String.IsNullOrWhiteSpace(title)) skill.Title = title.Trim();
        if (!String.IsNullOrWhiteSpace(description)) skill.Description = description.Trim();
        var id = await repo.SaveAsync(skill, user);
        return String.IsNullOrEmpty(id) ? "The skill could not be saved." : $"Updated the skill \"{skill.Title}\".";
    }

    async Task<string> ProposeSkillArchive([Description("The skill's id")] string skillId, CancellationToken ct)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var repo = this.Get<SkillProfileRepository>();
        var skill = await repo.GetSkillProfileAsync(skillId, user);
        if (skill == null)
            return "No skill of the learner's has that id. Nothing was changed.";

        if (!await this.Ask("Coach_WriteKindSkillArchive", skill.Title ?? "", [skill.Title ?? ""], true, ct, destructive: true))
            return Declined;

        var count = await repo.SetArchivedAsync(skillId, true, user);
        return count > 0 ? $"Archived \"{skill.Title}\". It can be restored from Skills." : "The skill could not be archived.";
    }

    async Task<string> ProposeResourceEntry(
        [Description("The resource's title")] string title,
        [Description("A short description")] string description,
        [Description("Its type, e.g. Vocabulary List, Article, Video, Podcast; empty for a vocabulary list")] string? mediaType = null,
        [Description("Comma-separated tags")] string? tags = null,
        CancellationToken ct = default)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;
        if (String.IsNullOrWhiteSpace(title))
            return "A resource needs a title.";

        if (!await this.Ask("Coach_WriteKindResourceAdd", title.Trim(), [title.Trim(), description], true, ct))
            return Declined;

        var lang = (await this.Get<ILearnerProfileQueries>().GetProfileFactsAsync(user, CancellationToken.None))?.TargetLanguage ?? "Korean";
        var resource = new LearningResource
        {
            Title = title.Trim(),
            Description = description,
            MediaType = String.IsNullOrWhiteSpace(mediaType) ? "Vocabulary List" : mediaType.Trim(),
            Language = lang,
            Tags = tags,
            UserProfileId = user
        };
        var id = await this.Get<LearningResourceRepository>().SaveResourceAsync(resource, user);
        return String.IsNullOrEmpty(id) ? "The resource could not be saved." : $"Created \"{resource.Title}\" (resource id {id}).";
    }

    async Task<string> ProposeResourceEdit(
        [Description("The resource's id")] string resourceId,
        [Description("New title, or empty to keep")] string? title = null,
        [Description("New description, or empty to keep")] string? description = null,
        [Description("New comma-separated tags, or empty to keep")] string? tags = null,
        CancellationToken ct = default)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var repo = this.Get<LearningResourceRepository>();
        var resource = await repo.GetResourceAsync(resourceId, user);
        if (resource == null || resource.IsSmartResource)
            return "That is not one of the learner's own resources. Nothing was changed.";

        var lines = new List<string>();
        if (!String.IsNullOrWhiteSpace(title)) lines.Add($"{resource.Title} → {title.Trim()}");
        if (!String.IsNullOrWhiteSpace(description)) lines.Add(description.Trim());
        if (!String.IsNullOrWhiteSpace(tags)) lines.Add($"{resource.Tags ?? "-"} → {tags.Trim()}");
        if (lines.Count == 0)
            return "Nothing to change was given.";

        if (!await this.Ask("Coach_WriteKindResourceEdit", resource.Title ?? "", lines, true, ct))
            return Declined;

        if (!String.IsNullOrWhiteSpace(title)) resource.Title = title.Trim();
        if (!String.IsNullOrWhiteSpace(description)) resource.Description = description.Trim();
        if (!String.IsNullOrWhiteSpace(tags)) resource.Tags = tags.Trim();
        var id = await repo.SaveResourceAsync(resource, user);
        return String.IsNullOrEmpty(id) ? "The resource could not be saved." : $"Updated \"{resource.Title}\".";
    }

    async Task<string> ProposeResourceRemoval([Description("The resource's id")] string resourceId, CancellationToken ct)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var repo = this.Get<LearningResourceRepository>();
        var resource = await repo.GetResourceAsync(resourceId, user);
        if (resource == null || resource.IsSmartResource)
            return "That is not one of the learner's own resources. Nothing was changed.";

        if (!await this.Ask("Coach_WriteKindResourceRemove", resource.Title ?? "", [resource.Title ?? ""], false, ct, destructive: true))
            return Declined;

        var count = await repo.DeleteResourceAsync(resource, user, allowSmartResource: false);
        return count > 0 ? $"Deleted \"{resource.Title}\". Its words stay in the learner's vocabulary." : "The resource could not be deleted.";
    }

    async Task<string> ProposePreferenceChange(
        [Description("Preferred session length in minutes: 5, 10, 15, 20, 30 or 45")] int sessionMinutes,
        CancellationToken ct)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        int[] allowed = [5, 10, 15, 20, 30, 45];
        if (!allowed.Contains(sessionMinutes))
            return "The session length must be 5, 10, 15, 20, 30 or 45 minutes.";

        var current = (await this.Get<ILearnerProfileQueries>().GetProfileFactsAsync(user, ct))?.PreferredSessionMinutes;
        if (!await this.Ask("Coach_WriteKindSettingChange", $"{current} → {sessionMinutes} min", [$"{current} min → {sessionMinutes} min"], true, ct))
            return Declined;

        var ok = await this.Get<UserProfileRepository>().SavePreferredSessionMinutesAsync(user, sessionMinutes, CancellationToken.None);
        if (!ok)
            return "The setting could not be saved.";

        var note = "";
        if (this.workspace.CanEditPlan || (await this.Get<IPlanService>().GetTodayAsync(CancellationToken.None)) != null)
        {
            var constraints = (this.workspace.ActiveConstraints ?? new PlanConstraints()) with { AvailableMinutes = sessionMinutes };
            var result = await this.workspace.ApplyAsync(constraints, null, this.workspace.ActiveFocusDescription, null, CancellationToken.None);
            note = result.IsApplied ? " Today's Plan was resized to match." : "";
        }
        return $"The preferred session length is now {sessionMinutes} minutes.{note}";
    }

    async Task<string> ProposeVocabularySet(
        [Description("The topic, in the learner's words")] string topic,
        [Description("Exactly ten pairs, one per item, written 'target term|native term'")] string[] pairs,
        CancellationToken ct)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return NoLearner;

        var parsed = (pairs ?? [])
            .Select(x => x.Split('|', 2, StringSplitOptions.TrimEntries))
            .Where(x => x.Length == 2 && x[0].Length > 0 && x[1].Length > 0)
            .DistinctBy(x => x[0])
            .Take(10)
            .ToList();
        if (parsed.Count < 5)
            return "Write ten 'target|native' pairs for the topic and call this again.";

        var title = topic.Trim();
        if (!await this.Ask("Coach_WriteKindVocabularyAdd", title, parsed.Select(x => $"{x[0]} = {x[1]}").ToList(), true, ct))
            return Declined;

        var lang = (await this.Get<ILearnerProfileQueries>().GetProfileFactsAsync(user, CancellationToken.None))?.TargetLanguage ?? "Korean";
        var resource = new LearningResource
        {
            Title = title,
            Description = $"Words about {title}",
            MediaType = "Vocabulary List",
            Language = lang,
            Tags = title,
            UserProfileId = user
        };
        var words = parsed.Select(x => new VocabularyWord
        {
            TargetLanguageTerm = x[0],
            NativeLanguageTerm = x[1],
            Language = lang,
            Tags = title
        }).ToList();

        var created = await this.Get<LearningResourceRepository>().CreateOwnedResourceWithVocabularyAsync(resource, words, user, CancellationToken.None);
        if (created.Status != ResourceCreationStatus.Success || created.ResourceId == null)
            return $"The list could not be saved ({created.Status}). Nothing was changed.";

        var launched = await this.workspace.RequestApprovalAsync(LaunchCard(CoachActivity.VocabularyQuiz, title), CancellationToken.None);
        if (launched)
            await this.Navigate(new CoachActivityLaunch(CoachActivity.VocabularyQuiz, [created.ResourceId], null, null));

        return $"Saved {words.Count} words as the vocabulary list \"{title}\" (resource id {created.ResourceId}).{(launched ? " The vocabulary review is opening." : " The learner chose not to start the review now.")}";
    }

    #endregion

    #region activities

    async Task<string> LaunchActivity(
        [Description("VocabularyQuiz, VocabularyMatching, Conversation, Cloze, Translation, NumberDrill, Writing, Reading, Shadowing, HowDoYouSay, WordAssociation, Diary, Flashcards, Scene, MinimalPairs or VideoWatching")] string activity,
        [Description("A resource id from a tool result, when the activity uses one")] string? resourceId = null,
        [Description("A skill id from a tool result")] string? skillId = null,
        [Description("For a conversation: the situation in the learner's words")] string? scenario = null,
        CancellationToken ct = default)
    {
        if (!Enum.TryParse<CoachActivity>(activity, true, out var kind))
            return "That activity does not exist. Use one of the listed names.";

        var user = this.UserId;
        var resourceIds = new List<string>();
        if (!String.IsNullOrWhiteSpace(resourceId) && user.Length > 0)
        {
            var owned = await this.Get<ILearningResourceQueries>().GetResourceSummaryAsync(user, resourceId, ct);
            if (owned != null)
                resourceIds.Add(owned.ResourceId);
        }
        string? skill = null;
        if (!String.IsNullOrWhiteSpace(skillId) && user.Length > 0)
            skill = (await this.Get<ISkillProfileQueries>().GetActiveSkillDetailAsync(user, skillId, ct))?.SkillId;

        var matched = kind == CoachActivity.Conversation ? BuiltInConversationScenarios.Match(scenario) : null;
        var scenarioName = matched?.Name;

        var accepted = await this.workspace.RequestApprovalAsync(LaunchCard(kind, scenarioName), ct);
        if (!accepted)
            return "The learner chose not to open it now. Nothing was opened.";

        var launch = new CoachActivityLaunch(kind, resourceIds, skill, scenarioName, null, matched?.Id);
        var ok = await this.Navigate(launch);
        return ok ? $"Opened {kind}." : $"{kind} could not be opened on this device.";
    }

    static CoachPendingAction LaunchCard(CoachActivity activity, string? detail)
    {
        var name = ActivityName(activity);
        return new CoachPendingAction
        {
            Kind = CoachActionKind.Launch,
            Title = LocalizationManager.Strings.Coach_ActivityLaunch_TitleFormat(name),
            Summary = detail ?? name,
            AcceptText = LocalizationManager.Strings.Coach_ActivityLaunch_Start,
            DeclineText = LocalizationManager.Strings.Coach_ActivityLaunch_NotNow,
            CountdownSeconds = 5
        };
    }

    public static string ActivityName(CoachActivity activity) => activity switch
    {
        CoachActivity.VocabularyQuiz => LocalizationManager.Strings.Activity_VocabQuiz,
        CoachActivity.VocabularyMatching => LocalizationManager.Strings.Activity_VocabMatching,
        CoachActivity.Conversation => LocalizationManager.Strings.Activity_Conversation,
        CoachActivity.Cloze => LocalizationManager.Strings.Activity_Cloze,
        CoachActivity.Translation => LocalizationManager.Strings.Activity_Translate,
        CoachActivity.NumberDrill => LocalizationManager.Strings.Activity_NumberDrill,
        CoachActivity.Writing => LocalizationManager.Strings.Activity_Writing,
        CoachActivity.Reading => LocalizationManager.Strings.Activity_Reading,
        CoachActivity.Shadowing => LocalizationManager.Strings.Activity_Shadowing,
        CoachActivity.HowDoYouSay => LocalizationManager.Strings.Activity_HowDoYouSay,
        CoachActivity.WordAssociation => LocalizationManager.Strings.Activity_WordAssociation,
        CoachActivity.Diary => LocalizationManager.Strings.Activity_Diary,
        CoachActivity.Scene => LocalizationManager.Strings.Activity_DescribeScene,
        CoachActivity.MinimalPairs => LocalizationManager.Strings.Activity_MinimalPairs,
        CoachActivity.VideoWatching => LocalizationManager.Strings.Activity_VideoWatching,
        _ => LocalizationManager.Strings.Activity_Generic
    };

    async Task<bool> Navigate(CoachActivityLaunch launch)
    {
        var navigator = services.GetService<ICoachNavigator>();
        if (navigator == null)
            return false;

        try
        {
            return await navigator.LaunchActivityAsync(launch);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Coach could not open {Activity}", launch.Activity);
            return false;
        }
    }

    #endregion
}
