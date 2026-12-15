using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SentenceStudio.Coach;
using SentenceStudio.Fonts;
using SentenceStudio.Services.Plans;
using SentenceStudio.Services.Progress;
using SentenceStudio.Settings;
using Shiny;
using Shiny.AiConversation;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Coach;

/// <summary>One saved coach conversation in the list.</summary>
public partial class CoachConversationItem(string sessionId, string title, string subtitle) : ObservableObject
{
    public string SessionId { get; } = sessionId;
    public string Title { get; } = title;
    public string Subtitle { get; } = subtitle;
    [ObservableProperty] public partial bool IsSelected { get; set; }
}

/// <summary>A row of the plan canvas.</summary>
public record CoachPlanRow(string Icon, string Title, string? ResourceTitle, string Minutes, string? Change, bool IsCompleted, bool IsRemoved)
{
    public bool HasResource => !String.IsNullOrWhiteSpace(this.ResourceTitle);
    public bool HasChange => !String.IsNullOrWhiteSpace(this.Change);
}

/// <summary>A row of the revision history.</summary>
public record CoachRevisionRow(string Time, string Summary, string Detail, bool IsUndone);

/// <summary>A quick plan constraint chip (minutes preset or a toggle).</summary>
public record CoachChip(string Key, string Text)
{
    public override string ToString() => this.Text;
}

/// <summary>A starter prompt for an empty conversation.</summary>
public record CoachStarter(string Text)
{
    public override string ToString() => this.Text;
}

/// <summary>
/// The Coach page (the original /coach): conversations with the coach on Shiny.AiConversation "coach" sessions,
/// Today's Plan canvas (current plan, suggested change, quick constraints, practice balance, evidence and
/// revision history) and what the coach remembers.
/// </summary>
[ShellMap<CoachPage>("Coach")]
public partial class CoachViewModel(
    IAiSessionManager manager,
    CoachWorkspace workspace,
    CoachPersona persona,
    ISettingsService settings,
    INavigator navigator,
    IDialogs dialogs,
    IToaster toaster
) : ObservableObject, IPageLifecycleAware, IDisposable
{
    public const int PaneChat = 0, PanePlan = 1, PaneConversations = 2, PaneMemory = 3;

    CancellationTokenSource? sessionEvents;
    bool loaded;

    public ObservableCollection<CoachConversationItem> Conversations { get; } = [];
    public ObservableCollection<CoachPlanRow> PlanRows { get; } = [];
    public ObservableCollection<CoachRevisionRow> Revisions { get; } = [];
    public ObservableCollection<CoachEvidence> Evidence { get; } = [];
    public ObservableCollection<CoachChip> Chips { get; } = [];
    public ObservableCollection<CoachStarter> Starters { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChatState))]
    public partial IAiSession? Session { get; set; }

    public string ChatState => this.Session == null ? "Loading" : "Ready";
    [ObservableProperty] public partial string PersonaName { get; set; } = LocalizationManager.Strings.Coach_RoleCoach;
    [ObservableProperty] public partial bool IsAiConfigured { get; set; } = true;
    [ObservableProperty] public partial bool HasMessages { get; set; } = true;
    [ObservableProperty] public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChat), nameof(ShowPlan), nameof(ShowConversations), nameof(ShowMemory), nameof(ShowSideTabs), nameof(ShowPaneTabs), nameof(ShowSide))]
    public partial bool IsWide { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChat), nameof(ShowPlan), nameof(ShowConversations), nameof(ShowMemory), nameof(ShowSide))]
    public partial int Pane { get; set; }

    /// <summary>The right column on wide screens: 0 plan, 1 memory.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPlan), nameof(ShowMemory))]
    public partial int SidePane { get; set; }

    public bool ShowChat => this.IsWide || this.Pane == PaneChat;
    public bool ShowConversations => this.IsWide || this.Pane == PaneConversations;
    public bool ShowPlan => this.IsWide ? this.SidePane == 0 : this.Pane == PanePlan;
    public bool ShowMemory => this.IsWide ? this.SidePane == 1 : this.Pane == PaneMemory;
    public bool ShowSide => this.IsWide || this.Pane is PanePlan or PaneMemory;
    public bool ShowSideTabs => this.IsWide;
    public bool ShowPaneTabs => !this.IsWide;
    public bool ShowStarters => !this.HasMessages && this.IsAiConfigured;
    public string AiMissingMessage { get; } = new AiNotConfiguredException().Message;

    // plan canvas
    [ObservableProperty] public partial bool CanEditPlan { get; set; }
    [ObservableProperty] public partial bool HasPlanItems { get; set; }
    [ObservableProperty] public partial string PlanBadge { get; set; } = LocalizationManager.Strings.Coach_StatusNoChange;
    [ObservableProperty] public partial string PlanTotal { get; set; } = "";
    [ObservableProperty] public partial string? FocusText { get; set; }
    [ObservableProperty] public partial bool HasFocus { get; set; }
    [ObservableProperty] public partial bool HasBalance { get; set; }
    [ObservableProperty] public partial int InputMinutes { get; set; }
    [ObservableProperty] public partial int OutputMinutes { get; set; }
    [ObservableProperty] public partial double InputPercent { get; set; }
    [ObservableProperty] public partial string BalanceWindow { get; set; } = "";
    [ObservableProperty] public partial bool HasEvidence { get; set; }
    [ObservableProperty] public partial bool HasRevisions { get; set; }
    [ObservableProperty] public partial bool CanUndo { get; set; }
    [ObservableProperty] public partial bool HasConversations { get; set; }
    [ObservableProperty] public partial bool HasActiveChips { get; set; }
    [ObservableProperty] public partial string? ActiveChipsText { get; set; }

    partial void OnHasMessagesChanged(bool value) => this.OnPropertyChanged(nameof(this.ShowStarters));
    partial void OnIsAiConfiguredChanged(bool value) => this.OnPropertyChanged(nameof(this.ShowStarters));

    public async void OnAppearing()
    {
        workspace.CurrentScreen = "Coach (the full-screen conversation with Today's Plan beside it)";
        workspace.Changed += this.OnWorkspaceChanged;
        persona.Changed += this.OnPersonaChanged;

        await settings.EnsureLoaded();
        this.IsAiConfigured = settings.Current.HasAi;
        await persona.RefreshAsync();
        this.PersonaName = persona.DisplayName;
        this.BuildChipsAndStarters();

        if (!this.loaded)
        {
            this.loaded = true;
            await this.OpenLatest();
        }
        await this.LoadConversations();
        await workspace.RefreshAsync();
    }

    public void OnDisappearing()
    {
        workspace.Changed -= this.OnWorkspaceChanged;
        persona.Changed -= this.OnPersonaChanged;
    }

    void OnPersonaChanged() => MainThread.BeginInvokeOnMainThread(() => this.PersonaName = persona.DisplayName);

    void OnWorkspaceChanged() => MainThread.BeginInvokeOnMainThread(this.ApplyWorkspace);

    #region conversations

    async Task OpenLatest()
    {
        try
        {
            var latest = await manager.Query(new SessionQuery(null, null, null, null, CoachProfiles.Coach, 0, 1));
            var session = latest.Count > 0 ? await manager.Get(latest[0].SessionId) : null;
            await this.Show(session ?? await manager.Start(new AiSessionSettings { Profile = CoachProfiles.Coach }));
        }
        catch (Exception ex)
        {
            await toaster.ShowAsync(LocalizationManager.Strings.Coach_ConversationCreateFailed + " " + ex.Message);
        }
    }

    async Task Show(IAiSession session)
    {
        var old = this.Session;
        this.sessionEvents?.Cancel();
        this.sessionEvents = new CancellationTokenSource();

        var page = await session.GetMessages(null, 1);
        this.HasMessages = page.Messages.Count > 0;
        this.Session = session;
        this.Pane = PaneChat;
        this.ApplyWorkspace();
        _ = this.Watch(session, this.sessionEvents.Token);

        if (old != null && !ReferenceEquals(old, session))
            await old.DisposeAsync();

        foreach (var item in this.Conversations)
            item.IsSelected = item.SessionId == session.SessionId;
    }

    async Task Watch(IAiSession session, CancellationToken ct)
    {
        try
        {
            await foreach (var e in session.GetEvents(ct))
            {
                switch (e)
                {
                    case MessageAdded:
                        MainThread.BeginInvokeOnMainThread(() => this.HasMessages = true);
                        break;

                    case TitleChanged:
                    case UsageChanged:
                        MainThread.BeginInvokeOnMainThread(() => _ = this.LoadConversations());
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[coach] session events ended: {ex.Message}");
        }
    }

    async Task LoadConversations()
    {
        try
        {
            var list = await manager.Query(new SessionQuery(null, null, null, null, CoachProfiles.Coach, 0, 100));
            this.Conversations.Clear();
            foreach (var doc in list)
            {
                var title = String.IsNullOrWhiteSpace(doc.Title) ? LocalizationManager.Strings.Coach_ConversationUntitled : doc.Title;
                var when = doc.LastActivity.ToLocalTime().ToString(LocalizationManager.Strings.Coach_ConversationDateFormat, CultureInfo.CurrentUICulture);
                var subtitle = LocalizationManager.Strings.Coach_ConversationUpdatedFormat(when) + " · " + LocalizationManager.Strings.Coach_ConversationMessageCountFormat(doc.MessageCount);
                var item = new CoachConversationItem(doc.SessionId, title, subtitle) { IsSelected = doc.SessionId == this.Session?.SessionId };
                this.Conversations.Add(item);
            }
            this.HasConversations = this.Conversations.Count > 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[coach] conversations: {ex.Message}");
            await toaster.ShowAsync(LocalizationManager.Strings.Coach_ConversationsLoadFailed);
        }
    }

    [RelayCommand]
    async Task NewConversation()
    {
        try
        {
            // an empty conversation is reused rather than stacking up blank ones
            if (this.Session != null && !this.HasMessages)
            {
                this.Pane = PaneChat;
                return;
            }
            await this.Show(await manager.Start(new AiSessionSettings { Profile = CoachProfiles.Coach }));
            await this.LoadConversations();
        }
        catch (Exception ex)
        {
            await toaster.ShowAsync(LocalizationManager.Strings.Coach_ConversationCreateFailed + " " + ex.Message);
        }
    }

    [RelayCommand]
    async Task OpenConversation(CoachConversationItem item)
    {
        if (item.SessionId == this.Session?.SessionId)
        {
            this.Pane = PaneChat;
            return;
        }
        var session = await manager.Get(item.SessionId);
        if (session == null)
        {
            await toaster.ShowAsync(LocalizationManager.Strings.Coach_ConversationGone);
            await this.LoadConversations();
            return;
        }
        await this.Show(session);
    }

    [RelayCommand]
    async Task ConversationActions(CoachConversationItem item)
    {
        var rename = LocalizationManager.Strings.Coach_ConversationRename;
        var delete = LocalizationManager.Strings.Coach_ConversationDelete;
        var choice = await dialogs.ActionSheet(item.Title, LocalizationManager.Strings.Coach_Cancel, delete, rename);
        if (choice == rename)
            await this.Rename(item);
        else if (choice == delete)
            await this.Delete(item);
    }

    async Task Rename(CoachConversationItem item)
    {
        var name = await dialogs.Prompt(LocalizationManager.Strings.Coach_ConversationRenameTitle, LocalizationManager.Strings.Coach_ConversationRenameLabel, LocalizationManager.Strings.Coach_ConversationRenameSave, LocalizationManager.Strings.Coach_Cancel, initialValue: item.Title, maxLength: 80);
        if (String.IsNullOrWhiteSpace(name))
            return;

        try
        {
            if (item.SessionId == this.Session?.SessionId)
            {
                await this.Session.SetTitle(name.Trim());
            }
            else
            {
                await using var session = await manager.Get(item.SessionId);
                if (session != null)
                    await session.SetTitle(name.Trim());
            }
            await toaster.ShowAsync(LocalizationManager.Strings.Coach_ConversationRenamed);
            await this.LoadConversations();
        }
        catch
        {
            await toaster.ShowAsync(LocalizationManager.Strings.Coach_ConversationUpdateFailed);
        }
    }

    async Task Delete(CoachConversationItem item)
    {
        var body = LocalizationManager.Strings.Coach_ConversationDeleteBody + "\n\n" + LocalizationManager.Strings.Coach_ConversationDeleteImpact;
        if (!await dialogs.Confirm(LocalizationManager.Strings.Coach_ConversationDeleteTitle, body, LocalizationManager.Strings.Coach_ConversationDeleteConfirm, LocalizationManager.Strings.Coach_Cancel))
            return;

        try
        {
            var current = item.SessionId == this.Session?.SessionId;
            await manager.Delete(item.SessionId);
            workspace.ForgetSession(item.SessionId);
            if (current)
                await this.OpenLatest();
            await this.LoadConversations();
            await toaster.ShowAsync(LocalizationManager.Strings.Coach_ConversationDeleted);
        }
        catch
        {
            await toaster.ShowAsync(LocalizationManager.Strings.Coach_ConversationDeleteFailed);
        }
    }

    [RelayCommand]
    async Task SendStarter(CoachStarter starter)
    {
        if (this.Session == null || !this.IsAiConfigured)
            return;

        this.HasMessages = true;
        var turn = this.Session.Send(AiInput.Text(starter.Text));
        await turn.Completion;
    }

    [RelayCommand]
    Task OpenSettings() => navigator.NavigateTo("//Settings");

    #endregion

    #region plan canvas

    void BuildChipsAndStarters()
    {
        this.Chips.Clear();
        foreach (var minutes in new[] { 5, 10, 20 })
            this.Chips.Add(new CoachChip("min" + minutes, LocalizationManager.Strings.Coach_ChipMinutesFormat(minutes)));
        this.Chips.Add(new CoachChip("noaudio", LocalizationManager.Strings.Coach_ChipNoAudio));
        this.Chips.Add(new CoachChip("nospeech", LocalizationManager.Strings.Coach_ChipNoSpeech));
        this.Chips.Add(new CoachChip("notyping", LocalizationManager.Strings.Coach_ChipNoTyping));
        this.Chips.Add(new CoachChip("lowenergy", LocalizationManager.Strings.Coach_ChipLowEnergy));

        this.Starters.Clear();
        this.Starters.Add(new CoachStarter(LocalizationManager.Strings.Coach_Starter_Help));
        this.Starters.Add(new CoachStarter(LocalizationManager.Strings.Coach_Starter_VocabularyReview));
        this.Starters.Add(new CoachStarter(LocalizationManager.Strings.Coach_Starter_AddWord));
        this.Starters.Add(new CoachStarter(LocalizationManager.Strings.Coach_Starter_LastPractice));
    }

    void ApplyWorkspace()
    {
        this.IsBusy = workspace.IsBusy;
        this.CanEditPlan = workspace.CanEditPlan;

        this.PlanRows.Clear();
        foreach (var item in workspace.PlanItems)
        {
            this.PlanRows.Add(new CoachPlanRow(
                ActivityIcon(item.Activity),
                item.Title,
                item.ResourceTitle,
                LocalizationManager.Strings.Coach_PlanMinutesFormat(item.EstimatedMinutes),
                ChangeText(item.Change),
                item.IsCompleted,
                item.Change == CoachPlanChangeKind.Removed
            ));
        }
        this.HasPlanItems = this.PlanRows.Count > 0;
        this.PlanTotal = LocalizationManager.Strings.Coach_PlanTotalMinutesFormat(workspace.PlanTotalMinutes);

        var last = workspace.Revisions.LastOrDefault();
        this.PlanBadge = workspace.PendingSuggestion != null
            ? LocalizationManager.Strings.Coach_StatusSuggested
            : last == null ? LocalizationManager.Strings.Coach_StatusNoChange
            : last.IsUndone ? LocalizationManager.Strings.Coach_StatusRestored
            : LocalizationManager.Strings.Coach_StatusUpdated;

        this.FocusText = workspace.ActiveFocusDescription is { Length: > 0 } focus ? LocalizationManager.Strings.Coach_FocusHeadingFormat(focus) : null;
        this.HasFocus = this.FocusText != null;

        var balance = workspace.PracticeBalance;
        this.HasBalance = balance != null;
        if (balance != null)
        {
            this.InputMinutes = balance.InputMinutes;
            this.OutputMinutes = balance.OutputMinutes;
            var total = balance.InputMinutes + balance.OutputMinutes;
            this.InputPercent = total == 0 ? 0 : 100.0 * balance.InputMinutes / total;
            var format = LocalizationManager.Strings.Coach_EvidenceDateFormat;
            this.BalanceWindow = LocalizationManager.Strings.Coach_EvidenceWindowFormat(balance.From.ToString(format, CultureInfo.CurrentUICulture), balance.To.ToString(format, CultureInfo.CurrentUICulture));
        }

        this.Evidence.Clear();
        foreach (var e in workspace.GetEvidence(this.Session?.SessionId))
            this.Evidence.Add(e);
        this.HasEvidence = this.Evidence.Count > 0;

        this.Revisions.Clear();
        var timeFormat = LocalizationManager.Strings.Coach_RevisionTimeFormat;
        foreach (var r in workspace.Revisions.Reverse())
        {
            var detail = LocalizationManager.Strings.Coach_ReceiptUpdatedFormat(r.ChangedCount, r.PreservedCompleted, r.PreservedMinutes);
            this.Revisions.Add(new CoachRevisionRow(r.At.ToString(timeFormat, CultureInfo.CurrentUICulture), r.Summary, r.IsUndone ? LocalizationManager.Strings.Coach_ReceiptUndone : detail, r.IsUndone));
        }
        this.HasRevisions = this.Revisions.Count > 0;
        this.CanUndo = workspace.LastUndoable != null && !workspace.IsBusy;

        var active = this.Chips.Where(x => this.IsChipActive(x.Key)).Select(x => x.Text).ToList();
        this.HasActiveChips = active.Count > 0;
        this.ActiveChipsText = "✓ " + String.Join(" · ", active);
    }

    bool IsChipActive(string key)
    {
        var c = workspace.ActiveConstraints;
        if (c == null)
            return false;

        return key switch
        {
            "min5" => c.AvailableMinutes == 5,
            "min10" => c.AvailableMinutes == 10,
            "min20" => c.AvailableMinutes == 20,
            "noaudio" => !c.AudioAllowed,
            "nospeech" => !c.SpeechAllowed,
            "notyping" => !c.TypingAllowed,
            "lowenergy" => c.EnergyLevel == PlanEnergyLevel.Low,
            _ => false
        };
    }

    /// <summary>A chip tap is the learner's own request: it is applied straight away, with a receipt.</summary>
    [RelayCommand]
    async Task ToggleChip(CoachChip chip)
    {
        if (workspace.IsBusy || !workspace.CanEditPlan)
            return;

        var c = workspace.ActiveConstraints ?? new PlanConstraints();
        var next = chip.Key switch
        {
            "min5" => c with { AvailableMinutes = c.AvailableMinutes == 5 ? null : 5 },
            "min10" => c with { AvailableMinutes = c.AvailableMinutes == 10 ? null : 10 },
            "min20" => c with { AvailableMinutes = c.AvailableMinutes == 20 ? null : 20 },
            "noaudio" => c with { AudioAllowed = !c.AudioAllowed },
            "nospeech" => c with { SpeechAllowed = !c.SpeechAllowed },
            "notyping" => c with { TypingAllowed = !c.TypingAllowed },
            "lowenergy" => c with { EnergyLevel = c.EnergyLevel == PlanEnergyLevel.Low ? PlanEnergyLevel.Normal : PlanEnergyLevel.Low },
            _ => c
        };

        try
        {
            var result = await workspace.ApplyAsync(next, null, workspace.ActiveFocusDescription, null);
            var message = result.Outcome switch
            {
                PlanRevisionOutcome.Applied => LocalizationManager.Strings.Coach_ReceiptUpdatedFormat(result.AddedItemCount + result.ReplacedItemCount + result.AdjustedItemCount + result.RemovedItemCount, result.PreservedCompletedCount, result.PreservedMinutesSpent),
                PlanRevisionOutcome.NoChange => LocalizationManager.Strings.Coach_StatusNoChange,
                _ => LocalizationManager.Strings.Coach_Failed
            };
            await toaster.ShowAsync(message);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[coach] chip: {ex}");
            await toaster.ShowAsync(LocalizationManager.Strings.Coach_Failed);
        }
        this.ApplyWorkspace();
    }

    [RelayCommand]
    async Task UndoRevision()
    {
        try
        {
            var result = await workspace.UndoLastAsync();
            await toaster.ShowAsync(result?.IsSuccessful == true ? LocalizationManager.Strings.Coach_ReceiptUndone : LocalizationManager.Strings.Coach_Failed);
        }
        catch
        {
            await toaster.ShowAsync(LocalizationManager.Strings.Coach_Failed);
        }
    }

    static string? ChangeText(CoachPlanChangeKind kind) => kind switch
    {
        CoachPlanChangeKind.Added => LocalizationManager.Strings.Coach_ChangeAdded,
        CoachPlanChangeKind.Removed => LocalizationManager.Strings.Coach_ChangeRemoved,
        CoachPlanChangeKind.Adjusted => LocalizationManager.Strings.Coach_ChangeAdjusted,
        CoachPlanChangeKind.Kept => LocalizationManager.Strings.Coach_ChangeKept,
        _ => null
    };

    public static string ActivityIcon(PlanActivityType? type) => type switch
    {
        PlanActivityType.VocabularyReview => MaterialSymbolsFont.Checklist,
        PlanActivityType.Reading => MaterialSymbolsFont.Menu_book,
        PlanActivityType.Listening => MaterialSymbolsFont.Headphones,
        PlanActivityType.Shadowing => MaterialSymbolsFont.Graphic_eq,
        PlanActivityType.Cloze => MaterialSymbolsFont.Extension,
        PlanActivityType.Translation => MaterialSymbolsFont.Translate,
        PlanActivityType.Writing => MaterialSymbolsFont.Edit_square,
        PlanActivityType.SceneDescription => MaterialSymbolsFont.Image,
        PlanActivityType.Conversation => MaterialSymbolsFont.Forum,
        PlanActivityType.VocabularyGame => MaterialSymbolsFont.Grid_view,
        PlanActivityType.VideoWatching => MaterialSymbolsFont.Play_circle,
        PlanActivityType.NumberDrill => MaterialSymbolsFont.Timer,
        _ => MaterialSymbolsFont.Check_circle
    };

    #endregion

    public void Dispose()
    {
        workspace.Changed -= this.OnWorkspaceChanged;
        persona.Changed -= this.OnPersonaChanged;
        this.sessionEvents?.Cancel();
        if (this.Session != null)
            _ = this.Session.DisposeAsync().AsTask();
    }
}
