using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Features.Shared.Plan;
using SentenceStudio.Services.Progress;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.ActivityLog;

/// <summary>The original ActivityLog page: practice by week, a dot per day, and the day's plans on tap.</summary>
[ShellMap<ActivityLogPage>("ActivityLog")]
public partial class ActivityLogViewModel(
    IProgressService progressService,
    IToaster toaster,
    ILogger<ActivityLogViewModel> logger
) : ObservableObject, IPageLifecycleAware
{
    int weeksLoaded = 8;

    public ObservableCollection<ActivityWeekModel> Weeks { get; } = [];

    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial bool HasMore { get; set; }
    [ObservableProperty] public partial bool IsNarrow { get; set; }

    /// <summary>0 = all, 1 = input only, 2 = output only (the original's filter menu).</summary>
    [ObservableProperty] public partial int FilterIndex { get; set; }

    ActivityCategory? Filter => this.FilterIndex switch
    {
        1 => ActivityCategory.Input,
        2 => ActivityCategory.Output,
        _ => null
    };

    public async void OnAppearing() => await this.LoadDataAsync();

    public void OnDisappearing() { }

    public void SetWidth(double width)
    {
        if (width <= 0)
            return;

        var narrow = width < 768;
        if (narrow == this.IsNarrow)
            return;

        this.IsNarrow = narrow;
        foreach (var week in this.Weeks)
            week.SetNarrow(narrow);
    }

    async Task LoadDataAsync()
    {
        this.IsLoading = true;
        if (this.Weeks.Count == 0)
            this.State = "Loading";

        try
        {
            var toUtc = DateTime.UtcNow;
            var fromUtc = toUtc.AddDays(-(this.weeksLoaded * 7));
            var weeks = await progressService.GetActivityLogAsync(fromUtc, toUtc, this.Filter);

            this.Weeks.Clear();
            foreach (var week in weeks)
                this.Weeks.Add(new ActivityWeekModel(week, this.IsNarrow, this.ToggleDay));

            // fewer weeks than asked for: there is nothing older
            this.HasMore = weeks.Count >= this.weeksLoaded;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load the activity log");
            await toaster.DangerAsync(ex.Message);
        }
        finally
        {
            this.IsLoading = false;
            this.State = this.Weeks.Count == 0 ? "Empty" : "Content";
        }
    }

    [RelayCommand]
    Task Refresh()
    {
        this.weeksLoaded = 8;
        return this.LoadDataAsync();
    }

    partial void OnFilterIndexChanged(int value)
    {
        this.weeksLoaded = 8;
        _ = this.LoadDataAsync();
    }

    [RelayCommand]
    Task LoadMore()
    {
        this.weeksLoaded += 4;
        return this.LoadDataAsync();
    }

    // one day open at a time, across every week
    void ToggleDay(ActivityDayModel day)
    {
        var wasOpen = day.Week.SelectedDay?.Day.Date.Date == day.Day.Date.Date;
        foreach (var week in this.Weeks)
            week.SelectedDay = null;

        if (!wasOpen)
            day.Week.SelectedDay = day;
    }
}

/// <summary>One week row: its range, minutes and seven days.</summary>
public partial class ActivityWeekModel : ObservableObject
{
    public ActivityWeekModel(ActivityLogWeek week, bool narrow, Action<ActivityDayModel> toggle)
    {
        this.Week = week;
        this.RangeText = FormatWeekRange(week);
        this.MinutesText = $"{week.TotalMinutes} m";
        this.Days = week.Days.Select((d, i) => new ActivityDayModel(this, d, i, narrow, toggle)).ToList();
    }

    public ActivityLogWeek Week { get; }
    public string RangeText { get; }
    public string MinutesText { get; }
    public IReadOnlyList<ActivityDayModel> Days { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedLogDay), nameof(HasSelectedDay))]
    public partial ActivityDayModel? SelectedDay { get; set; }

    public ActivityLogDay? SelectedLogDay => this.SelectedDay?.Day;
    public bool HasSelectedDay => this.SelectedDay is not null;

    public void SetNarrow(bool narrow)
    {
        foreach (var day in this.Days)
            day.SetNarrow(narrow);
    }

    // "Apr 13 – 19", or "Apr 27 – May 3" across a month
    static string FormatWeekRange(ActivityLogWeek week)
    {
        var start = week.WeekStart.ToLocalTime();
        var end = week.WeekEnd.ToLocalTime();
        var culture = CultureInfo.CurrentCulture;
        return start.Month == end.Month
            ? $"{start.ToString("MMM d", culture)} – {end.Day}"
            : $"{start.ToString("MMM d", culture)} – {end.ToString("MMM d", culture)}";
    }
}

/// <summary>One day in a week row: the original ActivityDot (size by minutes, colour by input/output, ring when complete).</summary>
public partial class ActivityDayModel : ObservableObject
{
    readonly Action<ActivityDayModel> toggle;

    public ActivityDayModel(ActivityWeekModel week, ActivityLogDay day, int column, bool narrow, Action<ActivityDayModel> toggle)
    {
        this.Week = week;
        this.Column = column;
        this.Day = day;
        this.toggle = toggle;
        this.SetNarrow(narrow);

        this.HasActivity = day.TotalMinutes > 0;
        this.DotSize = day.TotalMinutes < 10 ? 12 : day.TotalMinutes < 25 ? 20 : 28;
        var input = PlanActivityPresentation.DotColor(ActivityCategory.Input);
        var output = PlanActivityPresentation.DotColor(ActivityCategory.Output);
        this.LeftColor = day.HasInput ? input : output;
        this.RightColor = day.HasOutput ? output : input;
        this.RingColor = day.AllPlansCompleted ? PlanActivityPresentation.ThemeColor("Success") : Colors.Transparent;
        this.RingThickness = day.AllPlansCompleted ? 2 : 0;
    }

    public ActivityWeekModel Week { get; }
    public ActivityLogDay Day { get; }
    public int Column { get; }

    public bool HasActivity { get; }
    public double DotSize { get; }
    public Color LeftColor { get; }
    public Color RightColor { get; }
    public Color RingColor { get; }
    public double RingThickness { get; }

    [ObservableProperty] public partial string DayName { get; set; } = "";
    [ObservableProperty] public partial bool ShowRest { get; set; }

    public void SetNarrow(bool narrow)
    {
        var name = this.Day.Date.ToString("ddd", CultureInfo.CurrentCulture);
        // M, T, W... on a phone; Mon, Tue... on a desktop
        this.DayName = narrow && name.Length > 0 ? name[..1] : name;
        this.ShowRest = !narrow && this.Day.TotalMinutes <= 0;
    }

    [RelayCommand]
    void Toggle() => this.toggle(this);
}
