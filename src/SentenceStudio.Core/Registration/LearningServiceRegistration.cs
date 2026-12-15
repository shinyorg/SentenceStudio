using SentenceStudio.Services.PlanGeneration;
using SentenceStudio.Services.Plans;
using SentenceStudio.Services.Progress;
using SentenceStudio.Services.Timer;

namespace SentenceStudio.Registration;

/// <summary>
/// Plans, progress, vocabulary learning and quizzes. Plans are generated locally (the original's device path:
/// ProgressService over LlmPlanGenerationService and DeterministicPlanBuilder; the API's IPlanService runs here too).
/// </summary>
public static class LearningServiceRegistration
{
    public static IServiceCollection AddLearningServices(this IServiceCollection services)
    {
        // the one local learner (replaces sign-in): see CoreRegistration.InitializeSentenceStudio
        services.AddSingleton<IUserScopeProvider>(static sp => sp.GetRequiredService<DeviceUserScopeProvider>());

        // "today" in the device's time zone, re-read on each resolve so DST and travel apply at once
        services.AddTransient<IPlanDateContext>(static sp => sp.GetRequiredService<DevicePlanDateContextProvider>().Current());

        // vocabulary progress
        services.AddSingleton<IVocabularyProgressService>(static sp => sp.GetRequiredService<VocabularyProgressService>());
        services.AddSingleton<IActivitySessionService>(static sp => sp.GetRequiredService<ActivitySessionService>());

        // progress, timing and the daily plan


        // the API's plan surface (IPlanService), now local; per-use because each instance fixes "today"
        return services;
    }
}
