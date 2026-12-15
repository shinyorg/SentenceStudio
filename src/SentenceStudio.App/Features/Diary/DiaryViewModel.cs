using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Shiny;

namespace SentenceStudio.Features.Diary;

/// <summary>One past diary entry as the list shows it.</summary>
public record DiaryListItem(string Id, string Date, string Snippet, string WordCount, bool HasFeedback);

/// <summary>The original Diary page: today's entry card and the past entries.</summary>
[ShellMap<DiaryPage>("Diary")]
public partial class DiaryViewModel(
    DiaryEntryRepository diaryRepo,
    INavigator navigator,
    ILogger<DiaryViewModel> logger
) : ObservableObject, IPageLifecycleAware
{

    public ObservableCollection<DiaryListItem> PastEntries { get; } = [];

    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial string TodayTitle { get; set; } = "";
    [ObservableProperty] public partial string TodayHint { get; set; } = "";
    [ObservableProperty] public partial bool HasPastEntries { get; set; }
    [ObservableProperty] public partial bool ShowEmpty { get; set; }

    public async void OnAppearing()
    {
        // reloaded on every return, as the original did on LocationChanged back to /diary
        try
        {
            var all = await diaryRepo.ListAsync();
            var today = DiaryEntryRepository.NormalizeEntryDate(DateTime.UtcNow);
            var todayEntry = all.FirstOrDefault(e => e.EntryDate == today);

            this.TodayTitle = todayEntry is null ? LocalizationManager.Strings.Diary_StartToday : LocalizationManager.Strings.Diary_ContinueToday;
            this.TodayHint = todayEntry is null
                ? LocalizationManager.Strings.Diary_StartTodayHint
                : LocalizationManager.Strings.Diary_WordCountFormat(todayEntry.WordCount);

            this.PastEntries.Clear();
            var past = all
                .Where(e => e.EntryDate != today)
                .Select(e => new DiaryListItem(
                    e.Id,
                    FormatDate(e.EntryDate),
                    Snippet(e.Content),
                    LocalizationManager.Strings.Diary_WordCountFormat(e.WordCount),
                    e.HasFeedback));
            foreach (var item in past)
                this.PastEntries.Add(item);

            this.HasPastEntries = this.PastEntries.Count > 0;
            this.ShowEmpty = !this.HasPastEntries && todayEntry is null;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error loading diary entries");
        }
        this.State = "Content";
    }

    public void OnDisappearing() { }

    [RelayCommand]
    Task OpenToday() => navigator.NavigateToDiaryEditor();

    [RelayCommand]
    Task OpenEntry(DiaryListItem item) => navigator.NavigateToDiaryViewer(item.Id);

    internal static string FormatDate(DateTime date)
    {
        var today = DiaryEntryRepository.NormalizeEntryDate(DateTime.UtcNow);
        if (date == today)
            return LocalizationManager.Strings.Diary_Today;
        if (date == today.AddDays(-1))
            return LocalizationManager.Strings.Diary_Yesterday;
        return date.ToString("ddd, MMM d, yyyy", CultureInfo.CurrentCulture);
    }

    static string Snippet(string? content)
    {
        var trimmed = (content ?? "").Trim();
        return trimmed.Length <= 120 ? trimmed : trimmed.Substring(0, 120) + "…";
    }
}
