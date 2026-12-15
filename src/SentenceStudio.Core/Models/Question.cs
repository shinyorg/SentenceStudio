using System.ComponentModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SentenceStudio.Shared.Models;

public partial class Question : ObservableObject
{
    public int Id { get; set; }
    
    [JsonPropertyName("question")]
    [ObservableProperty]
    public partial string? Body { get; set; }

    [JsonPropertyName("answer")]
    [ObservableProperty]
    public partial string? Answer { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public int StoryID { get; set; }     
}
