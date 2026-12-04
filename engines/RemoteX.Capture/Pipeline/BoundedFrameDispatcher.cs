using System.Diagnostics;
using System.Threading.Channels;
using RemoteX.Capture.Frames;
using RemoteX.Capture.Metrics;
using RemoteX.Contracts.Engines;

namespace RemoteX.Capture.Pipeline;

/// <summary>
/// Bounded asynchronous frame queue with DropOldest backpressure so slow consumers never block
/// native capture threads or accumulate unbounded frame memory.
/// </summary>
public sealed class BoundedFrameDispatcher : IAsyncDisposable
{
    private readonly Channel<PooledCapturedFrame> _channel;
    private readonly CapturePerformanceTracker _tracker;
    private readonly Action<ICapturedFrame> _onDeliver;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _dispatchTask;
    private int _disposed;

    public BoundedFrameDispatcher(
        int capacity,
        CapturePerformanceTracker tracker,
        Action<ICapturedFrame> onDeliver)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Bounded capacity must be positive.");
        }

        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
        _onDeliver = onDeliver ?? throw new ArgumentNullException(nameof(onDeliver));

        var options = new BoundedChannelOptions(capacity)
        {
            SingleWriter = false,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false
        };

        _channel = Channel.CreateBounded<PooledCapturedFrame>(options, droppedFrame =>
        {
            _tracker.RecordFrameDropped();
            droppedFrame.Dispose();
        });

        _dispatchTask = Task.Run(() => DispatchLoopAsync(_cts.Token));
    }

    public bool TryEnqueue(PooledCapturedFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        if (Volatile.Read(ref _disposed) != 0)
        {
            frame.Dispose();
            return false;
        }

        _tracker.RecordFrameCaptured();
        if (!_channel.Writer.TryWrite(frame))
        {
            _tracker.RecordFrameDropped();
            frame.Dispose();
            return false;
        }

        return true;
    }

    private async Task DispatchLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (PooledCapturedFrame frame in _channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    long deliveredTicks = Stopwatch.GetTimestamp();
                    _tracker.RecordFrameDelivered(frame.CaptureTimestampTicks, deliveredTicks);
                    _onDeliver(frame);
                }
                catch
                {
                    // Ensure frame is always returned to pool even if a subscriber throws
                }
                finally
                {
                    frame.Dispose();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on stop/dispose
        }
        finally
        {
            while (_channel.Reader.TryRead(out PooledCapturedFrame? remaining))
            {
                remaining.Dispose();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        _cts.Cancel();

        try
        {
            await _dispatchTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected
        }
        finally
        {
            _cts.Dispose();
        }
    }
}
