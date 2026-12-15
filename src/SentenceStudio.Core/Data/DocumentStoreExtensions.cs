using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>
/// Small helpers that keep the repository ports close to the EF code they replace.
/// </summary>
/// <remarks>
/// Notes for repository code (checked against Shiny.DocumentDb 15.1 on SQLite):
/// <list type="bullet">
/// <item><c>Upsert</c> merges (RFC 7396) and drops null properties, so it cannot clear a value: use
/// <see cref="Save{T}(IDocumentStore, T, object, CancellationToken)"/> (Insert or full-replace Update) instead.</item>
/// <item><c>Update</c> throws when the document is missing; <c>Remove</c> returns false.</item>
/// <item><c>ids.Contains(x.Id)</c> works with lists, arrays and sets (an empty set matches nothing).</item>
/// <item><c>x.SomeDate.Date</c> is not translated (it silently matches nothing), and <c>Max/Min</c> over a DateTime
/// throws: filter on ranges, or load and filter in memory.</item>
/// <item>Chained <c>OrderBy</c> calls are not <c>ThenBy</c>: sort in memory when more than one key matters.</item>
/// </list>
/// </remarks>
public static class DocumentStoreExtensions
{
    /// <summary>The results as a mutable list (EF's <c>ToListAsync</c>).</summary>
    public static async Task<List<T>> ToListAsync<T>(this IDocumentQuery<T> query, CancellationToken ct = default) where T : class
        => [.. await query.ToList(ct)];

    public static Task<T?> FirstOrDefaultAsync<T>(this IDocumentQuery<T> query, CancellationToken ct = default) where T : class
        => query.FirstOrDefault(ct);

    public static Task<bool> AnyAsync<T>(this IDocumentQuery<T> query, CancellationToken ct = default) where T : class
        => query.Any(ct);

    public static async Task<int> CountAsync<T>(this IDocumentQuery<T> query, CancellationToken ct = default) where T : class
        => (int)await query.Count(ct);

    /// <summary>
    /// Inserts the document, or replaces it whole when one with <paramref name="id"/> exists (EF's Add or Update).
    /// Unlike <c>Upsert</c>, a property set to null is cleared.
    /// </summary>
    public static async Task Save<T>(this IDocumentStore store, T document, object id, CancellationToken ct = default) where T : class
    {
        var existing = await store.Get<T>(id, cancellationToken: ct);
        if (existing is null)
            await store.Insert(document, cancellationToken: ct);
        else
            await store.Update(document, cancellationToken: ct);
    }

    /// <summary>Whether a document with <paramref name="id"/> exists.</summary>
    public static async Task<bool> Exists<T>(this IDocumentStore store, object id, CancellationToken ct = default) where T : class
        => await store.Get<T>(id, cancellationToken: ct) is not null;

    /// <summary>
    /// Queues an Insert or a full-replace Update on the session, deciding by whether the document exists now
    /// (a session is a write buffer: it cannot read its own pending writes).
    /// </summary>
    public static async Task<IDocumentSession> Save<T>(this IDocumentSession session, T document, object id, CancellationToken ct = default) where T : class
    {
        var existing = await session.Store.Get<T>(id, cancellationToken: ct);
        return existing is null ? session.Add(document) : session.Update(document);
    }
}
