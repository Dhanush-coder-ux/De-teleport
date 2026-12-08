using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using RemoteX.Capture.Frames;
using RemoteX.Capture.Interop;
using RemoteX.Capture.Metrics;
using RemoteX.Capture.Pipeline;
using RemoteX.Contracts.Engines;

namespace RemoteX.Capture.Windows;

/// <summary>
/// Managed <see cref="IScreenCaptureSession"/> backed by Windows Graphics Capture (primary)
/// or DXGI Desktop Duplication (fallback) through <c>RemoteX.Native.dll</c>.
/// </summary>
public sealed class WindowsScreenCaptureSession : IScreenCaptureSession, IGpuFrameSource
{
    private const int DefaultBoundedBufferCapacity = 3;

    private readonly ulong _nativeMonitorHandle;
    private readonly CaptureSessionOptions _options;
    private readonly ILogger _logger;
    private readonly CapturePerformanceTracker _tracker = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private readonly NativeCaptureInterop.NativeFrameCallback _frameCallbackDelegate;
    private readonly NativeCaptureInterop.NativeGpuFrameCallback _gpuFrameCallbackDelegate;
    private readonly NativeCaptureInterop.NativeStatusCallback _statusCallbackDelegate;
    private GCHandle _selfHandle;

    private IntPtr _nativeSessionHandle;
    private BoundedFrameDispatcher? _dispatcher;
    private Action<IntPtr, IntPtr, int, int, long>? _gpuTextureConsumer;
    private volatile bool _isRunning;
    private volatile bool _disposed;

    internal WindowsScreenCaptureSession(
        MonitorDescriptor monitor,
        ulong nativeMonitorHandle,
        CaptureSessionOptions options,
        ILogger logger)
    {
        Monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        _nativeMonitorHandle = nativeMonitorHandle;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _frameCallbackDelegate = OnNativeFrame;
        _gpuFrameCallbackDelegate = OnNativeGpuFrame;
        _statusCallbackDelegate = OnNativeStatus;
        _selfHandle = GCHandle.Alloc(this);

        InitializeNativeSession();
    }

    public MonitorDescriptor Monitor { get; private set; }
    public bool IsRunning => _isRunning;
    public string ActiveBackendName { get; private set; } = "Initializing";
    public CaptureMetrics Metrics => _tracker.GetSnapshot();

    public event EventHandler<ICapturedFrame>? FrameArrived;
    public event EventHandler<CaptureException>? CaptureFaulted;

    /// <summary>
    /// Attaches a GPU-native D3D11 texture consumer (such as a hardware H.264 encoder) and optionally
    /// suppresses redundant CPU staging texture readback while active.
    /// </summary>
    public void AttachGpuTextureConsumer(Action<IntPtr, IntPtr, int, int, long>? consumer, bool suppressCpuReadback = false)
    {
        _gpuTextureConsumer = consumer;
        if (_nativeSessionHandle != IntPtr.Zero && !_disposed)
        {
            NativeCaptureInterop.remotex_capture_set_gpu_callback(
                _nativeSessionHandle,
                consumer is not null ? _gpuFrameCallbackDelegate : null,
                consumer is not null ? GCHandle.ToIntPtr(_selfHandle) : IntPtr.Zero,
                suppressCpuReadback ? 1 : 0);
        }
    }

    public void ReleaseGpuTexture(IntPtr d3d11Texture2D)
    {
        if (d3d11Texture2D != IntPtr.Zero)
        {
            NativeCaptureInterop.remotex_capture_release_gpu_frame(d3d11Texture2D);
        }
    }

    private void InitializeNativeSession()
    {
        int preferredBackend = _options.BackendPreference switch
        {
            CaptureBackendPreference.WindowsGraphicsCapture => (int)NativeCaptureInterop.NativeBackend.Wgc,
            CaptureBackendPreference.DxgiDesktopDuplication => (int)NativeCaptureInterop.NativeBackend.Dxgi,
            _ => (int)NativeCaptureInterop.NativeBackend.Auto
        };

        int status = NativeCaptureInterop.remotex_capture_create(
            _nativeMonitorHandle,
            _options.TargetFps,
            _options.CaptureCursor ? 1 : 0,
            preferredBackend,
            _frameCallbackDelegate,
            _statusCallbackDelegate,
            GCHandle.ToIntPtr(_selfHandle),
            out IntPtr handle,
            out int selectedBackend);

        if (status != (int)NativeCaptureInterop.NativeStatus.Ok || handle == IntPtr.Zero)
        {
            FreeGcHandleSafe();
            throw NativeCaptureInterop.CreateException(status, "Failed to initialize native Windows capture session.");
        }

        _nativeSessionHandle = handle;
        ActiveBackendName = (NativeCaptureInterop.NativeBackend)selectedBackend switch
        {
            NativeCaptureInterop.NativeBackend.Wgc => "Windows Graphics Capture",
            NativeCaptureInterop.NativeBackend.Dxgi => "DXGI Desktop Duplication",
            _ => "Windows Native Capture"
        };

        _logger.LogInformation(
            "Initialized Windows capture session for {MonitorId} ({Width}x{Height}) using {Backend}.",
            Monitor.MonitorId,
            Monitor.Width,
            Monitor.Height,
            ActiveBackendName);
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_isRunning)
            {
                throw new CaptureException(CaptureErrorCode.AlreadyRunning, "Capture session is already running.");
            }

            _tracker.Reset();
            _dispatcher = new BoundedFrameDispatcher(DefaultBoundedBufferCapacity, _tracker, DeliverFrameToSubscribers);

            int status = NativeCaptureInterop.remotex_capture_start(_nativeSessionHandle);
            if (status != (int)NativeCaptureInterop.NativeStatus.Ok)
            {
                await _dispatcher.DisposeAsync().ConfigureAwait(false);
                _dispatcher = null;
                throw NativeCaptureInterop.CreateException(status, "Failed to start native capture session.");
            }

            _isRunning = true;
            _logger.LogInformation("Started screen capture on {MonitorId} ({Backend}).", Monitor.MonitorId, ActiveBackendName);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        if (!_isRunning && _dispatcher is null)
        {
            return;
        }

        _isRunning = false;

        if (_nativeSessionHandle != IntPtr.Zero)
        {
            NativeCaptureInterop.remotex_capture_stop(_nativeSessionHandle);
        }

        if (_dispatcher is not null)
        {
            await _dispatcher.DisposeAsync().ConfigureAwait(false);
            _dispatcher = null;
        }

        _logger.LogInformation(
            "Stopped screen capture on {MonitorId}. Captured={Captured}, Dropped={Dropped}.",
            Monitor.MonitorId,
            Metrics.FramesCaptured,
            Metrics.FramesDropped);
    }

    private void DeliverFrameToSubscribers(ICapturedFrame frame)
    {
        if (!_isRunning || _disposed)
        {
            return;
        }

        // Keep Monitor metadata synchronized if resolution changed dynamically
        if (frame.Width != Monitor.Width || frame.Height != Monitor.Height)
        {
            Monitor = Monitor with { Width = frame.Width, Height = frame.Height };
        }

        FrameArrived?.Invoke(this, frame);
    }

    private static void OnNativeFrame(
        IntPtr userContext,
        IntPtr bgraData,
        int width,
        int height,
        int stride,
        long qpcTimestamp,
        int backendUsed)
    {
        if (userContext == IntPtr.Zero || bgraData == IntPtr.Zero)
        {
            return;
        }

        GCHandle handle = GCHandle.FromIntPtr(userContext);
        if (!handle.IsAllocated || handle.Target is not WindowsScreenCaptureSession session)
        {
            return;
        }

        if (!session._isRunning || session._disposed)
        {
            return;
        }

        BoundedFrameDispatcher? dispatcher = session._dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        try
        {
            string backend = (NativeCaptureInterop.NativeBackend)backendUsed == NativeCaptureInterop.NativeBackend.Dxgi
                ? "DXGI Desktop Duplication"
                : "Windows Graphics Capture";

            long managedTimestamp = qpcTimestamp > 0 ? qpcTimestamp : Stopwatch.GetTimestamp();
            PooledCapturedFrame frame = PooledCapturedFrame.CopyFromNative(
                bgraData,
                width,
                height,
                stride,
                DateTimeOffset.UtcNow,
                managedTimestamp,
                backend);

            dispatcher.TryEnqueue(frame);
        }
        catch (Exception ex)
        {
            session._logger.LogWarning(ex, "Error copying native captured frame.");
        }
    }

    private static void OnNativeGpuFrame(
        IntPtr userContext,
        IntPtr d3d11Device,
        IntPtr d3d11Texture2D,
        int width,
        int height,
        long qpcTimestamp,
        int backendUsed)
    {
        if (userContext == IntPtr.Zero || d3d11Device == IntPtr.Zero || d3d11Texture2D == IntPtr.Zero)
        {
            return;
        }

        GCHandle handle = GCHandle.FromIntPtr(userContext);
        if (!handle.IsAllocated || handle.Target is not WindowsScreenCaptureSession session)
        {
            return;
        }

        if (!session._isRunning || session._disposed)
        {
            return;
        }

        Action<IntPtr, IntPtr, int, int, long>? consumer = session._gpuTextureConsumer;
        if (consumer is null)
        {
            return;
        }

        try
        {
            session._tracker.RecordFrameCaptured();
            long timestampTicks = qpcTimestamp > 0 ? qpcTimestamp : Stopwatch.GetTimestamp();
            consumer(d3d11Device, d3d11Texture2D, width, height, timestampTicks);
            session._tracker.RecordFrameDelivered(timestampTicks, Stopwatch.GetTimestamp());
        }
        catch (Exception ex)
        {
            session._logger.LogWarning(ex, "Error in GPU texture frame consumer.");
        }
    }

    private static void OnNativeStatus(IntPtr userContext, int statusCode, string? message)
    {
        if (userContext == IntPtr.Zero)
        {
            return;
        }

        GCHandle handle = GCHandle.FromIntPtr(userContext);
        if (!handle.IsAllocated || handle.Target is not WindowsScreenCaptureSession session)
        {
            return;
        }

        if (statusCode != (int)NativeCaptureInterop.NativeStatus.Ok)
        {
            session._isRunning = false;
            var ex = new CaptureException(
                NativeCaptureInterop.MapStatus(statusCode),
                string.IsNullOrWhiteSpace(message) ? "Native capture error occurred." : message);
            session._logger.LogWarning(ex, "Native capture reported status {StatusCode}: {Message}", statusCode, ex.Message);
            session.CaptureFaulted?.Invoke(session, ex);
        }
    }

    private void FreeGcHandleSafe()
    {
        if (_selfHandle.IsAllocated)
        {
            _selfHandle.Free();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await StopCoreAsync().ConfigureAwait(false);

            if (_nativeSessionHandle != IntPtr.Zero)
            {
                // Destroy stops and joins any native worker threads before freeing _selfHandle
                NativeCaptureInterop.remotex_capture_destroy(_nativeSessionHandle);
                _nativeSessionHandle = IntPtr.Zero;
            }

            FreeGcHandleSafe();
        }
        finally
        {
            _lifecycleGate.Release();
            _lifecycleGate.Dispose();
        }
    }
}
