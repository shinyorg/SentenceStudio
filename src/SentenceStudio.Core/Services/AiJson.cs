using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace SentenceStudio.Services;

/// <summary>
/// Serializer options for AI structured output. The persisted models double as AI response types (as they did in
/// the original), but storage needs fields the model must never fill in (Id, timestamps, owner). Those are taken out
/// of the schema and the parse here, and kept for DocumentDb, which uses <see cref="AppJsonContext"/> directly.
/// </summary>
public static class AiJson
{
    /// <summary>Property names (camelCase, as serialized) removed from every AI schema.</summary>
    public static readonly HashSet<string> IgnoredEverywhere = new(StringComparer.OrdinalIgnoreCase)
    {
        "createdAt", "updatedAt", "userProfileId", "metadata"
    };

    /// <summary>Per-type extras: add here when a persisted model is used as an AI response type.</summary>
    public static readonly Dictionary<Type, HashSet<string>> IgnoredByType = new();

    static AiJson()
    {
        // persisted values the original hid from JSON because the model doubled as AI output
        Ignore<Challenge>("id");
        Ignore<VideoImport>("completedAt");
    }

    public static void Ignore<T>(params string[] camelCaseNames)
    {
        if (!IgnoredByType.TryGetValue(typeof(T), out var set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IgnoredByType[typeof(T)] = set;
        }
        foreach (var name in camelCaseNames)
            set.Add(name);
    }

    static JsonSerializerOptions? options;

    public static JsonSerializerOptions Options => options ??= Create();

    static JsonSerializerOptions Create()
    {
        // the app's source-generated metadata first, reflection for AI-only DTOs it doesn't list
        var resolver = JsonTypeInfoResolver
            .Combine(AppJsonContext.Default, new DefaultJsonTypeInfoResolver())
            .WithAddedModifier(RemoveStorageOnly);

        return new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = resolver,
            PropertyNameCaseInsensitive = true
        };
    }

    static void RemoveStorageOnly(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object)
            return;

        IgnoredByType.TryGetValue(info.Type, out var extra);
        var remove = info.Properties
            .Where(p => IgnoredEverywhere.Contains(p.Name) || (extra?.Contains(p.Name) ?? false))
            .ToList();
        foreach (var p in remove)
            info.Properties.Remove(p);
    }
}
