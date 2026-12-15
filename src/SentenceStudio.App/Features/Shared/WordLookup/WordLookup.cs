using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Models;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Shared.WordLookup;

/// <summary>
/// The word panel the reading activities share (Reading, VideoWatching): a tapped word's meaning (the resource's own
/// vocabulary first, then a translation lookup that is recorded in the lookup history) and "remember this word", which
/// adds it to the resource. The host page sets <see cref="Configure"/> once its resource is loaded, binds
/// <see cref="InteractiveText"/>'s word commands to <see cref="WordTappedCommand"/> / <see cref="VocabularyWordTappedCommand"/>,
/// and shows <see cref="WordLookupPanel"/> in a FloatingPanel bound to <see cref="IsWordPanelOpen"/>.
/// </summary>
[Transient(AsSelf = true)]
public partial class WordLookup(
    LearningResourceRepository resourceRepo,
    TranslationService translationService,
    VocabularyLookupRepository lookupRepo,
    UserActivityRepository activityRepo,
    IPreferencesService preferences,
    IToaster toaster,
    ILogger<WordLookup> logger
) : ObservableObject
{
    [ObservableProperty] public partial bool IsWordPanelOpen { get; set; }
    [ObservableProperty] public partial string SelectedWord { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveWord), nameof(HasDefinition))]
    public partial string WordDefinition { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveWord), nameof(HasDefinition))]
    public partial bool IsTranslating { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveWord), nameof(HasDefinition))]
    public partial bool TranslationUnavailable { get; set; }
    [ObservableProperty] public partial string UnavailableText { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveWord), nameof(IsInVocabulary))]
    public partial VocabularyWord? SelectedVocabWord { get; set; }
    [ObservableProperty] public partial bool IsSavingWord { get; set; }

    /// <summary>The resource's vocabulary (refreshed after a save; <see cref="VocabularyChanged"/> tells the page).</summary>
    [ObservableProperty] public partial IList<VocabularyWord> VocabularyWords { get; set; } = [];

    public bool IsInVocabulary => this.SelectedVocabWord != null;
    public bool HasDefinition => !this.IsTranslating && !this.TranslationUnavailable && !String.IsNullOrEmpty(this.WordDefinition);
    public bool CanSaveWord => this.HasDefinition && this.SelectedVocabWord == null;

    /// <summary>Raised after a word was saved and the vocabulary reloaded.</summary>
    public event EventHandler<IList<VocabularyWord>>? VocabularyChanged;

    LearningResource? resource;
    string owner = "";
    string activity = Activity.Reading.ToString();
    string lookupActivity = VocabularyLookupActivity.Reading;
    Func<string?>? context;
    long lookupGeneration;
    bool closed;

    /// <summary>
    /// What the lookups belong to: the learner, the resource words are saved to, the activity recorded with them,
    /// and the sentence around the tapped word (for a better translation).
    /// </summary>
    public void Configure(string owner, LearningResource resource, string activity, string lookupActivity, Func<string?>? context)
    {
        this.owner = owner;
        this.resource = resource;
        this.activity = activity;
        this.lookupActivity = lookupActivity;
        this.context = context;
        this.VocabularyWords = resource.Vocabulary ?? [];
    }

    /// <summary>The page is leaving: a lookup still in flight records nothing.</summary>
    public void Close()
    {
        this.closed = true;
        this.lookupGeneration++;
    }

    [RelayCommand]
    async Task WordTapped(string word)
    {
        var clean = word.Trim().TrimEnd('.', ',', '!', '?', ':', ';', '"', '\'');
        var lookup = ++this.lookupGeneration;
        this.SelectedWord = clean;
        this.SelectedVocabWord = null;
        this.WordDefinition = "";
        this.IsTranslating = false;
        this.TranslationUnavailable = false;
        this.IsSavingWord = false;
        this.IsWordPanelOpen = true;

        var local = this.VocabularyWords.FirstOrDefault(x => x.TargetLanguageTerm?.Equals(clean, StringComparison.OrdinalIgnoreCase) == true);
        if (local is not null && !String.IsNullOrEmpty(local.NativeLanguageTerm))
        {
            this.SelectedVocabWord = local;
            this.WordDefinition = local.NativeLanguageTerm;
            return;
        }

        var lookupOwner = this.owner;
        if (!this.OwnerStillActive())
        {
            this.SetUnavailable(LocalizationManager.Strings.Reading_TranslationUnavailable);
            return;
        }

        this.IsTranslating = true;
        LookupTranslation? translation = null;
        var unavailable = LocalizationManager.Strings.Reading_TranslationUnavailable;
        try
        {
            translation = await translationService.TranslateLookupAsync(clean, this.context?.Invoke(), lookupOwner);
        }
        catch (AiNotConfiguredException ex)
        {
            unavailable = ex.Message;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Translation failed for: {Word}", clean);
        }

        // a later tap or close supersedes this lookup
        if (lookup == this.lookupGeneration)
        {
            this.IsTranslating = false;
            if (String.IsNullOrEmpty(translation?.Translation))
                this.SetUnavailable(unavailable);
            else
                this.WordDefinition = translation.Translation;
        }

        if (translation is not null && !this.closed && this.OwnerStillActive() && lookupOwner == this.owner)
        {
            await this.RecordActivity(lookupOwner, $"Dictionary lookup: {clean}");
            await this.RecordLookup(lookupOwner, clean, translation);
        }
    }

    void SetUnavailable(string text)
    {
        this.UnavailableText = text;
        this.TranslationUnavailable = true;
    }

    [RelayCommand]
    void VocabularyWordTapped(VocabularyWord word)
    {
        this.lookupGeneration++;
        this.IsTranslating = false;
        this.TranslationUnavailable = false;
        this.SelectedWord = word.TargetLanguageTerm ?? "";
        this.SelectedVocabWord = word;
        this.WordDefinition = word.NativeLanguageTerm ?? "";
        this.IsSavingWord = false;
        this.IsWordPanelOpen = true;
    }

    [RelayCommand]
    async Task SaveWord()
    {
        if (String.IsNullOrEmpty(this.SelectedWord) || String.IsNullOrEmpty(this.WordDefinition) || this.TranslationUnavailable)
            return;

        var saveOwner = this.owner;
        if (!this.OwnerStillActive())
        {
            _ = toaster.DangerAsync(LocalizationManager.Strings.Vocabulary_NoActiveProfile);
            return;
        }

        this.IsSavingWord = true;
        try
        {
            if (this.resource is null || String.IsNullOrEmpty(this.resource.Id))
            {
                _ = toaster.DangerAsync(LocalizationManager.Strings.Reading_CouldNotSaveWord);
                return;
            }

            var word = this.SelectedWord;
            var status = await resourceRepo.CreateAndAttachOwnedVocabularyAsync(
                this.resource.Id,
                new VocabularyWord { TargetLanguageTerm = word, NativeLanguageTerm = this.WordDefinition },
                String.IsNullOrWhiteSpace(this.resource.Language) ? null! : this.resource.Language,
                saveOwner
            );
            if (!this.OwnerStillActive())
                return;

            var alreadyPresent = status == ResourceVocabularyWriteStatus.AlreadyPresent;
            if (status != ResourceVocabularyWriteStatus.Success && !alreadyPresent)
            {
                logger.LogWarning("Could not save a word: {Status}.", status);
                _ = toaster.DangerAsync(LocalizationManager.Strings.Reading_CouldNotSaveWord);
                return;
            }

            var reloaded = await resourceRepo.GetResourceAsync(this.resource.Id, saveOwner);
            if (reloaded?.Vocabulary is { } vocabulary)
            {
                this.VocabularyWords = vocabulary.ToList();
                this.VocabularyChanged?.Invoke(this, this.VocabularyWords);
            }
            if (this.SelectedWord == word)
                this.SelectedVocabWord = this.VocabularyWords.FirstOrDefault(x => x.TargetLanguageTerm?.Equals(word, StringComparison.OrdinalIgnoreCase) == true);

            if (alreadyPresent)
            {
                _ = toaster.InfoAsync(LocalizationManager.Strings.Lookups_AlreadyPresentFormat(this.resource.Title ?? ""));
                return;
            }
            _ = toaster.SuccessAsync(LocalizationManager.Strings.Reading_WordSavedFormat(word));
            await this.RecordActivity(saveOwner, $"Added vocabulary: {word}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save word: {Word}", this.SelectedWord);
            _ = toaster.DangerAsync(LocalizationManager.Strings.Reading_ErrorSavingWord);
        }
        finally
        {
            this.IsSavingWord = false;
        }
    }

    [RelayCommand]
    void CloseWordPanel()
    {
        this.lookupGeneration++;
        this.IsTranslating = false;
        this.TranslationUnavailable = false;
        this.IsWordPanelOpen = false;
        this.SelectedWord = "";
        this.WordDefinition = "";
        this.SelectedVocabWord = null;
        this.IsSavingWord = false;
    }

    partial void OnIsWordPanelOpenChanged(bool value)
    {
        // closed by a drag or a backdrop tap: a lookup still in flight is superseded
        if (!value)
            this.lookupGeneration++;
    }

    bool OwnerStillActive()
        => !String.IsNullOrWhiteSpace(this.owner) && this.owner == preferences.Get("active_profile_id", String.Empty);

    async Task RecordActivity(string activityOwner, string input)
    {
        var saved = await activityRepo.SaveAsync(new UserActivity
        {
            Activity = this.activity,
            Input = input,
            Accuracy = 100,
            Fluency = 100,
            UserProfileId = activityOwner,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        if (saved < 0)
            logger.LogError("Could not save a UserActivity row.");
    }

    async Task RecordLookup(string lookupOwner, string word, LookupTranslation translation)
    {
        try
        {
            var status = await lookupRepo.RecordAsync(lookupOwner, new VocabularyLookupEntry(
                word, translation.Translation, translation.Origin, this.lookupActivity, this.resource?.Id));
            if (status != VocabularyLookupRecordStatus.Recorded)
                logger.LogWarning("Did not record a lookup: {Status}", status);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not record a lookup");
        }
    }
}
