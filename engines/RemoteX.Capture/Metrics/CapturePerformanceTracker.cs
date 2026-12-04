using System.Diagnostics;
using RemoteX.Contracts.Engines;

namespace RemoteX.Capture.Metrics;

/// <summary>
/// Measures actual capture FPS (sliding 1-second timestamp window), delivered/dropped frame counts,
/// and rolling average capture-to-delivery latency.
/// </summary>
public sealed class CapturePerformanceTracker
{
    private readonly Lock _sync = new();
    private readonly Queue<long> _deliveredTimestamps = new();
    private readonly Queue<double> _recentLatenciesMs = new();
    private readonly int _latencyWindowSize;

    private long _framesCaptured;
    private long _framesDropped;
    private double _latencySumMs;

    public CapturePerformanceTracker(int latencyWindowSize = 60)
    {
        _latencyWindowSize = Math.Max(5, latencyWindowSize);
    }

    public void RecordFrameCaptured()
    {
        lock (_sync)
        {
            _framesCaptured++;
        }
    }

    public void RecordFrameDropped()
    {
        lock (_sync)
        {
            _framesDropped++;
        }
    }

    public void RecordFrameDelivered(long captureTimestampTicks, long deliveredTimestampTicks)
    {
        double latencyMs = Stopwatch.GetElapsedTime(captureTimestampTicks, deliveredTimestampTicks).TotalMilliseconds;
        if (latencyMs < 0)
        {
            latencyMs = 0;
        }

        lock (_sync)
        {
            PruneOldTimestampsLocked(deliveredTimestampTicks);
            _deliveredTimestamps.Enqueue(deliveredTimestampTicks);

            _recentLatenciesMs.Enqueue(latencyMs);
            _latencySumMs += latencyMs;
            while (_recentLatenciesMs.Count > _latencyWindowSize)
            {
                _latencySumMs -= _recentLatenciesMs.Dequeue();
            }
        }
    }

    public CaptureMetrics GetSnapshot()
    {
        long nowTicks = Stopwatch.GetTimestamp();
        lock (_sync)
        {
            PruneOldTimestampsLocked(nowTicks);
            double fps = _deliveredTimestamps.Count;
            double avgLatencyMs = _recentLatenciesMs.Count > 0
                ? _latencySumMs / _recentLatenciesMs.Count
                : 0.0;

            return new CaptureMetrics(
                CurrentFps: fps,
                FramesCaptured: _framesCaptured,
                FramesDropped: _framesDropped,
                AverageCaptureLatency: TimeSpan.FromMilliseconds(avgLatencyMs));
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _deliveredTimestamps.Clear();
            _recentLatenciesMs.Clear();
            _framesCaptured = 0;
            _framesDropped = 0;
            _latencySumMs = 0;
        }
    }

    private void PruneOldTimestampsLocked(long nowTicks)
    {
        long oneSecondTicks = Stopwatch.Frequency;
        while (_deliveredTimestamps.Count > 0 && (nowTicks - _deliveredTimestamps.Peek()) > oneSecondTicks)
        {
            _deliveredTimestamps.Dequeue();
        }
    }
}
