using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Features.Shared.Plan;
using SentenceStudio.Services.Progress;
using Shiny;
using Shiny.Maui.Controls.Desktop.TrayIcon;

namespace SentenceStudio.Desktop;

/// <summary>
/// The menu bar (macOS) / notification area (Windows) icon: the streak as its badge, today's plan progress, "Start next
/// activity", the main areas, quick lookup and Quit. Core has no plan or progress events, so it refreshes every minute,
/// when the window is activated and after each navigation (an activity finishing goes back to a page).
/// </summary>
[Singleton(AsSelf = true)]
public sealed class TrayHost(
    ITrayIconFactory factory,
    IProgressService progress,
    IPreferencesService preferences,
    INavigator navigator,
    QuickLookupHost quickLookup,
    SentenceStudioHost host,
    ILogger<TrayHost> logger
) : IDisposable
{
    static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(1);

    ITrayIcon? icon;
    IDispatcherTimer? timer;
    Window? window;
    TrayProgressItem? planProgress;
    TrayMenuItem? startNext;
    DailyPlanItem? nextItem;
    bool refreshing;
    bool disposed;

    public void Start()
    {
        if (this.icon is not null || this.disposed)
            return;

        try
        {
            this.icon = factory.Create();
        }
        catch (Exception ex)
        {
            // PlatformNotSupportedException where the head has no tray
            logger.LogWarning(ex, "No tray icon on this platform");
            return;
        }

        this.icon.Tooltip = "Sentence Studio";
        // a flat black-on-transparent image that macOS tints for the light or dark menu bar; the app icon elsewhere
        this.icon.IsTemplateImage = OperatingSystem.IsMacOS();
        this.icon.SetIcon(OperatingSystem.IsMacOS() ? TrayImages.Template : TrayImages.AppIcon);
        this.icon.SetMenu(this.BuildMenu());

        // macOS opens the menu on a click (the menu has Show Sentence Studio); Windows opens it on a right click
        this.icon.PrimaryClick += this.OnClicked;
        this.icon.DoubleClick += this.OnClicked;

        var app = Microsoft.Maui.Controls.Application.Current!;
        this.window = app.Windows.FirstOrDefault();
        if (this.window is not null)
        {
            this.window.Activated += this.OnWindowActivated;
            this.window.Destroying += this.OnWindowDestroying;
        }
        if (this.window?.Page is Shell shell)
            shell.Navigated += this.OnNavigated;

        this.timer = app.Dispatcher.CreateTimer();
        this.timer.Interval = RefreshEvery;
        this.timer.Tick += (_, _) => _ = this.Refresh();
        this.timer.Start();

        _ = this.Refresh();
    }


    TrayMenu BuildMenu()
    {
        this.planProgress = new TrayProgressItem(LocalizationManager.Strings.Dashboard_TodaysPlan, 0, LocalizationManager.Strings.Desktop_NoPlan) { Detail = "" };
        this.startNext = new TrayMenuItem(LocalizationManager.Strings.Desktop_PlanDone, () => _ = this.StartNext()) { IsEnabled = false };

        return TrayMenu.Build(b => b
            .Item(LocalizationManager.Strings.Desktop_ShowApp, this.ShowApp)
            .Separator()
            .Progress(this.planProgress)
            .Item(this.startNext)
            .Separator()
            .Item(LocalizationManager.Strings.Nav_Dashboard, () => this.Open("//Dashboard"))
            .Item(LocalizationManager.Strings.Nav_Vocabulary, () => this.Open("//VocabularyTab"))
            .Item(LocalizationManager.Strings.Coach_Title, () => this.Open("//CoachTab"))
            .Item(LocalizationManager.Strings.Nav_Settings, () => this.Open("//Settings"))
            .Separator()
            .Item(LocalizationManager.Strings.Desktop_QuickLookup, this.OpenQuickLookup)
            .Separator()
            .Item(LocalizationManager.Strings.Desktop_Quit, this.Quit)
        );
    }

    /// <summary>Reads today's plan (cached; the Dashboard generates it) and updates the badge and the menu.</summary>
    public async Task Refresh()
    {
        if (this.icon is null || this.refreshing || this.disposed)
            return;

        this.refreshing = true;
        try
        {
            TodaysPlan? plan = null;
            if (!String.IsNullOrWhiteSpace(preferences.Get("active_profile_id", String.Empty)))
                plan = await progress.GetCachedPlanAsync();

            this.Apply(plan);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The tray could not read today's plan");
        }
        finally
        {
            this.refreshing = false;
        }
    }

    void Apply(TodaysPlan? plan)
    {
        if (this.icon is null || this.planProgress is null || this.startNext is null)
            return;

        var streak = plan?.Streak.CurrentStreak ?? 0;
        this.icon.Badge = streak > 0 ? streak.ToString() : null;
        this.icon.Tooltip = streak > 0 ? LocalizationManager.Strings.Desktop_StreakTooltipFormat(streak) : "Sentence Studio";

        if (plan is null || plan.TotalCount == 0)
        {
            this.planProgress.Value = 0;
            this.planProgress.Detail = "";
            this.planProgress.Caption = LocalizationManager.Strings.Desktop_NoPlan;
            this.planProgress.Tone = TrayTone.Neutral;
            this.nextItem = null;
            this.startNext.IsVisible = false;
            return;
        }

        var spent = plan.Items.Sum(x => x.MinutesSpent);
        this.planProgress.Value = (double)plan.CompletedCount / plan.TotalCount;
        this.planProgress.Detail = LocalizationManager.Strings.Desktop_PlanActivitiesFormat(plan.CompletedCount, plan.TotalCount);
        this.planProgress.Caption = LocalizationManager.Strings.Desktop_PlanMinutesFormat(spent, plan.EstimatedTotalMinutes);
        this.planProgress.Tone = plan.CompletedCount >= plan.TotalCount ? TrayTone.Success : TrayTone.Accent;

        this.nextItem = PlanItemRoute.Next(plan);
        this.startNext.IsVisible = true;
        this.startNext.IsEnabled = this.nextItem is not null;
        this.startNext.Label = this.nextItem is null
            ? LocalizationManager.Strings.Desktop_PlanDone
            : LocalizationManager.Strings.Desktop_StartNextActivityFormat(PlanActivityPresentation.Label(this.nextItem.ActivityType));
    }

    async Task StartNext()
    {
        var item = this.nextItem;
        if (item is null)
            return;
        this.ShowApp();
        await this.Navigate(PlanItemRoute.For(item));
    }

    void Open(string route)
    {
        this.ShowApp();
        _ = this.Navigate(route);
    }

    async Task Navigate(string route)
    {
        try
        {
            await navigator.NavigateTo(route);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Tray navigation to {Route} failed", route);
        }
    }

    void OpenQuickLookup()
    {
        this.ShowApp();
        quickLookup.Show();
    }

    void ShowApp() => host.ActivateMainWindow?.Invoke();

    void OnClicked(object? sender, TrayClickEventArgs e)
    {
        // on macOS the click opens the menu; bringing the window up under it would close it again
        if (!OperatingSystem.IsMacOS())
            this.ShowApp();
    }

    void OnWindowActivated(object? sender, EventArgs e) => _ = this.Refresh();

    void OnNavigated(object? sender, ShellNavigatedEventArgs e) => _ = this.Refresh();

    // the window closing ends the app on these hosts
    void OnWindowDestroying(object? sender, EventArgs e) => this.Dispose();

    /// <summary>Removes the icon (Windows keeps an orphaned one until the pointer passes over it) and quits.</summary>
    void Quit()
    {
        this.Dispose();
        var app = Microsoft.Maui.Controls.Application.Current;
        if (app is null)
            return;
        // closing the last window ends the app on the Skia hosts (Application.Quit is not wired there)
        foreach (var w in app.Windows.ToList())
            app.CloseWindow(w);
    }

    public void Dispose()
    {
        if (this.disposed)
            return;
        this.disposed = true;

        this.timer?.Stop();
        if (this.window is not null)
        {
            this.window.Activated -= this.OnWindowActivated;
            this.window.Destroying -= this.OnWindowDestroying;
            if (this.window.Page is Shell shell)
                shell.Navigated -= this.OnNavigated;
        }

        var current = this.icon;
        this.icon = null;
        if (current is null)
            return;
        current.PrimaryClick -= this.OnClicked;
        current.DoubleClick -= this.OnClicked;
        current.Dispose();
    }
}
