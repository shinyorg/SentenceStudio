using Shiny.AiConversation;

namespace SentenceStudio;

/// <summary>What differs between heads: where documents live and which speech engines the platform has.</summary>
public class SentenceStudioHost
{
    /// <summary>
    /// Registers the default (un-keyed) <c>IDocumentStore</c>: SQLite on devices, IndexedDB in the browser. The head
    /// creates its provider's options, sets <c>UseReflectionFallback = false</c> on them (a provider-specific property),
    /// and calls the given action, which applies the app's JSON context and <c>AppDocuments</c>.
    /// </summary>
    public required Action<IServiceCollection, Action<Shiny.DocumentDb.IDocumentStoreOptions>> AddDocumentStore { get; init; }

    /// <summary>Where AI conversations and the assistant's memory are kept.</summary>
    public required Action<AiConversationOptions> AddConversationStores { get; init; }

    /// <summary>The audio source/player and any native speech engines (AddNativeSpeechToText/AddNativeTextToSpeech).</summary>
    public required Action<IServiceCollection> AddPlatformSpeech { get; init; }

    /// <summary>False where the cloud speech SDKs cannot run (the browser).</summary>
    public bool CloudSpeech { get; init; } = true;

    /// <summary>
    /// Brings the app's main window to the front and makes it key (the tray icon and the quick lookup hot key). Set by
    /// the desktop heads (macOS, Windows); null elsewhere.
    /// </summary>
    public Action? ActivateMainWindow { get; init; }
}
