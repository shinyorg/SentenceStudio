using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SentenceStudio.Abstractions;
using SentenceStudio.Common;
using SentenceStudio.Features.Shared.Resources;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Resources;

/// <summary>A parsed word waiting to be saved with a new resource; its type can be changed before saving.</summary>
public sealed class DraftWord(VocabularyWord word, Action<DraftWord> remove)
{
    public System.Windows.Input.ICommand RemoveCommand => new Command(() => remove(this));

    public static IReadOnlyList<LexicalUnitType> Types { get; } = [LexicalUnitType.Word, LexicalUnitType.Phrase, LexicalUnitType.Sentence];

    public VocabularyWord Word { get; } = word;
    public string Target => this.Word.TargetLanguageTerm ?? "";
    public string Native => this.Word.NativeLanguageTerm ?? "";
    public string Tags => String.IsNullOrEmpty(this.Word.Tags) ? "—" : this.Word.Tags;
    public IReadOnlyList<LexicalUnitType> TypeOptions => Types;

    public LexicalUnitType Type
    {
        get => this.Word.LexicalUnitType;
        set => this.Word.LexicalUnitType = value;
    }
}

/// <summary>The original ResourceAdd page: a new learning resource, optionally with vocabulary pasted or read from a file.</summary>
[ShellMap<ResourceAddPage>("ResourceAdd")]
public partial class ResourceAddViewModel(
    LearningResourceRepository resourceRepo,
    IPreferencesService preferences,
    IServiceProvider services,
    INavigator navigator,
    IToaster toaster
) : ObservableObject
{

    public IReadOnlyList<string> MediaTypes { get; } = Constants.MediaTypes;
    public IReadOnlyList<string> Languages { get; } = Constants.Languages;
    public ObservableCollection<DraftWord> Words { get; } = [];

    [ObservableProperty] public partial string ResourceTitle { get; set; } = "";
    [ObservableProperty] public partial string Description { get; set; } = "";
    [ObservableProperty] public partial string Tags { get; set; } = "";
    [ObservableProperty] public partial string MediaUrl { get; set; } = "";
    [ObservableProperty] public partial string Transcript { get; set; } = "";
    [ObservableProperty] public partial string Translation { get; set; } = "";
    [ObservableProperty] public partial string Language { get; set; } = Constants.Languages[0];
    [ObservableProperty] public partial bool IsSaving { get; set; }
    [ObservableProperty] public partial bool IsImportingFile { get; set; }
    [ObservableProperty] public partial string FileImportStatus { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMediaContent))]
    public partial string MediaType { get; set; } = Constants.MediaTypes[0];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportVocabularyCommand))]
    public partial string VocabList { get; set; } = "";

    /// <summary>0 = comma, 1 = tab.</summary>
    [ObservableProperty] public partial int DelimiterIndex { get; set; }

    [ObservableProperty] public partial string WordsAddedText { get; set; } = "";
    [ObservableProperty] public partial bool HasWords { get; set; }

    public bool HasMediaContent => this.MediaType != "Vocabulary List";

    string Delimiter => this.DelimiterIndex == 1 ? "tab" : "comma";

    [RelayCommand]
    async Task Save()
    {
        if (this.IsSaving)
            return;

        if (String.IsNullOrWhiteSpace(this.ResourceTitle))
        {
            await toaster.DangerAsync(LocalizationManager.Strings.ResourceAdd_TitleRequired);
            return;
        }

        this.IsSaving = true;
        try
        {
            // import any remaining vocabulary text
            if (!String.IsNullOrWhiteSpace(this.VocabList))
                this.AppendVocabulary(this.VocabList);

            var now = DateTime.UtcNow;
            var resource = new LearningResource
            {
                Title = this.ResourceTitle,
                Description = this.Description,
                MediaType = String.IsNullOrWhiteSpace(this.MediaType) ? "Other" : this.MediaType,
                Language = String.IsNullOrWhiteSpace(this.Language) ? "Other" : this.Language,
                Tags = this.Tags,
                MediaUrl = this.HasMediaContent ? this.MediaUrl : null,
                Transcript = this.HasMediaContent ? this.Transcript : null,
                Translation = this.HasMediaContent ? this.Translation : null,
                CreatedAt = now,
                UpdatedAt = now
            };

            // the resource and its new words are created together, every word recorded to the learner who creates it
            var words = this.Words.Select(x => x.Word).ToList();
            var created = await resourceRepo.CreateOwnedResourceWithVocabularyAsync(
                resource, words, preferences.Get(UserProfileRepository.ActiveProfileIdKey, String.Empty));
            if (created.Status != ResourceCreationStatus.Success)
            {
                await toaster.DangerAsync(LocalizationManager.Strings.ResourceAdd_SaveFailedFormat(created.Status));
                return;
            }
            await toaster.SuccessAsync(LocalizationManager.Strings.ResourceAdd_SavedSuccess);
            await navigator.GoBack();
        }
        catch (Exception ex)
        {
            await toaster.DangerAsync(LocalizationManager.Strings.ResourceAdd_SaveFailedFormat(ex.Message));
        }
        finally
        {
            this.IsSaving = false;
        }
    }

    bool CanImportVocabulary() => !String.IsNullOrWhiteSpace(this.VocabList);

    [RelayCommand(CanExecute = nameof(CanImportVocabulary))]
    async Task ImportVocabulary()
    {
        if (String.IsNullOrWhiteSpace(this.VocabList))
        {
            await toaster.DangerAsync(LocalizationManager.Strings.ResourceAdd_NoVocabToImport);
            return;
        }

        try
        {
            var added = this.AppendVocabulary(this.VocabList);
            if (added > 0)
            {
                this.VocabList = "";
                await toaster.SuccessAsync(LocalizationManager.Strings.ResourceAdd_ImportedCountFormat(added));
            }
            else
            {
                await toaster.InfoAsync(LocalizationManager.Strings.ResourceAdd_NoDuplicates);
            }
        }
        catch (Exception ex)
        {
            await toaster.DangerAsync(LocalizationManager.Strings.ResourceAdd_ImportFailedFormat(ex.Message));
        }
    }

    [RelayCommand]
    async Task ImportFile()
    {
        this.IsImportingFile = true;
        this.FileImportStatus = "";
        try
        {
            var pick = await ContentFilePicker.PickTextAsync(services, LocalizationManager.Strings.ResourceAdd_ChooseFile, ".txt", ".csv");
            switch (pick.Status)
            {
                case TextFilePickStatus.Picked when String.IsNullOrWhiteSpace(pick.Content):
                    await toaster.DangerAsync(LocalizationManager.Strings.ResourceAdd_FileEmpty);
                    break;

                case TextFilePickStatus.Picked:
                    var added = this.AppendVocabulary(pick.Content!);
                    if (added > 0)
                    {
                        this.FileImportStatus = LocalizationManager.Strings.ResourceAdd_FileImportStatusFormat(added, pick.FileName);
                        await toaster.SuccessAsync(LocalizationManager.Strings.ResourceAdd_ImportedFromFileFormat(added));
                    }
                    else
                    {
                        await toaster.InfoAsync(LocalizationManager.Strings.ResourceAdd_NoDuplicatesInFile);
                    }
                    break;

                case TextFilePickStatus.Unavailable:
                    await toaster.WarningAsync(FilePickMessages.Unavailable);
                    break;

                case TextFilePickStatus.TooLarge:
                    await toaster.DangerAsync(LocalizationManager.Strings.NativeResources_FileTooLarge);
                    break;

                case TextFilePickStatus.Unsupported:
                    await toaster.DangerAsync(LocalizationManager.Strings.NativeResources_UnsupportedFile);
                    break;

                case TextFilePickStatus.Failed:
                    await toaster.DangerAsync(LocalizationManager.Strings.ResourceAdd_FileImportFailedFormat(pick.Error));
                    break;
            }
        }
        finally
        {
            this.IsImportingFile = false;
        }
    }

    void RemoveWord(DraftWord word)
    {
        this.Words.Remove(word);
        this.UpdateWordCount();
    }

    int AppendVocabulary(string text)
    {
        var parsed = VocabularyWord.ParseVocabularyWords(text, this.Delimiter);
        var fresh = parsed.Where(word => !this.Words.Any(existing =>
            String.Equals(existing.Word.TargetLanguageTerm?.Trim(), word.TargetLanguageTerm?.Trim(), StringComparison.OrdinalIgnoreCase)));

        var added = 0;
        foreach (var word in fresh)
        {
            word.CreatedAt = DateTime.UtcNow;
            word.UpdatedAt = DateTime.UtcNow;
            word.LexicalUnitType = VocabularyClassificationBackfillService.ClassifyHeuristic(word.TargetLanguageTerm ?? String.Empty, word.Tags);
            this.Words.Add(new DraftWord(word, this.RemoveWord));
            added++;
        }
        this.UpdateWordCount();
        return added;
    }

    void UpdateWordCount()
    {
        this.HasWords = this.Words.Count > 0;
        this.WordsAddedText = LocalizationManager.Strings.ResourceAdd_VocabWordsAddedFormat(this.Words.Count);
    }
}
