using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SentenceStudio.Features.Vocabulary;

/// <summary>A standing duplicate decision with its Undo.</summary>
public sealed class DuplicateDecisionItem
{
    public required VocabularyDuplicateDecisionSummary Decision { get; init; }
    public required string Text { get; init; }
    public string? Reason { get; init; }
    public bool HasReason => !String.IsNullOrWhiteSpace(this.Reason);
    public required ICommand UndoCommand { get; init; }
}

/// <summary>A review or blocked duplicate group as the cleanup panel shows it (rebuilt whenever a choice changes).</summary>
public sealed class DuplicateGroupItem
{
    public required VocabularyDuplicateGroup Group { get; init; }
    public string DisplayTerm => this.Group.DisplayTerm;
    public required string CopiesText { get; init; }
    public bool IsFocused { get; init; }
    public string? Differences { get; init; }
    public string? Suggestion { get; init; }
    public bool HasSuggestion => !String.IsNullOrWhiteSpace(this.Suggestion);
    public bool OffersChoice { get; init; }
    public string? BlockedReason { get; init; }
    public bool CanMerge { get; init; }
    public bool CanKeepApart { get; init; }
    public bool ShowMerge { get; init; } = true;
    public IReadOnlyList<DuplicateCopyItem> Copies { get; init; } = [];
    public required ICommand MergeCommand { get; init; }
    public ICommand? KeepApartCommand { get; init; }
    public ICommand? SkipCommand { get; init; }
}

/// <summary>One copy in a duplicate group: its include check, Keep / Current badges, details, Edit and Keep This.</summary>
public sealed partial class DuplicateCopyItem(Action<string> toggled) : ObservableObject
{
    public required string WordId { get; init; }
    public required string NativeTerm { get; init; }
    public required string Details { get; init; }
    public bool OffersChoice { get; init; }
    public bool IsKeeper { get; init; }
    public bool IsCurrent { get; init; }
    public bool CanKeepThis { get; init; }
    public bool IsEnabled { get; init; } = true;
    public required ICommand EditCommand { get; init; }
    public required ICommand KeepThisCommand { get; init; }

    bool included;
    public bool IsIncluded
    {
        get => this.included;
        set
        {
            if (this.SetProperty(ref this.included, value))
                toggled(this.WordId);
        }
    }

    /// <summary>Sets the check without reporting a toggle (when the item is built).</summary>
    public void Init(bool value) => this.included = value;
}
