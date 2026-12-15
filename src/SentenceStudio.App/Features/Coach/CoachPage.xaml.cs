namespace SentenceStudio.Features.Coach;

public partial class CoachPage : ContentPage
{
    const double WideWidth = 900;
    bool? appliedWide;

    public CoachPage()
    {
        this.InitializeComponent();
    }

    /// <summary>
    /// The original had separate phone and desktop compositions: wide, the conversations, the chat and the plan
    /// canvas sit side by side; narrow, one pane at a time with a segmented switch.
    /// </summary>
    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        if (width <= 0)
            return;

        var wide = width >= WideWidth;
        if (this.BindingContext is CoachViewModel vm && vm.IsWide != wide)
            vm.IsWide = wide;

        if (this.appliedWide == wide)
            return;

        this.appliedWide = wide;
        this.Columns.ColumnDefinitions.Clear();
        if (wide)
        {
            this.Columns.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(260)));
            this.Columns.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            this.Columns.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(340)));
            Grid.SetColumn(this.ConversationsPane, 0);
            Grid.SetColumn(this.ChatPane, 1);
            Grid.SetColumn(this.SidePane, 2);
        }
        else
        {
            this.Columns.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            Grid.SetColumn(this.ConversationsPane, 0);
            Grid.SetColumn(this.ChatPane, 0);
            Grid.SetColumn(this.SidePane, 0);
        }
    }
}
