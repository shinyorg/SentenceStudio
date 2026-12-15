using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SentenceStudio.Shared.Models;

public partial class Settings : ObservableObject
{
    [ObservableProperty]
    public partial string? OpenAIKey { get; set; }

    [ObservableProperty]
    public partial string? SyncfusionKey { get; set; }
}
