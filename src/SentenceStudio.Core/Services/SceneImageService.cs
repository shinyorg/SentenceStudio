using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using Shiny.DocumentDb;

namespace SentenceStudio.Services;

/// <summary>
/// The learner's Describe a Scene images. Every read and write is scoped to the active learner
/// (<see cref="ActiveOwner"/>); with no learner it returns nothing and writes nothing. Images saved
/// before they had an owner stay visible (the port is always the device that holds them).
/// </summary>
[Singleton(AsSelf = true)]
public class SceneImageService
{
    private readonly IDocumentStore _store;
    private readonly IPreferencesService _preferences;
    private readonly ILogger<SceneImageService> _logger;

    public SceneImageService(IDocumentStore store, IPreferencesService preferences, ILogger<SceneImageService> logger)
    {
        _store = store;
        _preferences = preferences;
        _logger = logger;
    }

    private async Task<List<SceneImage>> VisibleAsync(string owner) =>
        (await _store.Query<SceneImage>().ToListAsync())
            .Where(image => image.UserProfileId == owner || (image.UserProfileId == null && ActiveOwner.ShowsUnownedRows()))
            .ToList();

    public async Task<List<SceneImage>> ListAsync()
    {
        if (!ActiveOwner.TryResolve(_preferences, _logger, nameof(ListAsync), out var owner))
            return [];
        return await VisibleAsync(owner);
    }

    public async Task<SceneImage?> GetAsync(string url)
    {
        if (!ActiveOwner.TryResolve(_preferences, _logger, nameof(GetAsync), out var owner))
            return null;
        return (await VisibleAsync(owner)).FirstOrDefault(i => i.Url == url);
    }

    public async Task<int> SaveAsync(SceneImage item)
    {
        if (!ActiveOwner.TryResolve(_preferences, _logger, nameof(SaveAsync), out var owner))
            return -1;

        try
        {
            var stored = await _store.Get<SceneImage>(item.Id);
            if (stored is null)
            {
                item.UserProfileId = owner;
                await _store.Insert(item);
            }
            else if (stored.UserProfileId == owner
                || (stored.UserProfileId is null && ActiveOwner.ShowsUnownedRows()))
            {
                // The stored owner is kept; a caller cannot move an image to another learner.
                item.UserProfileId = stored.UserProfileId;
                await _store.Update(item);
            }
            else
            {
                _logger.LogWarning("SceneImageService.SaveAsync refused an image outside the active learner.");
                return -1;
            }

            return 1;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in SaveAsync");
            return -1;
        }
    }

    public async Task<int> DeleteAsync(SceneImage item)
    {
        if (!ActiveOwner.TryResolve(_preferences, _logger, nameof(DeleteAsync), out var owner))
            return -1;

        try
        {
            var stored = (await VisibleAsync(owner)).SingleOrDefault(image => image.Id == item.Id);
            if (stored is null)
                return 0;
            return await _store.Remove<SceneImage>(stored.Id) ? 1 : 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in DeleteAsync");
            return -1;
        }
    }

    public async Task<SceneImage?> GetRandomAsync()
    {
        var images = await ListAsync();
        return images.Count > 0 ? images[Random.Shared.Next(images.Count)] : null;
    }
}
