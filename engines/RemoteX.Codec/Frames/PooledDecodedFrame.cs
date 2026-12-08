using System.Buffers;
using RemoteX.Contracts.Engines;

namespace RemoteX.Codec.Frames;

/// <summary>
/// Decoded BGRA32 video frame backed by <see cref="ArrayPool{T}.Shared"/>.
/// </summary>
public sealed class PooledDecodedFrame : ICapturedFrame
{
    private byte[]? _buffer;
    private readonly int _length;

    private PooledDecodedFrame(
        byte[] buffer,
        int length,
        int width,
        int height,
        int stride,
        DateTimeOffset capturedAtUtc,
        long receivedTimestampTicks)
    {
        _buffer = buffer;
        _length = length;
        Width = width;
        Height = height;
        Stride = stride;
        PixelFormat = FramePixelFormat.Bgra32;
        CapturedAtUtc = capturedAtUtc;
        ReceivedTimestampTicks = receivedTimestampTicks;
    }

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public FramePixelFormat PixelFormat { get; }
    public DateTimeOffset CapturedAtUtc { get; }
    public long ReceivedTimestampTicks { get; }

    public ReadOnlyMemory<byte> PlaneData
    {
        get
        {
            byte[]? buf = Volatile.Read(ref _buffer);
            if (buf is null)
            {
                throw new ObjectDisposedException(nameof(PooledDecodedFrame));
            }

            return new ReadOnlyMemory<byte>(buf, 0, _length);
        }
    }

    public static unsafe PooledDecodedFrame CopyFromNative(
        IntPtr bgraPtr,
        int width,
        int height,
        int nativeStride,
        DateTimeOffset timestampUtc,
        long receivedTimestampTicks = 0)
    {
        int tightStride = checked(width * 4);
        int totalBytes = checked(tightStride * height);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(totalBytes);

        try
        {
            byte* src = (byte*)bgraPtr.ToPointer();
            fixed (byte* dst = buffer)
            {
                if (nativeStride == tightStride)
                {
                    Buffer.MemoryCopy(src, dst, totalBytes, totalBytes);
                }
                else
                {
                    for (int y = 0; y < height; y++)
                    {
                        Buffer.MemoryCopy(
                            src + ((long)y * nativeStride),
                            dst + ((long)y * tightStride),
                            tightStride,
                            tightStride);
                    }
                }
            }

            return new PooledDecodedFrame(buffer, totalBytes, width, height, tightStride, timestampUtc, receivedTimestampTicks);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }

    public void Dispose()
    {
        byte[]? buf = Interlocked.Exchange(ref _buffer, null);
        if (buf is not null)
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}
