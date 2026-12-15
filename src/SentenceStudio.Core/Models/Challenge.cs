using System.ComponentModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SentenceStudio.Shared.Models;

public partial class Challenge : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    
    [ObservableProperty]
    public partial string? SentenceText { get; set; }
    
    [ObservableProperty]
    public partial string? RecommendedTranslation { get; set; }
    
    public DateTime CreatedAt { get; set; }
    
    public DateTime UpdatedAt { get; set; }
    
    [Description("Includes all the English words to complete the full sentence, but only include the Korean if the word is necessary for a natural Korean sentence. Use the Korean dictionary form in the vocabulary array.")]
    public List<VocabularyWord>? Vocabulary { get; set; }
    
    [ObservableProperty]
    public partial string? VocabularyWord { get; set; }
    
    [ObservableProperty]
    public partial string? VocabularyWordAsUsed { get; set; }
    
    [Description("Five comma separated words from which the user can choose, including the correct vocabulary word.")]
    [ObservableProperty]
    public partial string? VocabularyWordGuesses { get; set; }
    
    [JsonIgnore]
    public UserActivity? UserActivity { get; set; }

    [JsonIgnore]
    public bool IsCurrent { get; set; }
}
