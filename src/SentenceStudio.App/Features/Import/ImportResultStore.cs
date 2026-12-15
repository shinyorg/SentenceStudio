using Shiny;
using System.Collections.Concurrent;

namespace SentenceStudio.Features.Import;

/// <summary>
/// Stores committed import results in memory so the Import Complete view survives navigating away and back
/// (ImportContent?Completed={key}). Results expire after 30 minutes. One local user, so one shared store.
/// </summary>
public interface IImportResultStore
{
    /// <summary>Save a result and return a cache key.</summary>
    Guid Save(ContentImportResult result);

    /// <summary>Retrieve a result by key, or null if expired/missing.</summary>
    ContentImportResult? TryGet(Guid key);
}

[Singleton(Type = typeof(Features.Import.IImportResultStore))]

public sealed class ImportResultStore : IImportResultStore
{
    static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);

    /// <summary>The app's store when DI has none registered (register <see cref="IImportResultStore"/> as a singleton to replace it).</summary>
    public static ImportResultStore Default { get; } = new();

    readonly ConcurrentDictionary<Guid, (ContentImportResult Result, DateTime ExpiresAt)> cache = new();

    public Guid Save(ContentImportResult result)
    {
        this.Evict();
        var key = Guid.NewGuid();
        this.cache[key] = (result, DateTime.UtcNow + Ttl);
        return key;
    }

    public ContentImportResult? TryGet(Guid key)
    {
        this.Evict();
        var found = this.cache.TryGetValue(key, out var entry) && entry.ExpiresAt > DateTime.UtcNow;
        return found ? entry.Result : null;
    }

    void Evict()
    {
        var now = DateTime.UtcNow;
        var expired = this.cache.Where(x => x.Value.ExpiresAt <= now).Select(x => x.Key).ToList();
        foreach (var key in expired)
            this.cache.TryRemove(key, out _);
    }
}
