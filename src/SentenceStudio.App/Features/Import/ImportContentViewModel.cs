using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using SentenceStudio.Common;
using SentenceStudio.Features.Shared.Resources;
using Shiny.Maui.Controls;
using Shiny.Maui.Controls.Toast;

using SentenceStudio.Features.Activities.Language;

namespace SentenceStudio.Features.Import;

public sealed record ImportOption<T>(T Value, string Name)
{
    public override string ToString() => this.Name;
}

/// <summary>An editable preview row (the original's ImportRow, observable so "select all" shows).</summary>
public partial class PreviewRow(ImportRow row) : ObservableObject
{
    static string T(string key) => LocalizationManager.Instance[key];

    public ImportRow Row { get; } = row;
    public int RowNumber => this.Row.RowNumber;
    public bool IsSelectable => this.Row.Status != RowStatus.Error;
    public bool IsAiTranslated => this.Row.IsAiTranslated;
    public bool IsDuplicate => this.Row.IsDuplicate;
    public string? Error => this.Row.Error;
    public bool HasError => !String.IsNullOrEmpty(this.Row.Error) && this.Row.Status != RowStatus.Ok;
    public string AiBadge => LocalizationManager.Strings.Import_AiTranslated_Badge;
    public string DuplicateBadge => LocalizationManager.Strings.Import_PreviewDuplicateBadge;
    public string DuplicateReason => this.Row.DuplicateReason is { } r ? T($"Import_PreviewDuplicate_{r}") : "";

    public string StatusText => this.Row.Status switch
    {
        RowStatus.Ok => "OK",
        RowStatus.Warning => "Warning",
        _ => "Error"
    };

    public PillType StatusType => this.Row.Status switch
    {
        RowStatus.Ok => PillType.Success,
        RowStatus.Warning => PillType.Warning,
        _ => PillType.Critical
    };

    public bool IsSelected
    {
        get => this.Row.IsSelected;
        set => this.SetProperty(this.Row.IsSelected, value && this.IsSelectable, this.Row, (r, v) => r.IsSelected = v);
    }

    public string TargetLanguageTerm
    {
        get => this.Row.TargetLanguageTerm ?? "";
        set => this.SetProperty(this.Row.TargetLanguageTerm, value, this.Row, (r, v) => r.TargetLanguageTerm = v);
    }

    public string NativeLanguageTerm
    {
        get => this.Row.NativeLanguageTerm ?? "";
        set => this.SetProperty(this.Row.NativeLanguageTerm, value, this.Row, (r, v) => r.NativeLanguageTerm = v);
    }
}

/// <summary>A committed item in the results list.</summary>
public sealed class ResultRow(ContentImportItemResult item)
{

    public ContentImportItemResult Item { get; } = item;
    public string Lemma => this.Item.Lemma;
    public string Native => this.Item.NativeLanguageTerm;
    public string? Reason => this.Item.Reason;
    public bool HasReason => !String.IsNullOrEmpty(this.Item.Reason);
    public bool IsClickable => this.Item.Status != ImportItemStatus.Failed && !String.IsNullOrEmpty(this.Item.VocabularyWordId);

    public string TypeText => this.Item.Type switch
    {
        LexicalUnitType.Word => LocalizationManager.Strings.Vocabulary_FilterTypeWord,
        LexicalUnitType.Phrase => LocalizationManager.Strings.Vocabulary_FilterTypePhrase,
        LexicalUnitType.Sentence => LocalizationManager.Strings.Vocabulary_FilterTypeSentence,
        _ => LocalizationManager.Strings.Vocabulary_Unknown
    };

    public PillType TypePill => this.Item.Type switch
    {
        LexicalUnitType.Word => PillType.Info,
        LexicalUnitType.Sentence => PillType.Caution,
        _ => PillType.None
    };

    public string StatusText => StatusName(this.Item.Status);
    public PillType StatusPill => StatusType(this.Item.Status);

    public static string StatusName(ImportItemStatus status) => status switch
    {
        ImportItemStatus.Created => LocalizationManager.Strings.Import_Created,
        ImportItemStatus.Updated => LocalizationManager.Strings.Import_Updated,
        ImportItemStatus.Skipped => LocalizationManager.Strings.Import_Skipped,
        ImportItemStatus.Failed => LocalizationManager.Strings.Import_Failed,
        _ => LocalizationManager.Strings.Vocabulary_Unknown
    };

    public static PillType StatusType(ImportItemStatus status) => status switch
    {
        ImportItemStatus.Created => PillType.Success,
        ImportItemStatus.Updated => PillType.Warning,
        ImportItemStatus.Skipped => PillType.Info,
        ImportItemStatus.Failed => PillType.Critical,
        _ => PillType.None
    };
}

/// <summary>A results filter chip: all items (no status) or one status, with its count.</summary>
public sealed record ResultFilter(ImportItemStatus? Status, string Name)
{
    public override string ToString() => this.Name;
}

/// <summary>
/// The original ImportContent page: paste text (or read a file / a web article), give format hints, preview the rows
/// <see cref="IContentImportService"/> parsed (auto-detecting the content type if asked), pick what to harvest, the
/// target resource and the duplicate policy, then commit and show the results.
/// </summary>
[ShellMap<ImportContentPage>("ImportContent")]
public partial class ImportContentViewModel(
    IContentImportService importService,
    IWebArticleFetcher articles,
    LearningResourceRepository resourceRepo,
    UserProfileRepository profileRepo,
    IServiceProvider services,
    INavigator navigator,
    IToaster toaster,
    ILogger<ImportContentViewModel> logger
) : ObservableObject, IPageLifecycleAware, IQueryAttributable
{
    enum Band { High, Medium, Low }

    IImportResultStore Store => services.GetService<IImportResultStore>() ?? ImportResultStore.Default;

    /// <summary>A key from <see cref="IImportResultStore"/>: show that committed result.</summary>
    [ShellProperty(required: false)]
    public string? Completed { get; set; }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
        => this.Completed = QueryArgs.Text(query, nameof(this.Completed)) ?? this.Completed;

    public IReadOnlyList<ImportOption<ContentType>> ContentTypes { get; } =
    [
        new(ContentType.Vocabulary, LocalizationManager.Strings.Import_ContentType_Vocabulary),
        new(ContentType.Phrases, LocalizationManager.Strings.Import_ContentType_Phrases),
        new(ContentType.Sentences, LocalizationManager.Strings.Import_ContentType_Sentences),
        new(ContentType.Transcript, LocalizationManager.Strings.Import_ContentType_Transcript),
        new(ContentType.Auto, LocalizationManager.Strings.Import_ContentType_Auto)
    ];

    public IReadOnlyList<ImportOption<string>> Delimiters { get; } =
    [
        new("auto", LocalizationManager.Strings.Import_Delimiter_Auto),
        new(",", LocalizationManager.Strings.Import_Delimiter_Comma),
        new("\t", LocalizationManager.Strings.Import_Delimiter_Tab),
        new("|", LocalizationManager.Strings.Import_Delimiter_Pipe)
    ];

    public IReadOnlyList<ContentType> ChoosableTypes { get; } = [ContentType.Vocabulary, ContentType.Phrases, ContentType.Sentences, ContentType.Transcript];
    public IReadOnlyList<string> Languages { get; } = Constants.Languages;

    public ObservableCollection<PreviewRow> Rows { get; } = [];
    public ObservableCollection<LearningResource> AvailableResources { get; } = [];
    public ObservableCollection<ResultRow> ResultRows { get; } = [];
    public ObservableCollection<ResultFilter> ResultFilters { get; } = [];
    public ObservableCollection<string> Warnings { get; } = [];

    // view: "Wizard", "Committing" or "Complete"
    [ObservableProperty] public partial string View { get; set; } = "Wizard";

    // step 1: source (0 paste, 1 file, 2 web article)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFileSource), nameof(IsWebSource))]
    public partial int SourceIndex { get; set; }
    public bool IsFileSource => this.SourceIndex == 1;
    public bool IsWebSource => this.SourceIndex == 2;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ParseContentCommand))]
    public partial string RawText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSourceStatus))]
    public partial string SourceStatus { get; set; } = "";
    public bool HasSourceStatus => !String.IsNullOrEmpty(this.SourceStatus);

    /// <summary>The web-article source's label ("Url:" without its colon).</summary>
    public string WebSourceLabel { get; } = LocalizationManager.Strings.Url.TrimEnd(':', ' ');
    [ObservableProperty] public partial string ArticleUrl { get; set; } = "";
    [ObservableProperty] public partial bool IsSourceLocked { get; set; }
    public bool IsSourceEditable => !this.IsSourceLocked;

    // step 2: format hints
    [ObservableProperty] public partial ImportOption<ContentType>? SelectedContentType { get; set; }
    [ObservableProperty] public partial ImportOption<string>? SelectedDelimiter { get; set; }
    [ObservableProperty] public partial bool HasHeaderRow { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ParseContentCommand))]
    public partial bool IsParsing { get; set; }

    // auto-detect
    [ObservableProperty] public partial bool ShowAutoHigh { get; set; }
    [ObservableProperty] public partial bool ShowAutoMedium { get; set; }
    [ObservableProperty] public partial bool ShowAutoLow { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoDetectNeedsConfirm))]
    public partial bool AutoDetectConfirmed { get; set; }
    public bool AutoDetectNeedsConfirm => !this.AutoDetectConfirmed;
    [ObservableProperty] public partial string AutoDetectText { get; set; } = "";
    [ObservableProperty] public partial string AutoDetectLowHint { get; set; } = "";
    [ObservableProperty] public partial string AutoDetectConfirmText { get; set; } = "";
    [ObservableProperty] public partial string AutoDetectConfirmedText { get; set; } = "";
    [ObservableProperty] public partial bool ShowTypeChooser { get; set; }
    [ObservableProperty] public partial ContentType ResolvedContentType { get; set; } = ContentType.Vocabulary;

    // harvest
    [ObservableProperty] public partial bool HarvestStepReady { get; set; }
    [ObservableProperty] public partial bool HarvestTranscript { get; set; }
    [ObservableProperty] public partial bool HarvestSentences { get; set; }
    [ObservableProperty] public partial bool HarvestPhrases { get; set; }
    [ObservableProperty] public partial bool HarvestWords { get; set; } = true;
    [ObservableProperty] public partial bool ShowHarvestValidationError { get; set; }

    // preview
    [ObservableProperty] public partial bool HasPreview { get; set; }
    [ObservableProperty] public partial string DetectedFormat { get; set; } = "";
    [ObservableProperty] public partial bool HasWarnings { get; set; }
    [ObservableProperty] public partial string SelectedCountText { get; set; } = "";
    [ObservableProperty] public partial bool SelectAllRows { get; set; } = true;

    // target
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNewTarget), nameof(IsExistingTarget))]
    public partial int TargetModeIndex { get; set; }
    public bool IsNewTarget => this.TargetModeIndex == 0;
    public bool IsExistingTarget => this.TargetModeIndex == 1;

    [ObservableProperty] public partial string NewResourceTitle { get; set; } = "";
    [ObservableProperty] public partial string NewResourceDescription { get; set; } = "";
    [ObservableProperty] public partial bool ShowTitleValidationError { get; set; }
    [ObservableProperty] public partial string TargetLanguage { get; set; } = "Korean";
    [ObservableProperty] public partial string NativeLanguage { get; set; } = "English";
    [ObservableProperty] public partial LearningResource? SelectedResource { get; set; }

    // dedup
    [ObservableProperty] public partial bool DedupSkip { get; set; } = true;
    [ObservableProperty] public partial bool DedupUpdate { get; set; }
    [ObservableProperty] public partial bool DedupImportAll { get; set; }

    // results
    [ObservableProperty] public partial int CreatedCount { get; set; }
    [ObservableProperty] public partial int SkippedCount { get; set; }
    [ObservableProperty] public partial int UpdatedCount { get; set; }
    [ObservableProperty] public partial int FailedCount { get; set; }
    [ObservableProperty] public partial bool HasResultItems { get; set; }
    [ObservableProperty] public partial ResultFilter? SelectedResultFilter { get; set; }

    ContentImportPreview? previewResult;
    ContentImportResult? importResult;
    ContentTypeDetectionResult? autoDetectResult;
    bool initialized;

    public async void OnAppearing()
    {
        if (this.initialized)
            return;

        this.initialized = true;
        this.SelectedContentType = this.ContentTypes[0];
        this.SelectedDelimiter = this.Delimiters[0];
        await this.LoadAvailableResources();

        // hydrate from the store when opened with ?Completed={guid}
        var hydrated = Guid.TryParse(this.Completed, out var key) && this.Store.TryGet(key) is not null;
        if (hydrated)
            this.ShowResult(this.Store.TryGet(key)!);
    }

    public void OnDisappearing() { }

    async Task LoadAvailableResources()
    {
        try
        {
            var profile = await profileRepo.GetAsync();
            if (profile is null)
                return;

            if (!String.IsNullOrWhiteSpace(profile.TargetLanguage))
                this.TargetLanguage = profile.TargetLanguage;
            if (!String.IsNullOrWhiteSpace(profile.NativeLanguage))
                this.NativeLanguage = profile.NativeLanguage;

            var all = await resourceRepo.GetAllResourcesLightweightAsync();
            this.AvailableResources.Clear();
            var owned = all.Where(r => !r.IsSmartResource && r.UserProfileId == profile.Id).OrderBy(r => r.Title);
            foreach (var r in owned)
                this.AvailableResources.Add(r);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load available resources");
        }
    }

    // ---------- source ----------

    [RelayCommand]
    async Task ChooseFile()
    {
        var pick = await ContentFilePicker.PickTextAsync(services, LocalizationManager.Strings.Import_Content_Title, ".txt", ".csv", ".tsv", ".md", ".srt", ".vtt", ".json");
        switch (pick.Status)
        {
            case TextFilePickStatus.Picked when String.IsNullOrWhiteSpace(pick.Content):
                await toaster.DangerAsync(LocalizationManager.Strings.ResourceAdd_FileEmpty);
                break;

            case TextFilePickStatus.Picked:
                this.RawText = pick.Content!;
                this.SourceStatus = pick.FileName ?? "";
                if (String.IsNullOrWhiteSpace(this.NewResourceTitle))
                    this.NewResourceTitle = Path.GetFileNameWithoutExtension(pick.FileName) ?? "";
                break;

            case TextFilePickStatus.Unavailable:
                this.SourceStatus = FilePickMessages.Unavailable;
                await toaster.WarningAsync(FilePickMessages.Unavailable);
                break;

            case TextFilePickStatus.TooLarge:
                await toaster.DangerAsync(LocalizationManager.Strings.NativeResources_FileTooLarge);
                break;

            case TextFilePickStatus.Unsupported:
                await toaster.DangerAsync(LocalizationManager.Strings.NativeResources_UnsupportedFile);
                break;

            case TextFilePickStatus.Failed:
                await toaster.DangerAsync(LocalizationManager.Strings.NativeResources_FileReadError);
                break;
        }
    }

    [RelayCommand]
    async Task FetchArticle()
    {
        var url = this.ArticleUrl.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            await toaster.DangerAsync($"{this.WebSourceLabel}: https://…");
            return;
        }

        var article = await articles.FetchReadableTextAsync(url);
        if (!article.Succeeded || String.IsNullOrWhiteSpace(article.Text))
        {
            await toaster.DangerAsync(article.Warning ?? LocalizationManager.Strings.Common_NetworkError);
            return;
        }

        this.RawText = article.Text;
        this.SourceStatus = article.Warning ?? article.Title ?? url;
        if (String.IsNullOrWhiteSpace(this.NewResourceTitle))
            this.NewResourceTitle = article.Title ?? "";

        // an article is running text: harvest it like a transcript unless the learner chose otherwise
        if (this.SelectedContentType?.Value == ContentType.Vocabulary)
            this.SelectedContentType = this.ContentTypes.First(x => x.Value == ContentType.Transcript);
    }

    // ---------- parse / auto-detect ----------

    bool CanParse() => !String.IsNullOrWhiteSpace(this.RawText) && !this.IsParsing;

    [RelayCommand(CanExecute = nameof(CanParse))]
    async Task ParseContent()
    {
        this.IsParsing = true;
        this.ShowHarvestValidationError = false;
        try
        {
            var selectedType = this.SelectedContentType?.Value ?? ContentType.Vocabulary;
            var runPreview = true;
            if (selectedType == ContentType.Auto)
            {
                // auto-detect: run the classifier before the preview
                var classification = await importService.ClassifyContentAsync(this.RawText, null);
                this.autoDetectResult = new ContentTypeDetectionResult
                {
                    ContentType = classification.ContentType,
                    Confidence = classification.Confidence,
                    Note = classification.Reasoning
                };
                runPreview = this.ApplyAutoDetect(this.autoDetectResult);
            }
            else
            {
                this.ResolvedContentType = selectedType;
                this.autoDetectResult = null;
                this.SetAutoBanner(null);
                this.ApplyHarvestDefaults(selectedType);
                this.HarvestStepReady = true;
            }

            if (runPreview)
                await this.RunPreview();
        }
        catch (AiNotConfiguredException)
        {
            await AiSetup.Prompt(navigator, toaster);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to parse content");
            await toaster.DangerAsync($"{LocalizationManager.Strings.Import_ParseError}: {ex.Message}");
        }
        finally
        {
            this.IsParsing = false;
        }
    }

    /// <summary>Shows the confidence banner; true when the type is sure enough to preview straight away.</summary>
    bool ApplyAutoDetect(ContentTypeDetectionResult result)
    {
        var band = ClassifyConfidence(result.Confidence);
        this.AutoDetectConfirmed = false;
        this.ShowTypeChooser = false;
        this.IsSourceLocked = true;
        this.SetAutoBanner(band);

        var type = TypeName(result.ContentType);
        var confidence = FormatConfidence(result.Confidence);
        this.AutoDetectText = band == Band.High ? LocalizationManager.Strings.Import_AutoDetectedFormat(type, confidence) : LocalizationManager.Strings.Import_AutoDetectLooksLikeFormat(type, confidence);
        this.AutoDetectConfirmText = LocalizationManager.Strings.Import_AutoDetectConfirmFormat(type);
        this.AutoDetectLowHint = String.IsNullOrEmpty(result.Note) ? "" : LocalizationManager.Strings.Import_AutoDetectLowHintFormat(type, confidence);

        switch (band)
        {
            case Band.High:
                this.ResolvedContentType = result.ContentType;
                this.AutoDetectConfirmed = true;
                this.ApplyHarvestDefaults(this.ResolvedContentType);
                this.HarvestStepReady = true;
                return true;

            case Band.Medium:
                // the learner confirms first
                this.ResolvedContentType = result.ContentType;
                this.HarvestStepReady = false;
                return false;

            default:
                // placeholder until the learner picks
                this.ResolvedContentType = ContentType.Vocabulary;
                this.HarvestStepReady = false;
                return false;
        }
    }

    void SetAutoBanner(Band? band)
    {
        this.ShowAutoHigh = band == Band.High;
        this.ShowAutoMedium = band == Band.Medium;
        this.ShowAutoLow = band == Band.Low;
    }

    async Task RunPreview()
    {
        this.IsParsing = true;
        try
        {
            var delimiter = this.SelectedDelimiter?.Value ?? "auto";
            var request = new ContentImportRequest
            {
                RawText = this.RawText,
                ContentType = this.ResolvedContentType,
                DelimiterOverride = delimiter == "auto" ? null : delimiter[0],
                HasHeaderRow = this.HasHeaderRow,
                TargetLanguage = this.TargetLanguage,
                NativeLanguage = this.NativeLanguage,
                HarvestTranscript = this.HarvestTranscript,
                HarvestSentences = this.HarvestSentences,
                HarvestPhrases = this.HarvestPhrases,
                HarvestWords = this.HarvestWords
            };

            var preview = await importService.ParseContentAsync(request);
            await importService.EnrichPreviewWithDuplicateInfoAsync(preview);
            this.previewResult = preview;

            this.Rows.Clear();
            foreach (var r in preview.Rows)
            {
                var row = new PreviewRow(r);
                row.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(PreviewRow.IsSelected))
                        this.UpdateSelectedCount();
                };
                this.Rows.Add(row);
            }

            this.DetectedFormat = preview.DetectedFormat;
            this.Warnings.Clear();
            foreach (var w in preview.Warnings)
                this.Warnings.Add(w);
            this.HasWarnings = this.Warnings.Count > 0;

            this.IsSourceLocked = true;
            this.HasPreview = true;
            this.selectAllUpdating = true;
            this.SelectAllRows = this.Rows.All(r => r.IsSelected);
            this.selectAllUpdating = false;
            this.UpdateSelectedCount();
        }
        catch (AiNotConfiguredException)
        {
            await AiSetup.Prompt(navigator, toaster);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to parse content");
            await toaster.DangerAsync($"{LocalizationManager.Strings.Import_ParseError}: {ex.Message}");
        }
        finally
        {
            this.IsParsing = false;
        }
    }

    void ApplyHarvestDefaults(ContentType type)
    {
        this.HarvestTranscript = type == ContentType.Transcript;
        this.HarvestSentences = type == ContentType.Sentences;
        this.HarvestPhrases = type == ContentType.Phrases;
        this.HarvestWords = type != ContentType.Auto;
    }

    [RelayCommand]
    Task ConfirmAutoDetect()
    {
        this.AutoDetectConfirmed = true;
        this.AutoDetectConfirmedText = LocalizationManager.Strings.Import_AutoDetectConfirmedAsFormat(TypeName(this.ResolvedContentType));
        this.ApplyHarvestDefaults(this.ResolvedContentType);
        this.HarvestStepReady = true;
        return this.RunPreview();
    }

    [RelayCommand]
    void OpenTypeChooser() => this.ShowTypeChooser = true;

    [RelayCommand]
    void CloseTypeChooser() => this.ShowTypeChooser = false;

    [RelayCommand]
    Task OverrideContentType(ContentType type)
    {
        this.ResolvedContentType = type;
        this.AutoDetectConfirmed = true;
        this.AutoDetectConfirmedText = LocalizationManager.Strings.Import_AutoDetectConfirmedAsFormat(TypeName(type));
        this.ShowTypeChooser = false;
        this.ApplyHarvestDefaults(type);
        this.HarvestStepReady = true;
        return this.RunPreview();
    }

    static Band ClassifyConfidence(float confidence) =>
        confidence >= 0.85f ? Band.High : confidence >= 0.70f ? Band.Medium : Band.Low;

    public static string TypeName(ContentType type) => type switch
    {
        ContentType.Vocabulary => LocalizationManager.Strings.Import_ContentType_Vocabulary,
        ContentType.Phrases => LocalizationManager.Strings.Import_ContentType_Phrases,
        ContentType.Sentences => LocalizationManager.Strings.Import_ContentType_Sentences,
        ContentType.Transcript => LocalizationManager.Strings.Import_ContentType_Transcript,
        _ => type.ToString()
    };

    static string FormatConfidence(float confidence) => $"{confidence * 100:F0}%";

    // ---------- preview selection ----------

    bool selectAllUpdating;

    partial void OnSelectAllRowsChanged(bool value)
    {
        if (this.selectAllUpdating)
            return;

        foreach (var row in this.Rows.Where(r => r.IsSelectable))
            row.IsSelected = value;
    }

    void UpdateSelectedCount() =>
        this.SelectedCountText = $"{LocalizationManager.Strings.Import_SelectedCount}: {this.Rows.Count(r => r.IsSelected)} / {this.Rows.Count}";

    partial void OnTargetModeIndexChanged(int value) => this.ShowTitleValidationError = false;
    partial void OnNewResourceTitleChanged(string value) => this.ShowTitleValidationError = false;

    // ---------- commit ----------

    DedupMode SelectedDedupMode => this.DedupUpdate ? DedupMode.Update : this.DedupImportAll ? DedupMode.ImportAll : DedupMode.Skip;

    [RelayCommand]
    async Task CommitImport()
    {
        if (this.previewResult is null || this.View == "Committing")
            return;

        // validate harvest checkboxes
        var harvestValid = this.HarvestTranscript || this.HarvestSentences || this.HarvestPhrases || this.HarvestWords;
        this.ShowHarvestValidationError = !harvestValid;
        if (!harvestValid)
        {
            await toaster.DangerAsync(LocalizationManager.Strings.Import_HarvestValidationError);
            return;
        }

        if (this.IsNewTarget && String.IsNullOrWhiteSpace(this.NewResourceTitle))
        {
            this.ShowTitleValidationError = true;
            await toaster.DangerAsync(LocalizationManager.Strings.Import_ResourceTitleRequired);
            return;
        }

        if (this.IsExistingTarget && this.SelectedResource is null)
        {
            await toaster.DangerAsync(LocalizationManager.Strings.Import_SelectResourceRequired);
            return;
        }

        if (!this.Rows.Any(r => r.IsSelected))
        {
            await toaster.DangerAsync(LocalizationManager.Strings.Import_NoRowsSelected);
            return;
        }

        if (this.SelectedDedupMode == DedupMode.Update)
            _ = toaster.WarningAsync(LocalizationManager.Strings.Import_UpdateModeWarning);

        this.View = "Committing";
        try
        {
            var profile = await profileRepo.GetAsync();
            if (profile is null)
            {
                this.View = "Wizard";
                await toaster.DangerAsync(LocalizationManager.Strings.Import_ProfileNotFound);
                return;
            }

            var updatedPreview = new ContentImportPreview
            {
                Rows = this.Rows.Select(x => x.Row).ToList(),
                DetectedFormat = this.previewResult.DetectedFormat,
                DetectedContentType = this.previewResult.DetectedContentType,
                Warnings = this.previewResult.Warnings,
                SourceText = this.previewResult.SourceText
            };

            var target = this.IsNewTarget
                ? new ImportTarget
                {
                    Mode = ImportTargetMode.New,
                    NewResourceTitle = this.NewResourceTitle,
                    NewResourceDescription = this.NewResourceDescription,
                    TargetLanguage = this.TargetLanguage,
                    NativeLanguage = this.NativeLanguage
                }
                : new ImportTarget
                {
                    Mode = ImportTargetMode.Existing,
                    ExistingResourceId = this.SelectedResource!.Id
                };

            var commit = new ContentImportCommit
            {
                Preview = updatedPreview,
                Target = target,
                DedupMode = this.SelectedDedupMode,
                HarvestTranscript = this.HarvestTranscript,
                HarvestSentences = this.HarvestSentences,
                HarvestPhrases = this.HarvestPhrases,
                HarvestWords = this.HarvestWords,
                // the learner reviewed (and could edit) these rows
                ReviewedByLearner = true
            };

            var result = await importService.CommitImportAsync(commit);

            // keep it so coming back re-shows the results
            this.Completed = this.Store.Save(result).ToString();
            this.ShowResult(result);
            await toaster.SuccessAsync(LocalizationManager.Strings.Import_ImportSuccess);
        }
        catch (AiNotConfiguredException)
        {
            this.View = "Wizard";
            await AiSetup.Prompt(navigator, toaster);
        }
        catch (Exception ex)
        {
            this.View = "Wizard";
            logger.LogError(ex, "Failed to commit import");
            await toaster.DangerAsync($"{LocalizationManager.Strings.Import_CommitError}: {ex.Message}");
        }
    }

    void ShowResult(ContentImportResult result)
    {
        this.importResult = result;
        this.CreatedCount = result.CreatedCount;
        this.SkippedCount = result.SkippedCount;
        this.UpdatedCount = result.UpdatedCount;
        this.FailedCount = result.FailedCount;
        this.HasResultItems = result.Items.Count > 0;

        this.ResultFilters.Clear();
        this.ResultFilters.Add(new ResultFilter(null, $"{LocalizationManager.Strings.Import_FilterAll} {result.Items.Count}"));
        var statuses = new[]
        {
            (ImportItemStatus.Created, result.CreatedCount),
            (ImportItemStatus.Updated, result.UpdatedCount),
            (ImportItemStatus.Skipped, result.SkippedCount),
            (ImportItemStatus.Failed, result.FailedCount)
        };
        foreach (var (status, count) in statuses.Where(x => x.Item2 > 0))
            this.ResultFilters.Add(new ResultFilter(status, $"{ResultRow.StatusName(status)} {count}"));

        this.SelectedResultFilter = this.ResultFilters[0];
        this.View = "Complete";
    }

    partial void OnSelectedResultFilterChanged(ResultFilter? value)
    {
        this.ResultRows.Clear();
        var items = this.importResult?.Items ?? [];
        foreach (var item in items.Where(i => value?.Status is null || i.Status == value.Status))
            this.ResultRows.Add(new ResultRow(item));
    }

    [RelayCommand]
    Task ViewResource()
    {
        var id = this.importResult?.ResourceId;
        return String.IsNullOrEmpty(id) ? Task.CompletedTask : navigator.NavigateToResourceEdit(id);
    }

    [RelayCommand]
    Task OpenResultItem(ResultRow row) =>
        row.IsClickable
            ? navigator.NavigateToVocabularyWordEdit(row.Item.VocabularyWordId!)
            : Task.CompletedTask;

    [RelayCommand]
    void StartNewImport()
    {
        this.RawText = "";
        this.SourceStatus = "";
        this.ArticleUrl = "";
        this.IsSourceLocked = false;
        this.SelectedContentType = this.ContentTypes[0];
        this.SelectedDelimiter = this.Delimiters[0];
        this.HasHeaderRow = false;
        this.previewResult = null;
        this.HasPreview = false;
        this.Rows.Clear();
        this.Warnings.Clear();
        this.HasWarnings = false;
        this.selectAllUpdating = true;
        this.SelectAllRows = true;
        this.selectAllUpdating = false;
        this.TargetModeIndex = 0;
        this.NewResourceTitle = "";
        this.NewResourceDescription = "";
        this.SelectedResource = null;
        this.DedupSkip = true;
        this.DedupUpdate = false;
        this.DedupImportAll = false;
        this.importResult = null;
        this.Completed = null;
        this.ResultRows.Clear();
        this.ResultFilters.Clear();
        this.autoDetectResult = null;
        this.AutoDetectConfirmed = false;
        this.SetAutoBanner(null);
        this.ShowTypeChooser = false;
        this.ApplyHarvestDefaults(ContentType.Vocabulary);
        this.ShowHarvestValidationError = false;
        this.HarvestStepReady = false;
        this.View = "Wizard";
    }

    partial void OnIsSourceLockedChanged(bool value) => this.OnPropertyChanged(nameof(this.IsSourceEditable));
}
