using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Settings;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Profile;

/// <summary>A display language choice: the stored value ("English") and its localized name.</summary>
public sealed record DisplayLanguageOption(string Value, string ResourceKey)
{
    public override string ToString() => LocalizationManager.Instance.GetString(this.ResourceKey);
}

/// <summary>
/// The original Profile page: name, email, languages and learning preferences of the one local learner.
/// Change password and delete account are gone with the account.
/// </summary>
[ShellMap<ProfilePage>("Profile")]
public partial class ProfileViewModel(
    UserProfileRepository profileRepo,
    IAppState appState,
    ISettingsService settings,
    IToaster toaster,
    ILogger<ProfileViewModel> logger
) : ObservableObject, IPageLifecycleAware
{
    public IReadOnlyList<string> Languages => LearnerProfileOptions.Languages;
    public IReadOnlyList<int> SessionOptions => LearnerProfileOptions.SessionMinutes;
    public IReadOnlyList<string> CefrLevels => LearnerProfileOptions.CefrLevels;
    public IReadOnlyList<DisplayLanguageOption> DisplayLanguages { get; } =
    [
        new("English", "Profile_DisplayLanguage_English"),
        new("Korean", "Profile_DisplayLanguage_Korean")
    ];

    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string Email { get; set; } = "";
    [ObservableProperty] public partial string NativeLanguage { get; set; } = "English";
    [ObservableProperty] public partial string TargetLanguage { get; set; } = "Korean";
    [ObservableProperty] public partial DisplayLanguageOption? DisplayLanguage { get; set; }
    [ObservableProperty] public partial object? PreferredSessionMinutes { get; set; } = 15;
    [ObservableProperty] public partial object? TargetCefrLevel { get; set; } = "A2";

    public async void OnAppearing() => await this.LoadProfile();

    public void OnDisappearing() { }

    async Task LoadProfile()
    {
        this.State = "Loading";
        try
        {
            var profile = await profileRepo.GetAsync();
            if (profile is null)
            {
                logger.LogWarning("LoadProfile: no active profile found");
            }
            else
            {
                this.Name = profile.Name ?? "";
                this.Email = profile.Email ?? "";
                // a stored value outside the lists (an older language name) is offered too, so saving keeps it
                this.NativeLanguage = profile.NativeLanguage ?? "English";
                this.TargetLanguage = profile.TargetLanguage ?? "Korean";
                this.DisplayLanguage = this.DisplayLanguages.FirstOrDefault(x => x.Value == profile.DisplayLanguage) ?? this.DisplayLanguages[0];
                this.PreferredSessionMinutes = profile.PreferredSessionMinutes > 0 ? profile.PreferredSessionMinutes : 15;
                this.TargetCefrLevel = profile.TargetCEFRLevel ?? "A2";
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "LoadProfile failed");
            await toaster.DangerAsync(LocalizationManager.Strings.Profile_LoadFailed);
        }
        finally
        {
            this.State = "Content";
        }
    }

    [RelayCommand]
    async Task SaveProfile()
    {
        var loc = LocalizationManager.Strings;
        try
        {
            var profile = await profileRepo.GetAsync() ?? new UserProfile();
            profile.Name = this.Name.Trim();
            profile.Email = this.Email.Trim();
            profile.NativeLanguage = this.NativeLanguage;
            profile.TargetLanguage = this.TargetLanguage;
            profile.DisplayLanguage = this.DisplayLanguage?.Value ?? "English";
            profile.PreferredSessionMinutes = this.PreferredSessionMinutes is int minutes ? minutes : 15;
            profile.TargetCEFRLevel = this.TargetCefrLevel as string ?? "A2";

            await profileRepo.SaveAsync(profile);
            appState.CurrentUserProfile = profile;

            // the display language applies app-wide now, and from the app settings on the next start
            var culture = profile.DisplayCulture;
            LocalizationManager.Instance.SetCulture(new CultureInfo(culture));
            var current = settings.Current;
            current.DisplayLanguage = culture;
            await settings.Save(current);

            await toaster.SuccessAsync(loc.Profile_Saved);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save profile");
            await toaster.DangerAsync(loc.Profile_SaveFailedFormat(ex.Message));
        }
    }
}
