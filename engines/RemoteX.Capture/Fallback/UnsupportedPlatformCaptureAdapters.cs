using RemoteX.Contracts.Engines;

namespace RemoteX.Capture.Fallback;

internal sealed class UnsupportedPlatformMonitorProvider : IMonitorProvider
{
    public Task<IReadOnlyList<MonitorDescriptor>> GetMonitorsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<MonitorDescriptor>>(Array.Empty<MonitorDescriptor>());
}

internal sealed class UnsupportedPlatformScreenCaptureService : IScreenCaptureService
{
    public string AdapterName => "Unsupported Platform (Scheduled Milestone 7)";
    public bool IsSupportedOnCurrentPlatform => false;

    public Task<IScreenCaptureSession> CreateSessionAsync(
        CaptureSessionOptions options,
        CancellationToken cancellationToken = default)
    {
        throw new CaptureException(
            CaptureErrorCode.UnsupportedPlatform,
            "Screen capture on macOS/Linux is scheduled for Milestone 7.");
    }
}
