using System.Text;
using System.Windows.Input;
using Shiny.Maui.Controls;

namespace SentenceStudio.Controls;

/// <summary>
/// The original's Shared/InteractiveText: a passage split into sentences and words, each word tappable for lookup.
/// Words in <see cref="VocabularyWords"/> are coloured and underlined (focus words also shaded); the sentence at
/// <see cref="SelectedSentenceIndex"/> is highlighted and, with <see cref="AutoScrollToSelection"/>, scrolled into view
/// in the nearest <see cref="ScrollView"/>. A tap on a word runs <see cref="WordTappedCommand"/> (string) or
/// <see cref="VocabularyWordTappedCommand"/> (<see cref="VocabularyWord"/>); a tap on punctuation runs
/// <see cref="SentenceTappedCommand"/> and a double tap anywhere in a sentence <see cref="SentenceDoubleTappedCommand"/> (int index).
/// </summary>
public class InteractiveText : ContentView
{
    public static readonly BindableProperty SentencesProperty = BindableProperty.Create(nameof(Sentences), typeof(IList<string>), typeof(InteractiveText), null, propertyChanged: Rebuild);
    public static readonly BindableProperty TextProperty = BindableProperty.Create(nameof(Text), typeof(string), typeof(InteractiveText), "", propertyChanged: Rebuild);
    public static readonly BindableProperty VocabularyWordsProperty = BindableProperty.Create(nameof(VocabularyWords), typeof(IList<VocabularyWord>), typeof(InteractiveText), null, propertyChanged: Rebuild);
    public static readonly BindableProperty FocusVocabularyIdsProperty = BindableProperty.Create(nameof(FocusVocabularyIds), typeof(IEnumerable<string>), typeof(InteractiveText), null, propertyChanged: Rebuild);
    public static readonly BindableProperty TextSizeProperty = BindableProperty.Create(nameof(TextSize), typeof(double), typeof(InteractiveText), 18.0, propertyChanged: Rebuild);
    public static readonly BindableProperty SelectedSentenceIndexProperty = BindableProperty.Create(nameof(SelectedSentenceIndex), typeof(int), typeof(InteractiveText), -1, propertyChanged: (b, o, n) => ((InteractiveText)b).OnSelectionChanged((int)o, (int)n));
    public static readonly BindableProperty AutoScrollToSelectionProperty = BindableProperty.Create(nameof(AutoScrollToSelection), typeof(bool), typeof(InteractiveText), true);
    public static readonly BindableProperty WordTappedCommandProperty = BindableProperty.Create(nameof(WordTappedCommand), typeof(ICommand), typeof(InteractiveText));
    public static readonly BindableProperty VocabularyWordTappedCommandProperty = BindableProperty.Create(nameof(VocabularyWordTappedCommand), typeof(ICommand), typeof(InteractiveText));
    public static readonly BindableProperty SentenceTappedCommandProperty = BindableProperty.Create(nameof(SentenceTappedCommand), typeof(ICommand), typeof(InteractiveText));
    public static readonly BindableProperty SentenceDoubleTappedCommandProperty = BindableProperty.Create(nameof(SentenceDoubleTappedCommand), typeof(ICommand), typeof(InteractiveText));

    public IList<string>? Sentences { get => (IList<string>?)this.GetValue(SentencesProperty); set => this.SetValue(SentencesProperty, value); }
    /// <summary>One block of text, used when <see cref="Sentences"/> is empty.</summary>
    public string Text { get => (string)this.GetValue(TextProperty); set => this.SetValue(TextProperty, value); }
    public IList<VocabularyWord>? VocabularyWords { get => (IList<VocabularyWord>?)this.GetValue(VocabularyWordsProperty); set => this.SetValue(VocabularyWordsProperty, value); }
    public IEnumerable<string>? FocusVocabularyIds { get => (IEnumerable<string>?)this.GetValue(FocusVocabularyIdsProperty); set => this.SetValue(FocusVocabularyIdsProperty, value); }
    public double TextSize { get => (double)this.GetValue(TextSizeProperty); set => this.SetValue(TextSizeProperty, value); }
    public int SelectedSentenceIndex { get => (int)this.GetValue(SelectedSentenceIndexProperty); set => this.SetValue(SelectedSentenceIndexProperty, value); }
    public bool AutoScrollToSelection { get => (bool)this.GetValue(AutoScrollToSelectionProperty); set => this.SetValue(AutoScrollToSelectionProperty, value); }
    public ICommand? WordTappedCommand { get => (ICommand?)this.GetValue(WordTappedCommandProperty); set => this.SetValue(WordTappedCommandProperty, value); }
    public ICommand? VocabularyWordTappedCommand { get => (ICommand?)this.GetValue(VocabularyWordTappedCommandProperty); set => this.SetValue(VocabularyWordTappedCommandProperty, value); }
    public ICommand? SentenceTappedCommand { get => (ICommand?)this.GetValue(SentenceTappedCommandProperty); set => this.SetValue(SentenceTappedCommandProperty, value); }
    public ICommand? SentenceDoubleTappedCommand { get => (ICommand?)this.GetValue(SentenceDoubleTappedCommandProperty); set => this.SetValue(SentenceDoubleTappedCommandProperty, value); }

    readonly ShinyFlexLayout flex = new()
    {
        Direction = Microsoft.Maui.Layouts.FlexDirection.Row,
        Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap,
        AlignItems = Microsoft.Maui.Layouts.FlexAlignItems.Center,
        AlignContent = Microsoft.Maui.Layouts.FlexAlignContent.Start
    };
    readonly List<List<Label>> sentenceViews = [];
    bool rebuildQueued;

    public InteractiveText()
    {
        this.Content = this.flex;
    }

    static void Rebuild(BindableObject b, object o, object n) => ((InteractiveText)b).QueueRebuild();

    void QueueRebuild()
    {
        // several properties usually change together (sentences, words, focus ids): build once
        if (this.rebuildQueued)
            return;
        this.rebuildQueued = true;
        this.Dispatcher.Dispatch(() =>
        {
            this.rebuildQueued = false;
            this.Build();
        });
    }

    sealed record Token(string Text, bool IsWord, VocabularyWord? Vocabulary, bool IsFocus, bool HasSpaceAfter);

    void Build()
    {
        this.flex.Children.Clear();
        this.sentenceViews.Clear();

        var vocab = new Dictionary<string, VocabularyWord>(StringComparer.OrdinalIgnoreCase);
        var usable = (this.VocabularyWords ?? []).Where(x => !String.IsNullOrEmpty(x.TargetLanguageTerm));
        foreach (var vw in usable)
            vocab[vw.TargetLanguageTerm!] = vw;

        var focus = (this.FocusVocabularyIds ?? []).ToHashSet(StringComparer.Ordinal);
        var sentences = this.Sentences is { Count: > 0 } list
            ? list.Where(x => x != "PARAGRAPH_BREAK").ToList()
            : String.IsNullOrEmpty(this.Text) ? [] : [this.Text];

        var size = this.TextSize;
        this.flex.RowSpacing = size * 0.45;

        for (var si = 0; si < sentences.Count; si++)
        {
            var views = new List<Label>();
            var tokens = Tokenize(sentences[si], vocab, focus);
            foreach (var token in tokens)
            {
                var label = this.CreateLabel(token, si, size);
                views.Add(label);
                this.flex.Children.Add(label);
            }
            // the gap between sentences
            if (views.Count > 0)
                views[^1].Padding = new Thickness(views[^1].Padding.Left, 0, size * 0.3, 0);
            this.sentenceViews.Add(views);
        }
        this.ApplySelection(this.SelectedSentenceIndex, true);
    }

    static List<Token> Tokenize(string sentence, Dictionary<string, VocabularyWord> vocab, HashSet<string> focus)
    {
        var raw = new List<string>();
        var current = new StringBuilder();
        var inWord = false;
        foreach (var c in sentence)
        {
            var isWordChar = Char.IsLetterOrDigit(c) || c == '\'' || c == '’';
            if (isWordChar != inWord && current.Length > 0)
            {
                raw.Add(current.ToString());
                current.Clear();
            }
            inWord = isWordChar;
            current.Append(c);
        }
        if (current.Length > 0)
            raw.Add(current.ToString());

        // whitespace is not drawn as a token: it becomes the gap after the token before it
        var tokens = new List<Token>();
        for (var i = 0; i < raw.Count; i++)
        {
            var text = raw[i].Trim();
            var spaceAfter = raw[i].Length > 0 && Char.IsWhiteSpace(raw[i][^1]);
            if (text.Length == 0)
            {
                if (tokens.Count > 0)
                    tokens[^1] = tokens[^1] with { HasSpaceAfter = true };
            }
            else
            {
                var isWord = text.Any(Char.IsLetterOrDigit);
                var word = isWord && vocab.TryGetValue(text, out var vw) ? vw : null;
                tokens.Add(new Token(text, isWord, word, word != null && focus.Contains(word.Id), spaceAfter));
            }
        }
        return tokens;
    }

    Label CreateLabel(Token token, int sentenceIndex, double size)
    {
        var label = new Label
        {
            Text = token.Text,
            FontSize = size,
            Padding = new Thickness(1, 0, token.HasSpaceAfter ? size * 0.3 : 1, 0),
            LineBreakMode = LineBreakMode.NoWrap
        };
        label.SetAppThemeColor(Label.TextColorProperty, Color("Text"), Color("TextDark"));

        if (token.Vocabulary != null)
        {
            label.FontAttributes = FontAttributes.Bold;
            label.TextDecorations = TextDecorations.Underline;
            label.SetAppThemeColor(Label.TextColorProperty, Color("Secondary"), Color("SecondaryDark"));
        }

        if (token.IsFocus)
        {
            var dark = Microsoft.Maui.Controls.Application.Current?.RequestedTheme == Microsoft.Maui.ApplicationModel.AppTheme.Dark;
            label.BackgroundColor = Color(dark ? "PrimaryDark" : "Primary").WithAlpha(0.10f);
        }

        var doubleTap = new TapGestureRecognizer { NumberOfTapsRequired = 2 };
        doubleTap.Tapped += (_, _) => Run(this.SentenceDoubleTappedCommand, sentenceIndex);
        label.GestureRecognizers.Add(doubleTap);

        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) =>
        {
            if (token.Vocabulary != null)
                Run(this.VocabularyWordTappedCommand, token.Vocabulary);
            else if (token.IsWord)
                Run(this.WordTappedCommand, token.Text);
            else
                Run(this.SentenceTappedCommand, sentenceIndex);
        };
        label.GestureRecognizers.Add(tap);
        label.BindingContext = token;
        return label;
    }

    static void Run(ICommand? command, object parameter)
    {
        if (command?.CanExecute(parameter) == true)
            command.Execute(parameter);
    }

    void OnSelectionChanged(int oldIndex, int newIndex)
    {
        this.ApplySelection(oldIndex, false);
        this.ApplySelection(newIndex, true);
        if (newIndex >= 0 && newIndex < this.sentenceViews.Count && this.sentenceViews[newIndex].Count > 0 && this.AutoScrollToSelection)
            _ = this.ScrollIntoView(this.sentenceViews[newIndex][0]);
    }

    void ApplySelection(int index, bool selected)
    {
        if (index < 0 || index >= this.sentenceViews.Count)
            return;

        var dark = Microsoft.Maui.Controls.Application.Current?.RequestedTheme == Microsoft.Maui.ApplicationModel.AppTheme.Dark;
        var primary = Color(dark ? "PrimaryDark" : "Primary");
        foreach (var label in this.sentenceViews[index])
        {
            var token = (Token)label.BindingContext;
            label.BackgroundColor = selected
                ? primary.WithAlpha(0.14f)
                : token.IsFocus ? primary.WithAlpha(0.10f) : Colors.Transparent;
        }
    }

    async Task ScrollIntoView(Element element)
    {
        var parent = this.Parent;
        while (parent != null && parent is not ScrollView)
            parent = parent.Parent;

        if (parent is ScrollView scroll)
        {
            try
            {
                await scroll.ScrollToAsync(element, ScrollToPosition.Center, true);
            }
            catch (Exception)
            {
                // scrolling is a nicety; a view not laid out yet just stays where it is
            }
        }
    }

    static Color Color(string key)
        => Microsoft.Maui.Controls.Application.Current?.Resources.TryGetValue(key, out var value) == true && value is Color c ? c : Colors.Gray;
}
