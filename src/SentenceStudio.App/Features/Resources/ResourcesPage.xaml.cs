namespace SentenceStudio.Features.Resources;

public partial class ResourcesPage : Shiny.Maui.Controls.ShinyContentPage
{
    public ResourcesPage()
    {
        this.InitializeComponent();
    }

    // the original's col-12 / col-md-6 / col-lg-4 grid
    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        if (this.GridList.ItemsLayout is GridItemsLayout grid)
            grid.Span = width >= 900 ? 3 : width >= 600 ? 2 : 1;
    }
}
