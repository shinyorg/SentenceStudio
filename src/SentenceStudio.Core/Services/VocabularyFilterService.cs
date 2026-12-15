using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Data;
using SentenceStudio.Shared.Models;
using Shiny.DocumentDb;

namespace SentenceStudio.Services;

/// <summary>
/// Service for filtering and sorting vocabulary words with optimized queries
/// </summary>
[Singleton(AsSelf = true)]
public class VocabularyFilterService
{
    private readonly IDocumentStore _store;
    private readonly ILogger<VocabularyFilterService> _logger;

    public VocabularyFilterService(IDocumentStore store, ILogger<VocabularyFilterService> logger)
    {
        _store = store;
        _logger = logger;
    }

    /// <summary>
    /// Filter vocabulary words by tag using optimized query
    /// Target: <50ms for 5000 words with index on Tags column
    /// </summary>
    public async Task<List<VocabularyWord>> FilterByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return new List<VocabularyWord>();
        }

        try
        {
            // SQLite LIKE is case-insensitive for ASCII; match that in memory
            var words = (await _store.Query<VocabularyWord>().ToListAsync(cancellationToken))
                .Where(w => w.Tags != null && w.Tags.Contains(tag, StringComparison.OrdinalIgnoreCase))
                .OrderBy(w => w.TargetLanguageTerm ?? string.Empty, StringComparer.Ordinal)
                .ToList();

            _logger.LogDebug("Filtered {Count} words by tag: {Tag}", words.Count, tag);
            return words;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to filter vocabulary by tag: {Tag}", tag);
            throw;
        }
    }
}
