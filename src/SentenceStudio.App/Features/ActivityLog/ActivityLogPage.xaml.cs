namespace SentenceStudio.Features.ActivityLog;

public partial class ActivityLogPage : ContentPage
{
    public ActivityLogPage()
    {
        this.InitializeComponent();
    }

    // day names shorten to one letter on a phone, as the original's d-md-none spans did
    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        if (this.BindingContext is ActivityLogViewModel vm)
            vm.SetWidth(width);
    }
}
