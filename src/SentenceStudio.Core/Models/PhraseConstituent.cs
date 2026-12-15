using System.Text.Json.Serialization;

namespace SentenceStudio.Shared.Models;

/// <summary>
/// Join entity linking phrase words to their constituent words.
/// Represents the "built from" relationship — e.g., "나는" is built from "나" and "는".
/// </summary>
public class PhraseConstituent
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    
    /// <summary>
    /// FK to the phrase word (the composite unit).
    /// </summary>
    public string PhraseWordId { get; set; } = string.Empty;
    
    /// <summary>
    /// FK to the constituent word (a component of the phrase).
    /// Nullable to support SetNull on delete.
    /// </summary>
    public string? ConstituentWordId { get; set; }
    
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    
    // Navigation properties
    [JsonIgnore]
    public VocabularyWord? PhraseWord { get; set; }
    
    [JsonIgnore]
    public VocabularyWord? ConstituentWord { get; set; }
}
