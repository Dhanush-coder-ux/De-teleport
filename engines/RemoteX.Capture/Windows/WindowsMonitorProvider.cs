using Microsoft.Extensions.Logging;
using RemoteX.Capture.Interop;
using RemoteX.Contracts.Engines;

namespace RemoteX.Capture.Windows;

internal sealed record WindowsMonitorEntry(MonitorDescriptor Descriptor, ulong NativeHandle);

/// <summary>
/// Enumerates physical Windows monitors via Win32 <c>EnumDisplayMonitors</c> and DisplayConfig.
/// </summary>
public sealed class WindowsMonitorProvider : IMonitorProvider
{
    private readonly ILogger<WindowsMonitorProvider> _logger;

    public WindowsMonitorProvider(ILogger<WindowsMonitorProvider> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<IReadOnlyList<MonitorDescriptor>> GetMonitorsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!OperatingSystem.IsWindows())
        {
            throw new CaptureException(CaptureErrorCode.UnsupportedPlatform, "WindowsMonitorProvider requires Windows.");
        }

        IReadOnlyList<WindowsMonitorEntry> entries = EnumerateNativeMonitors();
        IReadOnlyList<MonitorDescriptor> descriptors = entries.Select(e => e.Descriptor).ToList();
        return Task.FromResult(descriptors);
    }

    internal IReadOnlyList<WindowsMonitorEntry> EnumerateNativeMonitors()
    {
        try
        {
            int status = NativeCaptureInterop.remotex_enumerate_monitors(null, 0, out int count);
            if (status != (int)NativeCaptureInterop.NativeStatus.Ok)
            {
                throw NativeCaptureInterop.CreateException(status, "Failed to query monitor count.");
            }

            if (count <= 0)
            {
                return Array.Empty<WindowsMonitorEntry>();
            }

            var buffer = new NativeCaptureInterop.NativeMonitorInfo[count];
            status = NativeCaptureInterop.remotex_enumerate_monitors(buffer, buffer.Length, out int actualCount);
            if (status != (int)NativeCaptureInterop.NativeStatus.Ok)
            {
                throw NativeCaptureInterop.CreateException(status, "Failed to enumerate Windows displays.");
            }

            int validCount = Math.Min(buffer.Length, actualCount);
            var result = new List<WindowsMonitorEntry>(validCount);

            for (int i = 0; i < validCount; i++)
            {
                ref readonly var raw = ref buffer[i];
                string id = string.IsNullOrWhiteSpace(raw.MonitorId) ? $"DISPLAY_{i + 1}" : raw.MonitorId;
                string name = string.IsNullOrWhiteSpace(raw.FriendlyName) ? id : raw.FriendlyName;
                var descriptor = new MonitorDescriptor(
                    MonitorId: id,
                    FriendlyName: name,
                    Width: raw.Width,
                    Height: raw.Height,
                    Left: raw.Left,
                    Top: raw.Top,
                    IsPrimary: raw.IsPrimary != 0,
                    ScaleFactor: raw.ScaleFactor > 0 ? raw.ScaleFactor : 1.0);

                result.Add(new WindowsMonitorEntry(descriptor, raw.HMonitor));
            }

            return result;
        }
        catch (DllNotFoundException ex)
        {
            _logger.LogError(ex, "RemoteX.Native.dll could not be loaded.");
            throw new CaptureException(
                CaptureErrorCode.NativeLibraryLoadFailed,
                ex.Message,
                ex);
        }
    }
}
