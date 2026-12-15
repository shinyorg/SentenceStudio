using SentenceStudio.Features.Shared.Vocabulary;
using Shiny.Maui.Controls.DataGrid;

namespace SentenceStudio.Features.Vocabulary;

public partial class VocabularyPage : ContentPage
{
    double width;
    bool pushingSelection;

    public VocabularyPage()
    {
        this.InitializeComponent();

        // reflection-free cell values (the grid would otherwise read each PropertyName by reflection)
        this.TermColumn.ValueGetter = x => ((VocabularyCardItem)x).TargetTerm;
        this.MeaningColumn.ValueGetter = x => ((VocabularyCardItem)x).NativeTerm;
        this.StatusColumn.ValueGetter = x => ((VocabularyCardItem)x).StatusLabel;
        this.MasteryColumn.ValueGetter = x => (double?)((VocabularyCardItem)x).Progress?.MasteryScore;
        this.ResourcesColumn.ValueGetter = x => ((VocabularyCardItem)x).AssociatedResources.Count;
        this.UpdatedColumn.ValueGetter = x => ((VocabularyCardItem)x).Word.UpdatedAt.ToLocalTime();
        this.WordGrid.SelectionChanged += this.OnGridSelectionChanged;
    }

    protected override void OnBindingContextChanged()
    {
        base.OnBindingContextChanged();
        if (this.BindingContext is VocabularyViewModel vm)
        {
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(VocabularyViewModel.IsGridView) or nameof(VocabularyViewModel.IsBulkEditMode))
                    this.ApplyLayout();
                else if (e.PropertyName == nameof(VocabularyViewModel.BulkSelectedText))
                    this.PushSelectionToGrid();
            };
            vm.Words.CollectionChanged += (_, _) => this.PushSelectionToGrid();
            this.ApplyLayout();
        }
    }

    // the original's grid (col-12 / col-md-6 / col-lg-4) or list, and its stats bar hidden on phones
    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        this.width = width;
        this.ApplyLayout();
    }

    void ApplyLayout()
    {
        var grid = (this.BindingContext as VocabularyViewModel)?.IsGridView ?? true;
        var span = this.width >= 900 ? 3 : this.width >= 600 ? 2 : 1;

        if (this.List.ItemsLayout is GridItemsLayout layout && layout.Span != span)
            layout.Span = span;

        // Grid view scrolls the header with the cards. List view pins it above the DataGrid, which scrolls on its
        // own: the one header moves between the two.
        if (grid)
        {
            if (this.ListHeaderSlot.Content == this.HeaderStack)
                this.ListHeaderSlot.Content = null;
            if (this.List.Header != this.HeaderStack)
                this.List.Header = this.HeaderStack;
        }
        else
        {
            if (this.List.Header == this.HeaderStack)
                this.List.Header = null;
            if (this.ListHeaderSlot.Content != this.HeaderStack)
                this.ListHeaderSlot.Content = this.HeaderStack;
        }
        this.List.IsVisible = grid;
        this.ListHost.IsVisible = !grid;

        this.ApplyColumns();
        this.StatsRow.IsVisible = this.width <= 0 || this.width >= 700;
    }

    /// <summary>
    /// A phone keeps the term, its meaning and the status; the numbers need a wider window. Bulk edit turns on the
    /// grid's Multiple selection, which draws a check box on every row and the select-all one in the header.
    /// </summary>
    void ApplyColumns()
    {
        var bulk = (this.BindingContext as VocabularyViewModel)?.IsBulkEditMode ?? false;
        var wide = this.width <= 0 || this.width >= 700;

        this.MasteryColumn.IsVisible = wide;
        this.ResourcesColumn.IsVisible = wide;
        this.UpdatedColumn.IsVisible = wide;

        var mode = bulk ? DataGridSelectionMode.Multiple : DataGridSelectionMode.Single;
        if (this.WordGrid.SelectionMode != mode)
        {
            this.WordGrid.SelectionMode = mode;
            this.PushSelectionToGrid();
        }
    }

    /// <summary>The grid's ticks are the bulk selection: copy them onto the words it shows.</summary>
    void OnGridSelectionChanged(object? sender, DataGridSelectionChangedEventArgs e)
    {
        if (this.pushingSelection || this.BindingContext is not VocabularyViewModel { IsBulkEditMode: true } vm)
            return;

        var ticked = e.SelectedItems.OfType<VocabularyCardItem>().ToHashSet();
        var changed = vm.Words.Where(x => x.IsSelected != ticked.Contains(x)).ToList();

        // each word raises the view model's change, which would push a half-applied selection back
        this.pushingSelection = true;
        try
        {
            foreach (var item in changed)
                item.IsSelected = ticked.Contains(item);
        }
        finally
        {
            this.pushingSelection = false;
        }
    }

    /// <summary>
    /// The other way: Select all / Select none, a reset, or a filter bringing back words selected earlier. The view
    /// model's selection is kept by word id across filters; the grid only knows the words it is given.
    /// </summary>
    void PushSelectionToGrid()
    {
        if (this.pushingSelection || this.BindingContext is not VocabularyViewModel vm || this.WordGrid.SelectionMode != DataGridSelectionMode.Multiple)
            return;

        var wanted = vm.Words.Where(x => x.IsSelected).Cast<object>().ToList();
        var current = this.WordGrid.SelectedItems?.Cast<object>().ToHashSet() ?? [];
        if (current.SetEquals(wanted))
            return;

        this.pushingSelection = true;
        try
        {
            this.WordGrid.SelectedItems = wanted;
        }
        finally
        {
            this.pushingSelection = false;
        }
    }
}
