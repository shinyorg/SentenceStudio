using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Shared.Vocabulary;

/// <summary>A speech register choice with its localized label.</summary>
public sealed record RegisterOption(SpeechRegister Register, string Label)
{
    public override string ToString() => this.Label;

    public static string LabelFor(SpeechRegister r) => r switch
    {
        SpeechRegister.FormalPolite => LocalizationManager.Strings.Register_FormalPolite,
        SpeechRegister.InformalPolite => LocalizationManager.Strings.Register_InformalPolite,
        SpeechRegister.Casual => LocalizationManager.Strings.Register_Casual,
        SpeechRegister.PlainWritten => LocalizationManager.Strings.Register_PlainWritten,
        _ => LocalizationManager.Strings.Register_Unspecified
    };

    public static IReadOnlyList<RegisterOption> All { get; } = Enum.GetValues<SpeechRegister>().Select(r => new RegisterOption(r, LabelFor(r))).ToList();
}

/// <summary>A saved or suggested example sentence as the section shows and edits it.</summary>
public partial class ExampleSentenceItem(ExampleSentence sentence) : ObservableObject
{

    public ExampleSentence Sentence { get; } = sentence;

    [ObservableProperty] public partial bool IsEditing { get; set; }
    [ObservableProperty] public partial string EditTarget { get; set; } = sentence.TargetSentence;
    [ObservableProperty] public partial string EditNative { get; set; } = sentence.NativeSentence ?? "";
    [ObservableProperty] public partial RegisterOption? EditRegister { get; set; }

    public bool IsNotEditing => !this.IsEditing;
    partial void OnIsEditingChanged(bool value) => this.OnPropertyChanged(nameof(this.IsNotEditing));

    public string TargetSentence => this.Sentence.TargetSentence;
    public string? NativeSentence => this.Sentence.NativeSentence;
    public bool HasNative => !String.IsNullOrWhiteSpace(this.Sentence.NativeSentence);
    public bool IsCore => this.Sentence.IsCore;
    public bool IsFlagged => this.Sentence.IsFlagged;
    public string CoreText => LocalizationManager.Strings.RefSentences_Core;
    public string FlaggedText => LocalizationManager.Strings.RefSentences_Flagged;

    public string? SourceText => this.Sentence.Source switch
    {
        ExampleSentenceSource.AiGenerated => LocalizationManager.Strings.RefSentences_SourceAi,
        ExampleSentenceSource.UserAuthored => LocalizationManager.Strings.RefSentences_SourceUser,
        ExampleSentenceSource.FromReading => LocalizationManager.Strings.RefSentences_SourceReading,
        _ => null
    };
    public bool HasSource => this.SourceText is not null;
    public string RegisterText => RegisterOption.LabelFor(this.Sentence.Register);
    public bool HasRegister => this.Sentence.Register != SpeechRegister.Unspecified;
    public string DifficultyText => $"Lv {this.Sentence.DifficultyLevel}";
    public bool HasDifficulty => this.Sentence.DifficultyLevel is not null;

    /// <summary>Re-reads the sentence after it changed.</summary>
    public void Refresh() => this.OnPropertyChanged(String.Empty);
}

/// <summary>
/// The original ReferenceSentencesSection: a word's example sentences — add your own, generate suggestions with AI and
/// keep the good ones, set the core example, edit, flag and delete. Host it with <see cref="ReferenceSentencesView"/>
/// and call <see cref="Load"/> with the word.
/// </summary>
public partial class ReferenceSentencesViewModel(
    ExampleSentenceRepository repository,
    VocabularyExampleGenerationService exampleGen,
    IDialogs dialogs,
    INavigator navigator,
    IToaster toaster,
    ILogger<ReferenceSentencesViewModel> logger
) : ObservableObject
{

    VocabularyWord word = new();
    string nativeLanguage = "English";
    string targetLanguage = "Korean";

    /// <summary>Told the number of saved sentences whenever it changes (the word's encoding strength uses it).</summary>
    public Action<int>? CountChanged { get; set; }

    public ObservableCollection<ExampleSentenceItem> Sentences { get; } = [];
    public ObservableCollection<ExampleSentenceItem> Suggestions { get; } = [];
    public IReadOnlyList<RegisterOption> Registers => RegisterOption.All;

    [ObservableProperty] public partial bool IsGenerating { get; set; }
    [ObservableProperty] public partial string NewTarget { get; set; } = "";
    [ObservableProperty] public partial string NewNative { get; set; } = "";
    [ObservableProperty] public partial RegisterOption? NewRegister { get; set; } = RegisterOption.All[0];

    public string GenerateText => this.IsGenerating ? LocalizationManager.Strings.RefSentences_Generating : LocalizationManager.Strings.RefSentences_Generate;
    public bool HasSuggestions => this.Suggestions.Count > 0;
    public bool IsEmpty => this.Sentences.Count == 0 && this.Suggestions.Count == 0;

    partial void OnIsGeneratingChanged(bool value) => this.OnPropertyChanged(nameof(this.GenerateText));

    void NotifyLists()
    {
        this.OnPropertyChanged(nameof(this.HasSuggestions));
        this.OnPropertyChanged(nameof(this.IsEmpty));
    }

    public async Task Load(VocabularyWord word, string nativeLanguage, string targetLanguage)
    {
        this.word = word;
        this.nativeLanguage = nativeLanguage;
        this.targetLanguage = targetLanguage;
        try
        {
            var sentences = await repository.GetByVocabularyWordIdAsync(word.Id);
            this.SetSentences(sentences);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load example sentences for word {WordId}", word.Id);
        }
    }

    void SetSentences(IEnumerable<ExampleSentence> sentences)
    {
        var ordered = sentences.OrderByDescending(s => s.IsCore).ThenBy(s => s.CreatedAt).ToList();
        this.Sentences.Clear();
        foreach (var s in ordered)
            this.Sentences.Add(new ExampleSentenceItem(s));
        this.NotifyLists();
    }

    void Reorder() => this.SetSentences(this.Sentences.Select(x => x.Sentence).ToList());

    void NotifyCount() => this.CountChanged?.Invoke(this.Sentences.Count);

    [RelayCommand]
    async Task Generate()
    {
        if (this.IsGenerating)
            return;

        this.IsGenerating = true;
        try
        {
            var drafts = await exampleGen.GenerateSuggestionsAsync(this.word, this.nativeLanguage, this.targetLanguage, count: 4);
            if (drafts.Count == 0)
            {
                _ = toaster.DangerAsync(LocalizationManager.Strings.RefSentences_GenerateFailed);
                return;
            }
            foreach (var d in drafts)
                this.Suggestions.Add(new ExampleSentenceItem(d));
            this.NotifyLists();
        }
        catch (AiNotConfiguredException ex)
        {
            if (await dialogs.Confirm(LocalizationManager.Strings.Nav_Settings, ex.Message, LocalizationManager.Strings.Nav_Settings, LocalizationManager.Strings.Common_Cancel))
                await navigator.NavigateTo("//Settings");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Example generation failed for word {WordId}", this.word.Id);
            _ = toaster.DangerAsync(LocalizationManager.Strings.RefSentences_GenerateFailed);
        }
        finally
        {
            this.IsGenerating = false;
        }
    }

    [RelayCommand]
    async Task Keep(ExampleSentenceItem item)
    {
        if (String.IsNullOrWhiteSpace(item.EditTarget))
            return;

        var s = item.Sentence;
        s.TargetSentence = item.EditTarget.Trim();
        s.NativeSentence = String.IsNullOrWhiteSpace(item.EditNative) ? null : item.EditNative.Trim();
        s.Status = ExampleSentenceStatus.Curated;
        try
        {
            var saved = await repository.CreateAsync(s);
            this.Suggestions.Remove(item);
            this.Sentences.Add(new ExampleSentenceItem(saved));
            this.NotifyLists();
            _ = toaster.SuccessAsync(LocalizationManager.Strings.RefSentences_Kept);
            this.NotifyCount();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to keep an example sentence");
            _ = toaster.DangerAsync(LocalizationManager.Strings.Common_SaveFailedFormat(ex.Message));
        }
    }

    [RelayCommand]
    void Discard(ExampleSentenceItem item)
    {
        this.Suggestions.Remove(item);
        this.NotifyLists();
    }

    [RelayCommand]
    async Task AddManual()
    {
        if (String.IsNullOrWhiteSpace(this.NewTarget))
            return;

        var s = new ExampleSentence
        {
            VocabularyWordId = this.word.Id,
            TargetSentence = this.NewTarget.Trim(),
            NativeSentence = String.IsNullOrWhiteSpace(this.NewNative) ? null : this.NewNative.Trim(),
            Source = ExampleSentenceSource.UserAuthored,
            Status = ExampleSentenceStatus.Curated,
            Register = this.NewRegister?.Register ?? SpeechRegister.Unspecified,
            IsCore = this.Sentences.Count == 0
        };
        try
        {
            var saved = await repository.CreateAsync(s);
            this.Sentences.Add(new ExampleSentenceItem(saved));
            this.NewTarget = "";
            this.NewNative = "";
            this.NewRegister = RegisterOption.All[0];
            this.NotifyLists();
            _ = toaster.SuccessAsync(LocalizationManager.Strings.RefSentences_Saved);
            this.NotifyCount();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to add an example sentence");
            _ = toaster.DangerAsync(LocalizationManager.Strings.Common_SaveFailedFormat(ex.Message));
        }
    }

    /// <summary>The ⋮ menu (the original's dropdown): set core, edit, flag, delete.</summary>
    [RelayCommand]
    async Task Actions(ExampleSentenceItem item)
    {
        var setCore = LocalizationManager.Strings.RefSentences_SetCore;
        var edit = LocalizationManager.Strings.RefSentences_Edit;
        var flag = item.IsFlagged ? LocalizationManager.Strings.RefSentences_Unflag : LocalizationManager.Strings.RefSentences_Flag;
        var delete = LocalizationManager.Strings.RefSentences_Delete;
        var choice = await dialogs.ActionSheet(LocalizationManager.Strings.RefSentences_Actions, LocalizationManager.Strings.Common_Cancel, delete, setCore, edit, flag);

        if (choice == setCore)
            await this.SetCore(item);
        else if (choice == edit)
            this.StartEdit(item);
        else if (choice == flag)
            await this.ToggleFlag(item);
        else if (choice == delete)
            await this.Delete(item);
    }

    void StartEdit(ExampleSentenceItem item)
    {
        foreach (var other in this.Sentences)
            other.IsEditing = false;
        item.EditTarget = item.Sentence.TargetSentence;
        item.EditNative = item.Sentence.NativeSentence ?? "";
        item.EditRegister = this.Registers.FirstOrDefault(r => r.Register == item.Sentence.Register);
        item.IsEditing = true;
    }

    [RelayCommand]
    void CancelEdit(ExampleSentenceItem item) => item.IsEditing = false;

    [RelayCommand]
    async Task SaveEdit(ExampleSentenceItem item)
    {
        if (String.IsNullOrWhiteSpace(item.EditTarget))
            return;

        var s = item.Sentence;
        s.TargetSentence = item.EditTarget.Trim();
        s.NativeSentence = String.IsNullOrWhiteSpace(item.EditNative) ? null : item.EditNative.Trim();
        s.Register = item.EditRegister?.Register ?? SpeechRegister.Unspecified;
        try
        {
            await repository.UpdateAsync(s);
            item.IsEditing = false;
            item.Refresh();
            _ = toaster.SuccessAsync(LocalizationManager.Strings.RefSentences_Saved);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save an example sentence");
            _ = toaster.DangerAsync(LocalizationManager.Strings.Common_SaveFailedFormat(ex.Message));
        }
    }

    async Task SetCore(ExampleSentenceItem item)
    {
        var makeCore = !item.IsCore;
        await repository.SetCoreAsync(item.Sentence.Id, makeCore);
        // one core example at most
        if (makeCore)
        {
            foreach (var other in this.Sentences)
                other.Sentence.IsCore = other.Sentence.Id == item.Sentence.Id;
        }
        else
        {
            item.Sentence.IsCore = false;
        }
        this.Reorder();
    }

    async Task ToggleFlag(ExampleSentenceItem item)
    {
        item.Sentence.IsFlagged = !item.Sentence.IsFlagged;
        await repository.UpdateAsync(item.Sentence);
        item.Refresh();
    }

    async Task Delete(ExampleSentenceItem item)
    {
        await repository.DeleteAsync(item.Sentence.Id);
        this.Sentences.Remove(item);
        this.NotifyLists();
        _ = toaster.SuccessAsync(LocalizationManager.Strings.RefSentences_Deleted);
        this.NotifyCount();
    }
}
