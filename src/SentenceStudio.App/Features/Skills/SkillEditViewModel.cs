using SentenceStudio.Features.Activities.Language;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Skills;

/// <summary>The original SkillEdit page: edit or delete one skill profile.</summary>
[ShellMap<SkillEditPage>("SkillEdit")]
public partial class SkillEditViewModel(
    SkillProfileRepository skillRepo,
    INavigator navigator,
    IDialogs dialogs,
    IToaster toaster
) : ObservableObject, IPageLifecycleAware, IQueryAttributable
{

    [ShellProperty]
    public string SkillId { get; set; } = "";

    // a string route's query ("SkillEdit?SkillId=...") does not reach [ShellProperty] on its own
    public void ApplyQueryAttributes(IDictionary<string, object> query)
        => this.SkillId = QueryArgs.Text(query, nameof(this.SkillId)) ?? this.SkillId;

    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial string SkillTitle { get; set; } = "";
    [ObservableProperty] public partial string Description { get; set; } = "";
    [ObservableProperty] public partial string Created { get; set; } = "";
    [ObservableProperty] public partial string Updated { get; set; } = "";

    SkillProfile? profile;
    bool busy;

    public async void OnAppearing()
    {
        if (this.profile is not null)
            return;

        try
        {
            this.profile = await skillRepo.GetSkillProfileAsync(this.SkillId);
            if (this.profile is null)
            {
                this.State = "NotFound";
                await toaster.DangerAsync(LocalizationManager.Strings.SkillEdit_NotFound);
                return;
            }
            this.SkillTitle = this.profile.Title ?? "";
            this.Description = this.profile.Description ?? "";
            this.SetDates();
            this.State = "Content";
        }
        catch (Exception ex)
        {
            this.State = "NotFound";
            await toaster.DangerAsync(LocalizationManager.Strings.SkillEdit_LoadFailedFormat(ex.Message));
        }
    }

    public void OnDisappearing() { }

    void SetDates()
    {
        this.Created = this.profile!.CreatedAt.ToLocalTime().ToString("g");
        this.Updated = this.profile.UpdatedAt.ToLocalTime().ToString("g");
    }

    [RelayCommand]
    Task Back() => navigator.GoBack();

    [RelayCommand]
    async Task Save()
    {
        if (this.profile is null || this.busy)
            return;

        if (String.IsNullOrWhiteSpace(this.SkillTitle))
        {
            await toaster.DangerAsync(LocalizationManager.Strings.SkillAdd_TitleRequired);
            return;
        }

        this.busy = true;
        try
        {
            this.profile.Title = this.SkillTitle;
            this.profile.Description = this.Description;
            var outcome = RepositoryMutationOutcome.From(await skillRepo.SaveAsync(this.profile));
            if (!outcome.Succeeded)
            {
                await toaster.DangerAsync(LocalizationManager.Strings.SkillEdit_SaveFailedFormat(LocalizationManager.Strings.SkillEdit_NotFound));
                return;
            }
            await toaster.SuccessAsync(LocalizationManager.Strings.SkillEdit_SavedSuccess);
            await navigator.GoBack();
        }
        catch (Exception ex)
        {
            await toaster.DangerAsync(LocalizationManager.Strings.SkillEdit_SaveFailedFormat(ex.Message));
        }
        finally
        {
            this.busy = false;
        }
    }

    [RelayCommand]
    async Task Delete()
    {
        if (this.profile is null || this.busy)
            return;

        var confirmed = await dialogs.Confirm(LocalizationManager.Strings.SkillEdit_ConfirmDelete, LocalizationManager.Strings.SkillEdit_DeleteMessage, LocalizationManager.Strings.Common_Delete, LocalizationManager.Strings.Common_Cancel);
        if (!confirmed)
            return;

        this.busy = true;
        try
        {
            var outcome = RepositoryMutationOutcome.From(await skillRepo.DeleteAsync(this.profile));
            if (!outcome.Succeeded)
            {
                await toaster.DangerAsync(LocalizationManager.Strings.SkillEdit_DeleteFailedFormat(LocalizationManager.Strings.SkillEdit_NotFound));
                return;
            }
            await toaster.SuccessAsync(LocalizationManager.Strings.SkillEdit_DeletedSuccess);
            await navigator.GoBack();
        }
        catch (Exception ex)
        {
            await toaster.DangerAsync(LocalizationManager.Strings.SkillEdit_DeleteFailedFormat(ex.Message));
        }
        finally
        {
            this.busy = false;
        }
    }
}
