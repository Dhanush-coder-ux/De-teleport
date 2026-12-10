using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using RemoteX.Codec.Interop;

namespace RemoteX.Codec;

/// <summary>
/// Writes incoming decoded BGRA frames directly to a local MP4 file via Media Foundation IMFSinkWriter
/// on a dedicated background task without blocking UI rendering or writing anything to a database.
/// </summary>
public sealed class LocalMp4ScreenRecorder : IAsyncDisposable
{
    private readonly record struct BufferedFrame(byte[] Data, int Width, int Height, int Stride, long TimestampHns);

    private readonly IntPtr _handle;
    private readonly Channel<BufferedFrame> _queue;
    private readonly Task _writerTask;
    private readonly long _startTicks;
    private int _disposed;

    public string OutputFilePath { get; }

    private LocalMp4ScreenRecorder(string outputFilePath, IntPtr handle)
    {
        OutputFilePath = outputFilePath;
        _handle = handle;
        _startTicks = Stopwatch.GetTimestamp();
        _queue = Channel.CreateBounded<BufferedFrame>(
            new BoundedChannelOptions(4) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            dropped => ArrayPool<byte>.Shared.Return(dropped.Data));
        _writerTask = Task.Run(RunWriteLoopAsync);
    }

    public static LocalMp4ScreenRecorder Start(string outputFilePath, int width, int height, int fps = 60, int bitrateKbps = 14000)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Local MP4 screen recording requires Windows Media Foundation.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(outputFilePath);
        int evenW = Math.Max(2, width & ~1);
        int evenH = Math.Max(2, height & ~1);

        int status = NativeCodecInterop.remotex_recorder_create(
            outputFilePath, evenW, evenH, Math.Clamp(fps, 15, 60), Math.Clamp(bitrateKbps, 2000, 35000), out IntPtr handle);
        if (status != 0 || handle == IntPtr.Zero)
        {
            string details = NativeCodecInterop.GetLastErrorMessage();
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(details) ? $"Failed to start local recorder (status {status})." : details);
        }

        return new LocalMp4ScreenRecorder(outputFilePath, handle);
    }

    public void EnqueueFrame(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        if (Volatile.Read(ref _disposed) != 0 || width <= 0 || height <= 0 || stride < width * 4)
        {
            return;
        }

        int needed = stride * height;
        if (bgra.Length < needed)
        {
            return;
        }

        byte[] pooled = ArrayPool<byte>.Shared.Rent(needed);
        bgra[..needed].CopyTo(pooled);
        long tsHns = (long)(Stopwatch.GetElapsedTime(_startTicks).TotalSeconds * 10_000_000.0);

        if (!_queue.Writer.TryWrite(new BufferedFrame(pooled, width, height, stride, tsHns)))
        {
            ArrayPool<byte>.Shared.Return(pooled);
        }
    }

    private async Task RunWriteLoopAsync()
    {
        try
        {
            await foreach (BufferedFrame frame in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    unsafe
                    {
                        fixed (byte* ptr = frame.Data)
                        {
                            NativeCodecInterop.remotex_recorder_write_bgra(
                                _handle, (IntPtr)ptr, frame.Width, frame.Height, frame.Stride, frame.TimestampHns);
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(frame.Data);
                }
            }
        }
        catch
        {
            // Recorder shutdown/cleanup handled in DisposeAsync
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _queue.Writer.TryComplete();
        try
        {
            await _writerTask.ConfigureAwait(false);
        }
        finally
        {
            while (_queue.Reader.TryRead(out BufferedFrame leftover))
            {
                ArrayPool<byte>.Shared.Return(leftover.Data);
            }

            if (_handle != IntPtr.Zero)
            {
                NativeCodecInterop.remotex_recorder_destroy(_handle);
            }
        }
    }
}
