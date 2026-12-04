using Microsoft.Extensions.Logging;
using RemoteX.Capture.Interop;
using RemoteX.Contracts.Engines;

namespace RemoteX.Capture.Windows;

/// <summary>
/// Windows <see cref="IScreenCaptureService"/> selecting Windows Graphics Capture (WGC)
/// with automatic DXGI Desktop Duplication fallback.
/// </summary>
public sealed class WindowsScreenCaptureService : IScreenCaptureService
{
    private readonly WindowsMonitorProvider _monitorProvider;
    private readonly ILogger<WindowsScreenCaptureService> _logger;

    public WindowsScreenCaptureService(
        WindowsMonitorProvider monitorProvider,
        ILogger<WindowsScreenCaptureService> logger)
    {
        _monitorProvider = monitorProvider ?? throw new ArgumentNullException(nameof(monitorProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string AdapterName => "Windows Capture (WGC Primary / DXGI Fallback)";

    public bool IsSupportedOnCurrentPlatform
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            try
            {
                // WGC or DXGI is available on Windows 10/11
                _ = NativeCaptureInterop.remotex_capture_is_wgc_supported();
                return true;
            }
            catch (DllNotFoundException)
            {
                return false;
            }
        }
    }

    public Task<IScreenCaptureSession> CreateSessionAsync(
        CaptureSessionOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        if (!OperatingSystem.IsWindows())
        {
            throw new CaptureException(CaptureErrorCode.UnsupportedPlatform, "Windows screen capture is only supported on Windows.");
        }

        IReadOnlyList<WindowsMonitorEntry> monitors = _monitorProvider.EnumerateNativeMonitors();
        if (monitors.Count == 0)
        {
            throw new CaptureException(CaptureErrorCode.MonitorNotFound, "No active monitors were detected.");
        }

        WindowsMonitorEntry? target = string.IsNullOrWhiteSpace(options.MonitorId) ||
                                      string.Equals(options.MonitorId, "primary", StringComparison.OrdinalIgnoreCase)
            ? monitors.FirstOrDefault(m => m.Descriptor.IsPrimary) ?? monitors[0]
            : monitors.FirstOrDefault(m => string.Equals(m.Descriptor.MonitorId, options.MonitorId, StringComparison.OrdinalIgnoreCase));

        if (target is null)
        {
            throw new CaptureException(
                CaptureErrorCode.MonitorNotFound,
                $"Monitor '{options.MonitorId}' was not found or has been disconnected.");
        }

        try
        {
            IScreenCaptureSession session = new WindowsScreenCaptureSession(
                target.Descriptor,
                target.NativeHandle,
                options,
                _logger);

            return Task.FromResult(session);
        }
        catch (DllNotFoundException ex)
        {
            throw new CaptureException(
                CaptureErrorCode.NativeLibraryLoadFailed,
                "RemoteX.Native.dll could not be loaded.",
                ex);
        }
    }
}
