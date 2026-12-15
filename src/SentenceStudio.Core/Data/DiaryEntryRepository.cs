using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>
/// The learner's diary: one entry per (user, day, language), the day stored as UTC midnight
/// (<see cref="NormalizeEntryDate"/>). A unique index in AppDocuments enforces the rule.
/// </summary>
[Singleton(AsSelf = true)]
public class DiaryEntryRepository
{
    private readonly IDocumentStore _store;
    private readonly ILogger<DiaryEntryRepository> _logger;
    private readonly IPreferencesService? _preferences;

    public DiaryEntryRepository(
        IDocumentStore store,
        ILogger<DiaryEntryRepository> logger,
        IPreferencesService preferences)
    {
        _store = store;
        _logger = logger;
        _preferences = preferences;
    }

    private string ActiveUserId => _preferences?.Get("active_profile_id", string.Empty) ?? string.Empty;

    public static DateTime NormalizeEntryDate(DateTime date)
        => DateTime.SpecifyKind(date.Date, DateTimeKind.Utc);

    public async Task<List<DiaryEntry>> ListAsync()
    {
        var userId = ActiveUserId;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("DiaryEntryRepository.ListAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<DiaryEntry>();
        }

        return (await _store.Query<DiaryEntry>().Where(e => e.UserProfileId == userId).ToList())
            .OrderByDescending(e => e.EntryDate)
            .ThenByDescending(e => e.UpdatedAt)
            .ToList();
    }

    public async Task<DiaryEntry?> GetByDateAsync(DateTime date, string language)
    {
        var userId = ActiveUserId;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("DiaryEntryRepository.GetByDateAsync called without an active user — returning null to prevent cross-tenant data leak.");
            return null;
        }

        var normalized = NormalizeEntryDate(date);
        return (await _store.Query<DiaryEntry>()
                .Where(e => e.UserProfileId == userId && e.Language == language)
                .ToList())
            .FirstOrDefault(e => NormalizeEntryDate(e.EntryDate) == normalized);
    }

    public async Task<DiaryEntry?> GetByIdAsync(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        var userId = ActiveUserId;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("DiaryEntryRepository.GetByIdAsync called without an active user — returning null to prevent cross-tenant data leak.");
            return null;
        }

        var entry = await _store.Get<DiaryEntry>(id);
        return entry is not null && entry.UserProfileId == userId ? entry : null;
    }

    public async Task<DiaryEntry> UpsertAsync(DiaryEntry entry)
    {
        var userId = ActiveUserId;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("DiaryEntryRepository.UpsertAsync refused: no active user.");
            throw new InvalidOperationException("A diary entry cannot be saved without an active profile.");
        }
        if (!string.IsNullOrEmpty(entry.UserProfileId) && entry.UserProfileId != userId)
        {
            _logger.LogWarning("DiaryEntryRepository.UpsertAsync refused an entry owned by another profile.");
            throw new UnauthorizedAccessException("A diary entry cannot change owners.");
        }

        try
        {
            var stored = string.IsNullOrEmpty(entry.Id) ? null : await _store.Get<DiaryEntry>(entry.Id);
            if (stored is not null && stored.UserProfileId != userId)
            {
                _logger.LogWarning("DiaryEntryRepository.UpsertAsync refused to overwrite an entry owned by another profile.");
                throw new UnauthorizedAccessException("The diary entry belongs to another owner.");
            }

            entry.UserProfileId = userId;
            entry.EntryDate = NormalizeEntryDate(entry.EntryDate);
            entry.WordCount = CountWords(entry.Content, entry.Language);

            var now = DateTime.UtcNow;
            entry.UpdatedAt = now;

            if (stored is not null)
            {
                await _store.Update(entry);
            }
            else
            {
                if (string.IsNullOrEmpty(entry.Id))
                    entry.Id = Guid.NewGuid().ToString();
                if (entry.CreatedAt == default)
                    entry.CreatedAt = now;
                await _store.Insert(entry);
            }

            return entry;
        }
        catch (Exception ex) when (ex is not UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Error saving diary entry {Id}", entry.Id);
            throw;
        }
    }

    public async Task<DiaryEntry?> SaveFeedbackAsync(string id, string? recommended, string? notes, string? strengths)
    {
        var userId = ActiveUserId;
        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(id))
        {
            _logger.LogWarning("DiaryEntryRepository.SaveFeedbackAsync refused: no active user or entry id.");
            return null;
        }

        var entry = await _store.Get<DiaryEntry>(id);
        if (entry == null || entry.UserProfileId != userId)
        {
            _logger.LogWarning("DiaryEntryRepository.SaveFeedbackAsync found no entry with that id for the active user.");
            return null;
        }
        entry.FeedbackRecommended = recommended;
        entry.FeedbackNotes = notes;
        entry.FeedbackStrengths = strengths;
        entry.FeedbackAt = DateTime.UtcNow;
        entry.UpdatedAt = entry.FeedbackAt.Value;
        await _store.Update(entry);
        return entry;
    }

    public static int CountWords(string? content, string? language = null)
    {
        if (string.IsNullOrWhiteSpace(content)) return 0;
        return content.Split(
            new[] { ' ', '\t', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries).Length;
    }
}
