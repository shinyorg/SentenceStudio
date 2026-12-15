using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;

namespace SentenceStudio;

/// <summary>
/// SS_SEED=1 fills an empty install with a small Korean sample (one resource of café vocabulary, a skill, onboarding
/// marked done) so a page snapshot shows real content. Runs once: it does nothing when the profile already owns a
/// resource. Development only.
/// </summary>
public static class DevSeed
{
    static readonly (string Ko, string En)[] Words =
    [
        ("커피", "coffee"), ("물", "water"), ("주세요", "please give me"), ("얼마예요", "how much is it"),
        ("따뜻한", "warm / hot"), ("차가운", "cold"), ("케이크", "cake"), ("메뉴", "menu"),
        ("계산", "payment / the bill"), ("카드", "card"), ("현금", "cash"), ("포장", "takeout"),
        ("여기서 먹을게요", "I'll eat here"), ("감사합니다", "thank you"), ("안녕하세요", "hello")
    ];

    public static async Task Run(IServiceProvider services)
    {
        var log = services.GetRequiredService<ILogger<App>>();
        var profile = await services.GetRequiredService<LocalProfileBootstrapper>().EnsureLocalProfileAsync();
        var resources = services.GetRequiredService<LearningResourceRepository>();
        var existing = await resources.GetAllResourcesAsync();
        if (existing.Any(x => !x.IsSmartResource))
        {
            Console.Error.WriteLine("[seed] already seeded");
            return;
        }

        var resource = new LearningResource
        {
            Title = "At the café",
            Description = "Ordering drinks and paying at a Korean café.",
            MediaType = "Vocabulary List",
            Language = profile.TargetLanguage ?? "Korean",
            Tags = "sample,café"
        };
        var words = Words
            .Select(w => new VocabularyWord { TargetLanguageTerm = w.Ko, NativeLanguageTerm = w.En, Language = resource.Language })
            .ToList();
        var result = await resources.CreateOwnedResourceWithVocabularyAsync(resource, words, profile.Id);

        var skills = services.GetRequiredService<SkillProfileRepository>();
        if ((await skills.ListAsync()).Count == 0)
        {
            await skills.SaveAsync(new SkillProfile
            {
                Title = "Ordering at a café",
                Description = "Ask for drinks, sizes and temperature; pay by card or cash.",
                Language = resource.Language
            });
        }

        services.GetRequiredService<LocalProfileBootstrapper>().MarkOnboarded();
        log.LogInformation("Seeded {Count} words: {Status}", words.Count, result.Status);
        Console.Error.WriteLine($"[seed] resource '{resource.Title}' with {words.Count} words: {result.Status}");
    }
}
