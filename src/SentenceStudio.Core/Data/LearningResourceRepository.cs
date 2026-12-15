using Shiny;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;
using SentenceStudio.Services;
using Shiny.DocumentDb;

namespace SentenceStudio.Data;

/// <summary>
/// Learning resources and the learner's vocabulary over the document store. Ported from the EF
/// repository: every read and write is the learner's own (the one ownership rule), the EF
/// cascades are replayed in one session per operation, and the navigation lists the original
/// loaded with Include are filled from the <see cref="ResourceVocabularyMapping"/> documents.
/// </summary>
[Singleton(AsSelf = true)]
public partial class LearningResourceRepository : SentenceStudio.Application.Resources.ILearningResourceQueries
{
    private readonly IDocumentStore _store;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<LearningResourceRepository> _logger;
    private readonly IPreferencesService? _preferences;

    // Lazily resolved: only GetStarterVocabulary needs the AI.
    private IAiService? _aiService;
    private IAiService AiService => _aiService ??= _serviceProvider.GetService<IAiService>()
        ?? throw new InvalidOperationException(
            "IAiService is not registered or could not be constructed in this host.");

    // Lazily resolved too: the platform file system is registered by the app, and only GetStarterVocabulary reads it.
    private IFileSystemService FileSystem => _serviceProvider.GetService<IFileSystemService>()
        ?? throw new InvalidOperationException(
            "IFileSystemService is not registered in this host.");

    public LearningResourceRepository(
        IDocumentStore store,
        ILogger<LearningResourceRepository> logger,
        IPreferencesService preferences,
        IServiceProvider serviceProvider)
    {
        _store = store;
        _logger = logger;
        _preferences = preferences;
        _serviceProvider = serviceProvider;
    }

    private string ActiveUserId => _preferences?.Get(ActiveOwner.PreferenceKey, string.Empty) ?? string.Empty;

    private string ResolveUserId(string? userProfileId) =>
        !string.IsNullOrEmpty(userProfileId) ? userProfileId : ActiveUserId;

    // --- Added for VocabularyService replacement ---
    public async Task<VocabularyWord?> GetWordByNativeTermAsync(
        string nativeTerm, string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("GetWordByNativeTermAsync called without an active user — returning null to prevent cross-tenant data leak.");
            return null;
        }

        return (await VocabularyWordOwnership.AvailableTo(_store, userId)
                .Where(w => w.NativeLanguageTerm == nativeTerm)
                .ToListAsync())
            .OrderBy(w => w.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    public async Task<VocabularyWord?> GetWordByTargetTermAsync(
        string targetTerm,
        string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("GetWordByTargetTermAsync called without an active user — returning null to prevent cross-tenant data leak.");
            return null;
        }

        var normalizedTargetTerm = targetTerm?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedTargetTerm))
            return null;

        // Only the learner's own words (the one ownership rule); one their resources link first.
        var matchingWords = (await VocabularyWordOwnership.AvailableTo(_store, userId)
                .Where(word => word.TargetLanguageTerm == normalizedTargetTerm)
                .ToListAsync())
            .OrderBy(word => word.Id, StringComparer.Ordinal)
            .ToList();
        if (matchingWords.Count == 0)
            return null;

        var linked = await WordIdsOnOwnedResourcesAsync(userId, matchingWords.Select(word => word.Id).ToArray());
        return matchingWords.FirstOrDefault(word => linked.Contains(word.Id)) ?? matchingWords[0];
    }

    public async Task<List<VocabularyWord>> GetAllVocabularyWordsAsync()
    {
        var userId = ActiveUserId;
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("GetAllVocabularyWordsAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<VocabularyWord>();
        }

        return await _store.Query<VocabularyWord>().OwnedBy(userId).ToListAsync();
    }

    public async Task<List<string>> GetVocabularyTargetTermsByLanguageAsync(string language, int? limit = null)
    {
        var userId = ActiveUserId;
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("GetVocabularyTargetTermsByLanguageAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<string>();
        }

        var resourceIds = (await _store.Query<LearningResource>()
                .Where(resource => resource.UserProfileId == userId && resource.Language == language)
                .ToListAsync())
            .Select(resource => resource.Id)
            .ToArray();
        if (resourceIds.Length == 0)
            return new List<string>();
        var wordIds = (await _store.Query<ResourceVocabularyMapping>()
                .Where(mapping => resourceIds.Contains(mapping.ResourceId))
                .ToListAsync())
            .Select(mapping => mapping.VocabularyWordId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (wordIds.Length == 0)
            return new List<string>();

        var terms = (await _store.Query<VocabularyWord>().OwnedBy(userId)
                .Where(word => wordIds.Contains(word.Id))
                .ToListAsync())
            .Select(word => word.TargetLanguageTerm!)
            .Distinct();
        if (limit.HasValue)
            terms = terms.Take(limit.Value);
        return terms.ToList();
    }

    public async Task<int> SaveWordAsync(VocabularyWord word, string? userProfileId = null)
    {
        var learner = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(learner) || word is null)
        {
            _logger.LogWarning("SaveWordAsync called without an active user — refusing to save to prevent cross-tenant data changes.");
            return -1;
        }

        try
        {
            var stored = await _store.Get<VocabularyWord>(word.Id);
            if (stored is not null && !VocabularyWordOwnership.IsLearners(stored.UserProfileId, learner))
            {
                _logger.LogWarning("Refused saving vocabulary word {WordId}: it is not the learner's.", word.Id);
                return -1;
            }

            if (stored is not null)
            {
                // Links are their own documents; the lists on this object are never written.
                word.LearningResources?.Clear();
                word.ResourceMappings?.Clear();
            }

            // The learner creating a word owns it; the stored owner stays on an update.
            word.UserProfileId = learner;
            TrimTerms(word);
            if (stored is null)
                await _store.Insert(word);
            else
                await _store.Update(word);
            return 1;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving vocabulary word {WordId}", word?.Id);
            return -1;
        }
    }

    public static List<LearningResource> OrderResourcesSmartFirst(IEnumerable<LearningResource> resources) =>
        resources
            .OrderByDescending(r => r.IsSmartResource)
            .ThenBy(r => r.IsSmartResource ? (r.Title ?? string.Empty) : string.Empty, StringComparer.CurrentCultureIgnoreCase)
            .ThenByDescending(r => r.IsSmartResource ? DateTime.MinValue : r.UpdatedAt)
            .ThenByDescending(r => r.CreatedAt)
            .ToList();

    public async Task<List<LearningResource>> GetAllResourcesAsync()
    {
        var userId = ActiveUserId;
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("GetAllResourcesAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<LearningResource>();
        }

        // Only the learner's own words of each resource; others stay linked but unseen.
        var list = await _store.Query<LearningResource>()
            .Where(r => r.UserProfileId == userId)
            .ToListAsync();
        await FillVocabularyAsync(list, userId);
        return OrderResourcesSmartFirst(list);
    }

    public async Task<List<LearningResource>> GetAllResourcesLightweightAsync(
        string filterType = null!, List<string> filterLanguages = null!, string? userProfileId = null)
    {
        var userId = !string.IsNullOrEmpty(userProfileId) ? userProfileId : ActiveUserId;
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("GetAllResourcesLightweightAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<LearningResource>();
        }

        var query = _store.Query<LearningResource>().Where(r => r.UserProfileId == userId);

        if (!string.IsNullOrEmpty(filterType) && filterType != "All")
            query = query.Where(r => r.MediaType == filterType);

        if (filterLanguages != null && filterLanguages.Count > 0)
            query = query.Where(r => filterLanguages.Contains(r.Language!));

        var list = (await query.ToListAsync())
            .OrderByDescending(r => r.UpdatedAt)
            .ThenByDescending(r => r.CreatedAt)
            .ToList();
        return OrderResourcesSmartFirst(list);
    }

    public async Task<LearningResource?> GetResourceAsync(string resourceId, string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("GetResourceAsync called without an active user — returning null to prevent cross-tenant data leak.");
            return null;
        }

        // Only the learner's own words are loaded (the one ownership rule): a word another
        // learner owns, or no one owns, stays linked but is not shown or used.
        var resource = await _store.Query<LearningResource>()
            .Where(r => r.Id == resourceId && r.UserProfileId == userId)
            .FirstOrDefaultAsync();

        if (resource is null)
        {
            _logger.LogWarning("GetResourceAsync refused a missing or unowned resource for the active user.");
            return null;
        }

        await FillVocabularyAsync([resource], userId);
        return resource;
    }

    public async Task<ResourceMetadataUpdateResult> UpdateResourceMetadataAsync(
        string resourceId,
        string userProfileId,
        ResourceMetadataSnapshot? original,
        string title,
        string? description,
        string? tags,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userProfileId))
        {
            _logger.LogWarning("UpdateResourceMetadataAsync called without an owner — refusing write to prevent cross-tenant data changes.");
            return ResourceMetadataUpdateResult.NotFoundOrForbidden;
        }

        if (string.IsNullOrWhiteSpace(resourceId) || string.IsNullOrWhiteSpace(title) || original is null)
        {
            _logger.LogWarning("UpdateResourceMetadataAsync refused an invalid resource ID, title, or original snapshot.");
            return ResourceMetadataUpdateResult.ValidationFailed;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var updatedAt = DateTime.UtcNow;
        if (updatedAt <= original.UpdatedAt)
            updatedAt = original.UpdatedAt.AddTicks(10);

        var resource = await _store.Get<LearningResource>(resourceId, cancellationToken: cancellationToken);
        if (resource is not null && MatchOriginalMetadata(resource, userProfileId, original))
        {
            resource.Title = title;
            resource.Description = description;
            resource.Tags = tags;
            resource.UpdatedAt = updatedAt;
            await _store.Update(resource, cancellationToken: cancellationToken);
            return ResourceMetadataUpdateResult.Success;
        }

        if (resource is null || resource.UserProfileId != userProfileId)
        {
            _logger.LogWarning("UpdateResourceMetadataAsync refused a missing or unowned resource.");
            return ResourceMetadataUpdateResult.NotFoundOrForbidden;
        }

        if (resource.IsSmartResource)
        {
            _logger.LogWarning("UpdateResourceMetadataAsync refused a smart resource.");
            return ResourceMetadataUpdateResult.SmartReadOnly;
        }

        return ResourceMetadataUpdateResult.Conflict;
    }

    public async Task<ResourceMetadataUpdateResult> UpdateResourceContentAsync(
        string resourceId, string userProfileId, ResourceContentSnapshot? original,
        ResourceContentUpdate? content, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userProfileId))
        {
            _logger.LogWarning("UpdateResourceContentAsync refused an absent owner.");
            return ResourceMetadataUpdateResult.NotFoundOrForbidden;
        }

        if (string.IsNullOrWhiteSpace(resourceId) || original is null || content is null
            || string.IsNullOrWhiteSpace(content.Title))
            return ResourceMetadataUpdateResult.ValidationFailed;

        cancellationToken.ThrowIfCancellationRequested();
        var updatedAt = DateTime.UtcNow;
        if (updatedAt <= original.Metadata.UpdatedAt)
            updatedAt = original.Metadata.UpdatedAt.AddTicks(10);

        var resource = await _store.Get<LearningResource>(resourceId, cancellationToken: cancellationToken);
        if (resource is not null
            && MatchOriginalMetadata(resource, userProfileId, original.Metadata)
            && resource.MediaType == original.MediaType
            && resource.Language == original.Language
            && resource.MediaUrl == original.MediaUrl
            && resource.Transcript == original.Transcript
            && resource.Translation == original.Translation)
        {
            resource.Title = content.Title;
            resource.Description = content.Description;
            resource.Tags = content.Tags;
            resource.MediaType = content.MediaType;
            resource.Language = content.Language;
            resource.MediaUrl = content.MediaUrl;
            resource.Transcript = content.Transcript;
            resource.Translation = content.Translation;
            resource.UpdatedAt = updatedAt;
            await _store.Update(resource, cancellationToken: cancellationToken);
            return ResourceMetadataUpdateResult.Success;
        }

        if (resource is null || resource.UserProfileId != userProfileId)
            return ResourceMetadataUpdateResult.NotFoundOrForbidden;
        return resource.IsSmartResource
            ? ResourceMetadataUpdateResult.SmartReadOnly
            : ResourceMetadataUpdateResult.Conflict;
    }

    /// <summary>
    /// The resource is the owner's editable (non-smart) resource and still as the snapshot saw it.
    /// Replaces the original's SQL predicate: the store compares the timestamp in memory, so the
    /// snapshot's SQLite text form is not needed.
    /// </summary>
    internal static bool MatchOriginalMetadata(
        LearningResource resource, string userProfileId, ResourceMetadataSnapshot original) =>
        resource.UserProfileId == userProfileId
        && !resource.IsSmartResource
        && resource.UpdatedAt == original.UpdatedAt
        && resource.Title == original.Title
        && resource.Description == original.Description
        && resource.Tags == original.Tags;

    [Obsolete("Pass the original ResourceMetadataSnapshot and handle ResourceMetadataUpdateResult.")]
    public Task<bool> UpdateResourceMetadataAsync(
        string resourceId, string userProfileId, string title,
        string? description, string? tags, CancellationToken cancellationToken = default)
    {
        _logger.LogError("UpdateResourceMetadataAsync refused a metadata write without an original snapshot.");
        throw new InvalidOperationException(
            "Resource metadata updates require an original resource snapshot.");
    }

    public async Task<string> SaveResourceAsync(LearningResource resource, string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("SaveResourceAsync called without an active user — refusing write to prevent cross-tenant data changes.");
            return string.Empty;
        }

        // Set timestamps
        if (resource.CreatedAt == default)
            resource.CreatedAt = DateTime.UtcNow;

        resource.UpdatedAt = DateTime.UtcNow;

        try
        {
            var vocabularyWordIds = (resource.Vocabulary ?? new List<VocabularyWord>())
                .Select(v => v.Id).ToList();

            var stored = await _store.Get<LearningResource>(resource.Id);
            if (stored is not null && stored.UserProfileId != userId)
            {
                _logger.LogWarning("SaveResourceAsync refused an unowned resource.");
                return string.Empty;
            }

            if (vocabularyWordIds.Count > 0
                && !await AreVocabularyWordsAvailableToUserAsync(vocabularyWordIds, userId))
            {
                _logger.LogWarning("SaveResourceAsync refused a resource containing missing or unowned vocabulary.");
                return string.Empty;
            }

            resource.UserProfileId = userId;

            // Vocabulary links are only ever added here, never removed. A caller that loaded the
            // resource without its words sends an empty list, and replacing the links with it
            // would unlink every word of the resource. Unlinking has its own owner-scoped paths
            // (RemoveVocabularyFromResourceAsync, BulkRemoveWordsFromResourceAsync). Only the
            // learner's own words are linked; a link to a word they cannot see stays as it is.
            var ownedWords = vocabularyWordIds.Count == 0
                ? new List<VocabularyWord>()
                : await _store.Query<VocabularyWord>().OwnedBy(userId)
                    .Where(v => vocabularyWordIds.Contains(v.Id))
                    .ToListAsync();
            var linked = stored is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : (await _store.Query<ResourceVocabularyMapping>()
                        .Where(mapping => mapping.ResourceId == resource.Id)
                        .ToListAsync())
                    .Select(mapping => mapping.VocabularyWordId)
                    .ToHashSet(StringComparer.Ordinal);

            await using var session = _store.OpenSession();
            if (stored is null)
                session.Add(resource);
            else
                session.Update(resource);
            foreach (var word in ownedWords.Where(word => linked.Add(word.Id)))
            {
                session.Add(new ResourceVocabularyMapping
                {
                    ResourceId = resource.Id,
                    VocabularyWordId = word.Id
                });
            }
            await session.SaveChanges();

            if (stored is null)
                resource.Vocabulary = ownedWords;
            return resource.Id;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SaveResourceAsync error");
            return string.Empty;
        }
    }

    public async Task<ResourceCreationResult> CreateOwnedResourceWithVocabularyAsync(
        LearningResource resource, IReadOnlyList<VocabularyWord> words,
        string userProfileId, CancellationToken cancellationToken = default, bool triggerSync = true)
    {
        if (string.IsNullOrWhiteSpace(userProfileId))
        {
            _logger.LogWarning("CreateOwnedResourceWithVocabularyAsync refused an absent owner.");
            return new(ResourceCreationStatus.NotFoundOrForbidden);
        }

        if (resource is null || words is null || resource.IsSmartResource
            || string.IsNullOrWhiteSpace(resource.Id)
            || string.IsNullOrWhiteSpace(resource.Title)
            || resource.Vocabulary.Count != 0 || resource.VocabularyMappings.Count != 0
            || words.Any(word => string.IsNullOrWhiteSpace(word.Id)
                || string.IsNullOrWhiteSpace(word.TargetLanguageTerm))
            || words.Select(word => word.Id).Distinct(StringComparer.Ordinal).Count() != words.Count
            || words.Select(word => word.TargetLanguageTerm!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() != words.Count)
            return new(ResourceCreationStatus.Invalid);

        cancellationToken.ThrowIfCancellationRequested();
        if (!await _store.Exists<UserProfile>(userProfileId, cancellationToken))
            return new(ResourceCreationStatus.NotFoundOrForbidden);

        var ids = words.Select(word => word.Id).ToArray();
        if (await _store.Exists<LearningResource>(resource.Id, cancellationToken)
            || ids.Length != 0 && await _store.Query<VocabularyWord>()
                .Where(word => ids.Contains(word.Id)).AnyAsync(cancellationToken))
            return new(ResourceCreationStatus.AlreadyExists);
        if (resource.Tags?.Contains("starter", StringComparison.OrdinalIgnoreCase) == true
            && (await _store.Query<LearningResource>()
                    .Where(row => row.UserProfileId == userProfileId)
                    .ToListAsync(cancellationToken))
                .Any(row => row.Language == resource.Language && row.Tags != null && row.Tags.Contains("starter", StringComparison.Ordinal)))
            return new(ResourceCreationStatus.AlreadyExists);

        var now = DateTime.UtcNow;
        resource.UserProfileId = userProfileId;
        resource.CreatedAt = now;
        resource.UpdatedAt = now;
        await using var session = _store.OpenSession();
        session.Add(resource);
        foreach (var word in words)
        {
            word.UserProfileId = userProfileId;
            word.CreatedAt = now;
            word.UpdatedAt = now;
            TrimTerms(word);
            session.Add(word);
            session.Add(new ResourceVocabularyMapping
            {
                ResourceId = resource.Id,
                VocabularyWordId = word.Id
            });
        }

        await session.SaveChanges(cancellationToken);
        return new(ResourceCreationStatus.Success, resource.Id);
    }

    public async Task<int> DeleteResourceAsync(
        LearningResource resource, string? userProfileId = null,
        bool allowSmartResource = true, bool triggerSync = true)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("DeleteResourceAsync called without an active user — refusing delete to prevent cross-tenant data changes.");
            return 0;
        }

        var resourceId = resource.Id;
        var owned = await _store.Get<LearningResource>(resourceId);
        if (owned is null || owned.UserProfileId != userId || (!allowSmartResource && owned.IsSmartResource))
        {
            _logger.LogWarning("DeleteResourceAsync refused a missing or unowned resource.");
            return 0;
        }

        try
        {
            // The resource's links cascade with it; its words, and the learner's progress and
            // history on them, stay.
            var work = new PendingWrites();
            var affected = await QueueResourceRemovalAsync(work, [resourceId], CancellationToken.None);
            await work.SaveAsync(_store);
            return affected;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DeleteResourceAsync error for resource {ResourceId}", resourceId);
            return -1;
        }
    }

    public async Task<List<LearningResource>> SearchResourcesAsync(string query)
    {
        var userId = ActiveUserId;
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("SearchResourcesAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<LearningResource>();
        }

        bool Has(string? text) => text != null && text.Contains(query, StringComparison.Ordinal);
        return (await _store.Query<LearningResource>()
                .Where(r => r.UserProfileId == userId)
                .ToListAsync())
            .Where(r => Has(r.Title) || Has(r.Description) || Has(r.Tags) || Has(r.Language))
            .ToList();
    }

    // Get resources of a specific type
    public async Task<List<LearningResource>> GetResourcesByTypeAsync(string mediaType)
    {
        var userId = ActiveUserId;
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("GetResourcesByTypeAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<LearningResource>();
        }

        return await _store.Query<LearningResource>()
            .Where(r => r.UserProfileId == userId && r.MediaType == mediaType)
            .ToListAsync();
    }

    // Get all vocabulary lists
    public Task<List<LearningResource>> GetVocabularyListsAsync()
    {
        return GetResourcesByTypeAsync("Vocabulary List");
    }

    // Get resources by language
    public async Task<List<LearningResource>> GetResourcesByLanguageAsync(string language)
    {
        var userId = ActiveUserId;
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("GetResourcesByLanguageAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<LearningResource>();
        }

        return await _store.Query<LearningResource>()
            .Where(r => r.UserProfileId == userId && r.Language == language)
            .ToListAsync();
    }

    // Get all smart resources
    public async Task<List<LearningResource>> GetSmartResourcesAsync(string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("GetSmartResourcesAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<LearningResource>();
        }

        return await _store.Query<LearningResource>()
            .Where(r => r.UserProfileId == userId && r.IsSmartResource)
            .ToListAsync();
    }

    // Get smart resource by type
    public async Task<LearningResource?> GetSmartResourceByTypeAsync(string smartResourceType)
    {
        var userId = ActiveUserId;
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("GetSmartResourceByTypeAsync called without an active user — returning null to prevent cross-tenant data leak.");
            return null;
        }

        return await _store.Query<LearningResource>()
            .Where(r => r.UserProfileId == userId && r.IsSmartResource && r.SmartResourceType == smartResourceType)
            .FirstOrDefaultAsync();
    }

    public async Task<int> MergeSmartResourceCopiesAsync(
        string keeperId, IReadOnlyCollection<string> copyIds, string? userProfileId = null,
        CancellationToken ct = default)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("MergeSmartResourceCopiesAsync called without an active user — refusing to prevent cross-tenant data changes.");
            return 0;
        }

        var copies = copyIds.Where(id => !string.IsNullOrWhiteSpace(id) && id != keeperId)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (string.IsNullOrWhiteSpace(keeperId) || copies.Length == 0)
            return 0;

        try
        {
            var keeper = await _store.Query<LearningResource>()
                .Where(r => r.Id == keeperId && r.UserProfileId == userId && r.IsSmartResource)
                .FirstOrDefaultAsync(ct);
            if (keeper is null || string.IsNullOrEmpty(keeper.SmartResourceType))
            {
                _logger.LogWarning("MergeSmartResourceCopiesAsync refused a missing or unowned keeper.");
                return 0;
            }

            var type = keeper.SmartResourceType;
            var owned = await _store.Query<LearningResource>()
                .Where(r => copies.Contains(r.Id) && r.UserProfileId == userId
                    && r.IsSmartResource && r.SmartResourceType == type)
                .ToListAsync(ct);
            if (owned.Count == 0)
                return 0;
            var ownedIds = owned.Select(r => r.Id).ToArray();

            await using var session = _store.OpenSession();
            foreach (var row in await _store.Query<ExampleSentence>()
                .Where(s => s.LearningResourceId != null && ownedIds.Contains(s.LearningResourceId))
                .ToListAsync(ct))
            {
                row.LearningResourceId = keeperId;
                session.Update(row);
            }
            foreach (var row in await _store.Query<VideoImport>()
                .Where(v => v.LearningResourceId != null && ownedIds.Contains(v.LearningResourceId))
                .ToListAsync(ct))
            {
                row.LearningResourceId = keeperId;
                session.Update(row);
            }
            foreach (var row in await _store.Query<VocabularyLookup>()
                .Where(l => l.ResourceId != null && ownedIds.Contains(l.ResourceId))
                .ToListAsync(ct))
            {
                row.ResourceId = keeperId;
                session.Update(row);
            }
            foreach (var row in await _store.Query<VocabularyLearningContext>()
                .Where(c => c.LearningResourceId != null && ownedIds.Contains(c.LearningResourceId))
                .ToListAsync(ct))
            {
                row.LearningResourceId = keeperId;
                session.Update(row);
            }

            // The copies' word links go with them; the rows retargeted above are no longer theirs.
            foreach (var mapping in await _store.Query<ResourceVocabularyMapping>()
                .Where(m => ownedIds.Contains(m.ResourceId))
                .ToListAsync(ct))
                session.Remove<ResourceVocabularyMapping>(mapping.Id);
            foreach (var id in ownedIds)
                session.Remove<LearningResource>(id);
            await session.SaveChanges(ct);
            return owned.Count;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MergeSmartResourceCopiesAsync error for resource {ResourceId}", keeperId);
            return -1;
        }
    }

    // Add vocabulary word to a learning resource
    public async Task<bool> AddVocabularyToResourceAsync(
        string resourceId,
        string vocabularyWordId,
        string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("AddVocabularyToResourceAsync called without an active user — refusing write to prevent cross-tenant data changes.");
            return false;
        }

        try
        {
            var resource = await _store.Get<LearningResource>(resourceId);
            if (resource is null
                || resource.UserProfileId != userId
                || !await IsVocabularyWordAvailableToUserAsync(vocabularyWordId, userId))
            {
                _logger.LogWarning("AddVocabularyToResourceAsync refused a missing or unowned resource/vocabulary pair.");
                return false;
            }

            if (await _store.Query<ResourceVocabularyMapping>()
                    .Where(m => m.ResourceId == resourceId && m.VocabularyWordId == vocabularyWordId)
                    .AnyAsync())
                return false;

            await _store.Insert(new ResourceVocabularyMapping
            {
                ResourceId = resourceId,
                VocabularyWordId = vocabularyWordId
            });
            return true;
        }
        catch (Exception ex)
        {
            // False is how this method reports a failure. Not every caller checks it, so the
            // log is the only place the cause is sure to be kept.
            _logger.LogError(ex, "Adding vocabulary word {WordId} to resource {ResourceId} failed.", vocabularyWordId, resourceId);
            return false;
        }
    }

    // Remove vocabulary word from a learning resource
    public async Task<bool> RemoveVocabularyFromResourceAsync(
        string resourceId,
        string vocabularyWordId,
        string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("RemoveVocabularyFromResourceAsync called without an active user — refusing write to prevent cross-tenant data changes.");
            return false;
        }

        try
        {
            var resource = await _store.Get<LearningResource>(resourceId);
            // Only a link to the learner's own word; a hidden word's link stays.
            if (resource is not null && resource.UserProfileId == userId
                && await IsVocabularyWordAvailableToUserAsync(vocabularyWordId, userId))
            {
                var mappings = await _store.Query<ResourceVocabularyMapping>()
                    .Where(m => m.ResourceId == resourceId && m.VocabularyWordId == vocabularyWordId)
                    .ToListAsync();
                if (mappings.Count > 0)
                {
                    await using var session = _store.OpenSession();
                    foreach (var mapping in mappings)
                        session.Remove<ResourceVocabularyMapping>(mapping.Id);
                    await session.SaveChanges();
                    return true;
                }
            }

            _logger.LogWarning("RemoveVocabularyFromResourceAsync refused a missing or unowned resource/vocabulary pair.");
            return false;
        }
        catch (Exception ex)
        {
            // As in AddVocabularyToResourceAsync: false reaches the caller, the cause is logged.
            _logger.LogError(ex, "Removing vocabulary word {WordId} from resource {ResourceId} failed.", vocabularyWordId, resourceId);
            return false;
        }
    }

    public async Task<bool> StarterResourceExistsAsync(
        string? targetLanguage = null, string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("StarterResourceExistsAsync called without an active user — returning false to prevent cross-tenant data leak (and to avoid blocking starter creation).");
            return false;
        }

        var query = _store.Query<LearningResource>().Where(r => r.UserProfileId == userId);
        if (!string.IsNullOrEmpty(targetLanguage))
            query = query.Where(r => r.Language == targetLanguage);

        return (await query.ToListAsync())
            .Any(r => r.Tags != null && r.Tags.Contains("starter", StringComparison.Ordinal));
    }

    public async Task GetStarterVocabulary(string nativeLanguage, string targetLanguage)
    {
        // Guard: don't create duplicates
        if (await StarterResourceExistsAsync(targetLanguage))
        {
            _logger.LogInformation("Starter resource already exists for {Language}, skipping creation", targetLanguage);
            return;
        }

        // The template only substitutes two values, so it is filled without a template engine.
        string prompt;
        using (var templateStream = await FileSystem.OpenAppPackageFileAsync("GetStarterVocabulary.scriban-txt"))
        using (var reader = new StreamReader(templateStream))
        {
            prompt = RenderStarterPrompt(await reader.ReadToEndAsync(), nativeLanguage, targetLanguage);
        }

        try
        {
            var response = await AiService.SendPrompt<string>(prompt);

            if (string.IsNullOrWhiteSpace(response))
            {
                _logger.LogWarning("AI returned empty response for starter vocabulary");
                return;
            }

            var resource = new LearningResource
            {
                Title = "Sentence Studio Starter Vocabulary",
                Description = $"Starter vocabulary for learning {targetLanguage}",
                MediaType = "Vocabulary List",
                Language = targetLanguage,
                Tags = "starter,vocabulary",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            var vocabularyWords = VocabularyWord.ParseVocabularyWords(response);

            // Save the resource first
            if (string.IsNullOrEmpty(await SaveResourceAsync(resource)))
            {
                _logger.LogWarning("Starter vocabulary was not created: its resource could not be saved.");
                return;
            }

            foreach (var word in vocabularyWords)
            {
                // The learner whose starter resource this is creates the words.
                word.UserProfileId = resource.UserProfileId;
                if (word.CreatedAt == default)
                    word.CreatedAt = DateTime.UtcNow;
                word.UpdatedAt = DateTime.UtcNow;
                TrimTerms(word);
                await _store.Insert(word);

                // Associate the word with the resource
                await AddVocabularyToResourceAsync(resource.Id, word.Id);
            }

            _logger.LogInformation("Starter vocabulary resource created");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred in GetStarterVocabulary");
        }
    }

    internal static string RenderStarterPrompt(string template, string nativeLanguage, string targetLanguage) =>
        System.Text.RegularExpressions.Regex.Replace(
            template,
            @"\{\{\s*(native_language|target_language)\s*\}\}",
            match => match.Groups[1].Value == "native_language" ? nativeLanguage : targetLanguage);

    // --- Enhanced Vocabulary Management Methods ---

    public async Task<List<VocabularyWord>> GetAllVocabularyWordsWithResourcesAsync(
        string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("GetAllVocabularyWordsWithResourcesAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<VocabularyWord>();
        }

        var words = await _store.Query<VocabularyWord>().OwnedBy(userId).ToListAsync();
        await FillLearningResourcesAsync(words, userId);
        return words;
    }

    public async Task<List<VocabularyWord>> SearchVocabularyWordsAsync(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return await GetAllVocabularyWordsWithResourcesAsync();

        var userId = ActiveUserId;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("SearchVocabularyWordsAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<VocabularyWord>();
        }

        var searchTerm = query.ToLower().Trim();
        var words = (await _store.Query<VocabularyWord>().OwnedBy(userId).ToListAsync())
            .Where(vw => MatchesSearch(vw, searchTerm))
            .ToList();
        await FillLearningResourcesAsync(words, userId);
        return words;
    }

    public async Task<List<VocabularyWord>> SearchVocabularyWordsForResourceAsync(
        string query, string language, string resourceId, int limit = 20,
        string? userProfileId = null, CancellationToken cancellationToken = default)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("SearchVocabularyWordsForResourceAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<VocabularyWord>();
        }

        if (string.IsNullOrWhiteSpace(language)
            || language.Equals("Other", StringComparison.OrdinalIgnoreCase)
            || !await _store.Query<LearningResource>()
                .Where(resource => resource.Id == resourceId && resource.UserProfileId == userId
                    && !resource.IsSmartResource && resource.Language == language)
                .AnyAsync(cancellationToken))
            return [];

        return await SearchWordsOutsideResourceAsync(query, language, resourceId, userId, Math.Max(0, limit), cancellationToken);
    }

    public async Task<List<VocabularyWord>> GetOrphanedVocabularyWordsAsync(string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("GetOrphanedVocabularyWordsAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<VocabularyWord>();
        }

        // Only the learner's own words that none of their resources link (the one ownership
        // rule: another account's word, or one recorded to no one, is never offered).
        var linked = await WordIdsOnOwnedResourcesAsync(userId, null);
        return (await VocabularyWordOwnership.AvailableTo(_store, userId).ToListAsync())
            .Where(vw => !linked.Contains(vw.Id))
            .ToList();
    }

    public async Task<List<VocabularyWord>> GetAssociatedVocabularyWordsAsync(string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
            return new List<VocabularyWord>();

        var linked = await WordIdsOnOwnedResourcesAsync(userId, null);
        var words = (await _store.Query<VocabularyWord>().OwnedBy(userId).ToListAsync())
            .Where(vw => linked.Contains(vw.Id))
            .ToList();
        await FillLearningResourcesAsync(words, userId);
        return words;
    }

    public async Task<VocabularyWord?> GetVocabularyWordWithResourcesAsync(string wordId, string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
            return null;

        var word = await _store.Query<VocabularyWord>().OwnedBy(userId)
            .Where(vw => vw.Id == wordId)
            .FirstOrDefaultAsync();
        if (word is not null)
            await FillLearningResourcesAsync([word], userId);
        return word;
    }

    public async Task<VocabularyWord?> GetVocabularyWordByIdAsync(string wordId, string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
            return null;

        return await _store.Query<VocabularyWord>().OwnedBy(userId)
            .Where(vw => vw.Id == wordId)
            .FirstOrDefaultAsync();
    }

    public async Task<List<LearningResource>> GetResourcesForVocabularyWordAsync(string wordId, string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
            return new List<LearningResource>();

        var word = await GetVocabularyWordWithResourcesAsync(wordId, userId);
        return word?.LearningResources.ToList() ?? new List<LearningResource>();
    }

    public async Task<(int TotalWords, int AssociatedWords, int OrphanedWords)> GetVocabularyStatsAsync()
    {
        var userId = ActiveUserId;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("GetVocabularyStatsAsync called without an active user — returning zeroed stats to prevent cross-tenant data leak.");
            return (0, 0, 0);
        }

        var linked = await WordIdsOnOwnedResourcesAsync(userId, null);
        var words = await _store.Query<VocabularyWord>().OwnedBy(userId).ToListAsync();
        int totalWords = words.Count;
        int associatedWords = words.Count(w => linked.Contains(w.Id));
        var orphanedWords = totalWords - associatedWords;

        return (totalWords, associatedWords, orphanedWords);
    }

    public async Task<VocabularyWordDeleteResult> DeleteVocabularyWordAsync(
        string wordId, string? userProfileId = null, CancellationToken ct = default)
    {
        var owner = ResolveUserId(userProfileId);
        if (string.IsNullOrEmpty(owner))
        {
            _logger.LogWarning("DeleteVocabularyWordAsync called without an active user — refusing to delete to prevent cross-tenant data changes.");
            return VocabularyWordDeleteResult.NotFound;
        }
        if (string.IsNullOrWhiteSpace(wordId))
            return VocabularyWordDeleteResult.NotFound;

        try
        {
            var refusal = await DeleteRefusalAsync(_store, wordId, owner, ct);
            if (refusal is { } refused)
                return refused;

            // Every remaining link is on one of the learner's resources (another would have
            // refused the delete above); the word's dependents go with it.
            var work = new PendingWrites();
            await QueueWordRemovalAsync(work, [wordId], ct);
            await work.SaveAsync(_store, ct);
            return VocabularyWordDeleteResult.Deleted;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Deleting vocabulary word {WordId} failed.", wordId);
            return VocabularyWordDeleteResult.Failed;
        }
    }

    private static async Task<VocabularyWordDeleteResult?> DeleteRefusalAsync(
        IDocumentStore store, string wordId, string owner, CancellationToken ct)
    {
        string[] ids = [wordId];
        if (!(await VocabularyWordOwnership.OwnedByAsync(store, ids, owner, ct)).Contains(wordId))
            return VocabularyWordDeleteResult.NotFound;
        if ((await VocabularyWordDependents.OthersDependOnAsync(store, ids, owner, ct)).Count > 0)
            return VocabularyWordDeleteResult.RefusedShared;
        if ((await VocabularyWordDependents.AnswersStillUseAsync(store, ids, ct)).Count > 0)
            return VocabularyWordDeleteResult.RefusedAnswers;
        return null;
    }

    public async Task<VocabularyWord?> GetVocabularyWordForLearnerAsync(
        string wordId, string? userProfileId, CancellationToken ct = default)
    {
        var owner = ResolveUserId(userProfileId);
        if (string.IsNullOrEmpty(owner))
        {
            _logger.LogWarning("GetVocabularyWordForLearnerAsync called without an active user — returning null to prevent cross-tenant data leak.");
            return null;
        }
        if (string.IsNullOrWhiteSpace(wordId))
            return null;
        return await _store.Query<VocabularyWord>().OwnedBy(owner)
            .Where(w => w.Id == wordId)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<bool> SetPhraseConstituentsForLearnerAsync(
        string phraseWordId, IReadOnlyCollection<string> constituentIds, string? userProfileId,
        CancellationToken ct = default)
    {
        var owner = ResolveUserId(userProfileId);
        if (string.IsNullOrEmpty(owner))
        {
            _logger.LogWarning("SetPhraseConstituentsForLearnerAsync called without an active user — refusing to write to prevent cross-tenant data changes.");
            return false;
        }
        if (string.IsNullOrWhiteSpace(phraseWordId) || constituentIds is null)
            return false;

        if (!(await VocabularyWordOwnership.OwnedByAsync(_store, [phraseWordId], owner, ct)).Contains(phraseWordId))
        {
            _logger.LogWarning("SetPhraseConstituentsForLearnerAsync refused a phrase that is not the learner's.");
            return false;
        }

        var wanted = await VocabularyWordOwnership.OwnedByAsync(_store,
            constituentIds.Where(id => !string.IsNullOrWhiteSpace(id) && id != phraseWordId).ToArray(),
            owner, ct);
        // The links the editor showed: those whose part is the learner's own word.
        var links = await _store.Query<PhraseConstituent>()
            .Where(link => link.PhraseWordId == phraseWordId && link.ConstituentWordId != null)
            .ToListAsync(ct);
        var ownedParts = await VocabularyWordOwnership.OwnedByAsync(_store,
            links.Select(link => link.ConstituentWordId!).ToArray(), owner, ct);
        var shown = links.Where(link => ownedParts.Contains(link.ConstituentWordId!)).ToList();
        var removed = shown.Where(link => !wanted.Contains(link.ConstituentWordId!)).ToList();
        var linked = shown.Select(link => link.ConstituentWordId!).ToHashSet(StringComparer.Ordinal);
        var added = wanted.Where(id => !linked.Contains(id)).ToList();
        if (removed.Count == 0 && added.Count == 0)
            return true;

        var work = new PendingWrites();
        foreach (var link in removed)
            work.Remove<PhraseConstituent>(link.Id);
        foreach (var id in added)
        {
            var link = new PhraseConstituent
            {
                PhraseWordId = phraseWordId, ConstituentWordId = id, CreatedAt = DateTime.UtcNow
            };
            work.Add(link, link.Id);
        }
        await work.SaveAsync(_store, ct);
        return true;
    }

    public async Task<VocabularyWordSaveResult> SaveLearnersVocabularyWordAsync(
        VocabularyWord word, string? userProfileId, CancellationToken ct = default)
    {
        var owner = ResolveUserId(userProfileId);
        if (string.IsNullOrEmpty(owner) || word is null)
        {
            _logger.LogWarning("SaveLearnersVocabularyWordAsync called without an active user — refusing to save to prevent cross-tenant data changes.");
            return VocabularyWordSaveResult.NotLearnersOwn;
        }
        if (!string.IsNullOrEmpty(word.Id)
            && await _store.Exists<VocabularyWord>(word.Id, ct)
            && !(await VocabularyWordOwnership.OwnedByAsync(_store, [word.Id], owner, ct)).Contains(word.Id))
        {
            _logger.LogWarning("Refused saving vocabulary word {WordId}: it is not the learner's.", word.Id);
            return VocabularyWordSaveResult.NotLearnersOwn;
        }
        return await SaveWordAsync(word, owner) < 0
            ? VocabularyWordSaveResult.Failed
            : VocabularyWordSaveResult.Saved;
    }

    public async Task<bool> UpdateVocabularyWordAsync(VocabularyWord word, string? userProfileId = null)
    {
        var owner = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(owner) || word is null)
        {
            _logger.LogWarning("UpdateVocabularyWordAsync called without an active user — refusing to update.");
            return false;
        }

        try
        {
            if (!await _store.Query<VocabularyWord>().OwnedBy(owner).Where(stored => stored.Id == word.Id).AnyAsync())
            {
                _logger.LogWarning("Refused updating vocabulary word {WordId}: it is not the learner's.", word.Id);
                return false;
            }
            word.UserProfileId = owner;
            word.UpdatedAt = DateTime.UtcNow;
            TrimTerms(word);
            await _store.Update(word);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Updating vocabulary word {WordId} failed.", word.Id);
            return false;
        }
    }

    public async Task<VocabularyWordTermsUpdateResult> UpdateVocabularyWordTermsAsync(string wordId, string targetTerm,
        string nativeTerm, string? userProfileId = null)
    {
        var owner = ResolveUserId(userProfileId);
        if (string.IsNullOrEmpty(owner))
        {
            _logger.LogWarning("UpdateVocabularyWordTermsAsync called without an active user — refusing to update.");
            return VocabularyWordTermsUpdateResult.NotLearnersOwn;
        }

        try
        {
            var word = await _store.Query<VocabularyWord>().OwnedBy(owner)
                .Where(candidate => candidate.Id == wordId)
                .FirstOrDefaultAsync();
            if (word == null)
                return VocabularyWordTermsUpdateResult.NotLearnersOwn;

            word.TargetLanguageTerm = targetTerm;
            word.NativeLanguageTerm = nativeTerm;
            word.UpdatedAt = DateTime.UtcNow;
            TrimTerms(word);
            await _store.Update(word);
            return VocabularyWordTermsUpdateResult.Updated;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating vocabulary word terms");
            return VocabularyWordTermsUpdateResult.Failed;
        }
    }

    public async Task<bool> BulkAssociateWordsWithResourceAsync(
        string resourceId,
        List<string> vocabularyWordIds,
        string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("BulkAssociateWordsWithResourceAsync called without an active user — refusing write to prevent cross-tenant data changes.");
            return false;
        }

        try
        {
            var resource = await _store.Get<LearningResource>(resourceId);
            if (resource == null || resource.UserProfileId != userId
                || !await AreVocabularyWordsAvailableToUserAsync(vocabularyWordIds, userId))
            {
                _logger.LogWarning("BulkAssociateWordsWithResourceAsync refused a missing or unowned resource/vocabulary set.");
                return false;
            }

            var wordIds = (await _store.Query<VocabularyWord>()
                    .Where(vw => vocabularyWordIds.Contains(vw.Id))
                    .ToListAsync())
                .Select(word => word.Id)
                .ToList();
            var linked = (await _store.Query<ResourceVocabularyMapping>()
                    .Where(mapping => mapping.ResourceId == resourceId)
                    .ToListAsync())
                .Select(mapping => mapping.VocabularyWordId)
                .ToHashSet(StringComparer.Ordinal);

            var work = new PendingWrites();
            foreach (var wordId in wordIds.Where(linked.Add))
            {
                // Every client refills a smart list from the learner's progress. The link's ID
                // comes from the list and the word, so the same word added twice is one row.
                var link = new ResourceVocabularyMapping
                {
                    ResourceId = resource.Id,
                    VocabularyWordId = wordId
                };
                if (resource.IsSmartResource)
                    link.Id = SyncIds.SmartResourceLink(resource.Id, wordId);
                var exists = resource.IsSmartResource && await _store.Exists<ResourceVocabularyMapping>(link.Id);
                if (!exists)
                    work.Add(link, link.Id);
            }
            await work.SaveAsync(_store);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Associating words with resource {ResourceId} failed.", resourceId);
            return false;
        }
    }

    public async Task<bool> BulkRemoveWordsFromResourceAsync(
        string resourceId,
        List<string> vocabularyWordIds,
        string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("BulkRemoveWordsFromResourceAsync called without an active user — refusing write to prevent cross-tenant data changes.");
            return false;
        }

        try
        {
            var ownsResource = await _store.Query<LearningResource>()
                .Where(r => r.Id == resourceId && r.UserProfileId == userId)
                .AnyAsync();
            if (!ownsResource)
            {
                _logger.LogWarning("BulkRemoveWordsFromResourceAsync refused a missing or unowned resource.");
                return false;
            }

            // Only links to the learner's own words; a hidden word's link stays.
            var ownWords = await VocabularyWordOwnership.OwnedByAsync(_store, vocabularyWordIds, userId);
            var mappingsToRemove = await _store.Query<ResourceVocabularyMapping>()
                .Where(rvm => rvm.ResourceId == resourceId && vocabularyWordIds.Contains(rvm.VocabularyWordId))
                .ToListAsync();

            var work = new PendingWrites();
            foreach (var mapping in mappingsToRemove.Where(mapping => ownWords.Contains(mapping.VocabularyWordId)))
                work.Remove<ResourceVocabularyMapping>(mapping.Id);
            await work.SaveAsync(_store);
            return true;
        }
        catch (Exception ex)
        {
            // As in AddVocabularyToResourceAsync: false reaches the caller, the cause is logged.
            _logger.LogError(ex, "Removing {Count} words from resource {ResourceId} failed.", vocabularyWordIds?.Count ?? 0, resourceId);
            return false;
        }
    }

    public async Task<VocabularyBulkDeleteResult> BulkDeleteVocabularyWordsAsync(
        List<string> vocabularyWordIds, string? userProfileId = null, CancellationToken ct = default)
    {
        int deleted = 0, shared = 0, answers = 0, notFound = 0, failed = 0;
        foreach (var id in (vocabularyWordIds ?? []).Distinct(StringComparer.Ordinal))
        {
            switch (await DeleteVocabularyWordAsync(id, userProfileId, ct))
            {
                case VocabularyWordDeleteResult.Deleted:
                    deleted++;
                    break;
                case VocabularyWordDeleteResult.RefusedShared:
                    shared++;
                    break;
                case VocabularyWordDeleteResult.RefusedAnswers:
                    answers++;
                    break;
                case VocabularyWordDeleteResult.NotFound:
                    notFound++;
                    break;
                default:
                    failed++;
                    break;
            }
        }
        return new VocabularyBulkDeleteResult(deleted, shared, answers, notFound, failed);
    }

    public async Task<List<VocabularyWord>> GetVocabularyWordsByResourceAsync(
        string resourceId,
        string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("GetVocabularyWordsByResourceAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new List<VocabularyWord>();
        }

        if (!await _store.Query<LearningResource>()
                .Where(r => r.Id == resourceId && r.UserProfileId == userId)
                .AnyAsync())
            return new List<VocabularyWord>();
        var wordIds = (await _store.Query<ResourceVocabularyMapping>()
                .Where(rvm => rvm.ResourceId == resourceId)
                .ToListAsync())
            .Select(rvm => rvm.VocabularyWordId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (wordIds.Length == 0)
            return new List<VocabularyWord>();
        return await _store.Query<VocabularyWord>().OwnedBy(userId)
            .Where(vw => wordIds.Contains(vw.Id))
            .ToListAsync();
    }

    private Task<bool> IsVocabularyWordAvailableToUserAsync(
        string vocabularyWordId,
        string userId) =>
        VocabularyWordOwnership.AvailableTo(_store, userId)
            .Where(word => word.Id == vocabularyWordId)
            .AnyAsync();

    private async Task<bool> AreVocabularyWordsAvailableToUserAsync(
        IReadOnlyCollection<string> vocabularyWordIds,
        string userId)
    {
        if (vocabularyWordIds.Any(string.IsNullOrWhiteSpace))
            return false;

        var distinctIds = vocabularyWordIds
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return await VocabularyWordOwnership.AvailableTo(_store, userId)
            .Where(word => distinctIds.Contains(word.Id))
            .CountAsync() == distinctIds.Count;
    }

    public async Task<VocabularyWord?> FindDuplicateVocabularyWordAsync(string targetTerm, string nativeTerm, CancellationToken ct = default)
    {
        var userId = ActiveUserId;
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("FindDuplicateVocabularyWordAsync called without an active user — returning null to prevent cross-tenant data leak.");
            return null;
        }

        var targetKey = VocabularyDuplicatePolicy.NormalizeTargetTerm(targetTerm);
        var nativeKey = VocabularyDuplicatePolicy.NormalizeKeyPart(nativeTerm);

        // Only the learner's own words, linked or not (the one ownership rule).
        var candidates = await _store.Query<VocabularyWord>().OwnedBy(userId).ToListAsync(ct);

        return candidates.FirstOrDefault(word =>
            VocabularyDuplicatePolicy.NormalizeTargetTerm(word.TargetLanguageTerm) == targetKey &&
            VocabularyDuplicatePolicy.NormalizeKeyPart(word.NativeLanguageTerm) == nativeKey);
    }

    public async Task<VocabularyDuplicateScanResult> FindDuplicateVocabularyGroupsAsync(
        string? focusTerm = null,
        int skip = 0,
        int take = 20,
        CancellationToken ct = default,
        string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("FindDuplicateVocabularyGroupsAsync called without an active user — returning empty result to prevent cross-tenant data leak.");
            return new VocabularyDuplicateScanResult(Array.Empty<VocabularyDuplicateGroup>(), 0, 0);
        }

        take = Math.Clamp(take, 1, 100);
        skip = Math.Max(0, skip);
        var groups = await ScanDuplicateGroupsAsync(_store, userId, VocabularyDuplicatePolicy.NormalizeTargetTerm(focusTerm), ct);

        var parts = groups.SelectMany(group => group.MergeParts).ToList();
        return new VocabularyDuplicateScanResult(
            groups.Skip(skip).Take(take).ToList(),
            groups.Count,
            groups.Sum(group => group.Words.Count - 1),
            parts.Count,
            parts.Sum(part => part.RemovableCount),
            groups.Count(group => group.EffectiveRisk == VocabularyDuplicateRisk.Review),
            groups.Count(group => group.EffectiveRisk == VocabularyDuplicateRisk.Blocked));
    }

    public async Task<IReadOnlyList<VocabularyDuplicateAiGroup>> GetDuplicateGroupsForAiAsync(
        CancellationToken ct = default, string? userProfileId = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("GetDuplicateGroupsForAiAsync called without an active user — returning no groups.");
            return [];
        }

        var groups = (await ScanDuplicateGroupsAsync(_store, userId, null, ct))
            .Where(group => group.EffectiveRisk == VocabularyDuplicateRisk.Review)
            .ToList();
        if (groups.Count == 0)
            return [];

        var ids = groups.SelectMany(group => group.Words.Select(info => info.Word.Id)).ToArray();
        var mappings = await _store.Query<ResourceVocabularyMapping>()
            .Where(mapping => ids.Contains(mapping.VocabularyWordId))
            .ToListAsync(ct);
        var resourceIds = mappings.Select(mapping => mapping.ResourceId).Distinct(StringComparer.Ordinal).ToArray();
        var resourceTitles = (await _store.Query<LearningResource>()
                .Where(resource => resourceIds.Contains(resource.Id) && resource.UserProfileId == userId)
                .ToListAsync(ct))
            .ToDictionary(resource => resource.Id, resource => resource.Title, StringComparer.Ordinal);
        var titles = mappings
            .Where(mapping => resourceTitles.ContainsKey(mapping.ResourceId))
            .Select(mapping => new { mapping.VocabularyWordId, Title = resourceTitles[mapping.ResourceId] })
            .Where(mapping => !string.IsNullOrWhiteSpace(mapping.Title))
            .GroupBy(mapping => mapping.VocabularyWordId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => group.Select(mapping => mapping.Title!.Trim()).Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal).Take(3).ToArray(),
                StringComparer.Ordinal);
        var examples = (await _store.Query<ExampleSentence>().OwnedBy(userId)
                .Where(sentence => ids.Contains(sentence.VocabularyWordId) && !sentence.IsFlagged)
                .ToListAsync(ct))
            .GroupBy(sentence => sentence.VocabularyWordId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group =>
                {
                    var best = group.OrderByDescending(sentence => sentence.IsCore).ThenBy(sentence => sentence.CreatedAt).First();
                    return string.IsNullOrWhiteSpace(best.NativeSentence)
                        ? best.TargetSentence.Trim()
                        : $"{best.TargetSentence.Trim()} ({best.NativeSentence.Trim()})";
                },
                StringComparer.Ordinal);

        return groups.Select(group => new VocabularyDuplicateAiGroup(group.NormalizedTerm, group.DisplayTerm,
                group.Words.Select(info => new VocabularyDuplicateAiCopy(
                    info.Word.Id,
                    info.Word.NativeLanguageTerm?.Trim() ?? string.Empty,
                    info.Word.Lemma,
                    info.Word.PartOfSpeech is { } partOfSpeech ? VocabularyPartOfSpeechTokens.ToToken(partOfSpeech) : null,
                    info.Word.LexicalUnitType.ToString(),
                    info.Word.Language,
                    Snippet(info.Word.MnemonicText, 160),
                    examples.GetValueOrDefault(info.Word.Id),
                    titles.GetValueOrDefault(info.Word.Id) ?? []))
                    .ToArray()))
            .ToArray();

        static string? Snippet(string? text, int length) => string.IsNullOrWhiteSpace(text) ? null
            : text.Trim().Length <= length ? text.Trim() : text.Trim()[..length];
    }

    private static async Task<List<VocabularyDuplicateGroup>> ScanDuplicateGroupsAsync(
        IDocumentStore store, string userId, string? focusKey, CancellationToken ct)
    {
        var words = await store.Query<VocabularyWord>().OwnedBy(userId)
            .Where(word => word.TargetLanguageTerm != null)
            .ToListAsync(ct);
        var candidateGroups = words
            .Select(word => (Word: word, Key: VocabularyDuplicatePolicy.BuildTargetKey(word)))
            .Where(item => !string.IsNullOrWhiteSpace(item.Key))
            .Where(item => string.IsNullOrWhiteSpace(focusKey) || item.Key == focusKey)
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .ToList();
        if (candidateGroups.Count == 0)
            return [];
        // Copies the learner (or the AI) kept apart stay hidden until a new copy of the term
        // arrives; an undone decision no longer hides them.
        var keptApart = (await store.Query<VocabularyDuplicateDecision>()
                .Where(decision => decision.UserProfileId == userId
                    && decision.Kind == VocabularyDuplicateDecisionKind.KeptApart && decision.UndoneAt == null)
                .ToListAsync(ct))
            .ToLookup(decision => decision.TermKey, decision => decision.CopyIdList.ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal);
        candidateGroups = candidateGroups
            .Where(group => !keptApart[group.Key].Any(copies => group.All(item => copies.Contains(item.Word.Id))))
            .ToList();
        if (candidateGroups.Count == 0)
            return [];

        var ids = candidateGroups.SelectMany(group => group.Select(item => item.Word.Id)).ToArray();
        var userResourceIds = await OwnedResourceIdsAsync(store, userId, ct);
        var resourceCounts = (await store.Query<ResourceVocabularyMapping>()
                .Where(mapping => ids.Contains(mapping.VocabularyWordId))
                .ToListAsync(ct))
            .Where(mapping => userResourceIds.Contains(mapping.ResourceId))
            .GroupBy(mapping => mapping.VocabularyWordId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(mapping => mapping.ResourceId).Distinct().Count(),
                StringComparer.Ordinal);
        var shared = await GetDeleteWordIdsWithOtherUserReferencesAsync(store, ids, userId, userResourceIds, ct);
        // The learner's own history on each copy (the keeper is the copy they have learned).
        var history = (await store.Query<VocabularyProgress>()
                .Where(progress => progress.UserId == userId && ids.Contains(progress.VocabularyWordId))
                .ToListAsync(ct))
            .GroupBy(progress => progress.VocabularyWordId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => (Mastery: (double)group.Max(progress => progress.MasteryScore),
                    Attempts: group.Sum(progress => progress.TotalAttempts)),
                StringComparer.Ordinal);

        var groups = new List<VocabularyDuplicateGroup>();
        foreach (var candidate in candidateGroups)
        {
            var copies = VocabularyDuplicateGroup.OrderWordsByMergePreference(candidate.Select(item =>
                new VocabularyDuplicateWordInfo(item.Word, resourceCounts.GetValueOrDefault(item.Word.Id),
                    EncodingScoreHelper.CalculateWithLabel(item.Word, 0).Score,
                    shared.Contains(item.Word.Id),
                    history.GetValueOrDefault(item.Word.Id).Mastery,
                    history.GetValueOrDefault(item.Word.Id).Attempts)));
            var keeper = copies.FirstOrDefault(info => !shared.Contains(info.Word.Id));
            var removable = keeper is null ? [] : copies
                .Where(info => info != keeper && !shared.Contains(info.Word.Id))
                .Select(info => info.Word.Id)
                .ToArray();
            // Every copy counts, the shared ones too: a merge keeps them but moves the learner's
            // links and history on them to the keeper, so a different meaning there is a loss too.
            var differences = keeper is null
                ? Array.Empty<VocabularyDuplicateDifference>()
                : VocabularyDuplicatePolicy.Differences(copies.Select(info => info.Word).ToArray());
            var (risk, blockedReason) = keeper is null
                ? (VocabularyDuplicateRisk.Blocked, "Vocabulary_DuplicatesAllShared")
                : removable.Length == 0
                    ? (VocabularyDuplicateRisk.Blocked, "Vocabulary_DuplicatesOthersShared")
                    : differences.Count > 0
                        ? (VocabularyDuplicateRisk.Review, (string?)null)
                        : (VocabularyDuplicateRisk.Safe, (string?)null);
            // The merges that lose nothing: each set of identical copies with one to keep and one
            // to remove (the whole group when it is safe).
            var parts = risk == VocabularyDuplicateRisk.Blocked ? Array.Empty<VocabularyDuplicateMergePart>()
                : VocabularyDuplicatePolicy.SameWordSets(copies, info => info.Word)
                    .Select(set => (Keeper: set.FirstOrDefault(info => !info.UsedByOthers), Set: set))
                    .Where(part => part.Keeper is not null
                        && part.Set.Any(info => info != part.Keeper && !info.UsedByOthers))
                    .Select(part => new VocabularyDuplicateMergePart(part.Keeper!.Word.Id,
                        part.Set.Where(info => info != part.Keeper).Select(info => info.Word.Id).ToArray(),
                        part.Set.Where(info => info != part.Keeper && !info.UsedByOthers)
                            .Select(info => info.Word.Id).ToArray()))
                    .ToArray();
            groups.Add(new VocabularyDuplicateGroup(
                candidate.Key,
                copies.First().Word.TargetLanguageTerm?.Trim() ?? candidate.Key,
                copies,
                risk == VocabularyDuplicateRisk.Safe,
                blockedReason,
                risk,
                keeper?.Word.Id,
                removable,
                differences,
                parts));
        }

        return groups
            .OrderBy(group => group.EffectiveRisk switch
            {
                VocabularyDuplicateRisk.Review => 0,
                VocabularyDuplicateRisk.Blocked => 1,
                _ => 2
            })
            .ThenByDescending(group => group.Words.Count)
            .ThenBy(group => group.DisplayTerm, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<VocabularyMergeAllResult> MergeSafeDuplicateGroupsAsync(
        CancellationToken ct = default, string? userProfileId = null, string? focusTerm = null,
        IReadOnlyCollection<string>? leaveOut = null, IReadOnlyCollection<string>? keepers = null)
    {
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("MergeSafeDuplicateGroupsAsync called without an active user — merging nothing.");
            return VocabularyMergeAllResult.None;
        }

        var safe = (await ScanDuplicateGroupsAsync(_store, userId,
                VocabularyDuplicatePolicy.NormalizeTargetTerm(focusTerm), ct))
            .SelectMany(group => group.MergeParts
                .Select(part => VocabularyDuplicatePolicy.ForPage(part, leaveOut, keepers))
                .OfType<VocabularyDuplicateMergePart>()
                .Select(part => (Group: group, Part: part)))
            .ToList();

        var merged = 0;
        var removed = 0;
        var refused = new List<(string DisplayTerm, string RefusalKey)>();
        // Cancelled: stop between merges and still report the ones already made.
        foreach (var (group, part) in safe.TakeWhile(_ => !ct.IsCancellationRequested))
        {
            // A copy another learner uses stays, but the learner's own links and history on it
            // still move to the keeper.
            VocabularyMergeResult? result = null;
            try
            {
                result = await MergeWithoutSyncAsync(part.KeeperId, part.OtherIds.ToList(), userId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Each group merges in its own session: one that fails is reported and the others
                // still merge.
                _logger.LogError(ex, "Merge all: the duplicate group {Term} did not merge.", group.NormalizedTerm);
                refused.Add((group.DisplayTerm, "Vocabulary_MergeFailed"));
            }
            if (result is { Changed: true })
            {
                merged++;
                removed += result.Deleted;
            }
            else if (result is not null)
            {
                refused.Add((group.DisplayTerm, result.RefusalKey ?? "Vocabulary_MergeRefusedNothingToMove"));
            }
        }

        _logger.LogInformation(
            "Merge all: {Merged} of {Safe} safe duplicate merges made, {Removed} copies removed, {Refused} refused, cancelled {Cancelled}.",
            merged, safe.Count, removed, refused.Count, ct.IsCancellationRequested);
        return new VocabularyMergeAllResult(merged, removed, refused);
    }

    public async Task<List<LearningResource>> GetResourcesContainingWordAsync(string vocabularyWordId)
    {
        var resourceIds = (await _store.Query<ResourceVocabularyMapping>()
                .Where(rvm => rvm.VocabularyWordId == vocabularyWordId)
                .ToListAsync())
            .Select(rvm => rvm.ResourceId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (resourceIds.Length == 0)
            return new List<LearningResource>();
        return await _store.Query<LearningResource>()
            .Where(lr => resourceIds.Contains(lr.Id))
            .ToListAsync();
    }

    public async Task<LearningResource?> FindDuplicateByMediaUrlAsync(string mediaUrl)
    {
        if (string.IsNullOrWhiteSpace(mediaUrl))
            return null;

        var normalizedUrl = mediaUrl.Trim().ToLower();

        return (await _store.Query<LearningResource>()
                .Where(lr => lr.MediaUrl != null)
                .ToListAsync())
            .FirstOrDefault(lr => lr.MediaUrl!.Trim().ToLower() == normalizedUrl);
    }

    public async Task<int> BulkUpdateLemmasAsync(Dictionary<string, string> wordIdToLemma,
        string? userProfileId = null)
    {
        if (wordIdToLemma == null || !wordIdToLemma.Any())
            return 0;
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("BulkUpdateLemmasAsync called without an active user — refusing write to prevent cross-tenant data changes.");
            return 0;
        }

        var ids = wordIdToLemma.Keys.ToArray();
        var words = await _store.Query<VocabularyWord>().OwnedBy(userId)
            .Where(w => ids.Contains(w.Id))
            .ToListAsync();
        var work = new PendingWrites();
        foreach (var word in words)
        {
            word.Lemma = wordIdToLemma[word.Id];
            word.UpdatedAt = DateTime.UtcNow;
            work.Update(word, word.Id);
        }
        await work.SaveAsync(_store);
        return words.Count;
    }

    public async Task<int> BulkSetLanguageAsync(List<string> vocabularyWordIds, string language,
        string? userProfileId = null)
    {
        if (vocabularyWordIds == null || vocabularyWordIds.Count == 0 || string.IsNullOrWhiteSpace(language))
            return 0;
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("BulkSetLanguageAsync called without an active user — refusing write to prevent cross-tenant data changes.");
            return 0;
        }

        try
        {
            var words = await _store.Query<VocabularyWord>().OwnedBy(userId)
                .Where(vw => vocabularyWordIds.Contains(vw.Id))
                .ToListAsync();

            var now = DateTime.UtcNow;
            var work = new PendingWrites();
            foreach (var word in words)
            {
                word.Language = language;
                word.UpdatedAt = now;
                work.Update(word, word.Id);
            }
            await work.SaveAsync(_store);
            return words.Count;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error bulk setting vocabulary word language");
            return 0;
        }
    }

    public async Task<int> BulkAddTagsAsync(List<string> vocabularyWordIds, IEnumerable<string> tagsToAdd,
        string? userProfileId = null)
    {
        if (vocabularyWordIds == null || vocabularyWordIds.Count == 0 || tagsToAdd == null)
            return 0;
        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("BulkAddTagsAsync called without an active user — refusing write to prevent cross-tenant data changes.");
            return 0;
        }

        var normalizedNewTags = tagsToAdd
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalizedNewTags.Count == 0)
            return 0;

        try
        {
            var words = await _store.Query<VocabularyWord>().OwnedBy(userId)
                .Where(vw => vocabularyWordIds.Contains(vw.Id))
                .ToListAsync();

            var now = DateTime.UtcNow;
            var work = new PendingWrites();
            int updated = 0;
            foreach (var word in words)
            {
                var existing = (word.Tags ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();
                var added = normalizedNewTags
                    .Where(tag => !existing.Any(e => string.Equals(e, tag, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                if (added.Count > 0)
                {
                    word.Tags = string.Join(", ", existing.Concat(added));
                    word.UpdatedAt = now;
                    work.Update(word, word.Id);
                    updated++;
                }
            }
            await work.SaveAsync(_store);
            return updated;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error bulk adding tags to vocabulary words");
            return 0;
        }
    }

    public async Task<int> MergeVocabularyWordsAsync(string keeperWordId, List<string> deleteWordIds,
        CancellationToken ct = default, string? userProfileId = null) =>
        (await MergeVocabularyWordsWithResultAsync(keeperWordId, deleteWordIds, ct, userProfileId)).Deleted;

    public async Task<VocabularyMergeResult> MergeVocabularyWordsWithResultAsync(string keeperWordId,
        List<string> deleteWordIds, CancellationToken ct = default, string? userProfileId = null)
    {
        if (string.IsNullOrWhiteSpace(keeperWordId) || deleteWordIds == null || !deleteWordIds.Any())
            return VocabularyMergeResult.None;

        // Never let the keeper appear in its own delete list.
        deleteWordIds = deleteWordIds.Where(id => !string.IsNullOrWhiteSpace(id) && id != keeperWordId).Distinct().ToList();
        if (!deleteWordIds.Any())
            return VocabularyMergeResult.None;

        var userId = ResolveUserId(userProfileId);
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("MergeVocabularyWordsAsync called without an active user — refusing to merge to prevent cross-tenant data changes.");
            return VocabularyMergeResult.None;
        }

        return await MergeWithoutSyncAsync(keeperWordId, deleteWordIds, userId, ct);
    }

    private async Task<VocabularyMergeResult> MergeWithoutSyncAsync(string keeperWordId,
        List<string> deleteWordIds, string userId, CancellationToken ct)
    {
        deleteWordIds = deleteWordIds.Where(id => !string.IsNullOrWhiteSpace(id) && id != keeperWordId).Distinct().ToList();
        if (string.IsNullOrWhiteSpace(keeperWordId) || deleteWordIds.Count == 0)
            return VocabularyMergeResult.Refused("Vocabulary_MergeRefusedNothingToMove");

        // The checks read the store, the writes are collected and committed in one session.
        var work = new PendingWrites();
        var merged = await MergeWithinTransactionAsync(work, keeperWordId, deleteWordIds, userId, ct);
        if (merged.Changed)
            await work.SaveAsync(_store, ct);
        return merged;
    }

    private async Task<VocabularyMergeResult> MergeWithinTransactionAsync(PendingWrites work,
        string keeperWordId, List<string> deleteWordIds, string userId, CancellationToken ct)
    {
        // B69: a word that is not recorded to the learner is never merged. The field merge would
        // hand its memory aids to the keeper, and the delete would remove a row the learner does
        // not own; a keeper that is not theirs would receive their aids.
        string[] requested = [keeperWordId, .. deleteWordIds];
        var existing = (await _store.Query<VocabularyWord>()
                .Where(word => requested.Contains(word.Id))
                .ToListAsync(ct))
            .Select(word => word.Id)
            .ToList();
        var ownedWords = await VocabularyWordOwnership.OwnedByAsync(_store, existing, userId, ct);
        var notOwned = existing.Count(id => !ownedWords.Contains(id));
        if (notOwned > 0)
        {
            _logger.LogWarning(
                "MergeVocabularyWordsAsync refused: {Count} copies are not active user {UserId}'s.",
                notOwned, userId);
            return VocabularyMergeResult.Refused("Vocabulary_MergeRefusedNotYours");
        }

        int deleted = 0;
        bool changed = false;
        var userResourceIds = await OwnedResourceIdsAsync(_store, userId, ct);

        // Current-user mappings for the keeper, to avoid duplicate resource links. A word is the
        // learner's by its recorded owner, so a keeper in none of their resources still merges.
        var keeperResourceIds = (await _store.Query<ResourceVocabularyMapping>()
                .Where(m => m.VocabularyWordId == keeperWordId)
                .ToListAsync(ct))
            .Where(m => userResourceIds.Contains(m.ResourceId))
            .Select(m => m.ResourceId)
            .ToHashSet(StringComparer.Ordinal);

        var keeperHasOtherUserReferences = (await GetDeleteWordIdsWithOtherUserReferencesAsync(
                _store, new[] { keeperWordId }, userId, userResourceIds, ct))
            .Contains(keeperWordId);
        if (keeperHasOtherUserReferences)
        {
            _logger.LogWarning(
                "MergeVocabularyWordsAsync keeper word {KeeperWordId} is shared outside active user {UserId} — refusing to merge to prevent cross-tenant artifact leaks.",
                keeperWordId, userId);
            return VocabularyMergeResult.Refused("Vocabulary_MergeRefusedKeeperShared");
        }

        var deleteWordIdsWithUnownedArtifacts = await GetDeleteWordIdsWithUnownedArtifactsAsync(_store, deleteWordIds, userId, ct);
        var mergeableDeleteWordIds = deleteWordIds
            .Where(id => !deleteWordIdsWithUnownedArtifacts.Contains(id))
            .ToList();
        if (mergeableDeleteWordIds.Count == 0)
        {
            _logger.LogWarning(
                "MergeVocabularyWordsAsync found only unowned-artifact-linked duplicates for active user {UserId} — refusing to merge to avoid orphaning data.",
                userId);
            return VocabularyMergeResult.Refused("Vocabulary_MergeRefusedNothingToMove");
        }

        // Reassign only the active user's resource mappings from the duplicates to the keeper.
        var mappingsToReassign = (await _store.Query<ResourceVocabularyMapping>()
                .Where(m => mergeableDeleteWordIds.Contains(m.VocabularyWordId))
                .ToListAsync(ct))
            .Where(m => userResourceIds.Contains(m.ResourceId))
            .OrderBy(m => mergeableDeleteWordIds.IndexOf(m.VocabularyWordId))
            .ToList();
        foreach (var mapping in mappingsToReassign)
        {
            if (keeperResourceIds.Add(mapping.ResourceId))
            {
                var link = new ResourceVocabularyMapping
                {
                    Id = Guid.NewGuid().ToString(),
                    ResourceId = mapping.ResourceId,
                    VocabularyWordId = keeperWordId
                };
                work.Add(link, link.Id);
            }
            work.Remove<ResourceVocabularyMapping>(mapping.Id);
            changed = true;
        }

        var deleteWordIdsWithOtherUserReferences = await GetDeleteWordIdsWithOtherUserReferencesAsync(
            _store, mergeableDeleteWordIds, userId, userResourceIds, ct, work);
        var unsharedDeleteWordIds = mergeableDeleteWordIds
            .Where(id => !deleteWordIdsWithOtherUserReferences.Contains(id))
            .ToList();

        // Preserve + recombine learning history before the words (and their cascade) are removed.
        changed |= await MergeVocabularyWordFieldsAsync(work, keeperWordId, unsharedDeleteWordIds, ownedWords, ct);
        changed |= await MergeLearningProgressAsync(work, keeperWordId, mergeableDeleteWordIds, userId, ct);
        changed |= await ReparentDependentVocabularyArtifactsAsync(work, keeperWordId, mergeableDeleteWordIds, unsharedDeleteWordIds, userId, ct);

        var removable = unsharedDeleteWordIds.Where(existing.Contains).ToArray();
        if (removable.Length > 0)
        {
            // What still points at a removed copy after the moves above goes with it, as the
            // database cascade did after the original's single SaveChanges.
            await QueueWordRemovalAsync(work, removable, ct);
            deleted = removable.Length;
            changed = true;
        }

        return new VocabularyMergeResult(deleted, changed);
    }

    private async Task<bool> ReparentDependentVocabularyArtifactsAsync(
        PendingWrites work,
        string keeperWordId,
        IReadOnlyCollection<string> deleteWordIds,
        IReadOnlyCollection<string> unsharedDeleteWordIds,
        string userId,
        CancellationToken ct)
    {
        if (deleteWordIds.Count == 0)
            return false;

        var changed = false;
        var deleteIds = deleteWordIds.ToArray();

        // A sentence is the learner's by its own recorded owner, not by the resource it came
        // from: their sentences with no resource move to the keeper too, and another learner's
        // sentence on the learner's resource never does.
        var examples = work.Live(await _store.Query<ExampleSentence>().OwnedBy(userId)
                .Where(e => deleteIds.Contains(e.VocabularyWordId))
                .ToListAsync(ct), e => e.Id);
        foreach (var example in examples)
        {
            example.VocabularyWordId = keeperWordId;
            example.UpdatedAt = DateTime.UtcNow;
            work.Update(example, example.Id);
            changed = true;
        }

        var minimalPairAttempts = work.Live(await _store.Query<MinimalPairAttempt>()
                .Where(a => a.UserId == userId && (deleteIds.Contains(a.PromptWordId) || deleteIds.Contains(a.SelectedWordId)))
                .ToListAsync(ct), a => a.Id);
        foreach (var attempt in minimalPairAttempts)
        {
            if (deleteWordIds.Contains(attempt.PromptWordId))
                attempt.PromptWordId = keeperWordId;

            if (deleteWordIds.Contains(attempt.SelectedWordId))
                attempt.SelectedWordId = keeperWordId;

            work.Update(attempt, attempt.Id);
            changed = true;
        }

        // Only the pairs of the words being merged: a moved pair can land only on one of these.
        var mergedWordIds = deleteWordIds.Append(keeperWordId).Distinct(StringComparer.Ordinal).ToArray();
        var allUserMinimalPairs = work.Live(await _store.Query<MinimalPair>()
                .Where(p => p.UserId == userId
                    && (mergedWordIds.Contains(p.VocabularyWordAId) || mergedWordIds.Contains(p.VocabularyWordBId)))
                .ToListAsync(ct), p => p.Id);
        var minimalPairByKey = allUserMinimalPairs
            .ToDictionary(pair => BuildPairKey(pair.VocabularyWordAId, pair.VocabularyWordBId), StringComparer.Ordinal);
        var minimalPairs = allUserMinimalPairs
            .Where(p => deleteWordIds.Contains(p.VocabularyWordAId) || deleteWordIds.Contains(p.VocabularyWordBId))
            .ToList();
        foreach (var pair in minimalPairs)
        {
            minimalPairByKey.Remove(BuildPairKey(pair.VocabularyWordAId, pair.VocabularyWordBId));
            var wordAId = deleteWordIds.Contains(pair.VocabularyWordAId) ? keeperWordId : pair.VocabularyWordAId;
            var wordBId = deleteWordIds.Contains(pair.VocabularyWordBId) ? keeperWordId : pair.VocabularyWordBId;
            (wordAId, wordBId) = NormalizePairOrder(wordAId, wordBId);
            var pairId = pair.Id;
            var attemptsOfPair = work.Live(await _store.Query<MinimalPairAttempt>()
                    .Where(a => a.PairId == pairId)
                    .ToListAsync(ct), a => a.Id)
                .Where(a => a.PairId == pairId)
                .ToList();

            var targetKey = BuildPairKey(wordAId, wordBId);
            minimalPairByKey.TryGetValue(targetKey, out var existingPair);

            if (wordAId == wordBId)
            {
                foreach (var attempt in attemptsOfPair)
                    work.Remove<MinimalPairAttempt>(attempt.Id);
                work.Remove<MinimalPair>(pair.Id);
            }
            else if (existingPair != null)
            {
                foreach (var attempt in attemptsOfPair)
                {
                    attempt.PairId = existingPair.Id;
                    work.Update(attempt, attempt.Id);
                }

                work.Remove<MinimalPair>(pair.Id);
            }
            else
            {
                pair.VocabularyWordAId = wordAId;
                pair.VocabularyWordBId = wordBId;
                pair.UpdatedAt = DateTime.UtcNow;
                work.Update(pair, pair.Id);
                minimalPairByKey[targetKey] = pair;
            }

            changed = true;
        }

        if (unsharedDeleteWordIds.Count > 0)
        {
            // Only the links of the words being merged: a moved link can land only on one of these.
            var linkedWordIds = unsharedDeleteWordIds.Append(keeperWordId)
                .Distinct(StringComparer.Ordinal).ToArray();
            var allPhraseConstituents = work.Live(await _store.Query<PhraseConstituent>()
                    .Where(pc => linkedWordIds.Contains(pc.PhraseWordId)
                        || (pc.ConstituentWordId != null && linkedWordIds.Contains(pc.ConstituentWordId)))
                    .ToListAsync(ct), pc => pc.Id);
            var phraseConstituentByKey = allPhraseConstituents
                .GroupBy(pc => BuildPhraseConstituentKey(pc.PhraseWordId, pc.ConstituentWordId), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var phraseConstituents = allPhraseConstituents
                .Where(pc => unsharedDeleteWordIds.Contains(pc.PhraseWordId) || (pc.ConstituentWordId != null && unsharedDeleteWordIds.Contains(pc.ConstituentWordId)))
                .ToList();
            foreach (var phraseConstituent in phraseConstituents)
            {
                phraseConstituentByKey.Remove(BuildPhraseConstituentKey(phraseConstituent.PhraseWordId, phraseConstituent.ConstituentWordId));
                var phraseWordId = unsharedDeleteWordIds.Contains(phraseConstituent.PhraseWordId)
                    ? keeperWordId
                    : phraseConstituent.PhraseWordId;
                var constituentWordId = phraseConstituent.ConstituentWordId != null && unsharedDeleteWordIds.Contains(phraseConstituent.ConstituentWordId)
                    ? keeperWordId
                    : phraseConstituent.ConstituentWordId;

                var targetKey = BuildPhraseConstituentKey(phraseWordId, constituentWordId);
                phraseConstituentByKey.TryGetValue(targetKey, out var existingLink);

                // A phrase copy whose part is another copy of the same word: the link would point
                // the keeper at itself.
                if (existingLink != null || phraseWordId == constituentWordId)
                {
                    work.Remove<PhraseConstituent>(phraseConstituent.Id);
                }
                else
                {
                    phraseConstituent.PhraseWordId = phraseWordId;
                    phraseConstituent.ConstituentWordId = constituentWordId;
                    work.Update(phraseConstituent, phraseConstituent.Id);
                    phraseConstituentByKey[targetKey] = phraseConstituent;
                }

                changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// Copies fields the keeper lacks from the duplicates. Only between the learner's own words
    /// (<paramref name="learnersWords"/>, B69): another learner's memory aids never move.
    /// </summary>
    private async Task<bool> MergeVocabularyWordFieldsAsync(
        PendingWrites work,
        string keeperWordId,
        IReadOnlyCollection<string> deleteWordIds,
        IReadOnlySet<string> learnersWords,
        CancellationToken ct)
    {
        if (!learnersWords.Contains(keeperWordId) || deleteWordIds.Count == 0)
            return false;
        var loadedKeeper = await _store.Get<VocabularyWord>(keeperWordId, cancellationToken: ct);
        var keeper = loadedKeeper is null ? null : work.Track(loadedKeeper, keeperWordId);
        if (keeper == null)
            return false;

        var ownDuplicates = deleteWordIds.Where(learnersWords.Contains).ToArray();
        // In the caller's (merge preference) order, so a field comes from the same copy everywhere.
        var duplicates = work.Live(await _store.Query<VocabularyWord>()
                .Where(w => ownDuplicates.Contains(w.Id))
                .ToListAsync(ct), w => w.Id)
            .OrderBy(w => Array.IndexOf(ownDuplicates, w.Id))
            .ToList();

        var changed = false;
        foreach (var duplicate in duplicates)
        {
            // An empty meaning is no difference (VocabularyDuplicatePolicy.Differences): it is filled here.
            changed |= CopyIfMissing(() => keeper.NativeLanguageTerm, value => keeper.NativeLanguageTerm = value,
                duplicate.NativeLanguageTerm);
            changed |= CopyIfMissing(() => keeper.Lemma, value => keeper.Lemma = value, duplicate.Lemma);
            if (keeper.PartOfSpeech is null or VocabularyPartOfSpeech.Unknown
                && duplicate.PartOfSpeech is not (null or VocabularyPartOfSpeech.Unknown))
            {
                keeper.PartOfSpeech = duplicate.PartOfSpeech;
                changed = true;
            }
            // Every copy's tags, once each (the "a, b" form BulkAddTagsAsync writes).
            var tags = (keeper.Tags ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            var added = (duplicate.Tags ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(tag => !tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (added.Count > 0)
            {
                keeper.Tags = string.Join(", ", tags.Concat(added));
                changed = true;
            }
            changed |= CopyIfMissing(() => keeper.MnemonicText, value => keeper.MnemonicText = value, duplicate.MnemonicText);
            changed |= CopyIfMissing(() => keeper.MnemonicImageUri, value => keeper.MnemonicImageUri = value, duplicate.MnemonicImageUri);
            changed |= CopyIfMissing(() => keeper.AudioPronunciationUri, value => keeper.AudioPronunciationUri = value, duplicate.AudioPronunciationUri);

            if (keeper.LexicalUnitType == LexicalUnitType.Unknown && duplicate.LexicalUnitType != LexicalUnitType.Unknown)
            {
                keeper.LexicalUnitType = duplicate.LexicalUnitType;
                changed = true;
            }

            // "Unknown" is no language: the copy that names one fills it.
            if (VocabularyDuplicatePolicy.IsUnknownLanguage(keeper.Language)
                && !VocabularyDuplicatePolicy.IsUnknownLanguage(duplicate.Language))
            {
                keeper.Language = duplicate.Language;
                changed = true;
            }
        }

        if (changed)
        {
            keeper.UpdatedAt = DateTime.UtcNow;
            TrimTerms(keeper);
            work.Update(keeper, keeper.Id);
        }

        return changed;
    }

    private static bool CopyIfMissing(Func<string?> getCurrent, Action<string?> setCurrent, string? candidate)
    {
        if (!string.IsNullOrWhiteSpace(getCurrent()) || string.IsNullOrWhiteSpace(candidate))
            return false;

        setCurrent(candidate);
        return true;
    }

    /// <summary>
    /// Words among <paramref name="deleteWordIds"/> another learner's data uses. With
    /// <paramref name="work"/>, the rows are read as this operation has changed them so far
    /// (the original read them through its change tracker's pending state after the mappings moved).
    /// </summary>
    private static async Task<HashSet<string>> GetDeleteWordIdsWithOtherUserReferencesAsync(
        IDocumentStore store,
        IReadOnlyCollection<string> deleteWordIds,
        string userId,
        IReadOnlySet<string> userResourceIds,
        CancellationToken ct,
        PendingWrites? work = null)
    {
        var sharedWordIds = new HashSet<string>(StringComparer.Ordinal);
        var ids = deleteWordIds.ToArray();
        if (ids.Length == 0)
            return sharedWordIds;

        var mappings = await store.Query<ResourceVocabularyMapping>()
            .Where(m => ids.Contains(m.VocabularyWordId))
            .ToListAsync(ct);
        sharedWordIds.UnionWith((work?.Live(mappings, m => m.Id) ?? mappings)
            .Where(m => ids.Contains(m.VocabularyWordId) && !userResourceIds.Contains(m.ResourceId))
            .Select(m => m.VocabularyWordId));

        sharedWordIds.UnionWith((await store.Query<VocabularyProgress>()
                .Where(p => ids.Contains(p.VocabularyWordId) && p.UserId != userId)
                .ToListAsync(ct))
            .Select(p => p.VocabularyWordId));

        var otherUserMinimalPairWords = await store.Query<MinimalPair>()
            .Where(p => p.UserId != userId && (ids.Contains(p.VocabularyWordAId) || ids.Contains(p.VocabularyWordBId)))
            .ToListAsync(ct);
        sharedWordIds.UnionWith(otherUserMinimalPairWords
            .SelectMany(pair => new[] { pair.VocabularyWordAId, pair.VocabularyWordBId })
            .Where(deleteWordIds.Contains));

        var otherUserAttemptWords = await store.Query<MinimalPairAttempt>()
            .Where(a => a.UserId != userId && (ids.Contains(a.PromptWordId) || ids.Contains(a.SelectedWordId)))
            .ToListAsync(ct);
        sharedWordIds.UnionWith(otherUserAttemptWords
            .SelectMany(attempt => new[] { attempt.PromptWordId, attempt.SelectedWordId })
            .Where(deleteWordIds.Contains));

        // A sentence not recorded to the learner (another learner's, or no one's) is someone
        // else's use of the word, by its recorded owner as everywhere.
        sharedWordIds.UnionWith(await SentenceWordsNotRecordedToAsync(store, deleteWordIds, userId, ct));

        sharedWordIds.UnionWith(await PhraseWordsLinkedToOthersAsync(store, deleteWordIds, userId, ct));

        return sharedWordIds;
    }

    private static async Task<HashSet<string>> GetDeleteWordIdsWithUnownedArtifactsAsync(
        IDocumentStore store,
        IReadOnlyCollection<string> deleteWordIds,
        string userId,
        CancellationToken ct)
    {
        var blockedWordIds = await PhraseWordsLinkedToOthersAsync(store, deleteWordIds, userId, ct);

        blockedWordIds.UnionWith(await SentenceWordsNotRecordedToAsync(store, deleteWordIds, userId, ct));

        return blockedWordIds;
    }

    /// <summary>
    /// Words among <paramref name="wordIds"/> in a phrase link (as the phrase or a part of it) whose
    /// other word is not recorded to <paramref name="userId"/>: that link is someone else's use of the
    /// word. A link between the learner's own words is theirs, and a merge moves it to the keeper.
    /// </summary>
    private static async Task<HashSet<string>> PhraseWordsLinkedToOthersAsync(
        IDocumentStore store, IReadOnlyCollection<string> wordIds, string userId, CancellationToken ct)
    {
        var ids = wordIds.ToArray();
        var links = await store.Query<PhraseConstituent>()
            .Where(pc => ids.Contains(pc.PhraseWordId) || (pc.ConstituentWordId != null && ids.Contains(pc.ConstituentWordId)))
            .ToListAsync(ct);
        var linkedToOthers = new HashSet<string>(StringComparer.Ordinal);
        if (links.Count == 0)
            return linkedToOthers;
        var involved = links
            .SelectMany(link => new[] { link.PhraseWordId, link.ConstituentWordId })
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var owned = await VocabularyWordOwnership.OwnedByAsync(store, involved, userId, ct);
        var othersLinks = links.Where(link => !(owned.Contains(link.PhraseWordId)
            && (link.ConstituentWordId is null || owned.Contains(link.ConstituentWordId))));
        foreach (var link in othersLinks)
        {
            if (wordIds.Contains(link.PhraseWordId))
                linkedToOthers.Add(link.PhraseWordId);
            if (link.ConstituentWordId != null && wordIds.Contains(link.ConstituentWordId))
                linkedToOthers.Add(link.ConstituentWordId);
        }
        return linkedToOthers;
    }

    /// <summary>
    /// Words among <paramref name="wordIds"/> with an example sentence not recorded to
    /// <paramref name="userId"/> (another learner's, or one recorded to no one: null or '').
    /// Decided by the sentence's recorded owner, the one ownership rule, never by its resource.
    /// </summary>
    private static async Task<HashSet<string>> SentenceWordsNotRecordedToAsync(
        IDocumentStore store, IReadOnlyCollection<string> wordIds, string userId, CancellationToken ct)
    {
        var ids = wordIds.ToArray();
        return (await store.Query<ExampleSentence>()
                .Where(example => ids.Contains(example.VocabularyWordId))
                .ToListAsync(ct))
            .Where(example => example.UserProfileId != userId)
            .Select(example => example.VocabularyWordId)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static (string WordAId, string WordBId) NormalizePairOrder(string wordAId, string wordBId) =>
        StringComparer.Ordinal.Compare(wordAId, wordBId) <= 0
            ? (wordAId, wordBId)
            : (wordBId, wordAId);

    private static string BuildPairKey(string wordAId, string wordBId)
    {
        (wordAId, wordBId) = NormalizePairOrder(wordAId, wordBId);
        return $"{wordAId}\u001f{wordBId}";
    }

    private static string BuildPhraseConstituentKey(string phraseWordId, string? constituentWordId) =>
        $"{phraseWordId}\u001f{constituentWordId ?? string.Empty}";

    /// <summary>
    /// Folds the learning progress and per-attempt contexts of the duplicate words into the keeper,
    /// for the learner. Collects the writes in <paramref name="work"/>; the caller commits them.
    /// </summary>
    private async Task<bool> MergeLearningProgressAsync(PendingWrites work, string keeperWordId, List<string> deleteWordIds, string userId, CancellationToken ct)
    {
        var allWordIds = new List<string>(deleteWordIds) { keeperWordId };

        var allProgresses = work.Live(await _store.Query<VocabularyProgress>()
                .Where(p => p.UserId == userId && allWordIds.Contains(p.VocabularyWordId))
                .ToListAsync(ct), p => p.Id);

        if (allProgresses.Count == 0)
            return false; // No practiced history on any of these words — nothing to preserve.

        var progressIds = allProgresses.Select(p => p.Id).ToList();
        var allContexts = work.Live(await _store.Query<VocabularyLearningContext>()
                .Where(c => progressIds.Contains(c.VocabularyProgressId))
                .ToListAsync(ct), c => c.Id);

        var contextsByProgress = allContexts
            .GroupBy(c => c.VocabularyProgressId)
            .ToDictionary(g => g.Key, g => g.ToList());

        int usersMerged = 0;
        int contextsReparented = 0;

        // A user who only had keeper progress is already correct and stays untouched.
        var userGroups = allProgresses.GroupBy(p => p.UserId)
            .Where(group => group.Any(p => p.VocabularyWordId != keeperWordId));
        foreach (var userGroup in userGroups)
        {
            var userProgresses = userGroup.ToList();
            var keeperProg = userProgresses.FirstOrDefault(p => p.VocabularyWordId == keeperWordId);
            var dupProgresses = userProgresses.Where(p => p.VocabularyWordId != keeperWordId).ToList();

            // Every learning context belonging to this user across keeper + duplicates.
            var userContexts = userProgresses
                .SelectMany(p => contextsByProgress.TryGetValue(p.Id, out var list) ? list : Enumerable.Empty<VocabularyLearningContext>())
                .ToList();

            if (keeperProg == null)
            {
                // This user practiced a duplicate but never the keeper word — give them a keeper record.
                keeperProg = new VocabularyProgress
                {
                    VocabularyWordId = keeperWordId,
                    UserId = userId
                };
                work.Add(keeperProg, keeperProg.Id);
            }

            VocabularyProgressFold.FoldInto(keeperProg, userProgresses, userContexts);
            work.Update(keeperProg, keeperProg.Id);

            // Re-parent every duplicate context onto the keeper before the duplicate progress
            // rows are removed, so their cascade has no children left to delete.
            foreach (var ctx in userContexts.Where(c => c.VocabularyProgressId != keeperProg.Id))
            {
                ctx.VocabularyProgressId = keeperProg.Id;
                ctx.UpdatedAt = DateTime.UtcNow;
                work.Update(ctx, ctx.Id);
                contextsReparented++;
            }

            foreach (var dp in dupProgresses)
                work.Remove<VocabularyProgress>(dp.Id);

            usersMerged++;
        }

        if (usersMerged > 0)
        {
            _logger.LogInformation(
                "Vocab merge: folded learning history into keeper {KeeperWordId} for {UserCount} user(s), re-parented {ContextCount} learning context(s) from {DuplicateCount} duplicate word(s).",
                keeperWordId, usersMerged, contextsReparented, deleteWordIds.Count);
        }

        return usersMerged > 0;
    }
}
