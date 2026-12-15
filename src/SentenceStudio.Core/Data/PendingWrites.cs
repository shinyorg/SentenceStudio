using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>
/// The writes of one multi-document operation, collected so the operation can read the state it
/// has made so far (what EF's change tracker gave the original) and commit them in one
/// <see cref="IDocumentSession"/>. Each document is written once: removes first, then updates,
/// then adds, so a unique index never sees a row that is leaving and one taking its place at once.
/// </summary>
internal sealed class PendingWrites
{
    private readonly Dictionary<string, object> _tracked = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Action<IDocumentSession>> _removes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Action<IDocumentSession>> _updates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Action<IDocumentSession>> _adds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _removed = new(StringComparer.Ordinal);

    private static string Key<T>(string id) => $"{typeof(T).Name}\u001f{id}";

    public bool HasChanges => _removes.Count > 0 || _updates.Count > 0 || _adds.Count > 0;

    /// <summary>
    /// The instance this operation works on: the one already tracked under that ID, else
    /// <paramref name="loaded"/> (now tracked). Null when the document was removed here.
    /// </summary>
    public T? Track<T>(T loaded, string id) where T : class
    {
        var key = Key<T>(id);
        if (_removed.Contains(key))
            return null;
        if (_tracked.TryGetValue(key, out var tracked))
            return (T)tracked;
        _tracked[key] = loaded;
        return loaded;
    }

    /// <summary>The loaded documents as this operation sees them: tracked instances, none removed here, plus those added here.</summary>
    public List<T> Live<T>(IEnumerable<T> loaded, Func<T, string> id) where T : class
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var live = new List<T>();
        foreach (var document in loaded)
        {
            var key = id(document);
            var current = Track(document, key);
            if (current is not null && seen.Add(key))
                live.Add(current);
        }
        live.AddRange(_tracked
            .Where(entry => _adds.ContainsKey(entry.Key) && entry.Value is T)
            .Select(entry => (T)entry.Value)
            .Where(document => seen.Add(id(document))));
        return live;
    }

    public bool IsRemoved<T>(string id) where T : class => _removed.Contains(Key<T>(id));

    public void Add<T>(T document, string id) where T : class
    {
        var key = Key<T>(id);
        _tracked[key] = document;
        _removed.Remove(key);
        _adds[key] = session => session.Add(document);
    }

    public void Update<T>(T document, string id) where T : class
    {
        var key = Key<T>(id);
        _tracked[key] = document;
        if (_adds.ContainsKey(key))
            _adds[key] = session => session.Add(document);
        else
            _updates[key] = session => session.Update(document);
    }

    public void Remove<T>(string id) where T : class
    {
        var key = Key<T>(id);
        _removed.Add(key);
        _tracked.Remove(key);
        _updates.Remove(key);
        if (!_adds.Remove(key))
            _removes[key] = session => session.Remove<T>(id);
    }

    /// <summary>Commits every write atomically. Nothing is written when there is nothing to write.</summary>
    public async Task SaveAsync(IDocumentStore store, CancellationToken ct = default)
    {
        if (!HasChanges)
            return;
        await using var session = store.OpenSession();
        foreach (var apply in _removes.Values.Concat(_updates.Values).Concat(_adds.Values))
            apply(session);
        await session.SaveChanges(ct);
        _removes.Clear();
        _updates.Clear();
        _adds.Clear();
    }
}
