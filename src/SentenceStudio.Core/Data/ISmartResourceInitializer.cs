namespace SentenceStudio.Data;

/// <summary>
/// What <see cref="UserProfileRepository.EnsureSmartResourcesAsync"/> needs from the smart-resource service
/// (the original called SentenceStudio.Services.SmartResourceService directly). Resolved optionally: when nothing
/// implements it, the ensure is skipped, as the original did when the service was not registered.
/// </summary>
public interface ISmartResourceInitializer
{
    Task InitializeSmartResourcesAsync(string targetLanguage, string userProfileId);
}
