using Shiny;
#nullable enable
using System.Diagnostics;
using Scriban;
using Microsoft.Extensions.Logging;
using SentenceStudio.Abstractions;

namespace SentenceStudio.Services
{
    [Singleton(AsSelf = true)]
    public class StorytellerService
    {
        private AiService _aiService;
        private LearningResourceRepository _resourceRepo;
        private SkillProfileRepository _skillRepository;
        private StoryRepository _storyRepository;
        private readonly IServiceProvider _serviceProvider;
        private readonly IFileSystemService _fileSystem;
        private readonly ILogger<StorytellerService> _logger;
        
        private List<VocabularyWord>? _words;

        public List<VocabularyWord>? Words {
            get {
                return _words;
            }
        }

        public StorytellerService(IServiceProvider service, ILogger<StorytellerService> logger)
        {
            _aiService = service.GetRequiredService<AiService>();
            _resourceRepo = service.GetRequiredService<LearningResourceRepository>();
            _skillRepository = service.GetRequiredService<SkillProfileRepository>();
            _storyRepository = service.GetRequiredService<StoryRepository>();
            _serviceProvider = service;
            _fileSystem = service.GetRequiredService<IFileSystemService>();
            _logger = logger;
        }

        public async Task<Story?> TellAStory(string resourceId, int numberOfWords, string skillID)
        {
            var watch = new Stopwatch();
            watch.Start();

            var userProfileRepo = _serviceProvider.GetRequiredService<UserProfileRepository>();
            var userProfile = await userProfileRepo.GetAsync();
            var resource = await _resourceRepo.GetResourceAsync(resourceId, userProfile?.Id);
            if (resource is null || resource.Vocabulary is null)
                return null;

            _words = resource.Vocabulary
                .Where(w => !string.IsNullOrWhiteSpace(w.NativeLanguageTerm) && !string.IsNullOrWhiteSpace(w.TargetLanguageTerm))
                .OrderBy(_ => Guid.NewGuid())
                .Take(numberOfWords)
                .ToList();

            var skillProfile = await _skillRepository.GetSkillProfileAsync(skillID, userProfile?.Id);

            // Get user's native language and use resource's language as target
            string nativeLanguage = userProfile?.NativeLanguage ?? "English";
            string targetLanguage = resource.Language ?? userProfile?.TargetLanguage ?? "Korean";

            var prompt = string.Empty;
            using Stream templateStream = await _fileSystem.OpenAppPackageFileAsync("TellAStory.scriban-txt");
            using (StreamReader reader = new StreamReader(templateStream))
            {
                var template = Template.Parse(await reader.ReadToEndAsync());
                prompt = await template.RenderAsync(new { 
                    terms = _words, 
                    skills = skillProfile?.Description,
                    native_language = nativeLanguage,
                    target_language = targetLanguage
                });
            }


            try
            {
                var response = await _aiService.SendPrompt<StorytellerResponse>(prompt);
                watch.Stop();
                _logger.LogDebug("Received response in: {Elapsed}", watch.Elapsed);

                // An answer without a story ends as a failed call does, below.
                var story = response?.Story
                    ?? throw new InvalidOperationException("The storyteller answer had no story.");

                story.ListID = resourceId;
                story.SkillID = skillID;

                await _storyRepository.SaveAsync(story);

                return story;
            }
            catch (Exception ex)
            {
                // Handle any exceptions that occur during the process
                _logger.LogError(ex, "Error occurred in TellAStory");
                return new();
            }
        }
    }
}
