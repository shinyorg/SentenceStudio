using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Skills;

/// <summary>The original Skills page: the learner's skill profiles as cards.</summary>
[ShellMap<SkillsPage>("Skills")]
public partial class SkillsViewModel(
    SkillProfileRepository skillRepo,
    INavigator navigator,
    IToaster toaster
) : ObservableObject, IPageLifecycleAware
{
    public ObservableCollection<SkillProfile> Profiles { get; } = [];

    [ObservableProperty] public partial string State { get; set; } = "Loading";

    public async void OnAppearing()
    {
        try
        {
            var profiles = await skillRepo.ListAsync();
            this.Profiles.Clear();
            foreach (var p in profiles)
                this.Profiles.Add(p);
        }
        catch (Exception ex)
        {
            await toaster.DangerAsync($"Failed to load skill profiles: {ex.Message}");
        }
        this.State = this.Profiles.Count == 0 ? "Empty" : "Content";
    }

    public void OnDisappearing() { }

    [RelayCommand]
    Task Add() => navigator.NavigateTo("SkillAdd");

    [RelayCommand]
    Task Edit(SkillProfile profile) => navigator.NavigateTo<SkillEditViewModel>(x => x.SkillId = profile.Id);
}
