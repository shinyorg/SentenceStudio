using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Services.Progress;
using SentenceStudio.Services.Timer;
using SentenceStudio.Settings;
using Shiny;
using Shiny.Maui.Controls;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Activities.Language;

/// <summary>A graded description, as the original's result card shows it.</summary>
public record SceneResult(Sentence Sentence)
{
    public string Answer => this.Sentence.Answer ?? "";
    public string AccuracyText => $"{(int)this.Sentence.Accuracy}%";
    public PillType AccuracyType => this.Sentence.Accuracy >= 80 ? PillType.Success : this.Sentence.Accuracy >= 50 ? PillType.Warning : PillType.Critical;
    public string? AccuracyExplanation => this.Sentence.AccuracyExplanation;
    public bool HasAccuracyExplanation => !String.IsNullOrEmpty(this.Sentence.AccuracyExplanation);
    public string? RecommendedSentence => this.Sentence.RecommendedSentence;
    public bool HasRecommendedSentence => !String.IsNullOrEmpty(this.Sentence.RecommendedSentence);
    public string FluencyText => $"{LocalizationManager.Strings.Writing_Fluency}: {(int)this.Sentence.Fluency}%";
    public bool HasFluency => this.Sentence.Fluency > 0;
    public string? FluencyExplanation => this.Sentence.FluencyExplanation;
    public bool HasFluencyExplanation => !String.IsNullOrEmpty(this.Sentence.FluencyExplanation);
    public string? GrammarNotes => this.Sentence.GrammarNotes;
    public bool HasGrammarNotes => !String.IsNullOrEmpty(this.Sentence.GrammarNotes);
}

/// <summary>
/// A gallery tile: the image, what to load it from (a device photo's file path), whether it is the scene on screen
/// and whether it is ticked for deletion.
/// </summary>
public partial class SceneGalleryItem(SceneImage image, string source, bool isCurrent) : ObservableObject
{
    public SceneImage Image { get; } = image;
    public string Url { get; } = source;
    public bool IsCurrent { get; } = isCurrent;
    [ObservableProperty] public partial bool IsChecked { get; set; }
}

/// <summary>
/// The original Scene page (Describe a Scene): a picture, the learner writes what they see, the AI grades each
/// description. A gallery sheet picks, adds (by URL, or a photo from the library or camera) and deletes the
/// learner's scene images.
/// </summary>
[ShellMap<ScenePage>("Scene")]
public partial class SceneViewModel(
    SceneImageService sceneService,
    TeacherService teacherService,
    IAiService aiService,
    IFileSystemService fileSystem,
    ISettingsService settings,
    UserProfileRepository profileRepo,
    UserActivityRepository activityRepo,
    LearningResourceRepository resourceRepo,
    VocabularyProgressService progressService,
    ProgressCacheService cacheService,
    IActivityTimerService activityTimer,
    IPreferencesService preferences,
    INavigator navigator,
    IToaster toaster,
    ILogger<SceneViewModel> logger
) : ObservableObject, IPageLifecycleAware, IQueryAttributable, IDisposable
{
    static string T(string key) => LocalizationManager.Instance[key];

    [ShellProperty(required: false)] public bool FromPlan { get; set; }
    [ShellProperty(required: false)] public int? TargetMinutes { get; set; }
    [ShellProperty(required: false)] public string? PlanItemId { get; set; }
    [ShellProperty(required: false)] public string? ResourceId { get; set; }
    [ShellProperty(required: false)] public string? SkillId { get; set; }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        // string routes ("Scene?resourceId=...&fromPlan=true") use the original's lowercase names
        this.FromPlan = QueryArgs.Bool(query, nameof(this.FromPlan)) ?? this.FromPlan;
        this.TargetMinutes = QueryArgs.Int(query, nameof(this.TargetMinutes)) ?? this.TargetMinutes;
        this.PlanItemId = QueryArgs.Text(query, nameof(this.PlanItemId)) ?? this.PlanItemId;
        this.ResourceId = QueryArgs.Text(query, nameof(this.ResourceId)) ?? this.ResourceId;
        this.SkillId = QueryArgs.Text(query, nameof(this.SkillId)) ?? this.SkillId;
    }

    /// <summary>Loading, Content, NoScene or AiNotConfigured.</summary>
    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial bool ShowTimer { get; set; }
    [ObservableProperty] public partial int TimerMinutes { get; set; } = 10;
    [ObservableProperty] public partial string ImageUrl { get; set; } = "";
    [ObservableProperty] public partial string UserInput { get; set; } = "";
    [ObservableProperty] public partial bool IsGrading { get; set; }
    [ObservableProperty] public partial bool IsDescribing { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoResults))]
    public partial int ResultCount { get; set; }
    public ObservableCollection<SceneResult> Results { get; } = [];
    public bool HasNoResults => this.ResultCount == 0;

    // gallery
    [ObservableProperty] public partial bool IsGalleryOpen { get; set; }
    [ObservableProperty] public partial bool IsLoadingGallery { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeleteText))]
    public partial bool IsSelecting { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeleteText), nameof(CanDelete))]
    public partial int CheckedCount { get; set; }
    [ObservableProperty] public partial string NewImageUrl { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGalleryEmpty))]
    public partial int GalleryCount { get; set; }
    public ObservableCollection<SceneGalleryItem> GalleryImages { get; } = [];

    // photos: the MediaPickerButton hands each pick over here, then it is stored and the picker emptied again
    public ObservableCollection<Shiny.Maui.Controls.Media.MediaPickerItem> PickedPhotos { get; } = [];
    public bool CanPickPhotos => ScenePhotos.CanPick;
    public bool CannotPickPhotos => !ScenePhotos.CanPick;
    public bool CanCapturePhoto => ScenePhotos.CanCapture;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotSavingPhoto))]
    public partial bool IsSavingPhoto { get; set; }
    public bool IsNotSavingPhoto => !this.IsSavingPhoto;
    public bool IsGalleryEmpty => this.GalleryCount == 0 && !this.IsLoadingGallery;
    public string DeleteText => LocalizationManager.Strings.Scene_DeleteFormat(this.CheckedCount);
    public bool CanDelete => this.CheckedCount > 0;

    ActivityTimerLease? timerLease;
    string owner = "";
    string targetLanguage = "Korean";
    string nativeLanguage = "English";
    string sceneDescription = "";
    SceneImage? currentScene;
    List<VocabularyWord> userVocabulary = [];
    long generation;
    bool leaving;
    bool started;

    public async void OnAppearing()
    {
        if (this.started)
            return;
        this.started = true;

        this.timerLease = activityTimer.StartSession("SceneDescription", this.PlanItemId, this.ResourceId, this.SkillId);
        this.ShowTimer = this.FromPlan;
        this.TimerMinutes = this.TargetMinutes ?? 10;

        await settings.EnsureLoaded();
        if (!settings.Current.HasAi)
        {
            this.State = "AiNotConfigured";
            return;
        }

        this.owner = preferences.Get("active_profile_id", String.Empty);
        if (String.IsNullOrWhiteSpace(this.owner))
        {
            this.State = "NoScene";
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
            return;
        }

        try
        {
            var profile = await profileRepo.GetByIdAsync(this.owner);
            this.targetLanguage = profile?.TargetLanguage ?? "Korean";
            this.nativeLanguage = profile?.NativeLanguage ?? "English";
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Describe a Scene could not read the learner's languages; using the defaults.");
        }

        try
        {
            // only the owner's words (those in the owner's resources) can be scored
            this.userVocabulary = await resourceRepo.GetAllVocabularyWordsWithResourcesAsync(this.owner) ?? [];
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Describe a Scene could not load vocabulary; grades will not score words.");
            this.userVocabulary = [];
        }

        await this.LoadNewScene();
    }

    public void OnDisappearing() { }

    [RelayCommand]
    async Task LoadNewScene()
    {
        if (!this.OwnerStillActive())
        {
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
            return;
        }

        if (String.IsNullOrEmpty(this.ImageUrl))
            this.State = "Loading";
        try
        {
            var scene = await sceneService.GetRandomAsync();
            if (scene is null)
                _ = toaster.WarningAsync(LocalizationManager.Strings.NativeScene_NoImagesFound);
            else
                this.ShowScene(scene, false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load scene");
            _ = toaster.DangerAsync(LocalizationManager.Strings.NativeScene_LoadFailed);
        }
        finally
        {
            this.State = String.IsNullOrEmpty(this.ImageUrl) ? "NoScene" : "Content";
        }
    }

    void ShowScene(SceneImage scene, bool clearResults)
    {
        // a grade in flight belongs to the scene it was written for
        this.generation++;
        this.currentScene = scene;
        this.ImageUrl = this.SourceOf(scene.Url);
        this.sceneDescription = scene.Description ?? "";
        if (clearResults)
        {
            this.Results.Clear();
            this.ResultCount = 0;
        }
        this.State = String.IsNullOrEmpty(this.ImageUrl) ? "NoScene" : "Content";
    }

    /// <summary>
    /// The grade compares the learner's text with the AI's description of the picture. An image added by URL (or a
    /// photo whose description failed when it was added) has none yet: it is described once (the DescribeThisImage prompt) and the description kept with the image.
    /// </summary>
    async Task<string> EnsureSceneDescription()
    {
        var scene = this.currentScene;
        if (!String.IsNullOrWhiteSpace(this.sceneDescription) || scene is null || String.IsNullOrWhiteSpace(scene.Url))
            return this.sceneDescription;

        this.IsDescribing = true;
        try
        {
            // a photo described in the background after it was added has its description stored already
            var stored = await sceneService.GetAsync(scene.Url);
            var description = String.IsNullOrWhiteSpace(stored?.Description)
                ? await this.Describe(scene)
                : stored.Description;
            if (!String.IsNullOrWhiteSpace(description) && ReferenceEquals(scene, this.currentScene))
                this.sceneDescription = description;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Describe a Scene could not describe the image; grading without a description.");
        }
        finally
        {
            this.IsDescribing = false;
        }
        return this.sceneDescription;
    }

    /// <summary>The DescribeThisImage prompt over the picture; a description is kept with the image.</summary>
    async Task<string> Describe(SceneImage scene)
    {
        using var stream = await fileSystem.OpenAppPackageFileAsync("DescribeThisImage.scriban-txt");
        using var reader = new StreamReader(stream);
        var prompt = await reader.ReadToEndAsync();
        var description = await aiService.SendImage(this.SourceOf(scene.Url), prompt);
        if (!String.IsNullOrWhiteSpace(description))
        {
            scene.Description = description;
            await sceneService.SaveAsync(scene);
        }
        return description;
    }

    /// <summary>What the image is loaded from: a device photo's file, otherwise its URL.</summary>
    string SourceOf(string? url) => ScenePhotos.Resolve(url, fileSystem.AppDataDirectory, this.owner);

    [RelayCommand]
    async Task SubmitDescription()
    {
        if (String.IsNullOrWhiteSpace(this.UserInput) || this.IsGrading)
            return;

        var gradeOwner = this.owner;
        if (!this.OwnerStillActive())
        {
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
            return;
        }

        var input = this.UserInput.Trim();
        var gradeGeneration = this.generation;
        this.UserInput = "";
        this.IsGrading = true;
        try
        {
            GradeResponse grade;
            try
            {
                var scene = await this.EnsureSceneDescription();
                grade = await teacherService.GradeDescription(input, scene, this.targetLanguage, this.nativeLanguage);
            }
            catch (AiNotConfiguredException)
            {
                this.State = "AiNotConfigured";
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error grading description");
                if (!this.IsSuperseded(gradeGeneration, gradeOwner))
                    _ = toaster.DangerAsync(LocalizationManager.Strings.NativeScene_GradeFailed);
                return;
            }

            // leaving, another scene or a profile change while grading: the late grade is dropped
            if (this.IsSuperseded(gradeGeneration, gradeOwner))
                return;

            this.Results.Insert(0, new SceneResult(new Sentence
            {
                Answer = input,
                Accuracy = grade.Accuracy,
                AccuracyExplanation = grade.AccuracyExplanation,
                Fluency = grade.Fluency,
                FluencyExplanation = grade.FluencyExplanation,
                RecommendedSentence = grade.GrammarNotes?.RecommendedTranslation ?? grade.RecommendedTranslation,
                GrammarNotes = grade.GrammarNotes?.Explanation
            }));
            this.ResultCount = this.Results.Count;

            var saveFailed = false;
            var saved = await activityRepo.SaveAsync(new UserActivity
            {
                Activity = Activity.SceneDescription.ToString(),
                Input = input,
                Accuracy = grade.Accuracy,
                Fluency = grade.Fluency,
                UserProfileId = gradeOwner,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            if (saved < 0)
            {
                logger.LogError("Describe a Scene could not save its UserActivity row.");
                saveFailed = true;
            }

            if (this.userVocabulary.Count > 0 && this.OwnerStillActive())
            {
                try
                {
                    await progressService.ExtractAndScoreVocabularyAsync(
                        grade.VocabularyAnalysis, this.userVocabulary, gradeOwner,
                        activity: "SceneDescription", difficultyWeight: 1.5f);
                    cacheService.InvalidateVocabSummary();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Describe a Scene could not score vocabulary for a grade.");
                    saveFailed = true;
                }
            }

            var labelKey = grade.Accuracy >= 80 ? "NativeScene_GradeExcellent"
                : grade.Accuracy >= 50 ? "NativeScene_GradeGood"
                : "NativeScene_GradeKeepPracticing";
            _ = toaster.SuccessAsync(String.Format(T(labelKey), (int)grade.Accuracy));
            if (saveFailed)
                _ = toaster.DangerAsync(LocalizationManager.Strings.NativeCommon_SaveFailed);
        }
        finally
        {
            this.IsGrading = false;
        }
    }

    bool OwnerStillActive()
        => !String.IsNullOrWhiteSpace(this.owner) && this.owner == preferences.Get("active_profile_id", String.Empty);

    bool IsSuperseded(long gradeGeneration, string gradeOwner)
        => this.leaving || gradeGeneration != this.generation || gradeOwner != this.owner || !this.OwnerStillActive();

    // ─── gallery ───

    [RelayCommand]
    async Task OpenGallery()
    {
        this.IsGalleryOpen = true;
        this.IsSelecting = false;
        await this.ReloadGallery();
    }

    async Task ReloadGallery()
    {
        this.IsLoadingGallery = true;
        try
        {
            var images = await sceneService.ListAsync() ?? [];
            this.GalleryImages.Clear();
            foreach (var image in images)
                this.GalleryImages.Add(new SceneGalleryItem(image, this.SourceOf(image.Url), image.Url == this.currentScene?.Url));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load gallery images");
            _ = toaster.DangerAsync(LocalizationManager.Strings.NativeScene_GalleryLoadFailed);
        }
        finally
        {
            this.IsLoadingGallery = false;
            this.GalleryCount = this.GalleryImages.Count;
            this.CheckedCount = 0;
        }
    }

    [RelayCommand]
    void CloseGallery()
    {
        this.IsGalleryOpen = false;
        this.IsSelecting = false;
        this.NewImageUrl = "";
    }

    [RelayCommand]
    void ToggleSelectMode()
    {
        this.IsSelecting = !this.IsSelecting;
        if (!this.IsSelecting)
        {
            foreach (var item in this.GalleryImages)
                item.IsChecked = false;
            this.CheckedCount = 0;
        }
    }

    [RelayCommand]
    void GalleryItemTapped(SceneGalleryItem item)
    {
        if (this.IsSelecting)
        {
            item.IsChecked = !item.IsChecked;
            this.CheckedCount = this.GalleryImages.Count(x => x.IsChecked);
        }
        else
        {
            this.ShowScene(item.Image, true);
            this.CloseGallery();
        }
    }

    [RelayCommand]
    async Task AddImage()
    {
        if (String.IsNullOrWhiteSpace(this.NewImageUrl))
            return;

        var url = this.NewImageUrl.Trim();
        this.NewImageUrl = "";
        try
        {
            var image = new SceneImage { Url = url };
            var saved = await sceneService.SaveAsync(image);
            if (saved < 0)
            {
                _ = toaster.DangerAsync(LocalizationManager.Strings.NativeScene_ImageSaveFailed);
                return;
            }
            await this.ReloadGallery();
            _ = toaster.SuccessAsync(LocalizationManager.Strings.NativeScene_ImageAdded);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to add image");
            _ = toaster.DangerAsync(LocalizationManager.Strings.NativeScene_ImageSaveFailed);
        }
    }

    /// <summary>
    /// The MediaPickerButton added a photo (already downscaled and re-encoded): store it under the app data folder,
    /// save it as a scene image and describe it in the background, the way a URL image is described.
    /// </summary>
    [RelayCommand]
    async Task PhotoPicked()
    {
        var photo = this.PickedPhotos.LastOrDefault();
        if (photo is null || this.IsSavingPhoto)
            return;

        // let the picker finish its own collection-changed work before the collection is emptied under it
        await Task.Yield();
        this.PickedPhotos.Clear();

        if (!this.OwnerStillActive())
        {
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
            return;
        }

        this.IsSavingPhoto = true;
        string? url = null;
        try
        {
            url = await ScenePhotos.SaveAsync(photo.Data, photo.ContentType, fileSystem.AppDataDirectory, this.owner);
            var image = new SceneImage { Url = url };
            if (await sceneService.SaveAsync(image) < 0)
            {
                ScenePhotos.Delete(url, fileSystem.AppDataDirectory, this.owner);
                _ = toaster.DangerAsync(LocalizationManager.Strings.NativeScene_ImageSaveFailed);
                return;
            }

            await this.ReloadGallery();
            _ = toaster.SuccessAsync(LocalizationManager.Strings.NativeScene_ImageAdded);
            _ = this.DescribeInBackground(image);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to add a photo");
            ScenePhotos.Delete(url, fileSystem.AppDataDirectory, this.owner);
            _ = toaster.DangerAsync(LocalizationManager.Strings.NativeScene_PhotoFailed);
        }
        finally
        {
            this.IsSavingPhoto = false;
        }
    }

    // a photo is described as soon as it is added; if that fails (no AI, offline) grading describes it later
    async Task DescribeInBackground(SceneImage image)
    {
        try
        {
            await this.Describe(image);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "A new scene photo could not be described yet; it will be at grading time.");
        }
    }

    [RelayCommand]
    async Task DeleteSelectedImages()
    {
        var toDelete = this.GalleryImages.Where(x => x.IsChecked).Select(x => x.Image).ToList();
        if (toDelete.Count == 0)
            return;

        try
        {
            foreach (var image in toDelete)
            {
                if (await sceneService.DeleteAsync(image) > 0)
                    ScenePhotos.Delete(image.Url, fileSystem.AppDataDirectory, this.owner);
            }

            this.IsSelecting = false;
            await this.ReloadGallery();

            // the scene on screen was deleted: clear it
            if (toDelete.Any(x => x.Url == this.currentScene?.Url))
            {
                this.generation++;
                this.currentScene = null;
                this.ImageUrl = "";
                this.sceneDescription = "";
                this.State = "NoScene";
            }
            _ = toaster.SuccessAsync(LocalizationManager.Strings.NativeScene_DeletedFormat(toDelete.Count));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to delete images");
            _ = toaster.DangerAsync(LocalizationManager.Strings.NativeScene_DeleteFailed);
        }
    }

    [RelayCommand]
    async Task GoBack()
    {
        this.Leave();
        await navigator.GoBack();
    }

    void Leave()
    {
        this.leaving = true;
        this.generation++;
        activityTimer.PauseAndStopOwnedSession(this.timerLease);
        this.timerLease = null;
    }

    public void Dispose() => this.Leave();
}
