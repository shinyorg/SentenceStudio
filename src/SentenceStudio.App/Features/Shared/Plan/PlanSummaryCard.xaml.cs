using SentenceStudio.Services.Progress;

namespace SentenceStudio.Features.Shared.Plan;

/// <summary>
/// The original Shared/PlanSummaryCard: the plans of one <see cref="ActivityLogDay"/>, each activity with its
/// completion, input/output dot, resource and skill, and minutes. <c>&lt;plan:PlanSummaryCard Day="{Binding SelectedDay}" /&gt;</c>
/// </summary>
public partial class PlanSummaryCard : ContentView
{
    public static readonly BindableProperty DayProperty = BindableProperty.Create(
        nameof(Day),
        typeof(ActivityLogDay),
        typeof(PlanSummaryCard),
        null,
        propertyChanged: (b, _, n) => ((PlanSummaryCard)b).Render(n as ActivityLogDay));

    public PlanSummaryCard()
    {
        this.InitializeComponent();
    }

    public ActivityLogDay? Day
    {
        get => (ActivityLogDay?)this.GetValue(DayProperty);
        set => this.SetValue(DayProperty, value);
    }

    void Render(ActivityLogDay? day)
    {
        this.Root.BindingContext = day is null ? null : PlanSummaryModel.From(day);
        this.Root.IsVisible = day is not null;
    }
}
