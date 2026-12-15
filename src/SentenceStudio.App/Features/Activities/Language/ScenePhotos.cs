using Microsoft.Maui.Media;

namespace SentenceStudio.Features.Activities.Language;

/// <summary>
/// Scene images the learner adds from the photo library or camera (the original's native Scene photos). The file is
/// kept under <c>{AppData}/SceneImages/{owner}/</c> and the image stores a relative
/// <see cref="SceneImage.DevicePhotoScheme"/> URL, so it survives the app container moving and only resolves inside
/// the owner's own folder. The browser has no lasting folder, so there the image keeps its bytes as a data URI.
/// </summary>
public static class ScenePhotos
{
    const string Folder = "SceneImages";

    static readonly Lazy<(bool Pick, bool Capture)> Support = new(Probe);

    /// <summary>The platform has a photo picker (MediaPicker throws on a head without one).</summary>
    public static bool CanPick => Support.Value.Pick;

    /// <summary>The platform has a camera the picker can capture from.</summary>
    public static bool CanCapture => Support.Value.Capture;

    static (bool, bool) Probe()
    {
        try
        {
            var picker = MediaPicker.Default;
            return (picker is not null, picker?.IsCaptureSupported ?? false);
        }
        catch (Exception)
        {
            // NotImplementedInReferenceAssemblyException, FeatureNotSupportedException...
            return (false, false);
        }
    }

    /// <summary>What a view and the AI read: the file path for a device photo, otherwise the URL itself.</summary>
    public static string Resolve(string? url, string appDataDirectory, string owner)
    {
        if (!SceneImage.IsDevicePhoto(url))
            return url ?? "";

        var name = Path.GetFileName(url![SceneImage.DevicePhotoScheme.Length..]);
        return Path.Combine(OwnerDirectory(appDataDirectory, owner), name);
    }

    /// <summary>Stores the photo and returns the URL to save on the <see cref="SceneImage"/>.</summary>
    public static async Task<string> SaveAsync(byte[] data, string contentType, string appDataDirectory, string owner)
    {
        var png = contentType.Contains("png", StringComparison.OrdinalIgnoreCase);
        if (OperatingSystem.IsBrowser())
            return $"data:{(png ? "image/png" : "image/jpeg")};base64,{Convert.ToBase64String(data)}";

        var directory = OwnerDirectory(appDataDirectory, owner);
        Directory.CreateDirectory(directory);
        var name = $"{Guid.NewGuid():N}.{(png ? "png" : "jpg")}";
        await File.WriteAllBytesAsync(Path.Combine(directory, name), data);
        return SceneImage.DevicePhotoScheme + name;
    }

    /// <summary>Removes a device photo's file; anything else has none.</summary>
    public static void Delete(string? url, string appDataDirectory, string owner)
    {
        if (!SceneImage.IsDevicePhoto(url))
            return;

        try
        {
            File.Delete(Resolve(url, appDataDirectory, owner));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[scene] a photo file could not be removed: {ex.Message}");
        }
    }

    // one folder per learner; an id that is not a safe file name falls back to a fixed one
    static string OwnerDirectory(string appDataDirectory, string owner)
    {
        var safe = !String.IsNullOrWhiteSpace(owner) && owner.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && owner != "." && owner != "..";
        return Path.Combine(appDataDirectory, Folder, safe ? owner : "default");
    }
}
