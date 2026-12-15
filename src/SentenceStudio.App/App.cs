using Shiny;
using System.Globalization;
using SentenceStudio.Settings;

namespace SentenceStudio;

[Singleton(AsSelf = true)]

public class App : Microsoft.Maui.Controls.Application
{
    readonly AppShell shell;
    readonly IServiceProvider services;

    public App(AppShell shell, IServiceProvider services)
    {
        this.shell = shell;
        this.services = services;
        // before any page is built. Shiny controls merge their own theme dictionary first, so test for AppStyles
        // itself rather than an empty list
        if (!this.Resources.MergedDictionaries.OfType<Resources.Styles.AppStyles>().Any())
            this.Resources.MergedDictionaries.Add(new Resources.Styles.AppStyles());
    }

    static readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once startup (settings, preferences, local profile, seeding) has finished.</summary>
    public static Task Ready => ready.Task;

    protected override Window CreateWindow(IActivationState? activationState)
    {
        _ = this.Initialize();
        return new Window(this.shell) { Title = "Sentence Studio" };
    }

    async Task Initialize()
    {
        try
        {
            await this.services.InitializeSentenceStudio();
            if (Environment.GetEnvironmentVariable("SS_SEED") == "1")
                await DevSeed.Run(this.services);

            var s = this.services.GetRequiredService<ISettingsService>().Current;
            if (!String.IsNullOrWhiteSpace(s.DisplayLanguage))
                LocalizationManager.Instance.SetCulture(new CultureInfo(s.DisplayLanguage));
            AppTheme.Apply(s.Theme);

            if (this.services.GetRequiredService<LocalProfileBootstrapper>().NeedsOnboarding)
                await this.services.GetRequiredService<Shiny.INavigator>().NavigateTo("Onboarding");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[app] startup failed: {ex}");
        }
        finally
        {
            ready.TrySetResult();
        }
    }
}
