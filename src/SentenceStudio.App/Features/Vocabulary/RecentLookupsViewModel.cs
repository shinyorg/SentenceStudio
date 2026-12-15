using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Services.Plans;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Vocabulary;

/// <summary>A looked-up word with the line under it and where it can be added.</summary>
public partial class LookupRow(VocabularyLookupItem item, IReadOnlyList<VocabularyLookupDestination> destinations, string sourceLine) : ObservableObject
{
    public VocabularyLookupItem Item { get; } = item;
    public IReadOnlyList<VocabularyLookupDestination> Destinations { get; } = destinations;
    public string Text => this.Item.Lookup.Text;
    public string? Translation => this.Item.Lookup.Translation;
    public string SourceLine { get; } = sourceLine;

    [ObservableProperty] public partial bool IsAdding { get; set; }
    [ObservableProperty] public partial bool CanAdd { get; set; } = true;
}

/// <summary>
/// The original RecentLookups page: words looked up in Writing and Reading, newest first, each with "Add to vocabulary"
/// into one of the learner's resources.
/// </summary>
[ShellMap<RecentLookupsPage>("RecentLookups")]
public partial class RecentLookupsViewModel(
    VocabularyLookupRepository lookupRepo,
    IPreferencesService preferences,
    IPlanDateContext learnerClock,
    IDialogs dialogs,
    IToaster toaster,
    ILogger<RecentLookupsViewModel> logger
) : ObservableObject, IPageLifecycleAware, IDisposable
{

    // the learner the list was loaded for; adds act only for them while they stay active
    string owner = String.Empty;
    bool disposed;
    bool adding;

    public ObservableCollection<LookupRow> Lookups { get; } = [];

    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial string StatusText { get; set; } = "";
    [ObservableProperty] public partial bool CanRetry { get; set; }

    public void OnAppearing() => _ = this.Load();
    public void OnDisappearing() { }
    public void Dispose() => this.disposed = true;

    [RelayCommand]
    async Task Load()
    {
        this.State = "Loading";
        this.CanRetry = false;
        this.owner = preferences.Get("active_profile_id", String.Empty);
        if (String.IsNullOrWhiteSpace(this.owner))
        {
            logger.LogWarning("Recent lookups opened without an active profile; nothing is loaded.");
            this.StatusText = LocalizationManager.Strings.Vocabulary_NoActiveProfile;
            this.State = "Status";
            return;
        }

        try
        {
            var page = await lookupRepo.GetRecentAsync(this.owner);
            this.Lookups.Clear();
            foreach (var item in page.Items)
                this.Lookups.Add(new LookupRow(item, page.DestinationsFor(item.Lookup), this.SourceLine(item)));
            this.State = this.Lookups.Count == 0 ? "Empty" : "Content";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Recent lookups could not be loaded");
            this.StatusText = LocalizationManager.Strings.Lookups_LoadFailed;
            this.CanRetry = true;
            this.State = "Status";
        }
    }

    string SourceLine(VocabularyLookupItem item)
    {
        var parts = new List<string>
        {
            item.Lookup.Activity switch
            {
                VocabularyLookupActivity.Reading => LocalizationManager.Strings.Activity_Reading,
                VocabularyLookupActivity.VideoWatching => LocalizationManager.Strings.Activity_VideoWatching,
                _ => LocalizationManager.Strings.Activity_Writing
            }
        };
        if (!String.IsNullOrWhiteSpace(item.ResourceTitle))
            parts.Add(item.ResourceTitle);
        var utc = DateTime.SpecifyKind(item.Lookup.LastLookedUpAt, DateTimeKind.Utc);
        parts.Add(TimeZoneInfo.ConvertTimeFromUtc(utc, learnerClock.TimeZone).ToString("g", CultureInfo.CurrentUICulture));
        return String.Join(" · ", parts);
    }

    /// <summary>The original's dropdown: pick the resource to add the word to.</summary>
    [RelayCommand]
    async Task Add(LookupRow row)
    {
        if (this.adding)
            return;

        if (row.Destinations.Count == 0)
        {
            await dialogs.Alert(LocalizationManager.Strings.Lookups_AddToVocabulary, LocalizationManager.Strings.Lookups_NoResource);
            return;
        }

        var titles = row.Destinations.Select(d => d.Title).ToArray();
        var choice = await dialogs.ActionSheet(LocalizationManager.Strings.Lookups_ChooseResource, LocalizationManager.Strings.Common_Cancel, null, titles);
        var destination = row.Destinations.FirstOrDefault(d => d.Title == choice);
        if (destination is not null)
            await this.AddTo(row, destination);
    }

    async Task AddTo(LookupRow row, VocabularyLookupDestination destination)
    {
        var current = this.owner;
        if (String.IsNullOrWhiteSpace(current) || !String.Equals(current, preferences.Get("active_profile_id", String.Empty), StringComparison.Ordinal))
        {
            logger.LogWarning("Add to vocabulary refused: the active profile changed or is absent.");
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
            return;
        }

        this.SetAdding(row, true);
        try
        {
            var status = await lookupRepo.AddToVocabularyAsync(current, row.Item.Lookup.Id, destination.ResourceId);
            if (this.disposed)
                return;
            switch (status)
            {
                case ResourceVocabularyWriteStatus.Success:
                    _ = toaster.SuccessAsync(LocalizationManager.Strings.Lookups_AddedFormat(destination.Title));
                    break;
                case ResourceVocabularyWriteStatus.AlreadyPresent:
                    _ = toaster.InfoAsync(LocalizationManager.Strings.Lookups_AlreadyPresentFormat(destination.Title));
                    break;
                default:
                    logger.LogWarning("Add to vocabulary from a lookup was refused: {Status}", status);
                    _ = toaster.DangerAsync(LocalizationManager.Strings.Lookups_AddFailed);
                    break;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Add to vocabulary from a lookup failed");
            if (!this.disposed)
                _ = toaster.DangerAsync(LocalizationManager.Strings.Lookups_AddFailed);
        }
        finally
        {
            this.SetAdding(row, false);
        }
    }

    void SetAdding(LookupRow row, bool value)
    {
        this.adding = value;
        row.IsAdding = value;
        foreach (var r in this.Lookups)
            r.CanAdd = !value;
    }
}
