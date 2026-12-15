namespace SentenceStudio.Features.Activities.Vocab;

public partial class FlashcardPage : ContentPage
{
    public FlashcardPage()
    {
        this.InitializeComponent();
    }

    // the original's pointer handlers: drag follows the finger, release flips or swipes
    async void OnCardPanned(object? sender, PanUpdatedEventArgs e)
    {
        if (this.BindingContext is not FlashcardViewModel vm)
            return;
        switch (e.StatusType)
        {
            case GestureStatus.Running:
                this.lastPanX = e.TotalX;
                vm.OnPanRunning(e.TotalX);
                break;
            case GestureStatus.Completed:
                await vm.OnPanCompleted(this.lastPanX);
                this.lastPanX = 0;
                break;
            case GestureStatus.Canceled:
                this.lastPanX = 0;
                vm.OnPanRunning(0);
                break;
        }
    }

    double lastPanX;
}
