using CommunityToolkit.Mvvm.ComponentModel;
using SentenceStudio.Models;

namespace SentenceStudio.Features.Vocabulary;

/// <summary>One choice of a filter shortcut (the original's &lt;option&gt;): the value written into the search, and its label.</summary>
public sealed record FilterOption(string Value, string Label)
{
    public override string ToString() => this.Label;
}

/// <summary>
/// One of the original's filter dropdowns (association, type, status, resource, tag, lemma, language, encoding) as a
/// chip group: picking a chip writes "type:value" into the search query, and the query decides which chip is picked.
/// </summary>
public partial class FilterCategory(string type, string title, Action<string, string> changed) : ObservableObject
{
    bool syncing;

    public string Type { get; } = type;
    public string Title { get; } = title;

    [ObservableProperty] public partial IReadOnlyList<FilterOption> Options { get; set; } = [];
    [ObservableProperty] public partial FilterOption? Selected { get; set; }
    [ObservableProperty] public partial bool IsAvailable { get; set; } = true;

    partial void OnSelectedChanged(FilterOption? value)
    {
        if (!this.syncing)
            changed(this.Type, value?.Value ?? "");
    }

    /// <summary>Shows <paramref name="value"/> (from the parsed query) as picked without writing the query again.</summary>
    public void Sync(string value)
    {
        this.syncing = true;
        try
        {
            this.Selected = String.IsNullOrEmpty(value)
                ? null
                : this.Options.FirstOrDefault(x => x.Value.Equals(value, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            this.syncing = false;
        }
    }
}

/// <summary>An active filter of the parsed query as a removable chip.</summary>
public sealed record ActiveFilter(FilterToken Token)
{
    public override string ToString() => $"{this.Token.Type}:{this.Token.Value}";
}

/// <summary>An autocomplete suggestion as a chip ("tag  travel (4)").</summary>
public sealed record SuggestionChip(AutocompleteSuggestion Suggestion)
{
    public override string ToString() => $"{this.Suggestion.Type}: {this.Suggestion.DisplayText}";
}
