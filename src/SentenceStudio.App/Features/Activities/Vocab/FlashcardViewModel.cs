using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SentenceStudio.Fonts;
using SentenceStudio.Services.Progress;
using SentenceStudio.Features.Activities.Language;
using Shiny;
using static SentenceStudio.Features.Activities.Vocab.VocabText;

namespace SentenceStudio.Features.Activities.Vocab;

/// <summary>One answered card in the flashcard summary.</summary>
public record FlashcardResult(PlanPreviewWord Word, bool WasCorrect)
{
    public string Icon => this.WasCorrect ? MaterialSymbolsFont.Check_circle : MaterialSymbolsFont.Cancel;
}

/// <summary>
/// The original's /flashcard-activity: the daily plan's preview words as cards. Tap flips a card; swipe right (or
/// Correct) and left (or Incorrect) record it; a summary follows the last card.
/// </summary>
[ShellMap<FlashcardPage>("Flashcards")]
public partial class FlashcardViewModel(INavigator navigator, IProgressService planProgressService) : ObservableObject, IPageLifecycleAware, IQueryAttributable
{
    public const double SwipeThreshold = 110d;
    const double SwipeThrowDistance = 560d;

    [ShellProperty(required: false)] public string? date { get; set; }

    /// <summary>String routes ("Flashcards?date=...") carry the original's query names; they don't reach [ShellProperty] on their own.</summary>
    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        this.date = QueryArgs.Text(query, nameof(this.date)) ?? this.date;
    }


    readonly List<FlashcardResult> results = new();
    List<PlanPreviewWord> words = new();
    bool started;

    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool ShowSummary { get; set; }
    [ObservableProperty] public partial bool IsFlipped { get; set; }
    [ObservableProperty] public partial string? LoadError { get; set; }
    [ObservableProperty] public partial int CurrentIndex { get; set; }
    [ObservableProperty] public partial double DragOffsetX { get; set; }
    [ObservableProperty] public partial bool IsSwipeAnimating { get; set; }

    public IReadOnlyList<FlashcardResult> Results => this.results.ToList();
    PlanPreviewWord? CurrentWord => this.CurrentIndex >= 0 && this.CurrentIndex < this.words.Count ? this.words[this.CurrentIndex] : null;
    public bool HasLoadError => !string.IsNullOrWhiteSpace(this.LoadError);
    public bool ShowCard => !this.IsBusy && !this.HasLoadError && !this.ShowSummary && this.CurrentWord != null;
    public string CardText => this.CurrentWord is { } w ? (this.IsFlipped ? w.NativeTerm : w.TargetTerm) : "";
    public string CardCounter => $"Card {this.CurrentIndex + 1} / {this.words.Count}";
    public int CorrectCount => this.results.Count(r => r.WasCorrect);
    public int IncorrectCount => this.results.Count(r => !r.WasCorrect);
    public int TotalCount => this.results.Count;
    public string CorrectText => $"{this.CorrectCount} {LocalizationManager.Strings.Common_Correct}";
    public string IncorrectText => $"{this.IncorrectCount} {LocalizationManager.Strings.Common_Incorrect}";
    public double CardRotation => Math.Clamp(this.DragOffsetX / 18d, -18d, 18d);
    public bool CanSwipe => !this.IsSwipeAnimating;

    partial void OnDragOffsetXChanged(double value) => this.OnPropertyChanged(nameof(this.CardRotation));
    partial void OnIsSwipeAnimatingChanged(bool value) => this.OnPropertyChanged(nameof(this.CanSwipe));

    public async void OnAppearing()
    {
        if (this.started)
            return;
        this.started = true;
        this.IsBusy = true;
        try
        {
            var plan = await planProgressService.GetCachedPlanAsync(this.ResolvePlanDate());
            var preview = plan?.Narrative?.VocabInsight?.PreviewWords;
            if (preview == null || !preview.Any())
            {
                this.LoadError = "No flashcard preview vocabulary is available for this daily plan.";
                return;
            }

            this.words = preview
                .Where(w => !string.IsNullOrWhiteSpace(w.TargetTerm) && !string.IsNullOrWhiteSpace(w.NativeTerm))
                .ToList();
            if (!this.words.Any())
                this.LoadError = "No flashcard preview vocabulary is available for this daily plan.";
        }
        catch (Exception ex)
        {
            this.LoadError = ex.Message;
        }
        finally
        {
            this.IsBusy = false;
            this.Refresh();
        }
    }

    public void OnDisappearing() { }

    DateTime ResolvePlanDate() =>
        !string.IsNullOrWhiteSpace(this.date) && DateTime.TryParse(this.date, out var parsed) ? parsed.Date : DateTime.UtcNow.Date;

    void Refresh() => this.OnPropertyChanged(string.Empty);

    /// <summary>A pan on the card (the original's pointer events): a long one swipes it; a tap (its own gesture) flips it.</summary>
    public async Task OnPanCompleted(double totalX)
    {
        if (this.IsSwipeAnimating)
            return;
        if (Math.Abs(totalX) >= SwipeThreshold)
        {
            await this.AnimateSwipeAsync(totalX > 0);
            return;
        }
        this.DragOffsetX = 0;
    }

    public void OnPanRunning(double totalX)
    {
        if (!this.IsSwipeAnimating)
            this.DragOffsetX = totalX;
    }

    [RelayCommand]
    void Flip()
    {
        if (this.IsSwipeAnimating)
            return;
        this.IsFlipped = !this.IsFlipped;
        this.OnPropertyChanged(nameof(this.CardText));
    }

    [RelayCommand]
    Task Swipe(bool wasCorrect) => this.AnimateSwipeAsync(wasCorrect);

    async Task AnimateSwipeAsync(bool wasCorrect)
    {
        if (this.CurrentWord is null || this.IsSwipeAnimating)
            return;

        this.IsSwipeAnimating = true;
        this.DragOffsetX = wasCorrect ? SwipeThrowDistance : -SwipeThrowDistance;
        await Task.Delay(160);
        this.RecordAnswer(wasCorrect);
        this.DragOffsetX = 0;
        this.IsSwipeAnimating = false;
        this.Refresh();
    }

    void RecordAnswer(bool wasCorrect)
    {
        if (this.CurrentWord is null)
            return;
        this.results.Add(new FlashcardResult(this.CurrentWord, wasCorrect));
        this.IsFlipped = false;
        this.CurrentIndex++;
        if (this.CurrentIndex >= this.words.Count)
            this.ShowSummary = true;
    }

    [RelayCommand]
    Task GoBack() => navigator.GoBack();
}
