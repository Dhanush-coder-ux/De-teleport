using Microsoft.Extensions.DependencyInjection;
using RemoteX.Capture;
using RemoteX.Capture.Windows;
using RemoteX.Contracts.Engines;
using Xunit;
using Xunit.Abstractions;

namespace RemoteX.IntegrationTests;

[Collection("WebRtcLiveStreaming")]
public sealed class WindowsCaptureIntegrationTests
{
    private readonly ITestOutputHelper _output;

    public WindowsCaptureIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static ServiceProvider CreateCaptureProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRemoteXCaptureModule();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task MonitorProvider_EnumeratesAtLeastOnePhysicalDisplayOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using ServiceProvider sp = CreateCaptureProvider();
        var provider = sp.GetRequiredService<IMonitorProvider>();

        IReadOnlyList<MonitorDescriptor> monitors = await provider.GetMonitorsAsync();

        Assert.NotEmpty(monitors);
        Assert.Contains(monitors, m => m.IsPrimary);

        foreach (MonitorDescriptor m in monitors)
        {
            _output.WriteLine($"Monitor: {m.MonitorId} | {m.FriendlyName} | {m.Width}x{m.Height} @ ({m.Left},{m.Top}) | Scale={m.ScaleFactor:F2} | Primary={m.IsPrimary}");
            Assert.False(string.IsNullOrWhiteSpace(m.MonitorId));
            Assert.True(m.Width > 0 && m.Height > 0);
            Assert.True(m.ScaleFactor > 0);
        }
    }

    [Fact]
    public async Task CaptureService_RejectsUnknownMonitor_AndHonorsCancellation()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using ServiceProvider sp = CreateCaptureProvider();
        var service = sp.GetRequiredService<IScreenCaptureService>();
        Assert.True(service.IsSupportedOnCurrentPlatform);

        var missingEx = await Assert.ThrowsAsync<CaptureException>(() =>
            service.CreateSessionAsync(new CaptureSessionOptions(@"\\.\DISPLAY_NONEXISTENT_999")));
        Assert.Equal(CaptureErrorCode.MonitorNotFound, missingEx.ErrorCode);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.CreateSessionAsync(new CaptureSessionOptions("primary"), cts.Token));
    }

    [Fact]
    public async Task WgcCaptureSession_CapturesRealBgraFrames_MeasuresFps_AndDisposesCleanly()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using ServiceProvider sp = CreateCaptureProvider();
        var service = sp.GetRequiredService<IScreenCaptureService>();

        await using IScreenCaptureSession session = await service.CreateSessionAsync(
            new CaptureSessionOptions("primary", TargetFps: 60, CaptureCursor: true, BackendPreference: CaptureBackendPreference.WindowsGraphicsCapture));

        int frameCount = 0;
        int firstWidth = 0;
        int firstHeight = 0;
        int firstStride = 0;
        int firstBytes = 0;
        bool hasNonZeroPixel = false;
        var firstFrameReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        session.FrameArrived += (_, frame) =>
        {
            int count = Interlocked.Increment(ref frameCount);
            if (count == 1)
            {
                firstWidth = frame.Width;
                firstHeight = frame.Height;
                firstStride = frame.Stride;
                firstBytes = frame.PlaneData.Length;

                ReadOnlySpan<byte> span = frame.PlaneData.Span;
                int step = Math.Max(4, span.Length / 256);
                for (int i = 0; i < span.Length; i += step)
                {
                    if (span[i] != 0)
                    {
                        hasNonZeroPixel = true;
                        break;
                    }
                }

                firstFrameReady.TrySetResult(true);
            }
        };

        await session.StartAsync();
        Assert.True(session.IsRunning);

        // Double start must raise AlreadyRunning
        var alreadyEx = await Assert.ThrowsAsync<CaptureException>(() => session.StartAsync());
        Assert.Equal(CaptureErrorCode.AlreadyRunning, alreadyEx.ErrorCode);

        // Wait up to 4 seconds for real desktop frame(s) and measure steady rate for ~1s
        Task completed = await Task.WhenAny(firstFrameReady.Task, Task.Delay(TimeSpan.FromSeconds(4)));
        Assert.Same(firstFrameReady.Task, completed);

        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        CaptureMetrics metrics = session.Metrics;

        await session.StopAsync();
        Assert.False(session.IsRunning);

        // Idempotent stop
        await session.StopAsync();

        string backend = (session as WindowsScreenCaptureSession)?.ActiveBackendName ?? "Unknown";
        _output.WriteLine($"Backend={backend} | Res={firstWidth}x{firstHeight} | Stride={firstStride} | Bytes={firstBytes} | Frames={frameCount} | MeasuredFPS={metrics.CurrentFps:F1} | Dropped={metrics.FramesDropped} | AvgLatency={metrics.AverageCaptureLatency.TotalMilliseconds:F2} ms");

        Assert.True(firstWidth > 0 && firstHeight > 0);
        Assert.Equal(firstWidth * 4, firstStride);
        Assert.Equal(firstStride * firstHeight, firstBytes);
        Assert.True(hasNonZeroPixel, "Expected real non-blank desktop pixel data from WGC.");
        Assert.True(metrics.FramesCaptured >= 1);
    }

    [Fact]
    public async Task DxgiFallback_InitializesOrReportsTypedUnsupportedAccessError()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using ServiceProvider sp = CreateCaptureProvider();
        var service = sp.GetRequiredService<IScreenCaptureService>();

        try
        {
            await using IScreenCaptureSession session = await service.CreateSessionAsync(
                new CaptureSessionOptions("primary", TargetFps: 30, CaptureCursor: true, BackendPreference: CaptureBackendPreference.DxgiDesktopDuplication));

            var frameTcs = new TaskCompletionSource<(int W, int H)>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.FrameArrived += (_, frame) => frameTcs.TrySetResult((frame.Width, frame.Height));

            await session.StartAsync();
            Task waitTask = await Task.WhenAny(frameTcs.Task, Task.Delay(TimeSpan.FromSeconds(3)));
            await session.StopAsync();

            if (waitTask == frameTcs.Task)
            {
                var (w, h) = await frameTcs.Task;
                _output.WriteLine($"DXGI Desktop Duplication captured real frame {w}x{h}");
                Assert.True(w > 0 && h > 0);
            }
            else
            {
                _output.WriteLine("DXGI Desktop Duplication started cleanly (desktop static during 3s window; no frame present delta).");
            }
        }
        catch (CaptureException ex) when (ex.ErrorCode is CaptureErrorCode.UnsupportedHardware or CaptureErrorCode.AccessDenied)
        {
            // Hybrid GPU laptops / headless sessions may deny DXGI DuplicateOutput while WGC succeeds
            _output.WriteLine($"DXGI Desktop Duplication returned expected environment error {ex.ErrorCode}: {ex.Message}");
        }
    }
}
