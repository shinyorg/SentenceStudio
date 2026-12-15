using System.Text.Json;
using System.Text.Json.Serialization;

namespace SentenceStudio.Sharing;

/// <summary>
/// The share-extension inbox: one JSON file per shared item. The original read it from the iOS app group
/// container; the port defaults to <c>AppDataDirectory/share-inbox</c> (a head with a share extension registers
/// its own instance over the app group path).
/// </summary>
public sealed class FileSystemSharedIngestQueue : ISharedIngestQueue
{
    private readonly string _directory;

    public FileSystemSharedIngestQueue(string directoryPath)
    {
        _directory = directoryPath;
        Directory.CreateDirectory(_directory);
    }

    public void Enqueue(SharedIngestItem item)
    {
        var json = JsonSerializer.Serialize(item, SharedIngestJsonContext.Default.SharedIngestItem);
        var finalPath = Path.Combine(_directory, $"{item.Id}.json");
        var tempPath = Path.Combine(_directory, $"{item.Id}.tmp");

        File.WriteAllText(tempPath, json);

        // Atomic replace: move temp over the final file
        File.Move(tempPath, finalPath, overwrite: true);
    }

    public IReadOnlyList<SharedIngestItem> List()
    {
        var results = new List<SharedIngestItem>();

        string[] files;
        try
        {
            files = Directory.GetFiles(_directory, "*.json");
        }
        catch
        {
            return results;
        }

        foreach (var file in files)
        {
            try
            {
                var json = File.ReadAllText(file);
                var item = JsonSerializer.Deserialize(json, SharedIngestJsonContext.Default.SharedIngestItem);
                if (item is not null)
                    results.Add(item);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Malformed, or deleted by a concurrent drain: skipped.
            }
        }

        results.Sort((a, b) => a.CapturedAtUtc.CompareTo(b.CapturedAtUtc));
        return results.AsReadOnly();
    }

    public bool Remove(string id)
    {
        var path = Path.Combine(_directory, $"{id}.json");
        if (!File.Exists(path))
            return false;

        try
        {
            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

[JsonSerializable(typeof(SharedIngestItem))]
internal partial class SharedIngestJsonContext : JsonSerializerContext;
