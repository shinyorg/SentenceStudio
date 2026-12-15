using Microsoft.Extensions.Logging;
using SentenceStudio.Application.Learners;

namespace SentenceStudio.Data;

public partial class UserProfileRepository
{
    public async Task<LearnerProfileFacts?> GetProfileFactsAsync(
        string userProfileId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userProfileId))
        {
            _logger.LogWarning(
                "UserProfileRepository.GetProfileFactsAsync called without an owner — returning null to prevent cross-tenant data leak.");
            return null;
        }

        var p = await _store.Get<UserProfile>(userProfileId, cancellationToken: cancellationToken);
        return p is null
            ? null
            : new LearnerProfileFacts(
                p.TargetLanguage,
                p.TargetLanguages,
                p.NativeLanguage,
                p.DisplayLanguage,
                p.PreferredSessionMinutes,
                p.TargetCEFRLevel,
                p.CreatedAt);
    }
}
