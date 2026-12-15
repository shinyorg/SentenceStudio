using System.Reflection;
using System.Runtime.InteropServices;

namespace SentenceStudio.Features.Feedback;

/// <summary>The app's version and the platform it runs on, for feedback, About and Diagnostics.</summary>
public static class AppInfoText
{
    public static string Version
    {
        get
        {
            var asm = typeof(AppInfoText).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return info ?? asm.GetName().Version?.ToString() ?? "1.0";
        }
    }

    public static string Platform
    {
        get
        {
            var os = OperatingSystem.IsBrowser() ? "Web"
                : OperatingSystem.IsIOS() ? "iOS"
                : OperatingSystem.IsAndroid() ? "Android"
                : OperatingSystem.IsMacCatalyst() ? "Mac Catalyst"
                : OperatingSystem.IsMacOS() ? "macOS"
                : OperatingSystem.IsWindows() ? "Windows"
                : OperatingSystem.IsLinux() ? "Linux"
                : "Unknown";
            return $"{os} ({RuntimeInformation.ProcessArchitecture})";
        }
    }

    public static string OsDescription => RuntimeInformation.OSDescription;
    public static string Runtime => RuntimeInformation.FrameworkDescription;
}
