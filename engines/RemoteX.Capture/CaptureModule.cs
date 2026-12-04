using Microsoft.Extensions.DependencyInjection;
using RemoteX.Capture.Audio;
using RemoteX.Capture.Fallback;
using RemoteX.Capture.Windows;
using RemoteX.Contracts.Engines;

namespace RemoteX.Capture;

/// <summary>
/// Describes the target OS capture backend selected for the current platform.
/// </summary>
public sealed record CaptureAdapterInfo(
    string Platform,
    string PrimaryBackend,
    string FallbackBackend,
    bool IsImplementedInCurrentMilestone);

public static class CaptureModule
{
    public static CaptureAdapterInfo GetPlannedAdapterInfo()
    {
        if (OperatingSystem.IsWindows())
        {
            return new CaptureAdapterInfo("Windows", "Windows Graphics Capture (WGC)", "DXGI Desktop Duplication", true);
        }

        if (OperatingSystem.IsMacOS())
        {
            return new CaptureAdapterInfo("macOS", "ScreenCaptureKit", "None", false);
        }

        if (OperatingSystem.IsLinux())
        {
            return new CaptureAdapterInfo("Linux", "PipeWire / XDG Desktop Portal", "X11 XShm", false);
        }

        return new CaptureAdapterInfo("Unknown", "Unsupported", "None", false);
    }

    public static IServiceCollection AddRemoteXCaptureModule(this IServiceCollection services)
    {
        services.AddSingleton(GetPlannedAdapterInfo());

        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<WindowsMonitorProvider>();
            services.AddSingleton<IMonitorProvider>(sp => sp.GetRequiredService<WindowsMonitorProvider>());
            services.AddSingleton<IScreenCaptureService, WindowsScreenCaptureService>();
            services.AddTransient<IAudioCaptureService, WindowsAudioCaptureService>();
            services.AddTransient<IAudioPlaybackService, WindowsAudioPlaybackService>();
        }
        else
        {
            services.AddSingleton<IMonitorProvider, UnsupportedPlatformMonitorProvider>();
            services.AddSingleton<IScreenCaptureService, UnsupportedPlatformScreenCaptureService>();
            services.AddTransient<IAudioCaptureService, UnsupportedAudioCaptureService>();
            services.AddTransient<IAudioPlaybackService, UnsupportedAudioPlaybackService>();
        }

        return services;
    }
}
