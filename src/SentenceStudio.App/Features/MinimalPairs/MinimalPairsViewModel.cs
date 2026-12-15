using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Repositories;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.MinimalPairs;

/// <summary>One pair card in the list.</summary>
public partial class MinimalPairItem(MinimalPair pair) : ObservableObject
{
    public MinimalPair Pair { get; } = pair;
    public string Id => this.Pair.Id;
    public string WordA => this.Pair.VocabularyWordA?.TargetLanguageTerm ?? "";
    public string WordB => this.Pair.VocabularyWordB?.TargetLanguageTerm ?? "";
    public string? ContrastLabel => this.Pair.ContrastLabel;
    public bool HasContrastLabel => !String.IsNullOrEmpty(this.Pair.ContrastLabel);

    [ObservableProperty] public partial bool IsSelected { get; set; }
}

/// <summary>The original MinimalPairs page: the learner's pairs, Focus/Mixed mode, start a session.</summary>
[ShellMap<MinimalPairsPage>("MinimalPairs")]
public partial class MinimalPairsViewModel(
    MinimalPairRepository pairRepo,
    IPreferencesService preferences,
    INavigator navigator,
    IDialogs dialogs,
    IToaster toaster,
    ILogger<MinimalPairsViewModel> logger
) : ObservableObject, IPageLifecycleAware
{

    public ObservableCollection<MinimalPairItem> Pairs { get; } = [];

    [ObservableProperty] public partial string State { get; set; } = "Loading";

    /// <summary>0 = Focus, 1 = Mixed (the ButtonGroup's segments).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFocus), nameof(StartText), nameof(CanStart))]
    public partial int ModeIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    public partial string? SelectedPairId { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartText), nameof(HasPairs), nameof(CanStart))]
    public partial int PairCount { get; set; }

    public bool IsFocus => this.ModeIndex == 0;
    public bool HasPairs => this.PairCount > 0;
    public bool CanStart => this.HasPairs && (!this.IsFocus || this.SelectedPairId != null);

    public string StartText => this.IsFocus
        ? LocalizationManager.Strings.MinimalPairs_StartSession
        : LocalizationManager.Strings.NativeMinimalPairs_StartSessionCountFormat(this.PairCount);

    string ActiveOwner => preferences.Get("active_profile_id", String.Empty);

    public async void OnAppearing() => await this.LoadPairs();

    public void OnDisappearing() { }

    async Task LoadPairs()
    {
        if (this.Pairs.Count == 0)
            this.State = "Loading";
        try
        {
            var owner = this.ActiveOwner;
            if (String.IsNullOrWhiteSpace(owner))
            {
                logger.LogWarning("Minimal Pairs opened without an active profile; no pairs are shown.");
                this.Pairs.Clear();
                await toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
                return;
            }

            var pairs = await pairRepo.GetUserPairsAsync(owner);
            this.Pairs.Clear();
            foreach (var pair in pairs)
                this.Pairs.Add(new MinimalPairItem(pair));

            if (this.SelectedPairId != null && this.Pairs.All(x => x.Id != this.SelectedPairId))
                this.SelectedPairId = null;
            this.RefreshSelection();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load minimal pairs");
            await toaster.DangerAsync(LocalizationManager.Strings.NativeMinimalPairs_LoadFailed);
        }
        finally
        {
            this.PairCount = this.Pairs.Count;
            this.State = this.Pairs.Count == 0 ? "Empty" : "Content";
        }
    }

    partial void OnModeIndexChanged(int value)
    {
        if (value == 1)
            this.SelectedPairId = null;
        this.RefreshSelection();
    }

    void RefreshSelection()
    {
        foreach (var item in this.Pairs)
            item.IsSelected = !this.IsFocus || item.Id == this.SelectedPairId;
    }

    [RelayCommand]
    void SelectPair(MinimalPairItem item)
    {
        if (!this.IsFocus)
            return;
        this.SelectedPairId = item.Id;
        this.RefreshSelection();
    }

    [RelayCommand]
    async Task StartSession()
    {
        if (this.IsFocus && this.SelectedPairId == null)
        {
            await toaster.DangerAsync(LocalizationManager.Strings.NativeMinimalPairs_SelectPairFirst);
            return;
        }
        if (this.Pairs.Count == 0)
        {
            await toaster.DangerAsync(LocalizationManager.Strings.NativeMinimalPairs_NoPairsToStart);
            return;
        }

        // Pair ids are text ("mp:<learner>:<word>:<word>"), so each one is escaped, as the original did.
        var mode = this.IsFocus ? "Focus" : "Mixed";
        var pairIds = this.IsFocus
            ? Uri.EscapeDataString(this.SelectedPairId!)
            : String.Join(",", this.Pairs.Select(p => Uri.EscapeDataString(p.Id)));
        var trials = this.IsFocus ? 10 : 20;

        await navigator.NavigateToMinimalPairSession(id: "0", pairIds: pairIds, mode: mode, trials: trials);
    }

    [RelayCommand]
    async Task Delete(MinimalPairItem item)
    {
        var message = LocalizationManager.Strings.NativeMinimalPairs_DeleteMessageFormat(item.WordA, item.WordB);
        var confirmed = await dialogs.Confirm(LocalizationManager.Strings.MinimalPairs_ConfirmDelete, message, LocalizationManager.Strings.Common_Delete, LocalizationManager.Strings.Common_Cancel);
        if (!confirmed)
            return;

        try
        {
            var success = await pairRepo.DeletePairAsync(this.ActiveOwner, item.Id);
            if (success)
            {
                await this.LoadPairs();
                await toaster.SuccessAsync(LocalizationManager.Strings.NativeMinimalPairs_Deleted);
            }
            else
            {
                logger.LogWarning("Minimal pair delete was refused (absent owner or pair not owned).");
                await toaster.DangerAsync(LocalizationManager.Strings.NativeMinimalPairs_DeleteFailed);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to delete pair");
            await toaster.DangerAsync(LocalizationManager.Strings.NativeMinimalPairs_DeleteFailed);
        }
    }

    [RelayCommand]
    Task CreatePair() => navigator.NavigateToMinimalPairCreate();
}
