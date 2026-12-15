using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.Generic;

namespace SentenceStudio.Shared.Models;

public partial class Sentence : ObservableObject
{
    // Observable properties for UI binding
    [ObservableProperty]
    public partial string? Problem { get; set; }

    [ObservableProperty]
    public partial string? Answer { get; set; }

    [ObservableProperty]
    public partial double Accuracy { get; set; }
    
    [ObservableProperty]
    public partial string? AccuracyExplanation { get; set; }

    [ObservableProperty]
    public partial double Fluency { get; set; }

    [ObservableProperty]
    public partial string? FluencyExplanation { get; set; }
    
    [ObservableProperty]
    public partial string? RecommendedSentence { get; set; }

    [ObservableProperty]
    public partial bool IsGrading { get; set; }
    
    // Other properties
    public string? GrammarNotes { get; set; }
    public List<string>? Vocabulary { get; set; }

    // Constructors
    public Sentence() { }
    
    public Sentence(string problem)
    {
        Problem = problem;
        Vocabulary = new List<string>();
    }
}
