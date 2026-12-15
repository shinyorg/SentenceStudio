using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Skills;

/// <summary>The original SkillAdd page: a title and a description for a new skill profile.</summary>
[ShellMap<SkillAddPage>("SkillAdd")]
public partial class SkillAddViewModel(
    SkillProfileRepository skillRepo,
    INavigator navigator,
    IToaster toaster
) : ObservableObject
{

    [ObservableProperty] public partial string SkillTitle { get; set; } = "";
    [ObservableProperty] public partial string Description { get; set; } = "";

    bool isSaving;

    [RelayCommand]
    async Task Save()
    {
        if (this.isSaving)
            return;

        if (String.IsNullOrWhiteSpace(this.SkillTitle))
        {
            await toaster.DangerAsync(LocalizationManager.Strings.SkillAdd_TitleRequired);
            return;
        }

        this.isSaving = true;
        try
        {
            var profile = new SkillProfile
            {
                Title = this.SkillTitle,
                Description = this.Description
            };
            await skillRepo.SaveAsync(profile);
            await toaster.SuccessAsync(LocalizationManager.Strings.SkillAdd_SavedSuccess);
            await navigator.GoBack();
        }
        catch (Exception ex)
        {
            await toaster.DangerAsync(LocalizationManager.Strings.SkillAdd_SaveFailedFormat(ex.Message));
        }
        finally
        {
            this.isSaving = false;
        }
    }
}
