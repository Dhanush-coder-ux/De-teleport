using System.Diagnostics;
using System.Runtime.InteropServices;
using RemoteX.Capture.Frames;
using RemoteX.Capture.Metrics;
using RemoteX.Capture.Pipeline;
using RemoteX.Contracts.Engines;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class CapturePipelineTests
{
    [Fact]
    public void PooledCapturedFrame_CopyFromNative_CopiesPaddedRowsToTightBgraAndDisposesSafely()
    {
        const int width = 4;
        const int height = 3;
        const int nativeStride = 32; // padded beyond 16 bytes
        byte[] nativeSource = new byte[nativeStride * height];

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width * 4; x++)
            {
                nativeSource[(y * nativeStride) + x] = (byte)(y * 10 + x + 1);
            }
        }

        IntPtr ptr = Marshal.AllocHGlobal(nativeSource.Length);
        try
        {
            Marshal.Copy(nativeSource, 0, ptr, nativeSource.Length);
            using var frame = PooledCapturedFrame.CopyFromNative(
                ptr, width, height, nativeStride, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), "Test");

            Assert.Equal(width, frame.Width);
            Assert.Equal(height, frame.Height);
            Assert.Equal(width * 4, frame.Stride);
            Assert.Equal(FramePixelFormat.Bgra32, frame.PixelFormat);
            Assert.Equal(width * height * 4, frame.PlaneData.Length);

            ReadOnlySpan<byte> span = frame.PlaneData.Span;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width * 4; x++)
                {
                    Assert.Equal((byte)(y * 10 + x + 1), span[(y * width * 4) + x]);
                }
            }

            // Double dispose must be safe and subsequent PlaneData access must throw ObjectDisposedException
            frame.Dispose();
            frame.Dispose();
            Assert.Throws<ObjectDisposedException>(() => _ = frame.PlaneData);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    [Fact]
    public async Task BoundedFrameDispatcher_DropsOldestWhenConsumerIsSlow_AndHandlesResolutionChanges()
    {
        var tracker = new CapturePerformanceTracker();
        var observedDimensions = new List<(int Width, int Height)>();
        var gate = new ManualResetEventSlim(false);

        await using var dispatcher = new BoundedFrameDispatcher(2, tracker, frame =>
        {
            gate.Wait(TimeSpan.FromSeconds(2));
            observedDimensions.Add((frame.Width, frame.Height));
        });

        // Push 6 frames with varying dimensions while consumer is blocked
        var resolutions = new[] { (128, 72), (192, 108), (256, 144), (320, 180), (640, 360), (800, 600) };
        foreach (var (w, h) in resolutions)
        {
            byte[] pixels = new byte[w * h * 4];
            var frame = PooledCapturedFrame.CreateFromSpan(pixels, w, h, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());
            dispatcher.TryEnqueue(frame);
        }

        gate.Set();
        await Task.Delay(150);

        CaptureMetrics metrics = tracker.GetSnapshot();
        Assert.Equal(6, metrics.FramesCaptured);
        Assert.True(metrics.FramesDropped >= 3, $"Expected bounded drop of oldest frames, got dropped={metrics.FramesDropped}");
        Assert.Contains((800, 600), observedDimensions);

        gate.Dispose();
    }

    [Fact]
    public void CapturePerformanceTracker_ComputesFpsAndAverageLatency()
    {
        var tracker = new CapturePerformanceTracker(latencyWindowSize: 10);
        long now = Stopwatch.GetTimestamp();
        long twoMsAgo = now - (Stopwatch.Frequency * 2 / 1000);

        for (int i = 0; i < 5; i++)
        {
            tracker.RecordFrameCaptured();
            tracker.RecordFrameDelivered(twoMsAgo, now);
        }
        tracker.RecordFrameDropped();

        CaptureMetrics snapshot = tracker.GetSnapshot();
        Assert.Equal(5, snapshot.FramesCaptured);
        Assert.Equal(1, snapshot.FramesDropped);
        Assert.Equal(5, snapshot.CurrentFps);
        Assert.InRange(snapshot.AverageCaptureLatency.TotalMilliseconds, 1.5, 3.0);

        tracker.Reset();
        CaptureMetrics afterReset = tracker.GetSnapshot();
        Assert.Equal(0, afterReset.FramesCaptured);
        Assert.Equal(0, afterReset.FramesDropped);
        Assert.Equal(0, afterReset.CurrentFps);
    }
}
