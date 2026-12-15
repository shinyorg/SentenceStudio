using Shiny;
using System.Collections.Concurrent;
using System.Text.Json;
using Shiny.Audio;
using Shiny.DocumentDb;

namespace SentenceStudio.Abstractions;

/// <summary>Plays a clip through Shiny.Audio, the same player the speech engines use.</summary>
[Singleton(Type = typeof(IAudioPlaybackService))]
public class ShinyAudioPlaybackService(IAudioPlayer player) : IAudioPlaybackService
{
    IAudioPlayback? current;

    public async Task PlayAsync(Stream audioStream, CancellationToken cancellationToken = default)
    {
        this.Stop();
        var playback = await player.StartAsync(audioStream, cancellationToken);
        this.current = playback;
        await playback.Completion;
    }

    public void Stop()
    {
        var playing = this.current;
        this.current = null;
        if (playing != null)
            _ = playing.StopAsync();
    }
}

/// <summary>There is no backend, so "online" only matters for the AI and cloud speech calls.</summary>
[Singleton(Type = typeof(IConnectivityService))]
public class NetworkConnectivityService : IConnectivityService
{
    public bool IsInternetAvailable
    {
        get
        {
            if (OperatingSystem.IsBrowser())
                return true;
            try
            {
                return System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable();
            }
            catch (PlatformNotSupportedException)
            {
                return true;
            }
        }
    }
}

/// <summary>One stored preference.</summary>
public class PreferenceEntry
{
    public string Id { get; set; } = "";
    public string Json { get; set; } = "null";
}

/// <summary>
/// Preferences kept in DocumentDb, so they behave the same on every head (including the browser).
/// Reads are synchronous from a cache filled by <see cref="Load"/> at startup; writes go through to the store.
/// </summary>
[Singleton(AsSelf = true)]
public class DocumentPreferencesService(IDocumentStore store) : IPreferencesService
{
    readonly ConcurrentDictionary<string, string> cache = new();

    public async Task Load()
    {
        var all = await store.Query<PreferenceEntry>().ToList();
        foreach (var entry in all)
            this.cache[entry.Id] = entry.Json;
    }

    public T Get<T>(string key, T defaultValue)
    {
        if (!this.cache.TryGetValue(key, out var json))
            return defaultValue;
        try
        {
            return JsonSerializer.Deserialize<T>(json) ?? defaultValue;
        }
        catch (JsonException)
        {
            return defaultValue;
        }
    }

    public void Set<T>(string key, T value)
    {
        var json = JsonSerializer.Serialize(value);
        this.cache[key] = json;
        _ = store.Upsert(new PreferenceEntry { Id = key, Json = json });
    }

    public void Remove(string key)
    {
        this.cache.TryRemove(key, out _);
        _ = store.Remove<PreferenceEntry>(key);
    }

    public void Clear()
    {
        this.cache.Clear();
        _ = store.Clear<PreferenceEntry>();
    }
}

/// <summary>
/// There is no account and no server, so "secure" values (API keys) live with the rest of the local data.
/// Swap for a keychain-backed store per head if that matters.
/// </summary>
[Singleton(Type = typeof(ISecureStorageService))]
public class LocalSecureStorageService(IPreferencesService preferences) : ISecureStorageService
{
    const string Prefix = "secure:";
    public Task<string?> GetAsync(string key) => Task.FromResult(preferences.Get<string?>(Prefix + key, null));
    public Task SetAsync(string key, string value)
    {
        preferences.Set(Prefix + key, value);
        return Task.CompletedTask;
    }
    public bool Remove(string key)
    {
        preferences.Remove(Prefix + key);
        return true;
    }
    public void RemoveAll() { }
}
