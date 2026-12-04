using System.Buffers;
using RemoteX.Contracts.Engines;

namespace RemoteX.Capture.Frames;

/// <summary>
/// Bounded-lifetime BGRA32 frame backed by <see cref="ArrayPool{T}.Shared"/> to minimize GC pressure.
/// </summary>
public sealed class PooledCapturedFrame : ICapturedFrame
{
    private byte[]? _buffer;
    private readonly int _length;

    private PooledCapturedFrame(
        byte[] buffer,
        int length,
        int width,
        int height,
        int stride,
        FramePixelFormat pixelFormat,
        DateTimeOffset capturedAtUtc,
        long captureTimestampTicks,
        string backendName)
    {
        _buffer = buffer;
        _length = length;
        Width = width;
        Height = height;
        Stride = stride;
        PixelFormat = pixelFormat;
        CapturedAtUtc = capturedAtUtc;
        CaptureTimestampTicks = captureTimestampTicks;
        BackendName = backendName;
    }

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public FramePixelFormat PixelFormat { get; }
    public DateTimeOffset CapturedAtUtc { get; }
    public long CaptureTimestampTicks { get; }
    public string BackendName { get; }

    public ReadOnlyMemory<byte> PlaneData
    {
        get
        {
            byte[]? buf = Volatile.Read(ref _buffer);
            if (buf is null)
            {
                throw new ObjectDisposedException(nameof(PooledCapturedFrame));
            }

            return new ReadOnlyMemory<byte>(buf, 0, _length);
        }
    }

    /// <summary>
    /// Copies native BGRA32 scanlines directly into a pooled buffer with tight stride (<c>width * 4</c>).
    /// Performs a single bulk copy when the native staging texture is already tightly packed.
    /// </summary>
    public static unsafe PooledCapturedFrame CopyFromNative(
        IntPtr nativePtr,
        int width,
        int height,
        int nativeStride,
        DateTimeOffset capturedAtUtc,
        long captureTimestampTicks,
        string backendName)
    {
        if (nativePtr == IntPtr.Zero)
        {
            throw new ArgumentNullException(nameof(nativePtr));
        }

        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Frame dimensions must be positive.");
        }

        int tightStride = checked(width * 4);
        if (nativeStride < tightStride)
        {
            throw new ArgumentOutOfRangeException(nameof(nativeStride), "Native stride is smaller than tight BGRA row width.");
        }

        int totalBytes = checked(tightStride * height);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(totalBytes);

        try
        {
            byte* srcBase = (byte*)nativePtr.ToPointer();
            fixed (byte* dstBase = buffer)
            {
                if (nativeStride == tightStride)
                {
                    Buffer.MemoryCopy(srcBase, dstBase, totalBytes, totalBytes);
                }
                else
                {
                    for (int row = 0; row < height; row++)
                    {
                        Buffer.MemoryCopy(
                            srcBase + ((long)row * nativeStride),
                            dstBase + ((long)row * tightStride),
                            tightStride,
                            tightStride);
                    }
                }
            }

            return new PooledCapturedFrame(
                buffer,
                totalBytes,
                width,
                height,
                tightStride,
                FramePixelFormat.Bgra32,
                capturedAtUtc,
                captureTimestampTicks,
                backendName);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }

    /// <summary>
    /// Creates a managed pooled frame from an existing span (used for unit testing and pipeline verification).
    /// </summary>
    public static PooledCapturedFrame CreateFromSpan(
        ReadOnlySpan<byte> bgraPixels,
        int width,
        int height,
        DateTimeOffset capturedAtUtc,
        long captureTimestampTicks,
        string backendName = "Managed")
    {
        int stride = checked(width * 4);
        int totalBytes = checked(stride * height);
        if (bgraPixels.Length < totalBytes)
        {
            throw new ArgumentException("Pixel buffer is smaller than width * height * 4.", nameof(bgraPixels));
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(totalBytes);
        bgraPixels[..totalBytes].CopyTo(buffer);
        return new PooledCapturedFrame(
            buffer,
            totalBytes,
            width,
            height,
            stride,
            FramePixelFormat.Bgra32,
            capturedAtUtc,
            captureTimestampTicks,
            backendName);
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
