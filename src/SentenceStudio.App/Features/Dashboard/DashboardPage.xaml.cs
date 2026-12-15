using System.ComponentModel;

namespace SentenceStudio.Features.Dashboard;

public partial class DashboardPage : ContentPage
{
    DashboardViewModel? model;
    bool tourScheduled;

    public DashboardPage()
    {
        this.InitializeComponent();

        // Sam's Fab lives inside SamView's own name scope, out of reach of {x:Reference}
        this.SamStep.Target = this.SamAssistant.FabHost;
    }

    // the cards size themselves like the original's Bootstrap columns, so the view model needs the width
    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        if (this.BindingContext is DashboardViewModel vm)
            vm.SetWidth(width);
    }

    protected override void OnBindingContextChanged()
    {
        base.OnBindingContextChanged();

        if (this.model != null)
            this.model.PropertyChanged -= this.OnModelPropertyChanged;

        this.model = this.BindingContext as DashboardViewModel;
        if (this.model == null)
            return;

        this.model.PropertyChanged += this.OnModelPropertyChanged;
        if (this.Width > 0)
            this.model.SetWidth(this.Width);
    }

    void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DashboardViewModel.IsTourReady))
            this.TryStartTour();
    }

    /// <summary>The first-run tour: once, when the dashboard has loaded for a learner past onboarding.</summary>
    void TryStartTour()
    {
        if (this.tourScheduled || this.model is not { IsTourReady: true } || this.Tour.HasRun)
            return;

        this.tourScheduled = true;
        // let the cards that just loaded lay out first, so the cut-outs land where they end up
        this.Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(800), () =>
        {
            if (this.model is { IsTourReady: true, State: "Dashboard" } && !this.Tour.HasRun)
                this.Tour.Start();
        });
    }

    void OnShowTourClicked(object? sender, EventArgs e)
    {
        if (this.model is { State: "Dashboard" })
            this.Tour.Restart();
    }
}
