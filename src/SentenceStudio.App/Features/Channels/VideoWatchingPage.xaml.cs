namespace SentenceStudio.Features.Channels;

public partial class VideoWatchingPage : Shiny.Maui.Controls.ShinyContentPage
{
    const double WideLayoutWidth = 900;
    VideoWatchingViewModel? viewModel;
    bool? wide;

    public VideoWatchingPage()
    {
        this.InitializeComponent();
    }

    protected override void OnBindingContextChanged()
    {
        base.OnBindingContextChanged();
        if (this.viewModel is not null)
            this.viewModel.CurrentLineChanged -= this.OnCurrentLineChanged;

        this.viewModel = this.BindingContext as VideoWatchingViewModel;
        if (this.viewModel is not null)
        {
            this.viewModel.CurrentLineChanged += this.OnCurrentLineChanged;
            // the view model drives the YouTube player through script calls on this WebView
            this.viewModel.AttachPlayer(new YouTubePlayerBridge(this.PlayerView));
        }
    }

    void OnCurrentLineChanged(object? sender, int index)
    {
        try
        {
            this.LinesView.ScrollTo(index, position: ScrollToPosition.Center, animate: true);
        }
        catch (Exception)
        {
            // a list not laid out yet stays where it is; the next line scrolls it
        }
    }

    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        if (width <= 0)
            return;

        var isWide = width >= WideLayoutWidth;
        if (this.wide != isWide)
        {
            this.wide = isWide;
            this.ApplyLayout(isWide);
        }

        // keep the player 16:9 inside its column
        var column = isWide ? (width - 32 - 16) * 3 / 5 : Math.Min(width, 1000) - 32;
        // no taller than part of the window, so the current line and the controls stay in view
        var playerHeight = column * 9 / 16;
        if (height > 0)
            playerHeight = Math.Min(playerHeight, height * (isWide ? 0.45 : 0.32));
        if (playerHeight > 0)
            this.PlayerFrame.HeightRequest = playerHeight;
    }

    /// <summary>Wide: the player and the current line on the left, the transcript on the right. Narrow: stacked.</summary>
    void ApplyLayout(bool isWide)
    {
        var root = this.LayoutRoot;
        root.RowDefinitions.Clear();
        root.ColumnDefinitions.Clear();
        if (isWide)
        {
            root.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            root.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(3, GridUnitType.Star)));
            root.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(2, GridUnitType.Star)));
            Grid.SetRow(this.TranscriptPanel, 0);
            Grid.SetColumn(this.TranscriptPanel, 1);
        }
        else
        {
            // the player column scrolls in its share; the transcript keeps the rest
            root.RowDefinitions.Add(new RowDefinition(new GridLength(3, GridUnitType.Star)));
            root.RowDefinitions.Add(new RowDefinition(new GridLength(2, GridUnitType.Star)));
            root.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            Grid.SetRow(this.TranscriptPanel, 1);
            Grid.SetColumn(this.TranscriptPanel, 0);
        }
    }
}
