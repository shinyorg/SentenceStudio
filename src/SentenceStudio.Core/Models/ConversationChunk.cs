using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using System.Text.Json;

namespace SentenceStudio.Shared.Models;

public partial class ConversationChunk : ObservableObject
{
    // Id property for CoreSync (Entity Framework/Database)
    public string Id { get; set; } = Guid.NewGuid().ToString();
    
    // Original properties with ObservableProperty for UI binding
    [ObservableProperty]
    public partial string? Text { get; set; }

    [ObservableProperty]
    public partial double Comprehension { get; set; }

    [ObservableProperty]
    public partial string? ComprehensionNotes { get; set; }

    /// <summary>
    /// Owning learner profile id, denormalized from the parent conversation.
    /// CoreSync ships each table independently, so a chunk can land on a device
    /// before (or without) its parent row; a join-only owner check would then
    /// have no owner to check against. Nullable for pre-scoping legacy rows,
    /// which stay hidden rather than being attributed to a guessed account.
    /// </summary>
    public string? UserProfileId { get; set; }

    // Other properties
    public DateTime SentTime { get; set; }
    public string? Author { get; set; }
    public string ConversationId { get; set; } = string.Empty;
    
    /// <summary>
    /// The role of this message (User or Assistant).
    /// </summary>
    public ConversationRole Role { get; set; }

    /// <summary>
    /// JSON-serialized grammar corrections for user messages.
    /// </summary>
    public string? GrammarCorrectionsJson { get; set; }

    /// <summary>
    /// Deserialized grammar corrections (not mapped to database).
    /// </summary>
    [JsonIgnore]
    public List<GrammarCorrectionDto> GrammarCorrections
    {
        get
        {
            if (string.IsNullOrEmpty(GrammarCorrectionsJson))
                return new List<GrammarCorrectionDto>();
            try
            {
                return JsonSerializer.Deserialize(GrammarCorrectionsJson, SentenceStudio.Services.SharedJsonContext.Default.ListGrammarCorrectionDto) ?? new();
            }
            catch
            {
                return new List<GrammarCorrectionDto>();
            }
        }
        set
        {
            GrammarCorrectionsJson = value?.Any() == true
                ? JsonSerializer.Serialize(value, SentenceStudio.Services.SharedJsonContext.Default.ListGrammarCorrectionDto)
                : null;
        }
    }
    
    // Additional properties for CoreSync compatibility
    [JsonIgnore]
    public string ConversationID 
    { 
        get => ConversationId; 
        set => ConversationId = value; 
    }
    
    [JsonIgnore]
    public string? Content 
    { 
        get => Text; 
        set => Text = value; 
    }
    
    [JsonIgnore]
    public string? Participant 
    { 
        get => Author; 
        set => Author = value; 
    }
    
    [JsonIgnore]
    public DateTime CreatedAt 
    { 
        get => SentTime; 
        set => SentTime = value; 
    }

    // Constructors
    public ConversationChunk() { }
    
    public ConversationChunk(string conversationId, DateTime sentTime, string author, string text)
    {
        ConversationId = conversationId;
        Text = text;
        SentTime = sentTime;
        Author = author;
    }
    
    public ConversationChunk(string conversationId, DateTime sentTime, string author, string text, ConversationRole role)
    {
        ConversationId = conversationId;
        Text = text;
        SentTime = sentTime;
        Author = author;
        Role = role;
    }
}
