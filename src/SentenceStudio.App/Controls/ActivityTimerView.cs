using SentenceStudio.Fonts;
using SentenceStudio.Services.Timer;

namespace SentenceStudio.Controls;

/// <summary>
/// The original's ActivityTimer: elapsed time for the running activity, pause/resume/stop, and progress toward
/// <see cref="TargetMinutes"/>. Put it in a page's toolbar area: <c>&lt;controls:ActivityTimerView IsActive="True" TargetMinutes="10" /&gt;</c>.
/// </summary>
public class ActivityTimerView : ContentView
{
    public static readonly BindableProperty IsActiveProperty = BindableProperty.Create(nameof(IsActive), typeof(bool), typeof(ActivityTimerView), false, propertyChanged: (b, _, _) => ((ActivityTimerView)b).Refresh());
    public static readonly BindableProperty TargetMinutesProperty = BindableProperty.Create(nameof(TargetMinutes), typeof(int), typeof(ActivityTimerView), 0, propertyChanged: (b, _, _) => ((ActivityTimerView)b).Refresh());

    public bool IsActive { get => (bool)this.GetValue(IsActiveProperty); set => this.SetValue(IsActiveProperty, value); }
    public int TargetMinutes { get => (int)this.GetValue(TargetMinutesProperty); set => this.SetValue(TargetMinutesProperty, value); }

    readonly Label time = new() { VerticalOptions = LayoutOptions.Center, FontAttributes = FontAttributes.Bold };
    readonly Label target = new() { VerticalOptions = LayoutOptions.Center, Opacity = 0.6, FontSize = 12 };
    readonly Button pauseResume = IconButton(MaterialSymbolsFont.Pause);
    readonly Button stop = IconButton(MaterialSymbolsFont.Stop);
    readonly ProgressBar progress = new() { HeightRequest = 3 };
    IActivityTimerService? timer;

    public ActivityTimerView()
    {
        this.pauseResume.Clicked += (_, _) =>
        {
            if (this.timer?.IsRunning == true)
                this.timer.Pause();
            else
                this.timer?.Resume();
        };
        this.stop.Clicked += (_, _) => this.timer?.StopSession();

        var row = new HorizontalStackLayout
        {
            Spacing = 6,
            Children =
            {
                new Label { Text = MaterialSymbolsFont.Timer, FontFamily = MaterialSymbolsFont.FontFamily, FontSize = 18, VerticalOptions = LayoutOptions.Center },
                this.time,
                this.target,
                this.pauseResume,
                this.stop
            }
        };
        this.Content = new VerticalStackLayout { Spacing = 2, Children = { row, this.progress } };
        this.Refresh();
    }

    static Button IconButton(string glyph) => new()
    {
        Text = glyph,
        FontFamily = MaterialSymbolsFont.FontFamily,
        FontSize = 18,
        Padding = new Thickness(4, 0),
        BackgroundColor = Colors.Transparent,
        TextColor = Microsoft.Maui.Controls.Application.Current?.RequestedTheme == Microsoft.Maui.ApplicationModel.AppTheme.Dark ? Colors.White : Colors.Black
    };

    protected override void OnHandlerChanged()
    {
        base.OnHandlerChanged();
        this.Detach();
        this.timer = this.Handler?.MauiContext?.Services.GetService<IActivityTimerService>();
        if (this.timer != null)
        {
            this.timer.TimerStateChanged += this.OnStateChanged;
            this.timer.TimerTick += this.OnTick;
        }
        this.Refresh();
    }

    void Detach()
    {
        if (this.timer == null)
            return;
        this.timer.TimerStateChanged -= this.OnStateChanged;
        this.timer.TimerTick -= this.OnTick;
        this.timer = null;
    }

    void OnStateChanged(object? sender, EventArgs e) => this.Dispatcher.Dispatch(this.Refresh);
    void OnTick(object? sender, TimeSpan e) => this.Dispatcher.Dispatch(this.Refresh);

    void Refresh()
    {
        var active = this.IsActive && this.timer != null;
        var elapsed = this.timer?.ElapsedTime ?? TimeSpan.Zero;
        this.time.Text = active ? $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}" : "--:--";
        this.target.IsVisible = active && this.TargetMinutes > 0;
        this.target.Text = $"/ {this.TargetMinutes} min";
        this.pauseResume.IsVisible = active;
        this.stop.IsVisible = active;
        this.pauseResume.Text = this.timer?.IsRunning == true ? MaterialSymbolsFont.Pause : MaterialSymbolsFont.Play_arrow;
        this.progress.IsVisible = active && this.TargetMinutes > 0;
        this.progress.Progress = this.TargetMinutes > 0 ? Math.Min(1, elapsed.TotalMinutes / this.TargetMinutes) : 0;
    }
}
