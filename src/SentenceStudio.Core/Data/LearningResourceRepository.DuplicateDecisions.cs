using Microsoft.Extensions.Logging;
using SentenceStudio.Services;

namespace SentenceStudio.Data;

/// <summary>
/// Duplicate decisions (docs/duplicate-merge-ai-plan.md): copies kept apart, the AI's confident
/// calls applied as merges and kept-apart records, and Undo. Every read and write is the
/// learner's own (the one ownership rule); an absent learner writes nothing. Each decision and
/// what it changed are committed together in one document session.
/// </summary>
public partial class LearningResourceRepository
{
    /// <summary>How many standing decisions the duplicate page lists (newest first).</summary>
    public const int DuplicateDecisionListSize = 50;

    /// <summary>
    /// Keeps the learner's copies of one term apart: records a kept-apart decision, so the
    /// duplicate scan stops showing them until a new copy of the term arrives or it is undone.
    /// Every copy must be the learner's own word, all with one target term; otherwise nothing is
    /// recorded (logged) and it returns false. Keeping the same copies apart again restores a
    /// decision that was undone.
    /// </summary>
    public async Task<bool> KeepDuplicatesApartAsync(IReadOnlyCollection<string> copyIds,
        VocabularyDuplicateDecider decidedBy, string? reason, CancellationToken ct = default,
        string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("KeepDuplicatesApartAsync called without an active user; nothing recorded.");
            return false;
        }
        return await KeepApartAsync(userId,
            copyIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal)
                .Select(id => new VocabularyDuplicateAiSet([id], string.Empty, null)).ToArray(),
            decidedBy, reason, ct);
    }

    /// <summary>
    /// The learner's standing duplicate decisions, newest first (at most
    /// <see cref="DuplicateDecisionListSize"/>), as the duplicate page lists them with their Undo:
    /// the term, and the meanings the copies have now (the kept word's for a merge). A page
    /// focused on one word (<paramref name="focusTerm"/>) lists only that term's.
    /// </summary>
    public async Task<IReadOnlyList<VocabularyDuplicateDecisionSummary>> GetStandingDuplicateDecisionsAsync(
        CancellationToken ct = default, string? userProfileId = null, string? focusTerm = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("GetStandingDuplicateDecisionsAsync called without an active user; returning none.");
            return [];
        }
        var termKey = VocabularyDuplicatePolicy.NormalizeTargetTerm(focusTerm);
        var query = _store.Query<VocabularyDuplicateDecision>()
            .Where(decision => decision.UserProfileId == userId && decision.UndoneAt == null);
        if (termKey.Length > 0)
            query = query.Where(decision => decision.TermKey == termKey);
        var decisions = (await query.ToListAsync(ct))
            .OrderByDescending(decision => decision.DecidedAt)
            .Take(DuplicateDecisionListSize)
            .ToList();
        var ids = decisions.SelectMany(decision => decision.KeeperId is { } keeper
                ? [keeper] : decision.CopyIdList).Distinct(StringComparer.Ordinal).ToArray();
        var words = ids.Length == 0
            ? new Dictionary<string, VocabularyWord>(StringComparer.Ordinal)
            : (await _store.Query<VocabularyWord>().OwnedBy(userId).Where(word => ids.Contains(word.Id))
                    .ToListAsync(ct))
                .ToDictionary(word => word.Id, StringComparer.Ordinal);
        return decisions.Select(decision =>
            {
                var shown = (decision.KeeperId is { } keeper ? [keeper] : decision.CopyIdList)
                    .Where(words.ContainsKey).Select(id => words[id]).ToList();
                var term = shown.Select(word => word.TargetLanguageTerm?.Trim()).FirstOrDefault(text => !string.IsNullOrEmpty(text));
                return new VocabularyDuplicateDecisionSummary(decision.Id, decision.Kind, term ?? decision.TermKey,
                    shown.Select(word => word.NativeLanguageTerm?.Trim() ?? string.Empty).ToArray(),
                    decision.DecidedBy, decision.Reason, decision.DecidedAt);
            })
            .ToArray();
    }

    /// <summary>
    /// Applies the AI's confident calls (they apply without asking, with a report and Undo).
    /// <paramref name="asked"/> are the groups as the AI saw them; a group whose copies changed
    /// since is not touched. A same-meaning set merges into the copy the learner chose with Keep
    /// This (<paramref name="keepers"/>), else the one they have learned (as everywhere), which
    /// takes the AI's meaning and language; copies that mean different things are kept apart with
    /// their clarified meanings. Each merge is committed with its decision record; a group that
    /// fails partway is reported with what it did (so it can be undone) and why it stopped, and
    /// the rest still apply. Calls that are not sure are returned for the learner, untouched.
    /// </summary>
    public async Task<VocabularyDuplicateApplyResult> ApplyDuplicateResolutionAsync(
        IReadOnlyList<VocabularyDuplicateAiGroup> asked, IReadOnlyList<VocabularyDuplicateAiResult> results,
        CancellationToken ct = default, string? userProfileId = null, IReadOnlyCollection<string>? keepers = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("ApplyDuplicateResolutionAsync called without an active user; nothing applied.");
            return VocabularyDuplicateApplyResult.None;
        }

        var current = (await ScanDuplicateGroupsAsync(_store, userId, null, ct))
            .ToDictionary(group => group.NormalizedTerm, StringComparer.Ordinal);
        var askedById = asked.ToDictionary(group => group.GroupId, StringComparer.Ordinal);
        var chosen = keepers?.ToHashSet(StringComparer.Ordinal) ?? [];

        var applied = new List<VocabularyDuplicateApplied>();
        var needsYou = new List<VocabularyDuplicateAiResult>();
        var refused = new List<(string DisplayTerm, string RefusalKey)>();
        foreach (var result in results.TakeWhile(_ => !ct.IsCancellationRequested))
        {
            var call = result.Call;
            askedById.TryGetValue(call.GroupId, out var seen);
            VocabularyDuplicateGroup? group = null;
            if (!call.IsSure)
            {
                needsYou.Add(result);
            }
            else if (seen is null || !current.TryGetValue(call.GroupId, out group) || Changed(group, seen))
            {
                refused.Add((seen?.Term ?? call.GroupId, "Vocabulary_DuplicatesChangedSinceAi"));
            }
            else
            {
                var (done, refusal) = await ApplyCallAsync(group, call, userId, chosen, ct);
                if (done is not null)
                    applied.Add(done);
                if (refusal is not null)
                    refused.Add((group.DisplayTerm, refusal));
            }
        }

        _logger.LogInformation(
            "AI duplicate resolution: {Applied} groups applied ({Removed} copies removed), {NeedsYou} for the learner, {Refused} refused, cancelled {Cancelled}.",
            applied.Count, applied.Sum(item => item.RemovedCopies), needsYou.Count, refused.Count, ct.IsCancellationRequested);
        return new VocabularyDuplicateApplyResult(applied, needsYou, refused);
    }

    /// <summary>
    /// The group is not as the AI saw it: a copy came or went, or a copy's meaning or language was
    /// edited meanwhile (an AI pass can take minutes; its meaning must not replace the edit).
    /// </summary>
    private static bool Changed(VocabularyDuplicateGroup group, VocabularyDuplicateAiGroup seen)
    {
        static string Key(string id, string? meaning, string? language) =>
            $"{id}\u001f{meaning?.Trim()}\u001f{language?.Trim()}";
        return !group.Words.Select(info => Key(info.Word.Id, info.Word.NativeLanguageTerm, info.Word.Language))
            .Order(StringComparer.Ordinal)
            .SequenceEqual(seen.Copies.Select(copy => Key(copy.Id, copy.Meaning, copy.Language)).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Undoes one of the learner's decisions: it puts back what the decision changed, field by
    /// field, unless the learner changed that field since. A kept-apart decision stops hiding its
    /// copies and their clarified meanings go back. A merge brings the merged-away copies back as
    /// new words with their own fields and resource links, and the kept word gets its own fields
    /// and resources back; the practice history stays on the kept word (it cannot be split
    /// exactly). Returns false (logged) when the decision is not the learner's, is already undone,
    /// or its kept word is gone.
    /// </summary>
    public async Task<bool> UndoDuplicateDecisionAsync(string decisionId, CancellationToken ct = default,
        string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrEmpty(userId) || string.IsNullOrWhiteSpace(decisionId))
        {
            _logger.LogWarning("UndoDuplicateDecisionAsync needs an active user and a decision; nothing undone.");
            return false;
        }

        var undone = await UndoAsync(decisionId, userId, ct);
        if (!undone)
            _logger.LogWarning("UndoDuplicateDecisionAsync: decision {DecisionId} was not undone.", decisionId);
        return undone;
    }

    private async Task<bool> UndoAsync(string decisionId, string userId, CancellationToken ct)
    {
        var decision = await _store.Get<VocabularyDuplicateDecision>(decisionId, cancellationToken: ct);
        if (decision is null || decision.UserProfileId != userId || decision.UndoneAt is not null)
            return false;
        var work = new PendingWrites();
        var record = VocabularyDuplicateUndoRecord.FromJson(decision.Before);
        if (decision.Kind == VocabularyDuplicateDecisionKind.Merged
            && !await UndoMergeAsync(work, decision, record, userId, ct))
            return false;
        if (decision.Kind == VocabularyDuplicateDecisionKind.KeptApart && record is not null)
            await RestoreUnchangedAsync(work, record, userId, ct);
        decision.UndoneAt = DateTime.UtcNow;
        work.Update(decision, decision.Id);
        await work.SaveAsync(_store, ct);
        return true;
    }

    /// <summary>
    /// One sure call on one group: each same-meaning set merges, then what is left is kept apart.
    /// Returns what was done (null when nothing was) and, when it stopped before the end, why;
    /// a merge already made stays reported with its decision, so it can be undone.
    /// </summary>
    private async Task<(VocabularyDuplicateApplied? Applied, string? RefusalKey)> ApplyCallAsync(
        VocabularyDuplicateGroup group, VocabularyDuplicateAiCall call, string userId,
        IReadOnlySet<string> keepers, CancellationToken ct)
    {
        var decisions = new List<string>();
        var removed = 0;
        (VocabularyDuplicateApplied?, string?) Done(string? refusal) =>
            (decisions.Count == 0 ? null : new VocabularyDuplicateApplied(group.DisplayTerm, call.Verdict, decisions,
                call.Sets.Select(set => set.Meaning).ToArray(), removed, call.Reason), refusal);

        if (group.EffectiveRisk == VocabularyDuplicateRisk.Blocked)
            return Done(group.MergeBlockedReason ?? "Vocabulary_MergeRefusedNothingToMove");
        // Merge order (the copy the learner has learned first) decides each set's keeper, unless
        // the learner chose one with Keep This.
        var order = group.Words.Select((info, index) => (info, index))
            .ToDictionary(item => item.info.Word.Id, item => item, StringComparer.Ordinal);
        // A copy another learner's data uses is never rewritten: it stays as it is (no clarified
        // meaning), but it is still one of the copies kept apart.
        VocabularyDuplicateAiSet Unchanged(string id) => new([id], string.Empty, null);
        var remaining = new List<VocabularyDuplicateAiSet>();
        try
        {
            foreach (var set in call.Sets)
            {
                ct.ThrowIfCancellationRequested();
                if (set.CopyIds.Count < 2)
                {
                    remaining.Add(order[set.CopyIds[0]].info.UsedByOthers ? Unchanged(set.CopyIds[0]) : set);
                }
                else
                {
                    var copies = set.CopyIds.Select(id => order[id]).OrderBy(item => item.index).Select(item => item.info).ToList();
                    var keeper = copies.FirstOrDefault(info => keepers.Contains(info.Word.Id) && !info.UsedByOthers)
                        ?? copies.FirstOrDefault(info => !info.UsedByOthers);
                    if (keeper is null)
                        return Done("Vocabulary_DuplicatesAllShared");
                    var others = copies.Where(info => info != keeper).Select(info => info.Word.Id).ToList();
                    var (merged, decisionId) = await MergeAndRecordAsync(keeper.Word.Id, others, userId, group.NormalizedTerm,
                        set.Meaning, set.Language, VocabularyDuplicateDecider.Ai, call.Reason, ct);
                    if (!merged.Changed)
                        return Done(merged.RefusalKey ?? "Vocabulary_MergeRefusedNothingToMove");
                    decisions.Add(decisionId);
                    removed += merged.Deleted;
                    remaining.Add(new VocabularyDuplicateAiSet([keeper.Word.Id], set.Meaning, set.Language));
                    // A copy the merge could not remove (another learner's data uses it) is still in
                    // the group, so it is one of the copies kept apart, as it is.
                    remaining.AddRange((await ExistingOwnedIdsAsync(userId, others, ct)).Select(Unchanged));
                }
            }
            // What is left means different things: kept apart, each with its clarified meaning.
            if (remaining.Count > 1)
            {
                if (!await KeepApartAsync(userId, remaining, VocabularyDuplicateDecider.Ai, call.Reason, ct))
                    return Done("Vocabulary_DuplicatesKeepApartFailed");
                decisions.Add(SyncIds.VocabularyDuplicateDecision(userId, VocabularyDuplicateDecisionKind.KeptApart,
                    group.NormalizedTerm, remaining.Select(set => set.CopyIds[0])));
            }
            return Done(null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // What was already made stays reported; the caller stops.
            return Done(decisions.Count == 0 ? null : "Vocabulary_MergeFailed");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AI duplicate resolution: the group {Term} stopped after {Made} decisions.",
                group.NormalizedTerm, decisions.Count);
            return Done("Vocabulary_MergeFailed");
        }
    }

    /// <summary>The learner's words among <paramref name="ids"/> that still exist.</summary>
    private async Task<IReadOnlyList<string>> ExistingOwnedIdsAsync(string userId, IReadOnlyList<string> ids,
        CancellationToken ct)
    {
        var existing = await VocabularyWordOwnership.OwnedByAsync(_store, ids.ToArray(), userId, ct);
        return ids.Where(existing.Contains).ToArray();
    }

    /// <summary>
    /// Merges <paramref name="otherIds"/> into <paramref name="keeperId"/> and records it, in one
    /// session: the copies' fields before the merge, then the merge, then the kept meaning and
    /// language, then the decision with the kept word as it is after.
    /// </summary>
    private async Task<(VocabularyMergeResult Result, string DecisionId)> MergeAndRecordAsync(string keeperId,
        IReadOnlyList<string> otherIds, string userId, string termKey, string? meaning, string? language,
        VocabularyDuplicateDecider decidedBy, string? reason, CancellationToken ct)
    {
        var copyIds = otherIds.Prepend(keeperId).ToArray();
        var decisionId = SyncIds.VocabularyDuplicateDecision(userId, VocabularyDuplicateDecisionKind.Merged, termKey, copyIds);
        var work = new PendingWrites();
        var before = await SnapshotAsync(work, copyIds, userId, ct);
        var merged = await MergeWithinTransactionAsync(work, keeperId, otherIds.ToList(), userId, ct);
        if (!merged.Changed)
            return (merged, decisionId);
        var keeper = await TrackedOwnedWordAsync(work, keeperId, userId, ct)
            ?? throw new InvalidOperationException("The kept word of a merge is not the learner's.");
        if (Clarify(keeper, meaning, language))
            work.Update(keeper, keeper.Id);
        var after = await SnapshotAsync(work, [keeperId], userId, ct);
        await RecordAsync(work, decisionId, userId, termKey, VocabularyDuplicateDecisionKind.Merged, copyIds,
            keeperId, decidedBy, reason, new VocabularyDuplicateUndoRecord(before, after).ToJson(), ct);
        await work.SaveAsync(_store, ct);
        return (merged, decisionId);
    }

    /// <summary>
    /// Records <paramref name="sets"/> (one copy each) as kept apart, giving each copy its set's
    /// meaning and language when they are given and differ (the values before and after go in the
    /// undo record). Every copy must be the learner's own word, all of one term; otherwise nothing
    /// is written.
    /// </summary>
    private async Task<bool> KeepApartAsync(string userId, IReadOnlyList<VocabularyDuplicateAiSet> sets,
        VocabularyDuplicateDecider decidedBy, string? reason, CancellationToken ct)
    {
        var ids = sets.Select(set => set.CopyIds.Count == 1 ? set.CopyIds[0] : string.Empty)
            .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length < 2 || ids.Length != sets.Count)
        {
            _logger.LogWarning("Keeping duplicates apart needs two or more distinct copies; nothing recorded.");
            return false;
        }

        var work = new PendingWrites();
        var words = work.Live(await _store.Query<VocabularyWord>().OwnedBy(userId).Where(word => ids.Contains(word.Id))
            .ToListAsync(ct), word => word.Id);
        var keys = words.Select(word => VocabularyDuplicatePolicy.NormalizeTargetTerm(word.TargetLanguageTerm))
            .Distinct(StringComparer.Ordinal).ToList();
        if (words.Count != ids.Length || keys.Count != 1 || keys[0].Length == 0)
        {
            _logger.LogWarning(
                "Keeping duplicates apart: the {Count} copies are not all the learner's words of one term; nothing recorded.",
                ids.Length);
            return false;
        }
        var byId = words.ToDictionary(word => word.Id, StringComparer.Ordinal);
        var changing = sets.Where(set => Changes(byId[set.CopyIds[0]], set.Meaning, set.Language))
            .Select(set => set.CopyIds[0]).ToArray();
        var before = changing.Length == 0 ? null : await SnapshotAsync(work, changing, userId, ct);
        foreach (var set in sets.Where(set => Clarify(byId[set.CopyIds[0]], set.Meaning, set.Language)))
            work.Update(byId[set.CopyIds[0]], set.CopyIds[0]);
        var record = before is null ? null
            : new VocabularyDuplicateUndoRecord(before, await SnapshotAsync(work, changing, userId, ct)).ToJson();
        await RecordAsync(work, SyncIds.VocabularyDuplicateDecision(userId, VocabularyDuplicateDecisionKind.KeptApart,
                keys[0], ids), userId, keys[0], VocabularyDuplicateDecisionKind.KeptApart, ids, null, decidedBy,
            reason, record, ct);
        await work.SaveAsync(_store, ct);
        _logger.LogInformation("Kept {Count} copies of a term apart ({DecidedBy}), {Clarified} meanings clarified.",
            ids.Length, decidedBy, changing.Length);
        return true;
    }

    /// <summary>Adds or refreshes a decision; its undo record is always this decision's own.</summary>
    private async Task RecordAsync(PendingWrites work, string id, string userId, string termKey,
        VocabularyDuplicateDecisionKind kind, IReadOnlyCollection<string> copyIds, string? keeperId,
        VocabularyDuplicateDecider decidedBy, string? reason, string? record, CancellationToken ct)
    {
        var loaded = await _store.Get<VocabularyDuplicateDecision>(id, cancellationToken: ct);
        var decision = loaded is null ? null : work.Track(loaded, id);
        if (decision is null)
        {
            decision = new VocabularyDuplicateDecision
            {
                Id = id, UserProfileId = userId, TermKey = termKey, Kind = kind,
                CopyIds = SyncIds.DuplicateDecisionCopies(copyIds),
            };
            work.Add(decision, id);
        }
        decision.KeeperId = keeperId;
        decision.DecidedBy = decidedBy;
        decision.Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        decision.Before = record;
        decision.DecidedAt = DateTime.UtcNow;
        decision.UndoneAt = null;
        work.Update(decision, id);
    }

    private static bool Changes(VocabularyWord word, string? meaning, string? language) =>
        (!string.IsNullOrWhiteSpace(meaning) && !string.Equals(word.NativeLanguageTerm?.Trim(), meaning.Trim(), StringComparison.Ordinal))
        || (!string.IsNullOrWhiteSpace(language) && !string.Equals(word.Language?.Trim(), language.Trim(), StringComparison.Ordinal));

    /// <summary>Gives the word the meaning and language; true when that changed it.</summary>
    private static bool Clarify(VocabularyWord word, string? meaning, string? language)
    {
        if (!Changes(word, meaning, language))
            return false;
        if (!string.IsNullOrWhiteSpace(meaning))
            word.NativeLanguageTerm = meaning.Trim();
        if (!string.IsNullOrWhiteSpace(language))
            word.Language = language.Trim();
        word.UpdatedAt = DateTime.UtcNow;
        return true;
    }

    /// <summary>The learner's word as <paramref name="work"/> has it, or null when it is not theirs or is gone.</summary>
    private async Task<VocabularyWord?> TrackedOwnedWordAsync(PendingWrites work, string id, string userId,
        CancellationToken ct)
    {
        var loaded = await _store.Get<VocabularyWord>(id, cancellationToken: ct);
        var word = loaded is null ? null : work.Track(loaded, id);
        return word is not null && word.UserProfileId == userId ? word : null;
    }

    /// <summary>
    /// The learner's words among <paramref name="ids"/> as they are (with what
    /// <paramref name="work"/> has changed), with their own resources.
    /// </summary>
    private async Task<IReadOnlyList<VocabularyDuplicateWordSnapshot>> SnapshotAsync(
        PendingWrites work, IReadOnlyCollection<string> ids, string userId, CancellationToken ct)
    {
        var wanted = ids.ToArray();
        var words = work.Live(await _store.Query<VocabularyWord>().Where(word => wanted.Contains(word.Id))
                .ToListAsync(ct), word => word.Id)
            .Where(word => wanted.Contains(word.Id) && word.UserProfileId == userId)
            .ToList();
        var ownResources = await OwnedResourceIdsAsync(_store, userId, ct);
        var resources = work.Live(await _store.Query<ResourceVocabularyMapping>()
                    .Where(mapping => wanted.Contains(mapping.VocabularyWordId))
                    .ToListAsync(ct), mapping => mapping.Id)
            .Where(mapping => wanted.Contains(mapping.VocabularyWordId) && ownResources.Contains(mapping.ResourceId))
            .GroupBy(mapping => mapping.VocabularyWordId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => group.Select(mapping => mapping.ResourceId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                StringComparer.Ordinal);
        return words.OrderBy(word => word.Id, StringComparer.Ordinal).Select(word => new VocabularyDuplicateWordSnapshot(
                word.Id, word.TargetLanguageTerm, word.NativeLanguageTerm, word.Lemma, word.Language, word.Tags,
                word.MnemonicText, word.MnemonicImageUri, word.AudioPronunciationUri, word.LexicalUnitType.ToString(),
                word.PartOfSpeech is { } partOfSpeech ? VocabularyPartOfSpeechTokens.ToToken(partOfSpeech) : null,
                word.CreatedAt, resources.GetValueOrDefault(word.Id) ?? []))
            .ToArray();
    }

    /// <summary>
    /// Puts back, on each of the learner's words in the record that still exists, every field the
    /// decision changed and the learner has not changed since (its value is still the one the
    /// decision left). A record without the after values changes no field.
    /// </summary>
    private async Task RestoreUnchangedAsync(PendingWrites work, VocabularyDuplicateUndoRecord record,
        string userId, CancellationToken ct)
    {
        if (record.After is not { } after)
            return;
        var ids = after.Select(snapshot => snapshot.Id).ToArray();
        var words = work.Live(await _store.Query<VocabularyWord>().OwnedBy(userId).Where(word => ids.Contains(word.Id))
                .ToListAsync(ct), word => word.Id)
            .ToDictionary(word => word.Id, StringComparer.Ordinal);
        var restorable = after
            .Select(then => (Then: then,
                Word: words.GetValueOrDefault(then.Id),
                Before: record.Words.FirstOrDefault(snapshot => snapshot.Id == then.Id)))
            .Where(item => item.Word is not null && item.Before is not null);
        foreach (var (then, word, before) in restorable)
        {
            if (RestoreUnchanged(word!, before!, then))
                work.Update(word!, word!.Id);
        }
    }

    /// <summary>Puts back the fields still as the decision left them; true when one changed.</summary>
    private static bool RestoreUnchanged(VocabularyWord word, VocabularyDuplicateWordSnapshot before,
        VocabularyDuplicateWordSnapshot after)
    {
        var changed = false;
        void Put<T>(T current, T decided, T original, Action<T> set)
        {
            if (EqualityComparer<T>.Default.Equals(current, decided) && !EqualityComparer<T>.Default.Equals(current, original))
            {
                set(original);
                changed = true;
            }
        }
        Put(word.TargetLanguageTerm, after.TargetLanguageTerm, before.TargetLanguageTerm, value => word.TargetLanguageTerm = value);
        Put(word.NativeLanguageTerm, after.NativeLanguageTerm, before.NativeLanguageTerm, value => word.NativeLanguageTerm = value);
        Put(word.Lemma, after.Lemma, before.Lemma, value => word.Lemma = value);
        Put(word.Language, after.Language, before.Language, value => word.Language = value);
        Put(word.Tags, after.Tags, before.Tags, value => word.Tags = value);
        Put(word.MnemonicText, after.MnemonicText, before.MnemonicText, value => word.MnemonicText = value);
        Put(word.MnemonicImageUri, after.MnemonicImageUri, before.MnemonicImageUri, value => word.MnemonicImageUri = value);
        Put(word.AudioPronunciationUri, after.AudioPronunciationUri, before.AudioPronunciationUri,
            value => word.AudioPronunciationUri = value);
        Put(word.LexicalUnitType.ToString(), after.LexicalUnitType, before.LexicalUnitType,
            value => word.LexicalUnitType = Enum.TryParse<LexicalUnitType>(value, out var kind) ? kind : LexicalUnitType.Unknown);
        Put(word.PartOfSpeech is { } partOfSpeech ? VocabularyPartOfSpeechTokens.ToToken(partOfSpeech) : null,
            after.PartOfSpeech, before.PartOfSpeech, value => word.PartOfSpeech = VocabularyPartOfSpeechTokens.FromToken(value));
        if (changed)
        {
            word.UpdatedAt = DateTime.UtcNow;
            TrimTerms(word);
        }
        return changed;
    }

    /// <summary>A word made again from its snapshot (an undone merge's removed copy).</summary>
    private static void Fill(VocabularyWord word, VocabularyDuplicateWordSnapshot snapshot)
    {
        word.TargetLanguageTerm = snapshot.TargetLanguageTerm;
        word.NativeLanguageTerm = snapshot.NativeLanguageTerm;
        word.Lemma = snapshot.Lemma;
        word.Language = snapshot.Language;
        word.Tags = snapshot.Tags;
        word.MnemonicText = snapshot.MnemonicText;
        word.MnemonicImageUri = snapshot.MnemonicImageUri;
        word.AudioPronunciationUri = snapshot.AudioPronunciationUri;
        word.LexicalUnitType = Enum.TryParse<LexicalUnitType>(snapshot.LexicalUnitType, out var kind) ? kind : LexicalUnitType.Unknown;
        word.PartOfSpeech = VocabularyPartOfSpeechTokens.FromToken(snapshot.PartOfSpeech);
        word.UpdatedAt = DateTime.UtcNow;
        TrimTerms(word);
    }

    /// <summary>
    /// A merge undone: the kept word gets back the fields the merge changed (those not edited
    /// since) and its own resources, and each copy the merge removed comes back as a new word (a
    /// new ID, so no device mistakes it for the deleted row) with its fields and the learner's
    /// resources that still exist. A copy another learner used stayed; only its links come back.
    /// </summary>
    private async Task<bool> UndoMergeAsync(PendingWrites work, VocabularyDuplicateDecision decision,
        VocabularyDuplicateUndoRecord? record, string userId, CancellationToken ct)
    {
        var keeperBefore = record?.Words.FirstOrDefault(snapshot => snapshot.Id == decision.KeeperId);
        var keeper = record is null || keeperBefore is null || decision.KeeperId is null
            ? null
            : await TrackedOwnedWordAsync(work, decision.KeeperId, userId, ct);
        if (keeper is null)
        {
            _logger.LogWarning("Undo of merge {DecisionId}: its record or kept word is gone.", decision.Id);
            return false;
        }

        if (record!.After?.FirstOrDefault(snapshot => snapshot.Id == keeper.Id) is { } keeperAfter
            && RestoreUnchanged(keeper, keeperBefore!, keeperAfter))
            work.Update(keeper, keeper.Id);
        var removed = record.Words.Where(snapshot => snapshot.Id != decision.KeeperId).ToList();
        var removedIds = removed.Select(snapshot => snapshot.Id).ToArray();
        var stayed = work.Live(await _store.Query<VocabularyWord>().OwnedBy(userId).Where(word => removedIds.Contains(word.Id))
                .ToListAsync(ct), word => word.Id)
            .ToDictionary(word => word.Id, StringComparer.Ordinal);
        var snapshotResources = removed.SelectMany(snapshot => snapshot.ResourceIds).Distinct(StringComparer.Ordinal).ToArray();
        var ownResources = (await _store.Query<LearningResource>()
                .Where(resource => resource.UserProfileId == userId && snapshotResources.Contains(resource.Id))
                .ToListAsync(ct))
            .Select(resource => resource.Id).ToHashSet(StringComparer.Ordinal);
        var restored = new List<(VocabularyWord Word, IReadOnlyList<string> Resources)>();
        foreach (var snapshot in removed)
        {
            if (!stayed.TryGetValue(snapshot.Id, out var word))
            {
                word = new VocabularyWord { Id = Guid.NewGuid().ToString(), UserProfileId = userId, CreatedAt = snapshot.CreatedAt };
                Fill(word, snapshot);
                work.Add(word, word.Id);
            }
            restored.Add((word, snapshot.ResourceIds));
        }

        // The learner's resources go back to the copies that held them; the kept word leaves the
        // ones it only gained in the merge.
        var keeperOwn = keeperBefore!.ResourceIds.ToHashSet(StringComparer.Ordinal);
        var moved = restored.SelectMany(item => item.Resources).Where(ownResources.Contains)
            .Where(resource => !keeperOwn.Contains(resource)).ToHashSet(StringComparer.Ordinal);
        var keeperId = keeper.Id;
        foreach (var mapping in (await _store.Query<ResourceVocabularyMapping>()
                     .Where(mapping => mapping.VocabularyWordId == keeperId)
                     .ToListAsync(ct))
                 .Where(mapping => moved.Contains(mapping.ResourceId)))
            work.Remove<ResourceVocabularyMapping>(mapping.Id);
        var restoredIds = restored.Select(item => item.Word.Id).ToArray();
        var linked = (await _store.Query<ResourceVocabularyMapping>()
                .Where(mapping => restoredIds.Contains(mapping.VocabularyWordId))
                .ToListAsync(ct))
            .Select(mapping => (mapping.VocabularyWordId, mapping.ResourceId)).ToHashSet();
        var links = restored
            .SelectMany(item => item.Resources.Where(ownResources.Contains).Select(resource => (item.Word.Id, resource)))
            .Where(linked.Add);
        foreach (var (wordId, resource) in links)
        {
            var link = new ResourceVocabularyMapping
            {
                Id = Guid.NewGuid().ToString(), ResourceId = resource, VocabularyWordId = wordId
            };
            work.Add(link, link.Id);
        }
        return true;
    }
}

/// <summary>One group the AI resolved: what it decided, the decisions recorded (for Undo) and why.</summary>
/// <param name="Meanings">The meaning of each set, in the AI's order.</param>
public sealed record VocabularyDuplicateApplied(
    string DisplayTerm, VocabularyDuplicateAiVerdict Verdict, IReadOnlyList<string> DecisionIds,
    IReadOnlyList<string> Meanings, int RemovedCopies, string Reason);

/// <summary>
/// What an AI duplicate pass did: the groups it applied (a group that stopped partway is here
/// with what it made, and in <see cref="Refused"/> with why it stopped), the calls left for the
/// learner (not sure enough, or unusable), and the groups it could not apply.
/// </summary>
public sealed record VocabularyDuplicateApplyResult(
    IReadOnlyList<VocabularyDuplicateApplied> Applied,
    IReadOnlyList<VocabularyDuplicateAiResult> NeedsYou,
    IReadOnlyList<(string DisplayTerm, string RefusalKey)> Refused)
{
    public static VocabularyDuplicateApplyResult None { get; } = new([], [], []);

    public int MergedGroups => Applied.Count(item => item.Verdict != VocabularyDuplicateAiVerdict.DifferentWords);

    public int KeptApartGroups => Applied.Count(item => item.Verdict == VocabularyDuplicateAiVerdict.DifferentWords);

    public int RemovedCopies => Applied.Sum(item => item.RemovedCopies);
}

/// <summary>
/// A standing duplicate decision as the page lists it: the term and the meanings its copies have
/// now (the kept word's for a merge), who decided and why.
/// </summary>
public sealed record VocabularyDuplicateDecisionSummary(
    string Id, VocabularyDuplicateDecisionKind Kind, string DisplayTerm, IReadOnlyList<string> Meanings,
    VocabularyDuplicateDecider DecidedBy, string? Reason, DateTime DecidedAt);
