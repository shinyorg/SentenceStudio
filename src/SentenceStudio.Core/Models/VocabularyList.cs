using System.Text.Json.Serialization;
using System;
using System.Collections.Generic;

namespace SentenceStudio.Shared.Models;

public class VocabularyList
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string? Name { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    
    [JsonIgnore]
    public List<VocabularyWord>? Words { get; set; }
    
    public override string ToString() => Name ?? string.Empty;
}
