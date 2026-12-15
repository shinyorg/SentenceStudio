using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using SentenceStudio.Services.Progress;

namespace SentenceStudio.Services;

/// <summary>
/// Source-generated JSON metadata for the JSON the models write into their own string columns (saved quiz state,
/// grammar corrections, plan narrative), as in the original. Callers with their own options keep them and set this as
/// the resolver, so names, casing and null handling stay as before. Partial: the services add their own types in
/// another part.
/// </summary>
[JsonSerializable(typeof(PlanNarrative))]
[JsonSerializable(typeof(List<GrammarCorrectionDto>))]
[JsonSerializable(typeof(VocabQuizSavedState))]
[JsonSerializable(typeof(VocabQuizSessionSnapshot))]
internal sealed partial class SharedJsonContext : JsonSerializerContext
{
    /// <summary>The type metadata for <paramref name="options"/>, which must use this context as resolver.</summary>
    internal static JsonTypeInfo<T> Info<T>(JsonSerializerOptions options) =>
        (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
}
