using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Common;
using SentenceStudio.Features.Shared.Resources;
using Shiny.Maui.Controls.Toast;

using SentenceStudio.Features.Activities.Language;

namespace SentenceStudio.Features.Resources;

/// <summary>A word in the resource's vocabulary list.</summary>
public sealed class ResourceWordRow(VocabularyWord word, bool canRemove, Action<ResourceWordRow> remove)
{
    public VocabularyWord Word { get; } = word;
    public string Target => this.Word.TargetLanguageTerm ?? "";
    public string Native => this.Word.NativeLanguageTerm ?? "";
    public bool CanRemove { get; } = canRemove;
    public ICommand RemoveCommand => new Command(() => remove(this));
}

/// <summary>A quick-add suggestion: an existing word, or (no <see cref="Word"/>) "add the typed term as a new word".</summary>
public sealed class QuickAddSuggestion(VocabularyWord? word, string display, string detail)
{
    public VocabularyWord? Word { get; } = word;
    public string Display { get; } = display;
    public string Detail { get; } = detail;
    public override string ToString() => this.Display;
}

/// <summary>
/// The original ResourceEdit page: a resource's details, study history, transcript/translation and vocabulary
/// (quick add, bulk import from text or a file, AI generation from the transcript). Smart resources are read-only.
/// </summary>
[ShellMap<ResourceEditPage>("ResourceEdit")]
public partial class ResourceEditViewModel(
    LearningResourceRepository resourceRepo,
    UserProfileRepository profileRepo,
    IAiService ai,
    IServiceProvider services,
    INavigator navigator,
    IDialogs dialogs,
    IToaster toaster,
    ILogger<ResourceEditViewModel> logger
) : ObservableObject, IPageLifecycleAware, IQueryAttributable, IDisposable
{

    [ShellProperty]
    public string ResourceId { get; set; } = "";

    // a string route's query ("ResourceEdit?resourceId=...") does not reach [ShellProperty] on its own
    public void ApplyQueryAttributes(IDictionary<string, object> query)
        => this.ResourceId = QueryArgs.Text(query, nameof(this.ResourceId)) ?? this.ResourceId;

    public IReadOnlyList<string> MediaTypes { get; } = Constants.MediaTypes;
    public IReadOnlyList<string> Languages { get; } = Constants.Languages;
    public ObservableCollection<ResourceWordRow> Words { get; } = [];
    public ObservableCollection<QuickAddSuggestion> QuickAddResults { get; } = [];

    [ObservableProperty] public partial string State { get; set; } = "Loading";
    [ObservableProperty] public partial string PageTitle { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string Created { get; set; } = "";
    [ObservableProperty] public partial string Updated { get; set; } = "";
    [ObservableProperty] public partial string VocabularyHeader { get; set; } = "";
    [ObservableProperty] public partial bool IsGenerating { get; set; }
    [ObservableProperty] public partial bool IsQuickAddSearching { get; set; }
    [ObservableProperty] public partial bool ShowQuickAddCreateForm { get; set; }
    [ObservableProperty] public partial string QuickAddNativeTerm { get; set; } = "";
    [ObservableProperty] public partial string FileImportStatus { get; set; } = "";
    [ObservableProperty] public partial bool IsImportingFile { get; set; }
    [ObservableProperty] public partial int DelimiterIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditable), nameof(IsSmart), nameof(CanUseQuickAdd), nameof(CannotUseQuickAdd), nameof(CanGenerate), nameof(MediaTypeChoice), nameof(LanguageChoice))]
    public partial LearningResource? Resource { get; set; }

    // A Picker that gets its items after its selection resets the selection to null and writes that back through a
    // two-way binding; these drop the null (and re-send the real value) so the resource keeps its type and language.
    public string? MediaTypeChoice
    {
        get => this.Resource?.MediaType;
        set => this.SetChoice(value, (r, v) => r.MediaType = v, nameof(this.MediaTypeChoice));
    }

    public string? LanguageChoice
    {
        get => this.Resource?.Language;
        set => this.SetChoice(value, (r, v) => r.Language = v, nameof(this.LanguageChoice));
    }

    void SetChoice(string? value, Action<LearningResource, string> apply, string property)
    {
        var resource = this.Resource;
        if (resource is null)
            return;

        if (value is null)
            Dispatcher.GetForCurrentThread()?.Dispatch(() => this.OnPropertyChanged(property));
        else
            apply(resource, value);
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportVocabularyCommand))]
    public partial string VocabList { get; set; } = "";

    [ObservableProperty] public partial string QuickAddQuery { get; set; } = "";
    [ObservableProperty] public partial QuickAddSuggestion? SelectedSuggestion { get; set; }

    public bool IsSmart => this.Resource?.IsSmartResource == true;
    public bool IsEditable => this.Resource is not null && !this.Resource.IsSmartResource;
    public bool HasWords => this.Words.Count > 0;
    public bool HasNoWords => this.Words.Count == 0;
    public bool CanGenerate => this.IsEditable && !String.IsNullOrWhiteSpace(this.Resource?.Transcript);

    public bool CanUseQuickAdd => this.IsEditable
        && !String.IsNullOrWhiteSpace(this.Resource!.Language)
        && !this.Resource.Language.Equals("Other", StringComparison.OrdinalIgnoreCase);
    public bool CannotUseQuickAdd => this.IsEditable && !this.CanUseQuickAdd;

    string Delimiter => this.DelimiterIndex == 1 ? "tab" : "comma";

    public async void OnAppearing()
    {
        if (this.Resource is not null)
            return;

        try
        {
            this.Resource = await resourceRepo.GetResourceAsync(this.ResourceId);
            if (this.Resource is null)
            {
                this.State = "NotFound";
                await toaster.DangerAsync(LocalizationManager.Strings.ResourceEdit_NotFound);
                return;
            }
            this.Resource.PropertyChanged += this.OnResourceChanged;
            this.PageTitle = this.Resource.Title ?? "Resource";
            this.SetDates();
            this.RefreshWords();
            this.State = "Content";
        }
        catch (Exception ex)
        {
            this.State = "NotFound";
            await toaster.DangerAsync(LocalizationManager.Strings.ResourceEdit_LoadFailedFormat(ex.Message));
        }
    }

    public void OnDisappearing() { }

    public void Dispose()
    {
        if (this.Resource is not null)
            this.Resource.PropertyChanged -= this.OnResourceChanged;
    }

    void OnResourceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LearningResource.Transcript) or nameof(LearningResource.Language))
        {
            this.OnPropertyChanged(nameof(this.CanGenerate));
            this.OnPropertyChanged(nameof(this.CanUseQuickAdd));
            this.OnPropertyChanged(nameof(this.CannotUseQuickAdd));
        }
    }

    void SetDates()
    {
        this.Created = this.Resource!.CreatedAt.ToLocalTime().ToString("g");
        this.Updated = this.Resource.UpdatedAt.ToLocalTime().ToString("g");
    }

    void RefreshWords()
    {
        this.Words.Clear();
        var editable = this.IsEditable;
        foreach (var w in this.Resource?.Vocabulary ?? [])
            this.Words.Add(new ResourceWordRow(w, editable, row => _ = this.RemoveWord(row)));

        this.VocabularyHeader = LocalizationManager.Strings.ResourceEdit_VocabularySectionFormat(this.Words.Count);
        this.OnPropertyChanged(nameof(this.HasWords));
        this.OnPropertyChanged(nameof(this.HasNoWords));
    }

    [RelayCommand]
    Task Back() => navigator.GoBack();

    [RelayCommand]
    async Task Save()
    {
        var resource = this.Resource;
        if (resource is null || this.IsBusy)
            return;

        if (resource.IsSmartResource)
        {
            logger.LogWarning("Attempt to save smart resource {ResourceId} blocked", resource.Id);
            return;
        }

        if (String.IsNullOrWhiteSpace(resource.Title))
        {
            await toaster.DangerAsync(LocalizationManager.Strings.ResourceEdit_TitleRequired);
            return;
        }

        if (String.IsNullOrWhiteSpace(resource.MediaType))
            resource.MediaType = "Other";
        if (String.IsNullOrWhiteSpace(resource.Language))
            resource.Language = "Other";

        this.IsBusy = true;
        try
        {
            resource.UpdatedAt = DateTime.UtcNow;
            var outcome = RepositoryMutationOutcome.From(await resourceRepo.SaveResourceAsync(resource));
            if (!outcome.Succeeded)
            {
                await toaster.DangerAsync(LocalizationManager.Strings.ResourceEdit_SaveFailedFormat(LocalizationManager.Strings.ResourceEdit_NotFound));
                return;
            }
            this.PageTitle = resource.Title ?? "Resource";
            this.SetDates();
            await toaster.SuccessAsync(LocalizationManager.Strings.ResourceEdit_SavedSuccess);
        }
        catch (Exception ex)
        {
            await toaster.DangerAsync(LocalizationManager.Strings.Common_SaveFailedFormat(ex.Message));
        }
        finally
        {
            this.IsBusy = false;
        }
    }

    [RelayCommand]
    async Task Delete()
    {
        var resource = this.Resource;
        if (resource is null)
            return;

        if (resource.IsSmartResource)
        {
            logger.LogWarning("Attempt to delete smart resource {ResourceId} blocked", resource.Id);
            return;
        }

        var confirmed = await dialogs.Confirm(LocalizationManager.Strings.ResourceEdit_ConfirmDelete, LocalizationManager.Strings.ResourceEdit_DeleteMessage, LocalizationManager.Strings.Common_Delete, LocalizationManager.Strings.Common_Cancel);
        if (!confirmed)
            return;

        this.IsBusy = true;
        try
        {
            var outcome = RepositoryMutationOutcome.From(await resourceRepo.DeleteResourceAsync(resource));
            if (!outcome.Succeeded)
            {
                await toaster.DangerAsync(LocalizationManager.Strings.ResourceEdit_DeleteFailedFormat(LocalizationManager.Strings.ResourceEdit_NotFound));
                return;
            }
            await toaster.SuccessAsync(LocalizationManager.Strings.ResourceEdit_DeletedSuccess);
            await navigator.GoBack();
        }
        catch (Exception ex)
        {
            await toaster.DangerAsync(LocalizationManager.Strings.Common_DeleteFailedFormat(ex.Message));
        }
        finally
        {
            this.IsBusy = false;
        }
    }

    // ---------- quick add ----------

    [RelayCommand]
    async Task QuickAddSearch(string? query)
    {
        var resource = this.Resource;
        var text = (query ?? this.QuickAddQuery).Trim();
        this.ShowQuickAddCreateForm = false;
        this.QuickAddNativeTerm = "";
        if (resource is null || !this.CanUseQuickAdd || text.Length == 0)
        {
            this.QuickAddResults.Clear();
            return;
        }

        this.IsQuickAddSearching = true;
        try
        {
            var results = await resourceRepo.SearchVocabularyWordsForResourceAsync(text, resource.Language ?? String.Empty, resource.Id);
            this.QuickAddResults.Clear();
            foreach (var w in results)
                this.QuickAddResults.Add(new QuickAddSuggestion(w, w.TargetLanguageTerm ?? "", w.NativeLanguageTerm ?? ""));

            // no matches: offer to add the typed term as a new word
            if (this.QuickAddResults.Count == 0)
                this.QuickAddResults.Add(new QuickAddSuggestion(null, LocalizationManager.Strings.ResourceEdit_AddNewWordFormat(text), LocalizationManager.Strings.ResourceEdit_NoMatches));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Quick-add vocabulary search failed for resource {ResourceId}", resource.Id);
            await toaster.DangerAsync(String.Format(LocalizationManager.Strings.FailedToLoadVocabularyData, ex.Message));
        }
        finally
        {
            this.IsQuickAddSearching = false;
        }
    }

    partial void OnSelectedSuggestionChanged(QuickAddSuggestion? value)
    {
        if (value is null)
            return;

        if (value.Word is null)
        {
            // keep the typed term; ask for its translation
            this.ShowQuickAddCreateForm = true;
            this.QuickAddResults.Clear();
            this.QuickAddQuery = this.lastQuery;
            return;
        }
        _ = this.AddExistingVocabulary(value.Word);
    }

    string lastQuery = "";

    partial void OnQuickAddQueryChanged(string value)
    {
        var isSuggestionText = this.QuickAddResults.Any(x => x.Display == value);
        if (!isSuggestionText)
            this.lastQuery = value;
    }

    async Task AddExistingVocabulary(VocabularyWord word)
    {
        var resource = this.Resource;
        if (resource is null || resource.IsSmartResource || this.IsBusy || String.IsNullOrWhiteSpace(word.Id))
            return;

        this.IsBusy = true;
        try
        {
            var added = await resourceRepo.AddVocabularyToResourceAsync(resource.Id, word.Id);
            if (added)
            {
                this.AppendWord(word);
                this.ClearQuickAdd();
                await toaster.SuccessAsync(LocalizationManager.Strings.VocabWordEdit_WordAdded);
            }
            else
            {
                await toaster.DangerAsync(LocalizationManager.Strings.FailedToAssociateVocabularyFormat(LocalizationManager.Strings.ResourceEdit_NotFound));
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Quick-add attach failed for resource {ResourceId} word {VocabularyWordId}", resource.Id, word.Id);
            await toaster.DangerAsync(LocalizationManager.Strings.FailedToAssociateVocabularyFormat(ex.Message));
        }
        finally
        {
            this.IsBusy = false;
        }
    }

    [RelayCommand]
    async Task ConfirmCreateQuickAddWord()
    {
        var resource = this.Resource;
        var targetTerm = this.lastQuery.Trim();
        if (resource is null || String.IsNullOrWhiteSpace(targetTerm) || resource.IsSmartResource || this.IsBusy)
            return;

        this.IsBusy = true;
        try
        {
            var word = await this.GetOrCreateWord(targetTerm, this.QuickAddNativeTerm.Trim(), null, resource.Language);
            var added = await resourceRepo.AddVocabularyToResourceAsync(resource.Id, word.Id);
            if (added)
            {
                this.AppendWord(word);
                this.ClearQuickAdd();
                await toaster.SuccessAsync(LocalizationManager.Strings.VocabWordEdit_WordAdded);
            }
            else
            {
                await toaster.DangerAsync(LocalizationManager.Strings.FailedToAssociateVocabularyFormat(LocalizationManager.Strings.ResourceEdit_NotFound));
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Quick-add create failed for resource {ResourceId} term {TargetTerm}", resource.Id, targetTerm);
            await toaster.DangerAsync(LocalizationManager.Strings.FailedToAssociateVocabularyFormat(ex.Message));
        }
        finally
        {
            this.IsBusy = false;
        }
    }

    void ClearQuickAdd()
    {
        this.QuickAddResults.Clear();
        this.ShowQuickAddCreateForm = false;
        this.QuickAddNativeTerm = "";
        this.SelectedSuggestion = null;
        this.QuickAddQuery = "";
        this.lastQuery = "";
    }

    void AppendWord(VocabularyWord word)
    {
        var resource = this.Resource!;
        resource.Vocabulary ??= [];
        if (!resource.Vocabulary.Any(existing => existing.Id == word.Id))
            resource.Vocabulary.Add(word);
        this.RefreshWords();
    }

    async Task RemoveWord(ResourceWordRow row)
    {
        var resource = this.Resource;
        var word = row.Word;
        if (resource is null || resource.IsSmartResource || String.IsNullOrWhiteSpace(word.Id))
            return;

        try
        {
            var removed = await resourceRepo.RemoveVocabularyFromResourceAsync(resource.Id, word.Id);
            if (removed)
            {
                resource.Vocabulary?.RemoveAll(w => w.Id == word.Id);
                this.RefreshWords();
                await toaster.SuccessAsync(LocalizationManager.Strings.ResourceEdit_RemoveWord);
            }
            else
            {
                await toaster.DangerAsync(LocalizationManager.Strings.FailedToDeleteVocabularyFormat(LocalizationManager.Strings.ResourceEdit_NotFound));
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Remove vocabulary failed for resource {ResourceId} word {VocabularyWordId}", resource.Id, word.Id);
            await toaster.DangerAsync(LocalizationManager.Strings.FailedToDeleteVocabularyFormat(ex.Message));
        }
    }

    // ---------- bulk import ----------

    bool CanImportVocabulary() => !String.IsNullOrWhiteSpace(this.VocabList);

    [RelayCommand(CanExecute = nameof(CanImportVocabulary))]
    async Task ImportVocabulary()
    {
        var resource = this.Resource;
        if (resource is null || String.IsNullOrWhiteSpace(this.VocabList))
            return;

        if (resource.IsSmartResource)
        {
            logger.LogWarning("Attempt to import vocabulary into smart resource {ResourceId} blocked", resource.Id);
            return;
        }

        try
        {
            var (added, outcome) = await this.AddParsedWords(resource, this.VocabList, saveWhenNone: true);
            if (!outcome)
            {
                await toaster.DangerAsync(LocalizationManager.Strings.ResourceEdit_ImportFailedFormat(LocalizationManager.Strings.ResourceEdit_NotFound));
                return;
            }
            this.VocabList = "";
            await toaster.SuccessAsync(LocalizationManager.Strings.ResourceEdit_ImportedCountFormat(added));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "ImportVocabulary error");
            await toaster.DangerAsync(LocalizationManager.Strings.ResourceEdit_ImportFailedFormat(ex.Message));
        }
    }

    [RelayCommand]
    async Task ImportFile()
    {
        var resource = this.Resource;
        if (resource is null)
            return;

        if (resource.IsSmartResource)
        {
            logger.LogWarning("Attempt to import file into smart resource {ResourceId} blocked", resource.Id);
            return;
        }

        this.IsImportingFile = true;
        this.FileImportStatus = "";
        try
        {
            var pick = await ContentFilePicker.PickTextAsync(services, LocalizationManager.Strings.ResourceEdit_ChooseFile, ".txt", ".csv");
            switch (pick.Status)
            {
                case TextFilePickStatus.Picked when String.IsNullOrWhiteSpace(pick.Content):
                    await toaster.DangerAsync(LocalizationManager.Strings.ResourceEdit_FileEmpty);
                    break;

                case TextFilePickStatus.Picked:
                    var (added, ok) = await this.AddParsedWords(resource, pick.Content!, saveWhenNone: false);
                    if (!ok)
                        await toaster.DangerAsync(LocalizationManager.Strings.ResourceEdit_FileImportFailedFormat(LocalizationManager.Strings.ResourceEdit_NotFound));
                    else if (added > 0)
                    {
                        this.FileImportStatus = LocalizationManager.Strings.ResourceEdit_FileImportStatusFormat(added, pick.FileName);
                        await toaster.SuccessAsync(LocalizationManager.Strings.ResourceEdit_ImportedFromFileFormat(added));
                    }
                    else
                        await toaster.InfoAsync(LocalizationManager.Strings.ResourceEdit_NoDuplicatesInFile);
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
                    await toaster.DangerAsync(LocalizationManager.Strings.ResourceEdit_FileImportFailedFormat(pick.Error));
                    break;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "HandleFileImport error");
            await toaster.DangerAsync(LocalizationManager.Strings.ResourceEdit_FileImportFailedFormat(ex.Message));
        }
        finally
        {
            this.IsImportingFile = false;
        }
    }

    /// <summary>Adds the parsed words that aren't in the resource yet and saves the mappings; false when the save was refused.</summary>
    async Task<(int Added, bool Saved)> AddParsedWords(LearningResource resource, string text, bool saveWhenNone)
    {
        using var mutation = ResourceVocabularyMutation.Begin(resource);
        var parsed = VocabularyWord.ParseVocabularyWords(text, this.Delimiter);
        resource.Vocabulary ??= [];

        var added = 0;
        var fresh = parsed.Where(word => !resource.Vocabulary.Any(existing =>
            String.Equals(existing.TargetLanguageTerm?.Trim(), word.TargetLanguageTerm?.Trim(), StringComparison.OrdinalIgnoreCase)));
        foreach (var word in fresh.ToList())
        {
            var dbWord = await this.GetOrCreateWord(word.TargetLanguageTerm?.Trim() ?? "", word.NativeLanguageTerm?.Trim() ?? "");
            resource.Vocabulary.Add(dbWord);
            added++;
        }

        if (added == 0 && !saveWhenNone)
            return (0, true);

        var outcome = mutation.Accept(await resourceRepo.SaveResourceAsync(resource));
        this.RefreshWords();
        return (added, outcome.Succeeded);
    }

    // ---------- AI generation ----------

    [RelayCommand]
    async Task GenerateVocabulary()
    {
        var resource = this.Resource;
        if (resource is null)
            return;

        if (resource.IsSmartResource)
        {
            logger.LogWarning("Attempt to generate vocabulary for smart resource {ResourceId} blocked", resource.Id);
            return;
        }

        if (String.IsNullOrWhiteSpace(resource.Transcript))
        {
            await toaster.DangerAsync(LocalizationManager.Strings.ResourceEdit_NoTranscript);
            return;
        }

        this.IsGenerating = true;
        try
        {
            var profile = await profileRepo.GetAsync();
            var targetLanguage = !String.IsNullOrWhiteSpace(resource.Language) ? resource.Language : profile?.TargetLanguage ?? "Korean";
            var nativeLanguage = profile?.NativeLanguage ?? "English";

            var prompt = $@"Extract all {targetLanguage} vocabulary from this transcript for a language learner.
Return a JSON array where each object has:
- ""TargetLanguageTerm"" ({targetLanguage}, dictionary form)
- ""NativeLanguageTerm"" ({nativeLanguage} translation)
- ""Lemma"" (the dictionary root form in {targetLanguage}, e.g. 주문하다 → 주문, 대학교 때 → 대학교)
- ""Language"" (the language of the term, usually ""{targetLanguage}"" but use the actual language if a term is borrowed or mixed)

Include nouns, verbs, adjectives, adverbs, and useful expressions.

Transcript:
{resource.Transcript}
";
            logger.LogDebug("Generating vocabulary for {Language} transcript ({Length} chars)", targetLanguage, resource.Transcript.Length);

            var vocabulary = await ai.SendPrompt<List<VocabularyWord>>(prompt);
            if (vocabulary is null || vocabulary.Count == 0)
            {
                await toaster.DangerAsync(LocalizationManager.Strings.ResourceEdit_GenerateFailed);
                return;
            }

            resource.Vocabulary ??= [];
            using var mutation = ResourceVocabularyMutation.Begin(resource);
            var newWordsCreated = 0;
            var existingWordsLinked = 0;
            var duplicatesSkipped = 0;

            var candidates = vocabulary
                .Where(x => !String.IsNullOrWhiteSpace(x.TargetLanguageTerm))
                .Select(x => (Data: x, Terms: OrderTerms(targetLanguage, x.TargetLanguageTerm!.Trim(), x.NativeLanguageTerm?.Trim() ?? "")))
                .Where(x => x.Terms is not null)
                .ToList();

            foreach (var (wordData, terms) in candidates)
            {
                var (targetTerm, nativeTerm) = terms!.Value;
                var duplicate = resource.Vocabulary.Any(w => String.Equals(w.TargetLanguageTerm?.Trim(), targetTerm, StringComparison.OrdinalIgnoreCase));
                if (duplicate)
                {
                    duplicatesSkipped++;
                }
                else
                {
                    try
                    {
                        var word = await this.GetOrCreateWord(targetTerm, nativeTerm, wordData.Lemma?.Trim(), wordData.Language?.Trim() ?? targetLanguage);
                        resource.Vocabulary.Add(word);
                        if ((DateTime.UtcNow - word.CreatedAt).TotalSeconds < 5)
                            newWordsCreated++;
                        else
                            existingWordsLinked++;
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Error processing word '{Term}'", targetTerm);
                    }
                }
            }

            var outcome = mutation.Accept(await resourceRepo.SaveResourceAsync(resource));
            this.RefreshWords();
            if (!outcome.Succeeded)
            {
                await toaster.DangerAsync(LocalizationManager.Strings.ResourceEdit_GenerateFailed);
                return;
            }

            var msg = LocalizationManager.Strings.ResourceEdit_GenerateSuccessFormat(vocabulary.Count, newWordsCreated, existingWordsLinked);
            if (duplicatesSkipped > 0)
                msg += ", " + LocalizationManager.Strings.ResourceEdit_SkippedDuplicatesFormat(duplicatesSkipped);
            await toaster.SuccessAsync(msg);
        }
        catch (AiNotConfiguredException)
        {
            await AiSetup.Prompt(navigator, toaster);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "GenerateVocabulary error");
            await toaster.DangerAsync(String.Format(LocalizationManager.Strings.ResourceEdit_GenerateFailed, ex.Message));
        }
        finally
        {
            this.IsGenerating = false;
        }
    }

    /// <summary>
    /// Detects swapped terms, only for non-Latin-script target languages (Korean, Japanese, Chinese, Arabic...):
    /// for Latin-script targets both terms are Latin, so the AI is trusted. Null drops the pair (both Latin).
    /// </summary>
    static (string Target, string Native)? OrderTerms(string targetLanguage, string target, string native)
    {
        if (IsLatinScriptLanguage(targetLanguage))
            return (target, native);

        var targetIsLatin = IsLikelyLatinScript(target);
        var nativeIsLatin = IsLikelyLatinScript(native);
        if (targetIsLatin && nativeIsLatin)
            return null;
        if (targetIsLatin)
            return (native, target);
        return (target, native);
    }

    async Task<VocabularyWord> GetOrCreateWord(string targetTerm, string nativeTerm, string? lemma = null, string? language = null)
    {
        var existing = await resourceRepo.GetWordByTargetTermAsync(targetTerm);
        if (existing is not null)
        {
            var changed = false;
            // backfill lemma and language when the existing word has none
            if (!String.IsNullOrWhiteSpace(lemma) && String.IsNullOrWhiteSpace(existing.Lemma))
            {
                existing.Lemma = lemma;
                changed = true;
            }
            if (!String.IsNullOrWhiteSpace(language) && String.IsNullOrWhiteSpace(existing.Language))
            {
                existing.Language = language;
                changed = true;
            }
            if (changed)
            {
                existing.UpdatedAt = DateTime.UtcNow;
                await resourceRepo.SaveWordAsync(existing);
            }
            return existing;
        }

        var word = new VocabularyWord
        {
            TargetLanguageTerm = targetTerm,
            NativeLanguageTerm = nativeTerm,
            Lemma = lemma,
            Language = language,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        var result = await resourceRepo.SaveWordAsync(word);
        if (result <= 0)
            throw new InvalidOperationException($"Failed to save word: {targetTerm}");

        return word;
    }

    static bool IsLikelyLatinScript(string text)
    {
        if (String.IsNullOrWhiteSpace(text))
            return false;

        var letters = text.Where(Char.IsLetter).ToList();
        var latin = letters.Count(c => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= 'À' && c <= 'ɏ'));
        return letters.Count > 0 && (latin / (double)letters.Count) > 0.8;
    }

    static readonly HashSet<string> LatinLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "English", "Spanish", "French", "German", "Italian", "Portuguese",
        "Dutch", "Swedish", "Norwegian", "Danish", "Finnish",
        "Polish", "Czech", "Romanian", "Hungarian", "Turkish",
        "Vietnamese", "Indonesian", "Malay", "Tagalog", "Swahili"
    };

    static bool IsLatinScriptLanguage(string language)
    {
        // strip parenthetical suffixes like "(auto-generated)"
        var paren = language.IndexOf('(');
        var normalized = paren > 0 ? language[..paren].Trim() : language;
        return LatinLanguages.Contains(normalized);
    }
}
