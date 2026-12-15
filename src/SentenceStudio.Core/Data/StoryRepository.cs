using Shiny;
using Microsoft.Extensions.Logging;
using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>Stories; their questions are embedded in the story document.</summary>
[Singleton(AsSelf = true)]
public class StoryRepository
{
    private readonly IDocumentStore _store;
    private readonly ILogger<StoryRepository> _logger;

    public StoryRepository(IDocumentStore store, ILogger<StoryRepository> logger)
    {
        _store = store;
        _logger = logger;
    }

    public async Task<List<Story>> ListAsync()
        => await _store.Query<Story>().ToListAsync();

    public async Task<Story> GetStory(int storyID)
        => (await _store.Get<Story>(storyID))!;

    /// <summary>Inserts (Id 0 is assigned) or replaces the story. Returns 1 when written, -1 on failure.</summary>
    public async Task<int> SaveAsync(Story item)
    {
        try
        {
            if (item.Id != 0)
                await _store.Save(item, item.Id);
            else
                await _store.Insert(item);
            return 1;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in SaveAsync");
            return -1;
        }
    }

    public async Task<int> DeleteAsync(Story item)
    {
        try
        {
            return await _store.Remove<Story>(item.Id) ? 1 : 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in DeleteAsync");
            return -1;
        }
    }
}
