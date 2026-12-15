using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>
/// Conversation scenarios. Built-in scenarios have the same fixed ID everywhere
/// (<see cref="SyncIds.BuiltInScenario"/>) and are visible to every learner; custom scenarios belong to the learner
/// who created them. Every read and write resolves the active learner (<see cref="ActiveOwner"/>): with none, reads
/// return built-ins only and nothing is written. Custom scenarios with no owner stay visible on the device.
/// The built-ins are stored by whoever calls <see cref="AddMissingBuiltInsAsync"/> (a service, as in the original).
/// </summary>
[Singleton(AsSelf = true)]
public class ScenarioRepository
{
    public const string DefaultScenarioName = "First Meeting";

    private readonly IDocumentStore _store;
    private readonly IPreferencesService? _preferences;
    private readonly ILogger<ScenarioRepository> _logger;

    public ScenarioRepository(IDocumentStore store, ILogger<ScenarioRepository> logger, IPreferencesService? preferences = null)
    {
        _store = store;
        _logger = logger;
        _preferences = preferences;
    }

    private async Task<List<ConversationScenario>> VisibleAsync(string? owner)
    {
        if (string.IsNullOrEmpty(owner))
            return await _store.Query<ConversationScenario>().Where(s => s.IsPredefined).ToListAsync();
        return ActiveOwner.ShowsUnownedRows()
            ? await _store.Query<ConversationScenario>()
                .Where(s => s.IsPredefined || s.UserProfileId == owner || s.UserProfileId == null)
                .ToListAsync()
            : await _store.Query<ConversationScenario>()
                .Where(s => s.IsPredefined || s.UserProfileId == owner)
                .ToListAsync();
    }

    private static bool IsVisible(ConversationScenario s, string? owner)
    {
        if (string.IsNullOrEmpty(owner))
            return s.IsPredefined;
        return s.IsPredefined || s.UserProfileId == owner
            || (s.UserProfileId == null && ActiveOwner.ShowsUnownedRows());
    }

    private string? Owner(string operation) =>
        ActiveOwner.TryResolve(_preferences, _logger, operation, out var owner) ? owner : null;

    /// <summary>Gets all scenarios ordered by predefined first, then by name.</summary>
    public async Task<List<ConversationScenario>> GetAllAsync()
    {
        var scenarios = await VisibleAsync(Owner(nameof(GetAllAsync)));
        return scenarios
            .OrderByDescending(s => s.IsPredefined)
            .ThenBy(s => s.Name)
            .ToList();
    }

    /// <summary>Gets a scenario by ID; null when it is unknown or another learner's.</summary>
    public async Task<ConversationScenario?> GetByIdAsync(string id)
    {
        var owner = Owner(nameof(GetByIdAsync));
        if (string.IsNullOrEmpty(id))
            return null;
        var scenario = await _store.Get<ConversationScenario>(id);
        return scenario is not null && IsVisible(scenario, owner) ? scenario : null;
    }

    /// <summary>Gets predefined scenarios only.</summary>
    public async Task<List<ConversationScenario>> GetPredefinedAsync()
    {
        var scenarios = await _store.Query<ConversationScenario>()
            .Where(s => s.IsPredefined)
            .ToListAsync();
        return scenarios.OrderBy(s => s.Name).ToList();
    }

    /// <summary>Gets the active learner's own scenarios only.</summary>
    public async Task<List<ConversationScenario>> GetUserScenariosAsync()
    {
        var owner = Owner(nameof(GetUserScenariosAsync));
        if (owner is null)
            return [];

        return (await VisibleAsync(owner))
            .Where(s => !s.IsPredefined)
            .OrderBy(s => s.Name)
            .ToList();
    }

    /// <summary>Gets the default scenario (First Meeting).</summary>
    public async Task<ConversationScenario?> GetDefaultAsync()
    {
        var id = SyncIds.BuiltInScenario(DefaultScenarioName);
        var scenario = await _store.Get<ConversationScenario>(id);
        return scenario is { IsPredefined: true } ? scenario : null;
    }

    /// <summary>Finds a scenario the learner can see by name (case-insensitive partial match).</summary>
    public async Task<ConversationScenario?> FindByNameAsync(string name)
    {
        var owner = Owner(nameof(FindByNameAsync));
        return (await VisibleAsync(owner))
            .FirstOrDefault(s => s.Name.Contains(name, StringComparison.OrdinalIgnoreCase)
                || (s.NameKorean != null && s.NameKorean.Contains(name)));
    }

    /// <summary>Checks if predefined scenarios exist.</summary>
    public Task<bool> HasPredefinedScenariosAsync() =>
        _store.Query<ConversationScenario>().Where(s => s.IsPredefined).Any();

    /// <summary>
    /// Adds the built-in scenarios this store lacks, under their fixed IDs. Built-ins belong to nobody and are never
    /// changed here once stored.
    /// </summary>
    public async Task<int> AddMissingBuiltInsAsync(IReadOnlyList<ConversationScenario> builtIns)
    {
        var ids = builtIns.Select(s => s.Id).ToArray();
        var stored = (await _store.Query<ConversationScenario>()
                .Where(s => ids.Contains(s.Id))
                .ToList())
            .Select(s => s.Id)
            .ToHashSet(StringComparer.Ordinal);
        var missing = builtIns.Where(s => !stored.Contains(s.Id)).ToList();
        if (missing.Count == 0)
            return 0;
        var now = DateTime.UtcNow;
        foreach (var scenario in missing)
        {
            if (!scenario.IsPredefined || !SyncIds.IsBuiltInScenario(scenario.Id))
                throw new ArgumentException("A built-in scenario needs its fixed ID.", nameof(builtIns));
            scenario.UserProfileId = null;
            scenario.CreatedAt = scenario.CreatedAt == default ? now : scenario.CreatedAt;
            scenario.UpdatedAt = now;
        }
        try
        {
            await _store.BatchInsert(missing);
        }
        catch (Exception)
        {
            // Another seeder stored them first under the same fixed IDs: nothing is missing any more.
            var nowStored = (await _store.Query<ConversationScenario>()
                    .Where(s => ids.Contains(s.Id))
                    .ToList())
                .Select(s => s.Id)
                .ToHashSet(StringComparer.Ordinal);
            if (missing.Any(s => !nowStored.Contains(s.Id)))
                throw;
            return 0;
        }
        return missing.Count;
    }

    /// <summary>
    /// Saves the active learner's new scenario or updates one of theirs. Returns the scenario's ID, or null when it
    /// was refused or failed. Built-ins are not saved here.
    /// </summary>
    public async Task<string?> SaveAsync(ConversationScenario scenario)
    {
        var owner = Owner(nameof(SaveAsync));
        if (owner is null || scenario.IsPredefined || SyncIds.IsBuiltInScenario(scenario.Id))
        {
            _logger.LogWarning("ScenarioRepository.SaveAsync refused: no active learner or a built-in scenario.");
            return null;
        }

        scenario.UpdatedAt = DateTime.UtcNow;
        if (scenario.CreatedAt == default)
            scenario.CreatedAt = DateTime.UtcNow;
        if (string.IsNullOrWhiteSpace(scenario.Id))
            scenario.Id = Guid.NewGuid().ToString();

        try
        {
            var stored = await _store.Get<ConversationScenario>(scenario.Id);
            if (stored is null)
            {
                scenario.UserProfileId = owner;
                await _store.Insert(scenario);
            }
            else if (!stored.IsPredefined && (stored.UserProfileId == owner
                || (stored.UserProfileId is null && ActiveOwner.ShowsUnownedRows())))
            {
                // The stored owner is kept; a caller cannot move a scenario to another learner.
                scenario.UserProfileId = stored.UserProfileId;
                await _store.Update(scenario);
            }
            else
            {
                _logger.LogWarning("ScenarioRepository.SaveAsync refused a scenario outside the active learner.");
                return null;
            }

            _logger.LogInformation("Saved scenario: {Name} (ID: {Id})", scenario.Name, scenario.Id);
            return scenario.Id;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving scenario: {Name}", scenario.Name);
            return null;
        }
    }

    /// <summary>
    /// Deletes one of the active learner's scenarios. Returns false if predefined, not found or another learner's.
    /// </summary>
    public async Task<bool> DeleteAsync(string id)
    {
        var owner = Owner(nameof(DeleteAsync));
        if (owner is null)
            return false;

        try
        {
            var scenario = string.IsNullOrEmpty(id) ? null : await _store.Get<ConversationScenario>(id);
            if (scenario == null || !IsVisible(scenario, owner))
            {
                _logger.LogWarning("Attempted to delete a scenario that is unknown or not the learner's: {Id}", id);
                return false;
            }

            if (scenario.IsPredefined)
            {
                _logger.LogWarning("Attempted to delete predefined scenario: {Name}", scenario.Name);
                return false;
            }

            // The learner's conversations that used this scenario keep no reference to it.
            var conversations = await _store.Query<Conversation>()
                .Where(c => c.ScenarioId == id && c.UserProfileId == owner)
                .ToList();

            await using var session = _store.OpenSession();
            foreach (var conv in conversations)
            {
                conv.ScenarioId = null;
                session.Update(conv);
            }
            session.Remove<ConversationScenario>(scenario.Id);
            await session.SaveChanges();

            _logger.LogInformation("Deleted scenario: {Name} (ID: {Id})", scenario.Name, id);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting scenario: {Id}", id);
            return false;
        }
    }
}
