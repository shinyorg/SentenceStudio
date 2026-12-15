using System.ComponentModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SentenceStudio.Shared.Models;

public partial class LearningResource : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [ObservableProperty]
    public partial string? Title { get; set; }

    [ObservableProperty]
    public partial string? Description { get; set; }

    // The type of media (podcast, video, image, vocabulary list, etc.)
    [ObservableProperty]
    public partial string? MediaType { get; set; }

    // URL to the media content (if applicable)
    [ObservableProperty]
    public partial string? MediaUrl { get; set; }

    // Original text content/transcript
    [ObservableProperty]
    public partial string? Transcript { get; set; }

    // Optional translated text
    [ObservableProperty]
    public partial string? Translation { get; set; }

    // Language of the content (e.g. "Korean", "Spanish")
    [ObservableProperty]
    public partial string? Language { get; set; }

    // Skills related to this resource
    public string? SkillID { get; set; }

    // For compatibility with existing VocabularyList
    public string? OldVocabularyListID { get; set; }

    // Tags for easier filtering
    [ObservableProperty]
    public partial string? Tags { get; set; }

    // Smart resource properties
    public bool IsSmartResource { get; set; } = false;

    [ObservableProperty]
    public partial string? SmartResourceType { get; set; } // "DailyReview", "NewWords", "Struggling"

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public string? UserProfileId { get; set; }

    // The vocabulary words associated with this resource (skip navigation)
    [JsonIgnore]
    public List<VocabularyWord> Vocabulary { get; set; } = new List<VocabularyWord>();

    // Navigation to join entity for more control
    [JsonIgnore]
    public List<ResourceVocabularyMapping> VocabularyMappings { get; set; } = new List<ResourceVocabularyMapping>();

    // Helper property to determine if this is a vocabulary list
    [JsonIgnore]
    public bool IsVocabularyList => MediaType == "Vocabulary List";

    // Helper property for system-generated resources
    [JsonIgnore]
    public bool IsSystemGenerated => IsSmartResource;
}
