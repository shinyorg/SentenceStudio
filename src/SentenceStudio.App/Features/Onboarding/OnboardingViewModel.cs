using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Features.Profile;
using SentenceStudio.Fonts;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Onboarding;

/// <summary>A row of the "creating your starter content" checklist.</summary>
public partial class OnboardingTask(string resourceKey) : ObservableObject
{
    public string Text => LocalizationManager.Instance.GetString(resourceKey);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Glyph), nameof(GlyphColor))]
    public partial bool IsDone { get; set; }

    [ObservableProperty] public partial bool IsRunning { get; set; }

    public string Glyph => this.IsDone ? MaterialSymbolsFont.Check_circle : MaterialSymbolsFont.Radio_button_unchecked;
    public Color GlyphColor => this.IsDone
        ? Shared.Plan.PlanActivityPresentation.ThemeColor("Success")
        : Shared.Plan.PlanActivityPresentation.ThemeColor("TextTertiary");
}

/// <summary>
/// The original Onboarding page as a Shiny Wizard: welcome, native language, target language, name (with suggested
/// names), learning preferences, then starter content or skip. It updates the local profile that
/// <see cref="LocalProfileBootstrapper"/> made and marks onboarding done.
/// </summary>
[ShellMap<OnboardingPage>("Onboarding")]
public partial class OnboardingViewModel(
    UserProfileRepository profileRepo,
    LearningResourceRepository resourceRepo,
    SkillProfileRepository skillRepo,
    NameGenerationService nameGen,
    LocalProfileBootstrapper bootstrapper,
    IAppState appState,
    INavigator navigator,
    IToaster toaster,
    ILogger<OnboardingViewModel> logger
) : ObservableObject, IPageLifecycleAware
{
    public const string StepWelcome = "Welcome";
    public const string StepNative = "Native";
    public const string StepTarget = "Target";
    public const string StepName = "Name";
    public const string StepPreferences = "Preferences";
    public const string StepFinish = "Finish";

    bool loaded;
    bool finished;
    bool profileSaved;

    public IReadOnlyList<string> Languages => LearnerProfileOptions.Languages;
    public IReadOnlyList<string> TargetLanguages => LearnerProfileOptions.TargetLanguages;
    public IReadOnlyList<int> SessionOptions => LearnerProfileOptions.SessionMinutes;
    public IReadOnlyList<string> CefrLevels => LearnerProfileOptions.CefrLevels;
    public ObservableCollection<string> SuggestedNames { get; } = [];

    public IReadOnlyList<OnboardingTask> ContentTasks { get; } =
    [
        new("Onboarding_SavingProfile"),
        new("Onboarding_GeneratingVocab"),
        new("Onboarding_CreatingSkillProfile")
    ];

    [ObservableProperty] public partial string CurrentStep { get; set; } = StepWelcome;
    [ObservableProperty] public partial object? NativeLanguage { get; set; } = "English";
    [ObservableProperty] public partial object? TargetLanguage { get; set; } = "Korean";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasName))]
    public partial string Name { get; set; } = "";

    [ObservableProperty] public partial object? PreferredSessionMinutes { get; set; } = 15;
    [ObservableProperty] public partial object? TargetCefrLevel { get; set; } = "A2";
    [ObservableProperty] public partial bool IsLoadingNames { get; set; }
    [ObservableProperty] public partial bool HasSuggestedNames { get; set; }
    [ObservableProperty] public partial bool IsCreatingContent { get; set; }

    public bool HasName => !String.IsNullOrWhiteSpace(this.Name);
    public bool IsNotCreatingContent => !this.IsCreatingContent;

    partial void OnIsCreatingContentChanged(bool value) => this.OnPropertyChanged(nameof(IsNotCreatingContent));

    public async void OnAppearing()
    {
        if (this.loaded)
            return;

        this.loaded = true;
        try
        {
            // the profile LocalProfileBootstrapper made (or one already set up) fills the defaults
            var existing = await profileRepo.GetAsync();
            if (existing is not null)
            {
                this.Name = existing.Name ?? "";
                if (!String.IsNullOrEmpty(existing.NativeLanguage))
                    this.NativeLanguage = existing.NativeLanguage;
                if (!String.IsNullOrEmpty(existing.TargetLanguage))
                    this.TargetLanguage = existing.TargetLanguage;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not load existing profile for onboarding");
        }
    }

    public void OnDisappearing() { }

    // a language tap moves on, as the original's language buttons did
    partial void OnNativeLanguageChanged(object? value)
    {
        if (value is not null && this.CurrentStep == StepNative)
            this.CurrentStep = StepTarget;
    }

    partial void OnTargetLanguageChanged(object? value)
    {
        if (value is not null && this.CurrentStep == StepTarget)
            this.CurrentStep = StepName;
    }

    partial void OnCurrentStepChanged(string? oldValue, string newValue)
    {
        // the names are suggested in the language being learned, so they are asked for after it is chosen
        if (oldValue == StepTarget && newValue == StepName)
            _ = this.LoadSuggestedNames();
    }

    async Task LoadSuggestedNames()
    {
        this.IsLoadingNames = true;
        try
        {
            var names = await nameGen.GenerateNamesAsync(this.TargetLanguage as string ?? "Korean");
            this.SuggestedNames.Clear();
            foreach (var n in names ?? [])
                this.SuggestedNames.Add(n);
        }
        catch (Exception ex)
        {
            // no AI key yet is normal on a first start: the learner types a name
            logger.LogWarning(ex, "Failed to generate names");
        }
        finally
        {
            this.HasSuggestedNames = this.SuggestedNames.Count > 0;
            this.IsLoadingNames = false;
        }
    }

    [RelayCommand]
    void PickName(object? name)
    {
        if (name is string s)
            this.Name = s;
    }

    [RelayCommand]
    async Task CreateStarterContent()
    {
        this.IsCreatingContent = true;
        foreach (var task in this.ContentTasks)
        {
            task.IsDone = false;
            task.IsRunning = false;
        }

        try
        {
            this.ContentTasks[0].IsRunning = true;
            await this.SaveProfile();
            this.Complete(0);

            var target = this.TargetLanguage as string ?? "Korean";
            await resourceRepo.GetStarterVocabulary(this.NativeLanguage as string ?? "English", target);
            this.Complete(1);

            var skill = new SkillProfile
            {
                Title = $"Beginner {target}",
                Language = target
            };
            await skillRepo.SaveAsync(skill);
            this.Complete(2);

            // a moment to see the last tick
            await Task.Delay(500);
            await this.FinishOnboarding();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to create starter content");
            await toaster.DangerAsync(ex is AiNotConfiguredException
                ? ex.Message
                : "Failed to create content. You can set it up later.");
            await this.FinishOnboarding();
        }
        finally
        {
            this.IsCreatingContent = false;
        }
    }

    void Complete(int index)
    {
        this.ContentTasks[index].IsRunning = false;
        this.ContentTasks[index].IsDone = true;
        if (index + 1 < this.ContentTasks.Count)
            this.ContentTasks[index + 1].IsRunning = true;
    }

    async Task SaveProfile()
    {
        // LocalProfileBootstrapper always made one; GetOrCreateDefaultAsync covers a store that lost it
        var profile = await profileRepo.GetAsync() ?? await profileRepo.GetOrCreateDefaultAsync();
        profile.Name = this.Name.Trim();
        profile.NativeLanguage = this.NativeLanguage as string ?? "English";
        profile.TargetLanguage = this.TargetLanguage as string ?? "Korean";
        profile.DisplayLanguage = "English";
        profile.PreferredSessionMinutes = this.PreferredSessionMinutes is int minutes ? minutes : 15;
        profile.TargetCEFRLevel = this.TargetCefrLevel as string ?? "A2";
        await profileRepo.SaveAsync(profile);
        appState.CurrentUserProfile = profile;
        this.profileSaved = true;
    }

    /// <summary>The wizard's Finish (on the last step it reads "Skip setup"), and the end of Create starter.</summary>
    [RelayCommand]
    async Task FinishOnboarding()
    {
        if (this.finished)
            return;

        this.finished = true;
        try
        {
            // Skip setup still keeps what the learner chose
            if (!this.profileSaved)
                await this.SaveProfile();

            bootstrapper.MarkOnboarded();
            await navigator.NavigateTo("//Dashboard");
        }
        catch (Exception ex)
        {
            this.finished = false;
            logger.LogError(ex, "Failed to finish onboarding");
            await toaster.DangerAsync(ex.Message);
        }
    }
}
