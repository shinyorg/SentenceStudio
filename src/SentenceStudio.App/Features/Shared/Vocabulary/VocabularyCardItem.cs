using CommunityToolkit.Mvvm.ComponentModel;
using Shiny.Maui.Controls;

namespace SentenceStudio.Features.Shared.Vocabulary;

/// <summary>
/// One word in a vocabulary list (the original Vocabulary page's VocabularyCardItem): the word, its resources, its
/// progress and encoding strength, and the mastery status the Known rule gives it in the learner's mode.
/// </summary>
public partial class VocabularyCardItem : ObservableObject
{
    static string T(string key) => LocalizationManager.Instance[key];

    public VocabularyWord Word { get; init; } = null!;
    public List<LearningResource> AssociatedResources { get; init; } = [];
    public VocabularyProgress? Progress { get; init; }
    public double EncodingScore { get; init; }
    public string EncodingLabel { get; init; } = "Basic";
    public LearningMode Mode { get; init; }

    [ObservableProperty] public partial bool IsSelected { get; set; }
    [ObservableProperty] public partial bool IsBulkMode { get; set; }

    /// <summary>Told when <see cref="IsSelected"/> changes (the list keeps its bulk selection).</summary>
    public Action<VocabularyCardItem>? SelectionChanged { get; set; }

    partial void OnIsSelectedChanged(bool value) => this.SelectionChanged?.Invoke(this);

    public bool IsKnown => VocabularyKnownRule.IsKnown(this.Progress, this.Mode);
    public VocabularyKnownSource KnownSource => VocabularyKnownRule.Source(this.Progress, this.Mode);
    public bool IsLearning => VocabularyKnownRule.IsLearning(this.Progress, this.Mode);
    public bool IsOrphaned => this.AssociatedResources.Count == 0;
    public bool IsAssociated => !this.IsOrphaned;

    /// <summary>The internal value the filters, counts and switches compare (not shown).</summary>
    public string StatusText => VocabularyKnownRule.Status(this.Progress, this.Mode) switch
    {
        LearningStatus.Known => "Known",
        LearningStatus.Learning => "Learning",
        _ => "Unknown"
    };

    // display
    public string TargetTerm => this.Word.TargetLanguageTerm ?? "";
    public string NativeTerm => this.Word.NativeLanguageTerm ?? "";
    public string Language => this.Word.Language ?? "";
    public bool HasLanguage => !String.IsNullOrWhiteSpace(this.Word.Language);
    public string Lemma => this.Word.Lemma ?? "";
    public bool HasLemma => !String.IsNullOrWhiteSpace(this.Word.Lemma);
    public string ResourcesText => LocalizationManager.Strings.Vocabulary_ResourcesCountFormat(this.AssociatedResources.Count);
    public string OrphanedText => LocalizationManager.Strings.Vocabulary_OrphanedBadge;

    // the Vocabulary list view's DataGrid columns: its cells bind to the column's PropertyName
    public double? Mastery => this.Progress?.MasteryScore;
    public int Resources => this.AssociatedResources.Count;
    public DateTime Updated => this.Word.UpdatedAt.ToLocalTime();

    public IReadOnlyList<string> TopTags => String.IsNullOrWhiteSpace(this.Word.Tags)
        ? []
        : this.Word.Tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(3).ToList();

    public string EncodingText => T(EncodingScoreHelper.GetLabelKey(this.EncodingLabel));
    public PillType EncodingPill => this.EncodingLabel switch
    {
        "Strong" => PillType.Success,
        "Good" => PillType.Warning,
        _ => PillType.None
    };

    public string StatusLabel => this.StatusText switch
    {
        "Known" => LocalizationManager.Strings.Vocabulary_Known,
        "Learning" => LocalizationManager.Strings.Vocabulary_Learning,
        _ => LocalizationManager.Strings.Vocabulary_Unknown
    };

    public PillType StatusPill => this.StatusText switch
    {
        "Known" => PillType.Success,
        "Learning" => PillType.Info,
        _ => PillType.None
    };

    // A word the learner marked Known may have no practice at all, so it must not claim any.
    public string StatusTooltip => this.StatusText switch
    {
        "Known" when this.KnownSource == VocabularyKnownSource.Learner => LocalizationManager.Strings.Vocabulary_StatusTooltipKnownByMark,
        "Known" => LocalizationManager.Strings.Vocabulary_StatusTooltipKnown,
        "Learning" => LocalizationManager.Strings.Vocabulary_StatusTooltipLearning,
        _ => LocalizationManager.Strings.Vocabulary_StatusTooltipUnknown
    };

    public static VocabularyCardItem Create(VocabularyWord word, IReadOnlySet<string> userResourceIds, VocabularyProgress? progress, LearningMode mode)
    {
        var exampleCount = word.ExampleSentences?.Count ?? 0;
        var (score, label) = EncodingScoreHelper.CalculateWithLabel(word, exampleCount);
        return new VocabularyCardItem
        {
            Word = word,
            AssociatedResources = word.LearningResources?.Where(r => userResourceIds.Contains(r.Id)).ToList() ?? [],
            Progress = progress,
            EncodingScore = score,
            EncodingLabel = label,
            Mode = mode
        };
    }
}
