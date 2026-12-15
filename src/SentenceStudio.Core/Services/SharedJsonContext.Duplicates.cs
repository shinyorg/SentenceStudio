using System.Text.Json.Serialization;

namespace SentenceStudio.Services;

/// <summary>The duplicate-decision types the original registered on <see cref="SharedJsonContext"/>.</summary>
[JsonSerializable(typeof(VocabularyDuplicateUndoRecord))]
[JsonSerializable(typeof(VocabularyDuplicateResolver.PromptGroup[]))]
internal sealed partial class SharedJsonContext;
