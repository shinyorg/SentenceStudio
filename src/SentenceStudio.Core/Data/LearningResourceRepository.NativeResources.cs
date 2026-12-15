using Microsoft.Extensions.Logging;
using SentenceStudio.Services;

namespace SentenceStudio.Data;

public partial class LearningResourceRepository
{
    public async Task<List<VocabularyWord>> SearchOwnedVocabularyForDraftAsync(
        string query, string language, string resourceId, string userProfileId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userProfileId))
        {
            _logger.LogWarning("Draft vocabulary search refused an absent owner.");
            return [];
        }
        if (string.IsNullOrWhiteSpace(language)
            || language.Equals("Other", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(resourceId))
            return [];
        // A changed form language is not persisted until Save, but only the
        // same owner's editable resource may search words in that draft language.
        if (!await _store.Query<LearningResource>()
                .Where(resource => resource.Id == resourceId && resource.UserProfileId == userProfileId
                    && !resource.IsSmartResource)
                .AnyAsync(cancellationToken))
            return [];

        // The learner's own words (the one ownership rule), linked or not, not yet in this resource.
        return await SearchWordsOutsideResourceAsync(query, language, resourceId, userProfileId, 20, cancellationToken);
    }

    public async Task<ResourceVocabularyWriteStatus> AttachOwnedVocabularyAsync(
        string resourceId, string wordId, string language, string userProfileId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userProfileId))
        {
            _logger.LogWarning("AttachOwnedVocabularyAsync refused an absent owner.");
            return ResourceVocabularyWriteStatus.NotFoundOrForbidden;
        }
        var (resource, refusal) = await EditableResourceAsync(
            userProfileId, resourceId, language, cancellationToken);
        if (resource is null)
            return refusal;

        var word = await _store.Get<VocabularyWord>(wordId, cancellationToken: cancellationToken);
        if (word is null || word.Language != language
            || !await IsVocabularyWordAvailableToUserAsync(wordId, userProfileId))
            return ResourceVocabularyWriteStatus.NotFoundOrForbidden;
        if (await _store.Query<ResourceVocabularyMapping>()
                .Where(mapping => mapping.ResourceId == resourceId && mapping.VocabularyWordId == wordId)
                .AnyAsync(cancellationToken))
            return ResourceVocabularyWriteStatus.AlreadyPresent;

        await _store.Insert(new ResourceVocabularyMapping
        {
            ResourceId = resourceId, VocabularyWordId = wordId
        }, cancellationToken: cancellationToken);
        return ResourceVocabularyWriteStatus.Success;
    }

    public async Task<ResourceVocabularyWriteStatus> CreateAndAttachOwnedVocabularyAsync(
        string resourceId, VocabularyWord word, string language, string userProfileId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userProfileId))
        {
            _logger.LogWarning("CreateAndAttachOwnedVocabularyAsync refused an absent owner.");
            return ResourceVocabularyWriteStatus.NotFoundOrForbidden;
        }
        if (word is null || string.IsNullOrWhiteSpace(word.TargetLanguageTerm))
            return ResourceVocabularyWriteStatus.Invalid;

        var (resource, refusal) = await EditableResourceAsync(
            userProfileId, resourceId, language, cancellationToken);
        if (resource is null)
            return refusal;

        var targetTerm = word.TargetLanguageTerm.Trim();
        // Only the learner's own words in the resource count; a hidden word is not shown there.
        if ((await AttachedOwnedTermsAsync(resourceId, userProfileId, cancellationToken))
            .Any(term => term != null && string.Equals(term, targetTerm, StringComparison.OrdinalIgnoreCase)))
            return ResourceVocabularyWriteStatus.AlreadyPresent;

        var work = new PendingWrites();
        var reusable = await FindReusableWordAsync(userProfileId, targetTerm,
            language, cancellationToken);
        if (reusable is null)
        {
            word.Id = Guid.NewGuid().ToString();
            word.UserProfileId = userProfileId;
            word.TargetLanguageTerm = targetTerm;
            word.NativeLanguageTerm = word.NativeLanguageTerm?.Trim() ?? string.Empty;
            word.Language = language;
            word.CreatedAt = DateTime.UtcNow;
            word.UpdatedAt = word.CreatedAt;
            if (word.LexicalUnitType == LexicalUnitType.Unknown)
                word.LexicalUnitType = VocabularyClassificationHeuristic.ClassifyHeuristic(targetTerm, word.Tags);
            work.Add(word, word.Id);
            reusable = word;
        }

        var link = new ResourceVocabularyMapping
        {
            ResourceId = resourceId, VocabularyWordId = reusable.Id
        };
        work.Add(link, link.Id);
        await work.SaveAsync(_store, cancellationToken);
        return ResourceVocabularyWriteStatus.Success;
    }

    public async Task<ResourceVocabularyImportResult> ImportOwnedVocabularyAsync(
        string resourceId, IReadOnlyList<VocabularyWord> words,
        string? language, string userProfileId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userProfileId))
        {
            _logger.LogWarning("ImportOwnedVocabularyAsync refused an absent owner.");
            return new(ResourceVocabularyWriteStatus.NotFoundOrForbidden);
        }
        if (words is null)
            return new(ResourceVocabularyWriteStatus.Invalid);

        var (resource, refusal) = await EditableResourceAsync(
            userProfileId, resourceId, language, cancellationToken,
            allowOtherLanguage: true);
        if (resource is null)
            return new(refusal);

        var seen = (await AttachedOwnedTermsAsync(resourceId, userProfileId, cancellationToken))
            .Where(term => term is not null)
            .Select(term => term!.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        var skipped = 0;
        var created = 0;
        var existingLinked = 0;
        var work = new PendingWrites();
        foreach (var candidate in words)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = candidate.TargetLanguageTerm?.Trim();
            if (string.IsNullOrWhiteSpace(target) || !seen.Add(target))
            {
                skipped++;
            }
            else
            {
                var wordLanguage = string.IsNullOrWhiteSpace(candidate.Language)
                    ? language : candidate.Language;
                var reusable = await FindReusableWordAsync(userProfileId, target,
                    wordLanguage, cancellationToken);
                if (reusable is null)
                {
                    candidate.Id = Guid.NewGuid().ToString();
                    candidate.UserProfileId = userProfileId;
                    candidate.TargetLanguageTerm = target;
                    candidate.NativeLanguageTerm = candidate.NativeLanguageTerm?.Trim()
                        ?? string.Empty;
                    candidate.Language = wordLanguage;
                    candidate.CreatedAt = DateTime.UtcNow;
                    candidate.UpdatedAt = candidate.CreatedAt;
                    if (candidate.LexicalUnitType == LexicalUnitType.Unknown)
                        candidate.LexicalUnitType = VocabularyClassificationHeuristic.ClassifyHeuristic(target, candidate.Tags);
                    work.Add(candidate, candidate.Id);
                    reusable = candidate;
                    created++;
                }
                else
                    existingLinked++;
                var link = new ResourceVocabularyMapping
                {
                    ResourceId = resourceId,
                    VocabularyWordId = reusable.Id
                };
                work.Add(link, link.Id);
                added++;
            }
        }
        await work.SaveAsync(_store, cancellationToken);
        return new(ResourceVocabularyWriteStatus.Success, added, skipped)
        {
            CreatedCount = created,
            ExistingLinkedCount = existingLinked
        };
    }

    public async Task<ResourceVocabularyWriteStatus> RemoveOwnedVocabularyAsync(
        string resourceId, string wordId, string userProfileId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userProfileId))
        {
            _logger.LogWarning("RemoveOwnedVocabularyAsync refused an absent owner.");
            return ResourceVocabularyWriteStatus.NotFoundOrForbidden;
        }
        var (resource, refusal) = await EditableResourceAsync(
            userProfileId, resourceId, null, cancellationToken);
        if (resource is null)
            return refusal;

        // Only a link to the learner's own word; a hidden word's link stays.
        var mappings = await _store.Query<ResourceVocabularyMapping>()
            .Where(row => row.ResourceId == resourceId && row.VocabularyWordId == wordId)
            .ToListAsync(cancellationToken);
        if (mappings.Count == 0
            || !await _store.Query<VocabularyWord>()
                .Where(word => word.Id == wordId && word.UserProfileId == userProfileId)
                .AnyAsync(cancellationToken))
            return ResourceVocabularyWriteStatus.NotFoundOrForbidden;
        var work = new PendingWrites();
        foreach (var mapping in mappings)
            work.Remove<ResourceVocabularyMapping>(mapping.Id);
        await work.SaveAsync(_store, cancellationToken);
        return ResourceVocabularyWriteStatus.Success;
    }

    /// <summary>The target terms of the owner's own words the resource links.</summary>
    private async Task<List<string?>> AttachedOwnedTermsAsync(string resourceId, string owner,
        CancellationToken cancellationToken)
    {
        var wordIds = (await _store.Query<ResourceVocabularyMapping>()
                .Where(mapping => mapping.ResourceId == resourceId)
                .ToListAsync(cancellationToken))
            .Select(mapping => mapping.VocabularyWordId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (wordIds.Length == 0)
            return [];
        return (await _store.Query<VocabularyWord>().OwnedBy(owner)
                .Where(word => wordIds.Contains(word.Id))
                .ToListAsync(cancellationToken))
            .Select(word => word.TargetLanguageTerm)
            .ToList();
    }

    private async Task<(LearningResource?, ResourceVocabularyWriteStatus)> EditableResourceAsync(
        string owner, string resourceId, string? language,
        CancellationToken cancellationToken, bool allowOtherLanguage = false)
    {
        if (string.IsNullOrWhiteSpace(resourceId)
            || language is not null && (string.IsNullOrWhiteSpace(language)
                || !allowOtherLanguage
                    && language.Equals("Other", StringComparison.OrdinalIgnoreCase)))
            return (null, ResourceVocabularyWriteStatus.Invalid);
        var resource = await _store.Query<LearningResource>()
            .Where(row => row.Id == resourceId && row.UserProfileId == owner)
            .FirstOrDefaultAsync(cancellationToken);
        if (resource is null)
            return (null, ResourceVocabularyWriteStatus.NotFoundOrForbidden);
        if (resource.IsSmartResource)
            return (null, ResourceVocabularyWriteStatus.SmartReadOnly);
        if (language is not null && resource.Language != language)
            return (null, ResourceVocabularyWriteStatus.Invalid);
        return (resource, ResourceVocabularyWriteStatus.Success);
    }

    // Reuse only the learner's own word (VocabularyWordOwnership.AvailableTo); otherwise the
    // caller creates a new word recorded to them. Never another account's or no one's word.
    private async Task<VocabularyWord?> FindReusableWordAsync(
        string owner, string targetTerm, string? language,
        CancellationToken cancellationToken) =>
        (await VocabularyWordOwnership.AvailableTo(_store, owner)
                .Where(word => word.TargetLanguageTerm == targetTerm)
                .ToListAsync(cancellationToken))
            .Where(word => word.Language == language)
            .OrderBy(word => word.Id, StringComparer.Ordinal)
            .FirstOrDefault();
}
