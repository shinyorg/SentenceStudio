namespace SentenceStudio.Features.Skills;

public partial class SkillsPage : ContentPage
{
    public SkillsPage()
    {
        this.InitializeComponent();
    }

    // the original's col-12 / col-md-6 / col-lg-4 grid
    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        if (this.List.ItemsLayout is GridItemsLayout grid)
        {
            var span = width >= 900 ? 3 : width >= 600 ? 2 : 1;
            if (grid.Span != span)
                grid.Span = span;
        }
    }
}
