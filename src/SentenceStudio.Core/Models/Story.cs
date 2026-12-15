using System.Text.Json.Serialization;
using System;
using System.Collections.Generic;

namespace SentenceStudio.Shared.Models;

public class Story
{
    public int Id { get; set; }
    public string ListID {get;set;} = string.Empty;
    public string SkillID {get;set;} = string.Empty;
    public string? Body { get; set; }
    
    public List<Question>? Questions { get; set; }
    
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
