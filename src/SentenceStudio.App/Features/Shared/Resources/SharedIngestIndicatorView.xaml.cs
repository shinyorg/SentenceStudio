using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace SentenceStudio.Features.Shared.Resources;

/// <summary>
/// The original's Components/SharedIngestIndicator: a banner while shared content (share sheet) is being imported,
/// then "added/imported" with a View (or Track) action that opens the Shell route for the notifier's Blazor route.
/// Completed banners dismiss themselves after 6 seconds.
/// </summary>
public partial class SharedIngestIndicatorView : ContentView
{
    readonly SharedIngestIndicatorState state;

    public SharedIngestIndicatorView()
    {
        this.state = new SharedIngestIndicatorState(this);
        this.InitializeComponent();
        this.Root.BindingContext = this.state;
    }

    internal IServiceProvider? Services => this.Handler?.MauiContext?.Services;

    protected override void OnHandlerChanged()
    {
        base.OnHandlerChanged();
        this.state.Attach(this.Services?.GetService<SharedIngestNotifier>());
    }
}

public partial class SharedIngestIndicatorState(SharedIngestIndicatorView view) : ObservableObject
{

    [ObservableProperty] public partial bool IsProcessing { get; set; }
    [ObservableProperty] public partial bool IsCompleted { get; set; }
    [ObservableProperty] public partial string Message { get; set; } = "";
    [ObservableProperty] public partial string ViewLabel { get; set; } = "";

    SharedIngestNotifier? notifier;
    CancellationTokenSource? autoDismiss;

    public void Attach(SharedIngestNotifier? value)
    {
        if (this.notifier is not null)
            this.notifier.Changed -= this.OnChanged;

        this.CancelAutoDismiss();
        this.notifier = value;
        if (value is null)
            return;

        value.Changed += this.OnChanged;
        this.Refresh();
        var recent = value.State == SharedIngestState.Completed
            && value.LastCompletedAtUtc is { } at
            && (DateTime.UtcNow - at).TotalSeconds < 30;
        if (recent)
            this.ScheduleAutoDismiss();
    }

    void OnChanged() => view.Dispatcher.Dispatch(() =>
    {
        this.Refresh();
        if (this.notifier?.State == SharedIngestState.Completed)
            this.ScheduleAutoDismiss();
    });

    void Refresh()
    {
        var n = this.notifier;
        this.IsProcessing = n?.State == SharedIngestState.Processing;
        this.IsCompleted = n?.State == SharedIngestState.Completed;
        if (n is null)
            return;

        this.Message = n.State == SharedIngestState.Processing
            ? n.Kind switch
            {
                SharedIngestNotificationKind.VideoImportStarted => LocalizationManager.Strings.SharedIngest_ImportingVideo,
                SharedIngestNotificationKind.ResourceImported => LocalizationManager.Strings.SharedIngest_ImportingLink,
                _ => LocalizationManager.Strings.SharedIngest_Processing
            }
            : n.Kind switch
            {
                SharedIngestNotificationKind.VideoImportStarted => LocalizationManager.Strings.SharedIngest_VideoStarted,
                SharedIngestNotificationKind.ResourceImported => LocalizationManager.Strings.SharedIngest_ImportedFormat(n.Title),
                _ => LocalizationManager.Strings.SharedIngest_AddedFormat(n.Count)
            };
        this.ViewLabel = n.Kind == SharedIngestNotificationKind.VideoImportStarted ? LocalizationManager.Strings.SharedIngest_TrackImport : LocalizationManager.Strings.SharedIngest_View;
    }

    void ScheduleAutoDismiss()
    {
        this.CancelAutoDismiss();
        var cts = new CancellationTokenSource();
        this.autoDismiss = cts;
        view.Dispatcher.DispatchDelayed(TimeSpan.FromSeconds(6), () =>
        {
            if (!cts.IsCancellationRequested)
                this.notifier?.ClearCompleted();
        });
    }

    void CancelAutoDismiss()
    {
        this.autoDismiss?.Cancel();
        this.autoDismiss = null;
    }

    [RelayCommand]
    async Task ViewAction()
    {
        var route = SharedIngestRoutes.ToShellRoute(this.notifier?.ActionRoute);
        this.notifier?.ClearCompleted();
        var navigator = view.Services?.GetService<INavigator>();
        if (navigator is not null)
            await navigator.NavigateTo(route);
    }

    [RelayCommand]
    void Dismiss() => this.notifier?.ClearCompleted();
}
