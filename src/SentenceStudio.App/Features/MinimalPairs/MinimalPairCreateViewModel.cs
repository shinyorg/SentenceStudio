using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Repositories;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.MinimalPairs;

/// <summary>The original MinimalPairCreate page: pick two words and an optional contrast label.</summary>
[ShellMap<MinimalPairCreatePage>("MinimalPairCreate")]
public partial class MinimalPairCreateViewModel(
    LearningResourceRepository vocabRepo,
    MinimalPairRepository pairRepo,
    IPreferencesService preferences,
    INavigator navigator,
    IToaster toaster,
    ILogger<MinimalPairCreateViewModel> logger
) : ObservableObject, IPageLifecycleAware
{

    List<VocabularyWord> availableWords = [];
    bool loaded;

    public ObservableCollection<VocabularyWord> FilteredWordsA { get; } = [];
    public ObservableCollection<VocabularyWord> FilteredWordsB { get; } = [];

    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial string ErrorMessage { get; set; } = "";
    [ObservableProperty] public partial string SearchA { get; set; } = "";
    [ObservableProperty] public partial string SearchB { get; set; } = "";
    [ObservableProperty] public partial string ContrastLabel { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWordA))]
    [NotifyCanExecuteChangedFor(nameof(CreatePairCommand))]
    public partial VocabularyWord? SelectedWordA { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWordB))]
    [NotifyCanExecuteChangedFor(nameof(CreatePairCommand))]
    public partial VocabularyWord? SelectedWordB { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreatePairCommand))]
    public partial bool IsSaving { get; set; }

    public bool HasWordA => this.SelectedWordA != null;
    public bool HasWordB => this.SelectedWordB != null;
    public bool HasError => !String.IsNullOrEmpty(this.ErrorMessage);

    partial void OnErrorMessageChanged(string value) => this.OnPropertyChanged(nameof(this.HasError));
    partial void OnSearchAChanged(string value) => Filter(this.FilteredWordsA, value);
    partial void OnSearchBChanged(string value) => Filter(this.FilteredWordsB, value);

    public async void OnAppearing()
    {
        if (this.loaded)
            return;
        this.loaded = true;
        try
        {
            this.availableWords = await vocabRepo.GetAllVocabularyWordsAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load vocabulary");
            await toaster.DangerAsync(LocalizationManager.Strings.NativeMinimalPairs_VocabularyLoadFailed);
        }
        finally
        {
            Filter(this.FilteredWordsA, this.SearchA);
            Filter(this.FilteredWordsB, this.SearchB);
            this.State = "Content";
        }
    }

    public void OnDisappearing() { }

    void Filter(ObservableCollection<VocabularyWord> target, string search)
    {
        var matches = String.IsNullOrWhiteSpace(search)
            ? this.availableWords
            : this.availableWords.Where(w =>
                w.TargetLanguageTerm?.StartsWith(search, StringComparison.OrdinalIgnoreCase) == true
                || w.NativeLanguageTerm?.Contains(search, StringComparison.OrdinalIgnoreCase) == true);

        target.Clear();
        foreach (var word in matches)
            target.Add(word);
    }

    bool CanCreate() => !this.IsSaving && this.SelectedWordA != null && this.SelectedWordB != null;

    [RelayCommand(CanExecute = nameof(CanCreate))]
    async Task CreatePair()
    {
        this.ErrorMessage = "";
        if (this.SelectedWordA == null || this.SelectedWordB == null)
        {
            this.ErrorMessage = LocalizationManager.Strings.MinimalPair_SelectBothWords;
            return;
        }
        if (this.SelectedWordA.Id == this.SelectedWordB.Id)
        {
            this.ErrorMessage = LocalizationManager.Strings.MinimalPair_SelectDifferent;
            return;
        }

        // The signed-in learner owns the pair; nothing is written without one.
        var owner = preferences.Get("active_profile_id", "");
        if (String.IsNullOrWhiteSpace(owner))
        {
            logger.LogWarning("Minimal pair create refused: no active profile.");
            this.ErrorMessage = LocalizationManager.Strings.Vocabulary_NoActiveProfile;
            return;
        }

        this.IsSaving = true;
        try
        {
            var pair = await pairRepo.CreatePairAsync(
                userId: owner,
                wordAId: this.SelectedWordA.Id,
                wordBId: this.SelectedWordB.Id,
                contrastLabel: String.IsNullOrWhiteSpace(this.ContrastLabel) ? null : this.ContrastLabel.Trim()
            );
            if (pair == null)
            {
                this.ErrorMessage = LocalizationManager.Strings.MinimalPair_FailedToCreate;
                return;
            }

            await toaster.SuccessAsync(LocalizationManager.Strings.MinimalPair_Created);
            await navigator.GoBack();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to create minimal pair");
            this.ErrorMessage = LocalizationManager.Strings.MinimalPair_FailedToCreate;
        }
        finally
        {
            this.IsSaving = false;
        }
    }
}
