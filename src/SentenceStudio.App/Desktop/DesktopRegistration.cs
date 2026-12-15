using Microsoft.Maui.Hosting;
using SentenceStudio.Desktop;
using Shiny;

// the extension sits beside UseSentenceStudio (MauiProgram) so it needs no using there
namespace SentenceStudio;

public static class DesktopRegistration
{
    /// <summary>
    /// The desktop add-on (Shiny.Maui.Controls.Desktop) on the macOS and Windows heads, and the start-up hook for the tray
    /// icon, the quick lookup hot key and the app-wide keyboard shortcuts on every head.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call it before <c>UseShinyControlsDrawn()</c>. <c>UseShinyDesktop()</c> sets the add-on's own key source for
    /// keyboard shortcuts (AppKit on macOS, GTK 4 on Linux); the drawn hosts read keys through Platform.Maui.Drawn
    /// instead, and <c>UseShinyControlsDrawn()</c> installs that source, so it has to come last.
    /// </para>
    /// <para>
    /// Not on Linux: its tray is libayatana-appindicator3 on GTK 3, and the Skia Linux host is GTK 4 (GirCore); the two
    /// GTK majors cannot be loaded into one process. Not on iOS, Android or the browser either: no tray, no global keys.
    /// </para>
    /// </remarks>
    public static MauiAppBuilder UseSentenceStudioDesktop(this MauiAppBuilder builder, SentenceStudioHost host)
    {
        if (IsDesktop)
            builder.UseShinyDesktop();

        builder.Services.AddSingleton(host);
        builder.Services.AddSingleton<IMauiInitializeService, DesktopStartup>();
        return builder;
    }

    /// <summary>The heads with a tray icon and global hot keys.</summary>
    public static bool IsDesktop => OperatingSystem.IsMacOS() || OperatingSystem.IsWindows();
}

/// <summary>Starts the desktop features on the UI thread once <see cref="App.Ready"/> has completed.</summary>
sealed class DesktopStartup : IMauiInitializeService
{
    public void Initialize(IServiceProvider services) => _ = this.Start(services);

    async Task Start(IServiceProvider services)
    {
        try
        {
            await App.Ready;
            var dispatcher = Microsoft.Maui.Controls.Application.Current?.Dispatcher;
            if (dispatcher is null)
                return;

            await dispatcher.DispatchAsync(() =>
            {
                services.GetRequiredService<AppShortcuts>().Start();
                if (DesktopRegistration.IsDesktop)
                {
                    services.GetRequiredService<QuickLookupHost>().Start();
                    services.GetRequiredService<TrayHost>().Start();
                }
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[desktop] start failed: {ex}");
        }
    }
}
