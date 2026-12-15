using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Application.Practice;
using SentenceStudio.Application.Resources;
using SentenceStudio.Contracts.Plans;
using SentenceStudio.Services.Plans;
using SentenceStudio.Services.Progress;

namespace SentenceStudio.Coach;

public enum CoachPlanChangeKind { None, Added, Removed, Adjusted, Kept }

/// <summary>One row of the plan canvas: the current plan, or a suggestion's preview with its change marker.</summary>
public sealed record CoachPlanItemView(
    string PlanItemId,
    PlanActivityType? Activity,
    string Title,
    string? ResourceTitle,
    int EstimatedMinutes,
    int MinutesSpent,
    bool IsCompleted,
    CoachPlanChangeKind Change
);

/// <summary>A plan change the coach worked out and the learner has not decided on yet.</summary>
public sealed record CoachPlanSuggestion(
    PlanConstraints? Constraints,
    IReadOnlyList<string>? FocusWordIds,
    string? FocusDescription,
    PlanSnapshot Before,
    PlanSnapshot After,
    IReadOnlyList<CoachPlanItemView> Items
)
{
    public int TotalMinutes => this.After.TotalEstimatedMinutes;
    public int ChangedCount => this.Items.Count(x => x.Change is CoachPlanChangeKind.Added or CoachPlanChangeKind.Removed or CoachPlanChangeKind.Adjusted);
}

/// <summary>An applied plan change, kept so it can be listed and undone.</summary>
public sealed record CoachRevision(
    string Id,
    DateTimeOffset At,
    string Summary,
    PlanSnapshot Before,
    PlanSnapshot After,
    int ChangedCount,
    int PreservedCompleted,
    int PreservedMinutes
)
{
    public bool IsUndone { get; init; }
}

/// <summary>What the coach read to answer ("Why this").</summary>
public sealed record CoachEvidence(string Kind, string Title, string Detail, DateTimeOffset AsOf);

/// <summary>Practice minutes by kind over a window, from logged practice only.</summary>
public sealed record CoachPracticeBalance(int InputMinutes, int OutputMinutes, DateOnly From, DateOnly To);

public enum CoachActionKind
{
    /// <summary>A change to the learner's data that waits for Apply / Not now.</summary>
    Write,
    /// <summary>A change to Today's Plan (Include it / Not now).</summary>
    Plan,
    /// <summary>Opening an activity, after a countdown the learner can cancel.</summary>
    Launch
}

/// <summary>The one thing the coach is waiting on the learner for: shown as a card under the conversation.</summary>
public sealed class CoachPendingAction
{
    public required CoachActionKind Kind { get; init; }
    public required string Title { get; init; }
    public required string Summary { get; init; }
    public IReadOnlyList<string> Lines { get; init; } = [];
    /// <summary>Shown under the summary: "You can undo this afterwards." / "This cannot be undone."</summary>
    public string? Notice { get; init; }
    public string? AcceptText { get; init; }
    public string? DeclineText { get; init; }
    /// <summary>For launches: accept on its own after this many seconds unless declined.</summary>
    public int? CountdownSeconds { get; init; }
    public bool IsDestructive { get; init; }

    internal TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// Shown instead of the card when no coach surface is on screen to answer it (the coach was asked through a
/// session no card is bound to). The app implements it with a dialog.
/// </summary>
public interface ICoachApprovalFallback
{
    Task<bool> ApproveAsync(CoachPendingAction action, CancellationToken ct);
}

/// <summary>Opens screens for the coach. Implemented by the app (navigation lives there).</summary>
public interface ICoachNavigator
{
    Task<bool> LaunchActivityAsync(CoachActivityLaunch launch);
}

/// <summary>An activity the coach offered to open.</summary>
public sealed record CoachActivityLaunch(
    CoachActivity Activity,
    IReadOnlyList<string> ResourceIds,
    string? SkillId,
    string? ScenarioName,
    IReadOnlyList<string>? FocusVocabularyIds = null,
    string? ScenarioId = null
);

public enum CoachActivity
{
    VocabularyQuiz,
    VocabularyMatching,
    Conversation,
    Cloze,
    Translation,
    NumberDrill,
    Writing,
    Reading,
    Shadowing,
    HowDoYouSay,
    WordAssociation,
    Diary,
    Flashcards,
    Scene,
    MinimalPairs,
    VideoWatching
}

/// <summary>
/// The coach's shared state, one per app: Today's Plan as the canvas shows it, the open suggestion, the change
/// history, what the coach read, and the one pending confirmation. The coach's tools and the coach screens both
/// work through it, so a chip tap and a tool call go down the same path.
/// </summary>
[Singleton(AsSelf = true)]
public class CoachWorkspace(
    IServiceProvider services,
    IUserScopeProvider scope,
    IPracticeHistoryQueries practice,
    ILearningResourceQueries resources,
    ILogger<CoachWorkspace> logger
)
{
    const int MaxEvidence = 12;
    readonly Lock gate = new();
    readonly List<CoachRevision> revisions = [];
    readonly Dictionary<string, List<CoachEvidence>> evidence = [];
    int approvalSurfaces;

    public event Action? Changed;

    public TodaysPlanDto? Plan { get; private set; }
    public bool PlanLoaded { get; private set; }
    public CoachPlanSuggestion? PendingSuggestion { get; private set; }
    public PlanConstraints? ActiveConstraints { get; private set; }
    public string? ActiveFocusDescription { get; private set; }
    public CoachPracticeBalance? PracticeBalance { get; private set; }
    public CoachPendingAction? PendingAction { get; private set; }
    public bool IsBusy { get; private set; }

    /// <summary>What the learner is looking at (set by the screen Sam is opened over), for "this" and "here".</summary>
    public string? CurrentScreen { get; set; }

    public IReadOnlyList<CoachRevision> Revisions
    {
        get { lock (this.gate) return this.revisions.ToList(); }
    }

    public bool CanEditPlan => this.Plan != null;

    public IReadOnlyList<CoachPlanItemView> PlanItems => this.PendingSuggestion?.Items ?? this.CurrentItems();
    public int PlanTotalMinutes => this.PendingSuggestion?.TotalMinutes ?? this.Plan?.EstimatedTotalMinutes ?? 0;

    string UserId => scope.TryGetUserProfileId(out var id) ? id : String.Empty;

    // a new IPlanService each time: an instance fixes "today" when it is made
    IPlanService NewPlanService() => services.GetRequiredService<IPlanService>();

    #region plan

    /// <summary>Reloads Today's Plan and the practice balance.</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        try
        {
            this.Plan = await this.NewPlanService().GetTodayAsync(ct).ConfigureAwait(false);
            await this.LoadResourceTitles(ct).ConfigureAwait(false);
            this.PracticeBalance = await this.ReadPracticeBalanceAsync(7, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Coach could not read Today's Plan");
            this.Plan = null;
        }
        this.PlanLoaded = true;
        this.RaiseChanged();
    }

    /// <summary>Minutes of input and output practice logged over the last <paramref name="days"/> days.</summary>
    public async Task<CoachPracticeBalance?> ReadPracticeBalanceAsync(int days, CancellationToken ct = default)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return null;

        var to = DateTime.UtcNow;
        var from = to.Date.AddDays(-(days - 1));
        var rows = await practice.GetCompletionsInRangeAsync(user, from, to.AddMinutes(1), ct).ConfigureAwait(false);
        var input = 0;
        var output = 0;
        foreach (var row in rows.Where(x => x.MinutesSpent > 0))
        {
            var category = Enum.TryParse<PlanActivityType>(row.ActivityType, true, out var type)
                ? ActivityCategoryMapper.Categorize(type)
                : ActivityCategory.Input;
            if (category == ActivityCategory.Output)
                output += row.MinutesSpent;
            else
                input += row.MinutesSpent;
        }
        if (input == 0 && output == 0)
            return null;

        return new CoachPracticeBalance(input, output, DateOnly.FromDateTime(from), DateOnly.FromDateTime(to));
    }

    /// <summary>A read-only preview of Today's Plan under <paramref name="constraints"/>, merged the way an apply would keep finished work.</summary>
    public async Task<(CoachPlanSuggestion? Suggestion, string? Problem)> PreviewAsync(
        PlanConstraints? constraints,
        IReadOnlyList<string>? focusWordIds,
        string? focusDescription,
        CancellationToken ct = default)
    {
        var plans = this.NewPlanService();
        var current = await plans.GetTodaySnapshotAsync(ct).ConfigureAwait(false);
        if (current.Items.Count == 0)
            return (null, "There is no plan for today to change. Offer to make a new plan instead.");

        var preview = await plans.PreviewPlanAsync(constraints, focusWordIds, ct).ConfigureAwait(false);
        if (!preview.IsSuccess || preview.Snapshot == null)
        {
            var problem = preview.Outcome switch
            {
                PlanPreviewOutcome.InvalidConstraints => "Those constraints are out of range: " + String.Join(" ", preview.ValidationErrors),
                PlanPreviewOutcome.NoFeasiblePlan => "No activity fits those constraints within the time.",
                _ => "No plan can be built for this learner."
            };
            return (null, problem);
        }

        await this.LoadResourceTitles(ct).ConfigureAwait(false);
        var merged = PlanRevisionPreview.Merge(current, preview.Snapshot);
        var items = this.Diff(current, merged);
        return (new CoachPlanSuggestion(constraints, focusWordIds, focusDescription, current, merged, items), null);
    }

    /// <summary>Shows a suggestion on the plan canvas while the learner decides.</summary>
    public void ShowSuggestion(CoachPlanSuggestion? suggestion)
    {
        this.PendingSuggestion = suggestion;
        this.RaiseChanged();
    }

    /// <summary>Applies a change to Today's Plan: completed and started work is kept, the rest is rebuilt.</summary>
    public async Task<PlanRevisionResult> ApplyAsync(
        PlanConstraints? constraints,
        IReadOnlyList<string>? focusWordIds,
        string? focusDescription,
        string? expectedVersion,
        CancellationToken ct = default)
    {
        this.SetBusy(true);
        try
        {
            var result = await this.NewPlanService().ApplyCoachConstraintsAsync(new CoachPlanRevisionRequest
            {
                Constraints = constraints,
                FocusVocabularyWordIds = focusWordIds,
                ExpectedPlanVersion = expectedVersion,
                OperationKey = Guid.NewGuid().ToString("N")
            }, ct).ConfigureAwait(false);

            if (result.IsApplied && result.Before != null && result.After != null)
            {
                this.ActiveConstraints = constraints;
                this.ActiveFocusDescription = focusDescription;
                var changed = result.AddedItemCount + result.RemovedItemCount + result.AdjustedItemCount + result.ReplacedItemCount;
                this.AddRevision(new CoachRevision(
                    Guid.NewGuid().ToString("N"),
                    DateTimeOffset.Now,
                    DescribeConstraints(constraints, focusDescription),
                    result.Before,
                    result.After,
                    changed,
                    result.PreservedCompletedCount,
                    result.PreservedMinutesSpent
                ));
            }
            this.PendingSuggestion = null;
            await this.RefreshAsync(ct).ConfigureAwait(false);
            return result;
        }
        finally
        {
            this.SetBusy(false);
        }
    }

    /// <summary>Restores the plan as it was before the last change that is still in effect.</summary>
    public async Task<PlanRevisionResult?> UndoLastAsync(CancellationToken ct = default)
    {
        var last = this.LastUndoable;
        if (last == null)
            return null;

        this.SetBusy(true);
        try
        {
            var result = await this.NewPlanService().UndoCoachRevisionAsync(new CoachPlanUndoRequest
            {
                TargetSnapshot = last.Before,
                ExpectedPlanVersion = last.After.Version,
                OperationKey = Guid.NewGuid().ToString("N"),
                RevisionId = last.Id
            }, ct).ConfigureAwait(false);

            if (result.IsSuccessful)
            {
                lock (this.gate)
                {
                    var index = this.revisions.FindIndex(x => x.Id == last.Id);
                    if (index >= 0)
                        this.revisions[index] = last with { IsUndone = true };
                }
                this.ActiveConstraints = null;
                this.ActiveFocusDescription = null;
            }
            await this.RefreshAsync(ct).ConfigureAwait(false);
            return result;
        }
        finally
        {
            this.SetBusy(false);
        }
    }

    public CoachRevision? LastUndoable
    {
        get { lock (this.gate) return this.revisions.LastOrDefault(x => !x.IsUndone); }
    }

    /// <summary>Replaces Today's Plan with a newly generated one (Regenerate Plan). Null when no plan can be built.</summary>
    public async Task<TodaysPlanDto?> RegenerateAsync(CancellationToken ct = default)
    {
        this.SetBusy(true);
        try
        {
            var plan = await this.NewPlanService().RegenerateTodayAsync(ct).ConfigureAwait(false);
            this.ActiveConstraints = null;
            this.ActiveFocusDescription = null;
            this.PendingSuggestion = null;
            await this.RefreshAsync(ct).ConfigureAwait(false);
            return plan;
        }
        finally
        {
            this.SetBusy(false);
        }
    }

    void AddRevision(CoachRevision revision)
    {
        lock (this.gate)
            this.revisions.Add(revision);
    }

    readonly Dictionary<string, string> resourceTitles = new(StringComparer.Ordinal);

    async Task LoadResourceTitles(CancellationToken ct)
    {
        var user = this.UserId;
        if (user.Length == 0)
            return;

        try
        {
            var all = await resources.GetResourceSummariesAsync(user, ct).ConfigureAwait(false);
            lock (this.gate)
            {
                foreach (var r in all.Where(x => !String.IsNullOrWhiteSpace(x.Title)))
                    this.resourceTitles[r.ResourceId] = r.Title!;
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Coach could not read resource titles");
        }
    }

    string? ResourceTitle(string? resourceId)
    {
        if (String.IsNullOrWhiteSpace(resourceId))
            return null;

        lock (this.gate)
            return this.resourceTitles.GetValueOrDefault(resourceId);
    }

    IReadOnlyList<CoachPlanItemView> CurrentItems()
    {
        if (this.Plan == null)
            return [];

        return this.Plan.Items
            .OrderBy(x => x.Priority)
            .Select(x => new CoachPlanItemView(
                x.Id,
                ParseActivity(x.ActivityType),
                ActivityLabel(x.ActivityType),
                x.ResourceTitle ?? this.ResourceTitle(x.ResourceId),
                x.EstimatedMinutes,
                x.MinutesSpent,
                x.IsCompleted,
                CoachPlanChangeKind.None
            ))
            .ToList();
    }

    IReadOnlyList<CoachPlanItemView> Diff(PlanSnapshot before, PlanSnapshot after)
    {
        var beforeById = before.Items.ToDictionary(x => x.PlanItemId, StringComparer.Ordinal);
        var afterIds = after.Items.Select(x => x.PlanItemId).ToHashSet(StringComparer.Ordinal);
        var list = new List<CoachPlanItemView>();

        foreach (var item in after.Items.OrderBy(x => x.Priority))
        {
            var change = CoachPlanChangeKind.Added;
            if (beforeById.TryGetValue(item.PlanItemId, out var old))
            {
                change = PlanRevisionPreview.IsPreserved(old)
                    ? CoachPlanChangeKind.Kept
                    : old.EstimatedMinutes != item.EstimatedMinutes ? CoachPlanChangeKind.Adjusted : CoachPlanChangeKind.None;
            }
            list.Add(this.ToView(item, change));
        }
        foreach (var removed in before.Items.Where(x => !afterIds.Contains(x.PlanItemId)))
            list.Add(this.ToView(removed, CoachPlanChangeKind.Removed));

        return list;
    }

    CoachPlanItemView ToView(PlanSnapshotItem item, CoachPlanChangeKind change)
    {
        var title = this.Plan?.Items.FirstOrDefault(x => x.Id == item.PlanItemId);
        return new CoachPlanItemView(
            item.PlanItemId,
            ParseActivity(item.ActivityType),
            ActivityLabel(item.ActivityType),
            title?.ResourceTitle ?? this.ResourceTitle(item.ResourceId),
            item.EstimatedMinutes,
            item.MinutesSpent,
            item.IsCompleted,
            change
        );
    }

    public static PlanActivityType? ParseActivity(string? activityType)
        => Enum.TryParse<PlanActivityType>(activityType, true, out var type) ? type : null;

    public static string ActivityLabel(string? activityType)
    {
        var key = ParseActivity(activityType) switch
        {
            PlanActivityType.VocabularyReview => "Activity_VocabularyReview",
            PlanActivityType.Reading => "Activity_Reading",
            PlanActivityType.Listening => "Activity_Listening",
            PlanActivityType.Shadowing => "Activity_Shadowing",
            PlanActivityType.Cloze => "Activity_ClozeExercise",
            PlanActivityType.Translation => "Activity_Translate",
            PlanActivityType.Writing => "Activity_Writing",
            PlanActivityType.SceneDescription => "Activity_DescribeScene",
            PlanActivityType.Conversation => "Activity_Conversation",
            PlanActivityType.VocabularyGame => "Activity_VocabMatching",
            PlanActivityType.VideoWatching => "Activity_VideoWatching",
            PlanActivityType.NumberDrill => "Activity_NumberDrill",
            _ => "Activity_Generic"
        };
        return LocalizationManager.Instance.GetString(key);
    }

    /// <summary>A short, plain description of a constraint change, for the revision history.</summary>
    public static string DescribeConstraints(PlanConstraints? c, string? focusDescription)
    {
        if (c == null)
            return focusDescription ?? "Default plan";

        var parts = new List<string>();
        if (c.AvailableMinutes is { } minutes)
            parts.Add($"{minutes} min");
        if (!c.AudioAllowed)
            parts.Add(LocalizationManager.Strings.Coach_ChipNoAudio);
        if (!c.SpeechAllowed)
            parts.Add(LocalizationManager.Strings.Coach_ChipNoSpeech);
        if (!c.TypingAllowed)
            parts.Add(LocalizationManager.Strings.Coach_ChipNoTyping);
        if (c.EnergyLevel == PlanEnergyLevel.Low)
            parts.Add(LocalizationManager.Strings.Coach_ChipLowEnergy);
        if (c.SkillEmphasis is { } emphasis)
            parts.Add(emphasis.ToString());
        if (!String.IsNullOrWhiteSpace(c.GoalTag))
            parts.Add(c.GoalTag);
        if (!String.IsNullOrWhiteSpace(focusDescription))
            parts.Add(focusDescription);

        return parts.Count == 0 ? "Default plan" : String.Join(" · ", parts);
    }

    #endregion

    #region approvals

    /// <summary>Card views call this while they are on screen, so an approval knows someone can answer it.</summary>
    public IDisposable AttachApprovalSurface()
    {
        Interlocked.Increment(ref this.approvalSurfaces);
        return new Detach(() => Interlocked.Decrement(ref this.approvalSurfaces));
    }

    /// <summary>
    /// Asks the learner before a change. Shows the card (or the app's fallback dialog when no card is on screen) and
    /// returns their answer; cancelling the turn declines it. A newer request declines an older one still open.
    /// </summary>
    public async Task<bool> RequestApprovalAsync(CoachPendingAction action, CancellationToken ct = default)
    {
        if (Volatile.Read(ref this.approvalSurfaces) == 0)
        {
            var fallback = services.GetService<ICoachApprovalFallback>();
            return fallback != null && await fallback.ApproveAsync(action, ct).ConfigureAwait(false);
        }

        this.PendingAction?.Decision.TrySetResult(false);
        this.PendingAction = action;
        this.RaiseChanged();

        using var registration = ct.Register(() => action.Decision.TrySetResult(false));
        try
        {
            return await action.Decision.Task.ConfigureAwait(false);
        }
        finally
        {
            if (ReferenceEquals(this.PendingAction, action))
            {
                this.PendingAction = null;
                this.RaiseChanged();
            }
        }
    }

    /// <summary>The learner's answer from the card.</summary>
    public void Resolve(bool accepted)
        => this.PendingAction?.Decision.TrySetResult(accepted);

    #endregion

    #region evidence

    /// <summary>Records something a tool read, for the "Why this" list of that conversation.</summary>
    public void AddEvidence(string sessionId, CoachEvidence item)
    {
        lock (this.gate)
        {
            if (!this.evidence.TryGetValue(sessionId, out var list))
                this.evidence[sessionId] = list = [];

            list.RemoveAll(x => x.Kind == item.Kind);
            list.Add(item);
            if (list.Count > MaxEvidence)
                list.RemoveAt(0);
        }
        this.RaiseChanged();
    }

    public IReadOnlyList<CoachEvidence> GetEvidence(string? sessionId)
    {
        if (sessionId == null)
            return [];

        lock (this.gate)
            return this.evidence.TryGetValue(sessionId, out var list) ? list.AsEnumerable().Reverse().ToList() : [];
    }

    public void ForgetSession(string sessionId)
    {
        lock (this.gate)
            this.evidence.Remove(sessionId);
        this.RaiseChanged();
    }

    #endregion

    void SetBusy(bool busy)
    {
        this.IsBusy = busy;
        this.RaiseChanged();
    }

    void RaiseChanged()
    {
        try
        {
            this.Changed?.Invoke();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Coach workspace listener failed");
        }
    }

    sealed class Detach(Action action) : IDisposable
    {
        int done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.done, 1) == 0)
                action();
        }
    }
}
