using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.ApplicationModel.DataTransfer;
using Shiny;
using Shiny.Maui.Controls.Toast;

namespace SentenceStudio.Features.Feedback;

/// <summary>
/// The original Feedback page without its server: the learner writes a bug report or feature request, previews it
/// as a markdown document, and saves it on the device, then copies it or shares it on to wherever it should go.
/// </summary>
[ShellMap<FeedbackPage>("Feedback")]
public partial class FeedbackViewModel(
    IServiceProvider services,
    IToaster toaster,
    ILogger<FeedbackViewModel> logger
) : ObservableObject
{
    public const string StateForm = "Form";
    public const string StatePreview = "Preview";
    public const string StateSaved = "Saved";

    static readonly string[] Types = ["auto-detect", "bug", "enhancement"];

    [ObservableProperty] public partial string State { get; set; } = StateForm;
    [ObservableProperty] public partial int TypeIndex { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PreviewFeedbackCommand))]
    public partial string Description { get; set; } = "";

    [ObservableProperty] public partial string PreviewTitle { get; set; } = "";
    [ObservableProperty] public partial string PreviewLabel { get; set; } = "";
    [ObservableProperty] public partial bool HasPreviewLabel { get; set; }
    [ObservableProperty] public partial string PreviewMarkdown { get; set; } = "";
    [ObservableProperty] public partial string? SavedPath { get; set; }

    /// <summary>Where saved feedback goes: a Feedback folder in the app's data folder.</summary>
    public static string FeedbackDirectory => Path.Combine(MauiProgram.AppDataDirectory, "Feedback");

    bool CanPreview => !String.IsNullOrWhiteSpace(this.Description);

    [RelayCommand(CanExecute = nameof(CanPreview))]
    void PreviewFeedback()
    {
        var description = this.Description.Trim();
        var type = Types[Math.Clamp(this.TypeIndex, 0, Types.Length - 1)];
        var loc = LocalizationManager.Strings;

        this.PreviewTitle = BuildTitle(description);
        this.PreviewLabel = type switch
        {
            "bug" => loc.Feedback_BugReport,
            "enhancement" => loc.Feedback_FeatureRequest,
            _ => ""
        };
        this.HasPreviewLabel = this.PreviewLabel.Length > 0;
        this.PreviewMarkdown = this.BuildDocument(description, type);
        this.State = StatePreview;
    }

    [RelayCommand]
    void Edit() => this.State = StateForm;

    [RelayCommand]
    async Task Save()
    {
        try
        {
            Directory.CreateDirectory(FeedbackDirectory);
            var file = Path.Combine(FeedbackDirectory, $"feedback-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.md");
            await File.WriteAllTextAsync(file, $"# {this.PreviewTitle}\n\n{this.PreviewMarkdown}");
            this.SavedPath = file;
            this.State = StateSaved;
            await toaster.SuccessAsync("Feedback saved on this device");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save feedback");
            await toaster.DangerAsync(ex.Message);
        }
    }

    [RelayCommand]
    async Task Copy()
    {
        try
        {
            var clipboard = services.GetService<IClipboard>() ?? Clipboard.Default;
            await clipboard.SetTextAsync($"# {this.PreviewTitle}\n\n{this.PreviewMarkdown}");
            await toaster.SuccessAsync("Copied to the clipboard");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Copying feedback failed");
            await toaster.DangerAsync(ex.Message);
        }
    }

    [RelayCommand]
    async Task Share()
    {
        try
        {
            var share = services.GetService<IShare>() ?? Microsoft.Maui.ApplicationModel.DataTransfer.Share.Default;
            if (this.SavedPath is not null && File.Exists(this.SavedPath))
            {
                await share.RequestAsync(new ShareFileRequest
                {
                    Title = this.PreviewTitle,
                    File = new ShareFile(this.SavedPath)
                });
            }
            else
            {
                await share.RequestAsync(new ShareTextRequest
                {
                    Title = this.PreviewTitle,
                    Text = $"# {this.PreviewTitle}\n\n{this.PreviewMarkdown}"
                });
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Sharing feedback failed");
            await toaster.DangerAsync(ex.Message);
        }
    }

    [RelayCommand]
    void ResetForm()
    {
        this.Description = "";
        this.TypeIndex = 0;
        this.PreviewTitle = "";
        this.PreviewLabel = "";
        this.PreviewMarkdown = "";
        this.SavedPath = null;
        this.State = StateForm;
    }

    // the first sentence (or line) of the description, kept short like an issue title
    static string BuildTitle(string description)
    {
        var firstLine = description.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "Feedback";
        var end = firstLine.IndexOfAny(['.', '!', '?']);
        var sentence = end > 10 ? firstLine[..(end + 1)] : firstLine;
        return sentence.Length > 80 ? sentence[..77].TrimEnd() + "..." : sentence;
    }

    string BuildDocument(string description, string type)
    {
        var sb = new StringBuilder();
        sb.AppendLine(type switch
        {
            "bug" => "**Type:** Bug report",
            "enhancement" => "**Type:** Feature request",
            _ => "**Type:** Feedback"
        });
        sb.AppendLine();
        sb.AppendLine("## Description");
        sb.AppendLine();
        sb.AppendLine(description);
        sb.AppendLine();
        sb.AppendLine("## App");
        sb.AppendLine();
        sb.AppendLine($"- Version: {AppInfoText.Version}");
        sb.AppendLine($"- Platform: {AppInfoText.Platform}");
        sb.AppendLine($"- OS: {AppInfoText.OsDescription}");
        sb.AppendLine($"- Time: {DateTime.UtcNow.ToString("u", CultureInfo.InvariantCulture)}");
        return sb.ToString();
    }
}
