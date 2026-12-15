using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;
using SentenceStudio.Abstractions;

namespace SentenceStudio.Features.Shared.Resources;

public enum TextFilePickStatus { Picked, Cancelled, Unavailable, TooLarge, Unsupported, Failed }

/// <summary>What <see cref="ContentFilePicker.PickTextAsync"/> found: the text of a picked file, or why there is none.</summary>
public sealed record TextFilePick(TextFilePickStatus Status, string? FileName = null, string? Content = null, string? Error = null);

/// <summary>
/// Picks a small text file (.txt/.csv...) for the import pages. Uses Core's <see cref="IFilePickerService"/> when a head
/// registers one, otherwise MAUI's file picker (from DI, then <c>FilePicker.Default</c>). A head that implements
/// neither reports <see cref="TextFilePickStatus.Unavailable"/>, so the page can say so instead of failing.
/// </summary>
public static class ContentFilePicker
{
    public const long MaxBytes = 1_048_576;

    public static async Task<TextFilePick> PickTextAsync(IServiceProvider services, string title, params string[] extensions)
    {
        try
        {
            var core = services.GetService<IFilePickerService>();
            if (core is not null)
                return await PickWithCore(core, title, extensions);

            var picker = services.GetService<IFilePicker>() ?? FilePicker.Default;
            return await PickWithMaui(picker, title, extensions);
        }
        catch (Exception ex) when (ex is NotImplementedException or NotSupportedException or PlatformNotSupportedException or FeatureNotSupportedException)
        {
            return new(TextFilePickStatus.Unavailable, Error: ex.Message);
        }
        catch (Exception ex)
        {
            return new(TextFilePickStatus.Failed, Error: ex.Message);
        }
    }

    static async Task<TextFilePick> PickWithCore(IFilePickerService picker, string title, string[] extensions)
    {
        var result = await picker.PickAsync(new FilePickerRequest(title, extensions));
        if (result is null)
            return new(TextFilePickStatus.Cancelled);

        await using var stream = result.Content;
        return await Read(result.FileName, stream, extensions);
    }

    static async Task<TextFilePick> PickWithMaui(IFilePicker picker, string title, string[] extensions)
    {
        var result = await picker.PickAsync(new PickOptions { PickerTitle = title });
        if (result is null)
            return new(TextFilePickStatus.Cancelled);

        await using var stream = await result.OpenReadAsync();
        return await Read(result.FileName, stream, extensions);
    }

    static async Task<TextFilePick> Read(string fileName, Stream stream, string[] extensions)
    {
        var ext = Path.GetExtension(fileName);
        var supported = extensions.Length == 0 || extensions.Any(x => String.Equals(x, ext, StringComparison.OrdinalIgnoreCase));
        if (!supported)
            return new(TextFilePickStatus.Unsupported, fileName);

        // read at most one byte past the limit, so a large file is refused without loading all of it
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        var read = await stream.ReadAsync(chunk);
        while (read > 0 && buffer.Length <= MaxBytes)
        {
            buffer.Write(chunk, 0, read);
            read = await stream.ReadAsync(chunk);
        }
        if (buffer.Length > MaxBytes)
            return new(TextFilePickStatus.TooLarge, fileName);

        buffer.Position = 0;
        using var reader = new StreamReader(buffer);
        var content = await reader.ReadToEndAsync();
        return new(TextFilePickStatus.Picked, fileName, content);
    }
}

/// <summary>Opens a web page outside the app (the system browser), through whatever the head registered.</summary>
public static class ExternalLinks
{
    public static async Task<bool> OpenAsync(IServiceProvider services, string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        try
        {
            var browser = services.GetService<IBrowser>() ?? Browser.Default;
            return await browser.OpenAsync(uri, BrowserLaunchMode.External);
        }
        catch (Exception)
        {
            return await TryLauncher(services, uri);
        }
    }

    static async Task<bool> TryLauncher(IServiceProvider services, Uri uri)
    {
        try
        {
            var launcher = services.GetService<ILauncher>() ?? Launcher.Default;
            return await launcher.OpenAsync(uri);
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>The <see cref="SharedIngestNotifier"/> carries the original's Blazor routes; these are the Shell routes for them.</summary>
public static class SharedIngestRoutes
{
    public static string ToShellRoute(string? blazorRoute) => (blazorRoute ?? "/vocabulary").Trim().ToLowerInvariant() switch
    {
        "/media-import" or "/import" => "MediaImport",
        "/resources" => "Resources",
        "/import-content" => "ImportContent",
        _ => "Vocabulary"
    };
}

/// <summary>Text for when a head has no file picker (there is no resource key for it).</summary>
public static class FilePickMessages
{
    public const string Unavailable = "Choosing a file isn't available on this platform. Paste the text instead.";
}
