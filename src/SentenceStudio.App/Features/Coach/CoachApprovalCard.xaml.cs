using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SentenceStudio.Coach;
using SentenceStudio.Fonts;

namespace SentenceStudio.Features.Coach;

/// <summary>
/// Drop-in card that answers <see cref="CoachWorkspace.RequestApprovalAsync"/>. While it is on screen the
/// coach asks through it instead of a dialog.
/// </summary>
public partial class CoachApprovalCard : ContentView
{
    CoachApprovalCardModel? model;

    public CoachApprovalCard()
    {
        this.InitializeComponent();
        this.HandlerChanged += (_, _) => this.Wire();
    }

    void Wire()
    {
        this.model?.Dispose();
        this.model = null;

        var services = this.Handler?.MauiContext?.Services;
        if (services == null)
            return;

        this.model = new CoachApprovalCardModel(services.GetRequiredService<CoachWorkspace>(), this.Dispatcher);
        this.BindingContext = this.model;
    }
}

public partial class CoachApprovalCardModel : ObservableObject, IDisposable
{
    readonly CoachWorkspace workspace;
    readonly IDispatcher dispatcher;
    readonly IDisposable surface;
    CoachPendingAction? shown;
    IDispatcherTimer? timer;
    int remaining;

    public CoachApprovalCardModel(CoachWorkspace workspace, IDispatcher dispatcher)
    {
        this.workspace = workspace;
        this.dispatcher = dispatcher;
        this.surface = workspace.AttachApprovalSurface();
        workspace.Changed += this.OnChanged;
        this.Apply();
    }

    public ObservableCollection<string> Lines { get; } = [];

    [ObservableProperty] public partial bool IsVisible { get; set; }
    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial string Summary { get; set; } = "";
    [ObservableProperty] public partial string? Notice { get; set; }
    [ObservableProperty] public partial bool HasNotice { get; set; }
    [ObservableProperty] public partial string AcceptText { get; set; } = "";
    [ObservableProperty] public partial string DeclineText { get; set; } = "";
    [ObservableProperty] public partial string Icon { get; set; } = MaterialSymbolsFont.Edit_note;
    [ObservableProperty] public partial string? CountdownText { get; set; }
    [ObservableProperty] public partial bool HasCountdown { get; set; }

    void OnChanged() => this.dispatcher.Dispatch(this.Apply);

    void Apply()
    {
        var action = this.workspace.PendingAction;
        if (ReferenceEquals(action, this.shown))
            return;

        this.shown = action;
        this.StopTimer();
        this.IsVisible = action != null;
        this.Lines.Clear();
        if (action == null)
            return;

        this.Title = action.Title;
        this.Summary = action.Summary;
        foreach (var line in action.Lines)
            this.Lines.Add(line);
        this.Notice = action.Notice;
        this.HasNotice = !String.IsNullOrWhiteSpace(action.Notice);
        this.AcceptText = action.AcceptText ?? LocalizationManager.Strings.Coach_WriteAccept;
        this.DeclineText = action.DeclineText ?? LocalizationManager.Strings.Coach_WriteDecline;
        this.Icon = action.Kind switch
        {
            CoachActionKind.Plan => MaterialSymbolsFont.Event_available,
            CoachActionKind.Launch => MaterialSymbolsFont.Play_circle,
            _ => action.IsDestructive ? MaterialSymbolsFont.Warning : MaterialSymbolsFont.Edit_note
        };

        this.HasCountdown = action.CountdownSeconds is > 0;
        if (action.CountdownSeconds is { } seconds and > 0)
            this.StartTimer(seconds);
    }

    void StartTimer(int seconds)
    {
        this.remaining = seconds;
        this.CountdownText = LocalizationManager.Strings.Coach_ActivityLaunch_CountdownFormat(this.remaining);
        this.timer = this.dispatcher.CreateTimer();
        this.timer.Interval = TimeSpan.FromSeconds(1);
        this.timer.Tick += (_, _) =>
        {
            this.remaining--;
            if (this.remaining <= 0)
            {
                this.StopTimer();
                this.workspace.Resolve(true);
                return;
            }
            this.CountdownText = LocalizationManager.Strings.Coach_ActivityLaunch_CountdownFormat(this.remaining);
        };
        this.timer.Start();
    }

    void StopTimer()
    {
        this.timer?.Stop();
        this.timer = null;
        this.CountdownText = null;
    }

    [RelayCommand]
    void Accept()
    {
        this.StopTimer();
        this.workspace.Resolve(true);
    }

    [RelayCommand]
    void Decline()
    {
        this.StopTimer();
        this.workspace.Resolve(false);
    }

    public void Dispose()
    {
        this.StopTimer();
        this.workspace.Changed -= this.OnChanged;
        this.surface.Dispose();
    }
}
