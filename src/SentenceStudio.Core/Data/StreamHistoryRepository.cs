using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>
/// The learner's saved audio (Stream history), scoped to the active profile (<see cref="ActiveOwner"/>). As in the
/// original, an active user with no stored profile is refused.
/// </summary>
[Singleton(AsSelf = true)]
public class StreamHistoryRepository
{
    private readonly IDocumentStore _store;
    private readonly IPreferencesService _preferences;
    private readonly ILogger<StreamHistoryRepository> _logger;

    public StreamHistoryRepository(
        IDocumentStore store,
        ILogger<StreamHistoryRepository> logger,
        IPreferencesService preferences)
    {
        _store = store;
        _logger = logger;
        _preferences = preferences;
    }

    private bool TryResolveOwner(string operation, out string userId) =>
        ActiveOwner.TryResolve(_preferences, _logger, $"StreamHistoryRepository.{operation}", out userId);

    public string? ActiveOwnerId() =>
        TryResolveOwner(nameof(ActiveOwnerId), out var userId) ? userId : null;

    private async Task<TResult> WithOwnerAsync<TResult>(
        string operation,
        TResult denied,
        Func<string, Task<TResult>> action)
    {
        if (!TryResolveOwner(operation, out var userId))
            return denied;

        if (!await _store.Exists<UserProfile>(userId))
        {
            _logger.LogWarning(
                "StreamHistoryRepository.{Operation} refused: active user has no local profile.",
                operation);
            return denied;
        }

        return await action(userId);
    }

    private static List<StreamHistory> Newest(IEnumerable<StreamHistory> items) =>
        items.OrderByDescending(h => h.CreatedAt).ToList();

    public Task<List<StreamHistory>> GetAllStreamHistoryAsync() =>
        WithOwnerAsync(
            nameof(GetAllStreamHistoryAsync),
            new List<StreamHistory>(),
            async userId => Newest(await _store.Query<StreamHistory>()
                .Where(h => h.UserProfileId == userId)
                .ToList()));

    public Task<StreamHistory?> GetStreamHistoryAsync(string id) =>
        WithOwnerAsync<StreamHistory?>(
            nameof(GetStreamHistoryAsync),
            null,
            async userId =>
            {
                var item = string.IsNullOrEmpty(id) ? null : await _store.Get<StreamHistory>(id);
                return item is not null && item.UserProfileId == userId ? item : null;
            });

    public Task<int> SaveStreamHistoryAsync(StreamHistory streamHistory)
    {
        ArgumentNullException.ThrowIfNull(streamHistory);
        return WithOwnerAsync(nameof(SaveStreamHistoryAsync), 0, async userId =>
        {
            if (!string.IsNullOrWhiteSpace(streamHistory.UserProfileId)
                && !string.Equals(streamHistory.UserProfileId, userId, StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "SaveStreamHistoryAsync refused: the supplied owner differs from the active user.");
                return 0;
            }

            try
            {
                // A new entry is one whose id is not stored yet; a stored id is only ever updated by its owner.
                if (string.IsNullOrWhiteSpace(streamHistory.Id))
                    streamHistory.Id = Guid.NewGuid().ToString();
                var existing = await _store.Get<StreamHistory>(streamHistory.Id);
                if (existing is null)
                {
                    streamHistory.UserProfileId = userId;
                    if (streamHistory.CreatedAt == default)
                        streamHistory.CreatedAt = DateTime.UtcNow;
                    streamHistory.UpdatedAt = DateTime.UtcNow;
                    await _store.Insert(streamHistory);
                    return 1;
                }

                if (existing.UserProfileId != userId)
                {
                    _logger.LogWarning(
                        "SaveStreamHistoryAsync refused: history entry is absent or owned by another user.");
                    return 0;
                }

                existing.Phrase = streamHistory.Phrase;
                existing.Duration = streamHistory.Duration;
                existing.VoiceId = streamHistory.VoiceId;
                existing.AudioFilePath = streamHistory.AudioFilePath;
                existing.FileName = streamHistory.FileName;
                existing.Title = streamHistory.Title;
                existing.Source = streamHistory.Source;
                existing.SourceUrl = streamHistory.SourceUrl;
                existing.UpdatedAt = DateTime.UtcNow;
                streamHistory.UserProfileId = userId;
                await _store.Update(existing);
                return 1;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred in SaveStreamHistoryAsync");
                return -1;
            }
        });
    }

    public Task<int> DeleteStreamHistoryAsync(StreamHistory streamHistory)
    {
        ArgumentNullException.ThrowIfNull(streamHistory);
        return WithOwnerAsync(nameof(DeleteStreamHistoryAsync), 0, async userId =>
        {
            if (!string.IsNullOrWhiteSpace(streamHistory.UserProfileId)
                && !string.Equals(streamHistory.UserProfileId, userId, StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "DeleteStreamHistoryAsync refused: the supplied owner differs from the active user.");
                return 0;
            }

            try
            {
                var existing = string.IsNullOrEmpty(streamHistory.Id)
                    ? null
                    : await _store.Get<StreamHistory>(streamHistory.Id);
                if (existing is null || existing.UserProfileId != userId)
                {
                    _logger.LogWarning(
                        "DeleteStreamHistoryAsync refused: history entry is absent or owned by another user.");
                    return 0;
                }

                return await _store.Remove<StreamHistory>(existing.Id) ? 1 : 0;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred in DeleteStreamHistoryAsync");
                return -1;
            }
        });
    }

    public Task<List<StreamHistory>> SearchStreamHistoryAsync(string query) =>
        WithOwnerAsync(
            nameof(SearchStreamHistoryAsync),
            new List<StreamHistory>(),
            async userId => Newest((await _store.Query<StreamHistory>()
                    .Where(h => h.UserProfileId == userId && h.Phrase != null)
                    .ToList())
                .Where(h => h.Phrase!.Contains(query))));

    public Task<List<StreamHistory>> GetStreamHistoryByVoiceAsync(string voiceId) =>
        WithOwnerAsync(
            nameof(GetStreamHistoryByVoiceAsync),
            new List<StreamHistory>(),
            async userId => Newest(await _store.Query<StreamHistory>()
                .Where(h => h.UserProfileId == userId && h.VoiceId == voiceId)
                .ToList()));

    public Task<StreamHistory?> GetStreamHistoryByPhraseAndVoiceAsync(
        string phrase, string voiceId) =>
        WithOwnerAsync<StreamHistory?>(
            nameof(GetStreamHistoryByPhraseAndVoiceAsync),
            null,
            async userId => Newest(await _store.Query<StreamHistory>()
                    .Where(h => h.UserProfileId == userId && h.Phrase == phrase && h.VoiceId == voiceId)
                    .ToList())
                .FirstOrDefault());
}
