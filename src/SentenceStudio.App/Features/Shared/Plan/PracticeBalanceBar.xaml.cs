namespace SentenceStudio.Features.Shared.Plan;

/// <summary>
/// The original Shared/PracticeBalanceBar, reusable by the dashboard, the activity log and the coach:
/// <c>&lt;plan:PracticeBalanceBar InputMinutes="{Binding Week.InputMinutes}" OutputMinutes="{Binding Week.OutputMinutes}" WindowLabel="Last 14 days" /&gt;</c>.
/// Always state the window the minutes cover.
/// </summary>
public partial class PracticeBalanceBar : ContentView
{
    public static readonly BindableProperty InputMinutesProperty = BindableProperty.Create(nameof(InputMinutes), typeof(int), typeof(PracticeBalanceBar), 0, propertyChanged: Changed);
    public static readonly BindableProperty OutputMinutesProperty = BindableProperty.Create(nameof(OutputMinutes), typeof(int), typeof(PracticeBalanceBar), 0, propertyChanged: Changed);
    public static readonly BindableProperty WindowLabelProperty = BindableProperty.Create(nameof(WindowLabel), typeof(string), typeof(PracticeBalanceBar), null, propertyChanged: Changed);
    public static readonly BindableProperty ShowHeadingProperty = BindableProperty.Create(nameof(ShowHeading), typeof(bool), typeof(PracticeBalanceBar), true);

    public PracticeBalanceBar()
    {
        this.InitializeComponent();
    }

    /// <summary>Minutes of input practice (reading, listening, review) in the stated window.</summary>
    public int InputMinutes { get => (int)this.GetValue(InputMinutesProperty); set => this.SetValue(InputMinutesProperty, value); }

    /// <summary>Minutes of output practice (speaking, writing) in the stated window.</summary>
    public int OutputMinutes { get => (int)this.GetValue(OutputMinutesProperty); set => this.SetValue(OutputMinutesProperty, value); }

    /// <summary>Human-readable window, for example "Last 14 days".</summary>
    public string? WindowLabel { get => (string?)this.GetValue(WindowLabelProperty); set => this.SetValue(WindowLabelProperty, value); }

    /// <summary>Draw the section heading. Off when the host already has one.</summary>
    public bool ShowHeading { get => (bool)this.GetValue(ShowHeadingProperty); set => this.SetValue(ShowHeadingProperty, value); }

    public bool HasWindowLabel => !String.IsNullOrWhiteSpace(this.WindowLabel);

    int Total => Math.Max(this.InputMinutes + this.OutputMinutes, 0);
    public double InputPercent => this.Total == 0 ? 0 : Math.Round(this.InputMinutes * 100.0 / this.Total);
    public double OutputPercent => this.Total == 0 ? 0 : Math.Round(this.OutputMinutes * 100.0 / this.Total);

    public string InputText => Minutes(this.InputMinutes);
    public string OutputText => Minutes(this.OutputMinutes);
    public string InputAccessibleLabel => $"{LocalizationManager.Strings.Coach_PracticeInput}: {this.InputText}";
    public string OutputAccessibleLabel => $"{LocalizationManager.Strings.Coach_PracticeOutput}: {this.OutputText}";

    static string Minutes(int minutes) => LocalizationManager.Strings.Coach_PracticeMinutesFormat(minutes);

    static void Changed(BindableObject bindable, object oldValue, object newValue)
    {
        var bar = (PracticeBalanceBar)bindable;
        bar.OnPropertyChanged(nameof(HasWindowLabel));
        bar.OnPropertyChanged(nameof(InputPercent));
        bar.OnPropertyChanged(nameof(OutputPercent));
        bar.OnPropertyChanged(nameof(InputText));
        bar.OnPropertyChanged(nameof(OutputText));
        bar.OnPropertyChanged(nameof(InputAccessibleLabel));
        bar.OnPropertyChanged(nameof(OutputAccessibleLabel));
    }
}
