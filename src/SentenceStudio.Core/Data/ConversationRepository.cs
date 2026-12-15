using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>
/// Owner-scoped persistence for the legacy Conversation activity.
///
/// Every read, write and delete resolves the owner from the <c>active_profile_id</c> preference and filters on it:
/// an unresolved owner means "no data", never "all data". Rows with no owner (<c>UserProfileId == null</c>) are
/// invisible to every user and are never claimed, exported or deleted by a heuristic.
/// </summary>
[Singleton(AsSelf = true)]
public class ConversationRepository : IConversationOwnerDataService
{
    private readonly IDocumentStore _store;
    private readonly ILogger<ConversationRepository> _logger;
    private readonly IPreferencesService? _preferences;

    public ConversationRepository(
        IDocumentStore store,
        ILogger<ConversationRepository> logger,
        IPreferencesService? preferences = null)
    {
        _store = store;
        _logger = logger;
        _preferences = preferences;
    }

    private string ActiveUserId
    {
        get
        {
            var preferenceId = _preferences?.Get(ActiveOwner.PreferenceKey, string.Empty) ?? string.Empty;
            return string.IsNullOrWhiteSpace(preferenceId) ? string.Empty : preferenceId;
        }
    }

    private bool TryResolveOwner(string operation, out string userId)
    {
        userId = ActiveUserId;
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning(
                "ConversationRepository.{Operation} called without an active user — refusing to touch conversation data.",
                operation);
            return false;
        }

        return true;
    }

    /// <summary>All conversations owned by the active user, newest first, chunks included.</summary>
    public async Task<List<Conversation>> GetAllConversationsAsync()
    {
        if (!TryResolveOwner(nameof(GetAllConversationsAsync), out var userId))
        {
            return new List<Conversation>();
        }

        var conversations = await _store.Query<Conversation>()
            .Where(c => c.UserProfileId == userId)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync();

        await FillChunksAsync(conversations, userId);
        return conversations;
    }

    /// <summary>The active user's most recent conversation, or null when they have none.</summary>
    public async Task<Conversation?> GetMostRecentConversationAsync()
    {
        if (!TryResolveOwner(nameof(GetMostRecentConversationAsync), out var userId))
        {
            return null;
        }

        var conversation = (await _store.Query<Conversation>()
                .Where(c => c.UserProfileId == userId)
                .ToList())
            .OrderByDescending(c => c.CreatedAt)
            .ThenByDescending(c => c.Id, StringComparer.Ordinal)
            .FirstOrDefault();

        if (conversation is not null)
        {
            conversation.Chunks = await OwnedChunksAsync(userId, conversation.Id);
        }

        return conversation;
    }

    /// <summary>A single conversation by id, only when the active user owns it.</summary>
    public async Task<Conversation?> GetConversationAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        if (!TryResolveOwner(nameof(GetConversationAsync), out var userId))
        {
            return null;
        }

        var conversation = await _store.Get<Conversation>(id);
        if (conversation is null || conversation.UserProfileId != userId)
        {
            return null;
        }

        conversation.Chunks = await OwnedChunksAsync(userId, conversation.Id);
        return conversation;
    }

    /// <summary>Chunks of a conversation the active user owns, oldest first.</summary>
    public async Task<List<ConversationChunk>> GetConversationChunksAsync(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            return new List<ConversationChunk>();
        }

        if (!TryResolveOwner(nameof(GetConversationChunksAsync), out var userId))
        {
            return new List<ConversationChunk>();
        }

        return await OwnedChunksAsync(userId, conversationId);
    }

    /// <summary>
    /// Inserts or updates a conversation, stamping the active user as owner on insert. Updating a row owned by
    /// someone else, or an ownerless row, is refused. Chunks are not saved with it (save them one by one).
    /// </summary>
    public async Task<string?> SaveConversationAsync(Conversation conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        if (!TryResolveOwner(nameof(SaveConversationAsync), out var userId))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(conversation.Id))
        {
            conversation.Id = Guid.NewGuid().ToString();
        }

        if (conversation.CreatedAt == default)
        {
            conversation.CreatedAt = DateTime.UtcNow;
        }

        try
        {
            var existing = await _store.Get<Conversation>(conversation.Id);

            if (existing is null)
            {
                conversation.UserProfileId = userId;
                await _store.Insert(conversation);
            }
            else if (existing.UserProfileId == userId)
            {
                conversation.UserProfileId = userId;
                await _store.Update(conversation);
            }
            else
            {
                _logger.LogWarning(
                    "ConversationRepository.SaveConversationAsync refused: the target conversation is not owned by the active user.");
                return null;
            }

            return conversation.Id;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in SaveConversationAsync");
            return null;
        }
    }

    /// <summary>
    /// Inserts or updates a chunk. The parent conversation must be owned by the active user.
    /// </summary>
    public async Task<bool> SaveConversationChunkAsync(ConversationChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);

        if (!TryResolveOwner(nameof(SaveConversationChunkAsync), out var userId))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(chunk.Id))
        {
            chunk.Id = Guid.NewGuid().ToString();
        }

        if (chunk.SentTime == default)
        {
            chunk.SentTime = DateTime.UtcNow;
        }

        try
        {
            var parent = string.IsNullOrWhiteSpace(chunk.ConversationId)
                ? null
                : await _store.Get<Conversation>(chunk.ConversationId);

            if (parent is null || parent.UserProfileId != userId)
            {
                _logger.LogWarning(
                    "ConversationRepository.SaveConversationChunkAsync refused: parent conversation is missing or not owned by the active user.");
                return false;
            }

            var existing = await _store.Get<ConversationChunk>(chunk.Id);

            if (existing is not null && existing.UserProfileId != userId)
            {
                _logger.LogWarning(
                    "ConversationRepository.SaveConversationChunkAsync refused: the target chunk is not owned by the active user.");
                return false;
            }

            chunk.UserProfileId = userId;

            if (existing is null)
            {
                await _store.Insert(chunk);
            }
            else
            {
                await _store.Update(chunk);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in SaveConversationChunkAsync");
            return false;
        }
    }

    /// <summary>
    /// Deletes a conversation with its chunks and memory state (the EF cascades), only when the active user owns it.
    /// </summary>
    public async Task<bool> DeleteConversationAsync(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            return false;
        }

        if (!TryResolveOwner(nameof(DeleteConversationAsync), out var userId))
        {
            return false;
        }

        try
        {
            var conversation = await _store.Get<Conversation>(conversationId);

            if (conversation is null || conversation.UserProfileId != userId)
            {
                _logger.LogWarning(
                    "ConversationRepository.DeleteConversationAsync refused: conversation is missing or not owned by the active user.");
                return false;
            }

            var chunks = await _store.Query<ConversationChunk>()
                .Where(cc => cc.ConversationId == conversationId)
                .ToList();
            var memories = await _store.Query<ConversationMemoryState>()
                .Where(m => m.ConversationId == conversationId)
                .ToList();

            await using var session = _store.OpenSession();
            foreach (var chunk in chunks)
            {
                session.Remove<ConversationChunk>(chunk.Id);
            }
            foreach (var memory in memories)
            {
                session.Remove<ConversationMemoryState>(memory.Id);
            }
            session.Remove<Conversation>(conversation.Id);
            await session.SaveChanges();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in DeleteConversationAsync");
            return false;
        }
    }

    // --- IConversationOwnerDataService (account export / deletion) -------------

    public async Task<ConversationOwnedExport> ExportOwnedAsync(
        string userProfileId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userProfileId))
        {
            _logger.LogWarning(
                "ConversationRepository.ExportOwnedAsync called with no user id — returning an empty export.");
            return ConversationOwnedExport.Empty;
        }

        var conversations = await _store.Query<Conversation>()
            .Where(c => c.UserProfileId == userProfileId)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync(cancellationToken);

        await FillChunksAsync(conversations, userProfileId, cancellationToken);
        return new ConversationOwnedExport(conversations);
    }

    public async Task<ConversationOwnedDeletionResult> DeleteOwnedAsync(
        string userProfileId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userProfileId))
        {
            _logger.LogWarning(
                "ConversationRepository.DeleteOwnedAsync called with no user id — deleting nothing.");
            return ConversationOwnedDeletionResult.None;
        }

        try
        {
            var chunks = await _store.Query<ConversationChunk>()
                .Where(cc => cc.UserProfileId == userProfileId)
                .ToList(cancellationToken);
            var conversations = await _store.Query<Conversation>()
                .Where(c => c.UserProfileId == userProfileId)
                .ToList(cancellationToken);

            if (chunks.Count == 0 && conversations.Count == 0)
            {
                return ConversationOwnedDeletionResult.None;
            }

            var conversationIds = conversations.Select(c => c.Id).ToArray();
            var memories = await _store.Query<ConversationMemoryState>()
                .Where(m => conversationIds.Contains(m.ConversationId))
                .ToList(cancellationToken);

            await using var session = _store.OpenSession();
            foreach (var chunk in chunks)
            {
                session.Remove<ConversationChunk>(chunk.Id);
            }
            foreach (var memory in memories)
            {
                session.Remove<ConversationMemoryState>(memory.Id);
            }
            foreach (var conversation in conversations)
            {
                session.Remove<Conversation>(conversation.Id);
            }
            await session.SaveChanges(cancellationToken);

            return new ConversationOwnedDeletionResult(conversations.Count, chunks.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in DeleteOwnedAsync");
            return ConversationOwnedDeletionResult.None;
        }
    }

    public async Task<ConversationUnownedDiagnostics> GetUnownedDiagnosticsAsync(
        CancellationToken cancellationToken = default)
    {
        var conversations = await _store.Query<Conversation>()
            .Where(c => c.UserProfileId == null)
            .CountAsync(cancellationToken);
        var chunks = await _store.Query<ConversationChunk>()
            .Where(cc => cc.UserProfileId == null)
            .CountAsync(cancellationToken);

        return new ConversationUnownedDiagnostics(conversations, chunks);
    }

    /// <summary>Owner match AND parent match, oldest first.</summary>
    private Task<List<ConversationChunk>> OwnedChunksAsync(
        string userId, string conversationId, CancellationToken ct = default) =>
        _store.Query<ConversationChunk>()
            .Where(cc => cc.ConversationId == conversationId && cc.UserProfileId == userId)
            .OrderBy(cc => cc.SentTime)
            .ToListAsync(ct);

    private async Task FillChunksAsync(List<Conversation> conversations, string userId, CancellationToken ct = default)
    {
        if (conversations.Count == 0)
        {
            return;
        }

        var ids = conversations.Select(c => c.Id).ToArray();
        var chunks = (await _store.Query<ConversationChunk>()
                .Where(cc => ids.Contains(cc.ConversationId) && cc.UserProfileId == userId)
                .ToList(ct))
            .OrderBy(cc => cc.SentTime)
            .ToLookup(cc => cc.ConversationId, StringComparer.Ordinal);

        foreach (var conversation in conversations)
        {
            conversation.Chunks = chunks[conversation.Id].ToList();
        }
    }
}
