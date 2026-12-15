using System.Text.Json.Serialization;
namespace SentenceStudio.Shared.Models;

public class ResourceVocabularyMapping
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string ResourceId { get; set; } = string.Empty;
    public string VocabularyWordId { get; set; } = string.Empty;
    
    // Navigation properties
    [JsonIgnore]
    public LearningResource Resource { get; set; } = null!;
    [JsonIgnore]
    public VocabularyWord VocabularyWord { get; set; } = null!;
    
    // Timestamps for tracking
    // public DateTime CreatedAt { get; set; }
    // public DateTime UpdatedAt { get; set; }
}
