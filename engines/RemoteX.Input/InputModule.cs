using Microsoft.Extensions.DependencyInjection;
using RemoteX.Contracts.Engines;
using RemoteX.Input.Windows;

namespace RemoteX.Input;

/// <summary>
/// OS input injection module (Milestone 4: Windows SendInput; Milestone 7: macOS &amp; Linux).
/// Input injection is strictly gated by explicit host permission per active session.
/// </summary>
public sealed record InputAdapterInfo(
    string Platform,
    string NativeBackend,
    bool RequiresExplicitSessionConsent,
    bool IsImplementedInCurrentMilestone);

public static class InputModule
{
    public static InputAdapterInfo GetPlannedAdapterInfo()
    {
        if (OperatingSystem.IsWindows())
        {
            return new InputAdapterInfo("Windows", "Win32 SendInput", true, true);
        }

        if (OperatingSystem.IsMacOS())
        {
            return new InputAdapterInfo("macOS", "CGEvent / Accessibility API", true, false);
        }

        if (OperatingSystem.IsLinux())
        {
            return new InputAdapterInfo("Linux", "libei / Portal RemoteDesktop / XTest", true, false);
        }

        return new InputAdapterInfo("Unknown", "Unsupported", true, false);
    }

    public static IServiceCollection AddRemoteXInputModule(this IServiceCollection services)
    {
        services.AddSingleton(GetPlannedAdapterInfo());
        services.AddTransient<IInputInjector, WindowsInputInjector>();
        return services;
    }
}
