namespace RemoteX.Contracts.Engines;

public enum FramePixelFormat
{
    Bgra32 = 0,
    Rgba32 = 1,
    Nv12 = 2
}

public sealed record MonitorDescriptor(
    string MonitorId,
    string FriendlyName,
    int Width,
    int Height,
    int Left,
    int Top,
    bool IsPrimary,
    double ScaleFactor = 1.0);

public enum CaptureBackendPreference
{
    Auto = 0,
    WindowsGraphicsCapture = 1,
    DxgiDesktopDuplication = 2
}

public enum CaptureErrorCode
{
    Unknown = 0,
    UnsupportedPlatform = 1,
    UnsupportedHardware = 2,
    AccessDenied = 3,
    MonitorNotFound = 4,
    DisplayDisconnected = 5,
    DeviceLost = 6,
    AlreadyRunning = 7,
    NativeLibraryLoadFailed = 8
}

public sealed class CaptureException : Exception
{
    public CaptureException(CaptureErrorCode errorCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }

    public CaptureErrorCode ErrorCode { get; }
}

public sealed record CaptureSessionOptions(
    string MonitorId,
    int TargetFps = 60,
    bool CaptureCursor = true,
    CaptureBackendPreference BackendPreference = CaptureBackendPreference.Auto);

public sealed record CaptureMetrics(
    double CurrentFps,
    long FramesCaptured,
    long FramesDropped,
    TimeSpan AverageCaptureLatency);

/// <summary>
/// Platform-agnostic captured frame abstraction. OS-specific textures or handles remain internal to the engine adapter.
/// </summary>
public interface ICapturedFrame : IDisposable
{
    int Width { get; }
    int Height { get; }
    int Stride { get; }
    FramePixelFormat PixelFormat { get; }
    DateTimeOffset CapturedAtUtc { get; }
    /// <summary>Local Stopwatch/QPC ticks at capture, or zero when unavailable.</summary>
    long CaptureTimestampTicks => 0;
    /// <summary>Viewer Stopwatch ticks when this decoded frame was reconstructed from RTP.</summary>
    long ReceivedTimestampTicks => 0;
    ReadOnlyMemory<byte> PlaneData { get; }
}

/// <summary>
/// Enumerates physical displays on the current OS.
/// </summary>
public interface IMonitorProvider
{
    Task<IReadOnlyList<MonitorDescriptor>> GetMonitorsAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Represents an active display capture session (Milestone 2).
/// </summary>
public interface IScreenCaptureSession : IAsyncDisposable
{
    MonitorDescriptor Monitor { get; }
    bool IsRunning { get; }
    CaptureMetrics Metrics { get; }

    event EventHandler<ICapturedFrame>? FrameArrived;

    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional GPU-native texture source exposed by capture sessions (such as Windows WGC/DXGI)
/// to feed hardware encoders without CPU staging readback.
/// </summary>
public interface IGpuFrameSource
{
    void AttachGpuTextureConsumer(Action<IntPtr, IntPtr, int, int, long>? consumer, bool suppressCpuReadback = false);
    void ReleaseGpuTexture(IntPtr d3d11Texture2D);
}

/// <summary>
/// Factory for OS-specific screen capture adapters (Windows WGC/DXGI, macOS ScreenCaptureKit, Linux PipeWire).
/// </summary>
public interface IScreenCaptureService
{
    string AdapterName { get; }
    bool IsSupportedOnCurrentPlatform { get; }

    Task<IScreenCaptureSession> CreateSessionAsync(
        CaptureSessionOptions options,
        CancellationToken cancellationToken = default);
}
