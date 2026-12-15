using System.Collections.ObjectModel;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using Shiny;
using Shiny.Controls.Keyboard;
using Shiny.Maui.Controls;
using Shiny.Maui.Controls.Desktop.QuickEntry;
using Shiny.Maui.Controls.QuickEntry;

namespace SentenceStudio.Desktop;

/// <summary>
/// Quick lookup: Primary+Shift+K anywhere (a global hot key) or the tray's "Quick lookup…" brings the app forward and
/// opens Shiny's quick entry popup over the current page. Typing a Korean or English word lists the learner's own
/// vocabulary that matches and the words they looked up before (Writing and Reading record lookups); a word that is not
/// in their vocabulary gets "Add to vocabulary", which opens a new word with it filled in.
/// </summary>
/// <remarks>
/// The popup is the in-app presentation: the add-on's desktop window is built for MAUI's native window handlers and the
/// Skia hosts draw their own windows. The in-app overlay reads no keys of its own, so the popup's arrows, Enter and Escape
/// are keyboard shortcuts on the prompt.
/// </remarks>
[Singleton(AsSelf = true)]
public sealed class QuickLookupHost(
    IGlobalHotKeyService hotKeys,
    IQuickEntryService quickEntry,
    LearningResourceRepository resourceRepo,
    VocabularyLookupRepository lookupRepo,
    IPreferencesService preferences,
    INavigator navigator,
    SentenceStudioHost host,
    ILogger<QuickLookupHost> logger
) : IDisposable
{
    public const string HotKey = "Primary+Shift+K";
    const string FallbackHotKey = "Primary+Alt+K";
    const int MaxWords = 5;
    const int MaxLookups = 3;
    const int MaxRecent = 6;

    readonly ObservableCollection<PromptSuggestion> suggestions = [];
    IDisposable? hotKeyRegistration;
    PromptView? prompt;
    bool configured;
    IReadOnlyList<VocabularyWord> words = [];
    IReadOnlyList<VocabularyLookup> lookups = [];

    /// <summary>The accelerator that was claimed, or null when none could be (another app owns both).</summary>
    public string? ClaimedHotKey { get; private set; }


    public void Start()
    {
        if (this.hotKeyRegistration is not null || !hotKeys.IsSupported)
            return;

        // the global grammar has no Primary: Cmd on macOS, Ctrl elsewhere. The fallback when another app owns it.
        var claimed = new[] { HotKey, FallbackHotKey }
            .Select(Native)
            .Select(accelerator => (Accelerator: accelerator, Registration: hotKeys.Register(accelerator, this.Toggle)))
            .FirstOrDefault(x => x.Registration is not null);
        this.hotKeyRegistration = claimed.Registration;
        this.ClaimedHotKey = claimed.Registration is null ? null : claimed.Accelerator;

        if (this.hotKeyRegistration is null)
            logger.LogWarning("The quick lookup hot key could not be claimed; the tray's Quick lookup still opens it");
    }

    static string Native(string gesture) => gesture.Replace("Primary", OperatingSystem.IsMacOS() ? "Cmd" : "Ctrl");

    void Toggle()
    {
        if (quickEntry.IsOpen)
            quickEntry.Hide();
        else
            this.Show();
    }

    /// <summary>Brings the app forward and opens the popup.</summary>
    public void Show()
    {
        this.Configure();
        host.ActivateMainWindow?.Invoke();
        quickEntry.Show();
    }

    public void Hide() => quickEntry.Hide();

    void Configure()
    {
        if (this.configured)
            return;
        this.configured = true;

        var options = quickEntry.Options;
        options.Presentation = QuickEntryPresentation.InApp;
        options.Placement = QuickEntryPlacement.TopCenter;
        options.Width = 560;
        options.MaxHeight = 460;
        options.ContentFactory = this.BuildPrompt;
        quickEntry.Opened += this.OnOpened;
    }

    View BuildPrompt()
    {
        var view = new PromptView
        {
            Placeholder = LocalizationManager.Strings.Desktop_QuickLookupPlaceholder,
            Suggestions = this.suggestions,
            MaxVisibleSuggestions = MaxWords + MaxLookups + 1,
            ShowSubmitButton = true,
            ClearOnSubmit = true
        };
        // the app's own surface and text colours (AppStyles), light and dark, in place of Shiny's theme
        Themed(view, PromptView.SurfaceColorProperty, "Surface");
        Themed(view, PromptView.TextColorProperty, "Text");
        Themed(view, PromptView.SubtleTextColorProperty, "TextSecondary");
        Themed(view, PromptView.PlaceholderColorProperty, "TextSecondary");
        Themed(view, PromptView.OutlineColorProperty, "Border");
        Themed(view, PromptView.AccentColorProperty, "Primary");

        view.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == PromptView.TextProperty.PropertyName)
                this.Filter(view.Text);
        };
        view.Submitted += this.OnSubmitted;

        // the in-app overlay hands its content no keys: Escape, the arrows and Enter as shortcuts on the prompt, which
        // also keeps the app's own shortcuts out while it is open
        KeyboardShortcuts.SetIsModal(view, true);
        var shortcuts = KeyboardShortcuts.GetShortcuts(view);
        shortcuts.Add(Key("Esc", () => quickEntry.Hide()));
        shortcuts.Add(Key("Down", () => view.HandleKey(QuickEntryKey.ArrowDown)));
        shortcuts.Add(Key("Up", () => view.HandleKey(QuickEntryKey.ArrowUp)));
        shortcuts.Add(Key("Enter", () => view.HandleKey(QuickEntryKey.Enter)));

        this.prompt = view;
        return view;
    }

    static void Themed(BindableObject view, BindableProperty property, string key)
    {
        var resources = Microsoft.Maui.Controls.Application.Current?.Resources;
        if (resources is null)
            return;
        var hasLight = resources.TryGetValue(key, out var light);
        var hasDark = resources.TryGetValue(key + "Dark", out var dark);
        if (hasLight && light is Color lightColor)
            view.SetAppThemeColor(property, lightColor, hasDark && dark is Color darkColor ? darkColor : lightColor);
    }

    static KeyboardShortcut Key(string gesture, Action pressed)
    {
        var shortcut = new KeyboardShortcut { Gesture = gesture, TextInput = TextInputBehavior.Always };
        shortcut.Pressed += (_, _) => pressed();
        return shortcut;
    }

    void OnOpened(object? sender, EventArgs e) => _ = this.Load();

    /// <summary>The learner's words and lookups, read each time the popup opens.</summary>
    async Task Load()
    {
        var owner = preferences.Get("active_profile_id", String.Empty);
        if (String.IsNullOrWhiteSpace(owner))
        {
            this.words = [];
            this.lookups = [];
            this.Filter(this.prompt?.Text);
            return;
        }

        try
        {
            this.words = await resourceRepo.GetAllVocabularyWordsAsync();
            var page = await lookupRepo.GetRecentAsync(owner);
            this.lookups = page.Items.Select(x => x.Lookup).ToList();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Quick lookup could not read the vocabulary");
        }
        this.Filter(this.prompt?.Text);
    }

    /// <summary>Replaces the rows with those for <paramref name="text"/>.</summary>
    IReadOnlyList<PromptSuggestion> Filter(string? text)
    {
        var term = text?.Trim() ?? String.Empty;
        var rows = term.Length == 0 ? this.Recent() : this.Matches(term);

        this.suggestions.Clear();
        foreach (var row in rows)
            this.suggestions.Add(row);
        return rows;
    }

    List<PromptSuggestion> Recent() => this.lookups
        .Take(MaxRecent)
        .Select(this.LookupRow)
        .ToList();

    List<PromptSuggestion> Matches(string term)
    {
        var library = this.words
            .Where(w => Contains(w.TargetLanguageTerm, term) || Contains(w.NativeLanguageTerm, term))
            .OrderBy(w => Rank(w, term))
            .ThenBy(w => w.TargetLanguageTerm?.Length ?? 0)
            .Take(MaxWords)
            .ToList();

        var known = new HashSet<string>(this.words.Select(w => w.TargetLanguageTerm?.Trim() ?? String.Empty), StringComparer.OrdinalIgnoreCase);
        var history = this.lookups
            .Where(l => Contains(l.Text, term) || Contains(l.Translation, term))
            .Where(l => !known.Contains(l.TargetTerm.Trim()))
            .Take(MaxLookups);

        var rows = library.Select(WordRow).Concat(history.Select(this.LookupRow)).ToList();

        var exact = this.words.Any(w => Same(w.TargetLanguageTerm, term) || Same(w.NativeLanguageTerm, term));
        if (!exact)
            rows.Add(new PromptSuggestion(LocalizationManager.Strings.Desktop_QuickLookupAddFormat(term), LocalizationManager.Strings.Desktop_QuickLookupAddHint, "+", new AddWord(term)));
        return rows;
    }

    static PromptSuggestion WordRow(VocabularyWord word) => new(
        word.TargetLanguageTerm ?? String.Empty,
        $"{word.NativeLanguageTerm} · {LocalizationManager.Strings.Desktop_QuickLookupInLibrary}",
        "✓",
        word
    );

    PromptSuggestion LookupRow(VocabularyLookup lookup)
    {
        var inLibrary = this.words.Any(w => Same(w.TargetLanguageTerm, lookup.TargetTerm));
        return new(
            lookup.TargetTerm,
            $"{lookup.NativeTerm} · {(inLibrary ? LocalizationManager.Strings.Desktop_QuickLookupInLibrary : LocalizationManager.Strings.Desktop_QuickLookupLookedUp)}",
            inLibrary ? "✓" : "↺",
            lookup
        );
    }

    static int Rank(VocabularyWord word, string term)
    {
        if (Same(word.TargetLanguageTerm, term) || Same(word.NativeLanguageTerm, term))
            return 0;
        if (Starts(word.TargetLanguageTerm, term) || Starts(word.NativeLanguageTerm, term))
            return 1;
        return 2;
    }

    static bool Contains(string? value, string term) => value?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
    static bool Starts(string? value, string term) => value?.Trim().StartsWith(term, StringComparison.OrdinalIgnoreCase) == true;
    static bool Same(string? value, string term) => String.Equals(value?.Trim(), term, StringComparison.OrdinalIgnoreCase);

    void OnSubmitted(object? sender, PromptSubmittedEventArgs e)
    {
        var route = this.RouteFor(e.Suggestion, e.Text);
        if (route is null)
            return;

        quickEntry.Hide();
        _ = this.Navigate(route);
    }

    /// <summary>Where a chosen row (or Enter on typed text) goes.</summary>
    string? RouteFor(object? suggestion, string text)
    {
        switch (suggestion)
        {
            case VocabularyWord word:
                return $"VocabularyWordEdit?WordId={Uri.EscapeDataString(word.Id)}";

            case VocabularyLookup lookup:
                var owned = this.words.FirstOrDefault(w => Same(w.TargetLanguageTerm, lookup.TargetTerm));
                return owned is not null
                    ? $"VocabularyWordEdit?WordId={Uri.EscapeDataString(owned.Id)}"
                    : NewWord(lookup.TargetTerm);

            case AddWord add:
                return NewWord(add.Term);
        }

        // Enter on the typed text: the word when it is theirs, else a new one
        var term = text.Trim();
        if (term.Length == 0)
            return null;
        var match = this.words.FirstOrDefault(w => Same(w.TargetLanguageTerm, term) || Same(w.NativeLanguageTerm, term));
        return match is not null
            ? $"VocabularyWordEdit?WordId={Uri.EscapeDataString(match.Id)}"
            : NewWord(term);
    }

    static string NewWord(string term) => $"VocabularyWordEdit?WordId=0&InitialTargetTerm={Uri.EscapeDataString(term)}";

    async Task Navigate(string route)
    {
        try
        {
            await navigator.NavigateTo(route);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Quick lookup could not open {Route}", route);
        }
    }

    public void Dispose()
    {
        this.hotKeyRegistration?.Dispose();
        this.hotKeyRegistration = null;
        quickEntry.Opened -= this.OnOpened;
    }

    /// <summary>The "Add to vocabulary" row.</summary>
    sealed record AddWord(string Term);
}
