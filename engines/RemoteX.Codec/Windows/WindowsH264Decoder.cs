using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using RemoteX.Codec.Frames;
using RemoteX.Codec.Interop;
using RemoteX.Contracts.Engines;

namespace RemoteX.Codec.Windows;

/// <summary>
/// Windows Media Foundation H.264 decoder supporting hardware acceleration (D3D11VA/DXVA2),
/// automatic software fallback, dynamic resolution changes, and keyframe error recovery.
/// </summary>
public sealed class WindowsH264Decoder : IVideoDecoder
{
    private readonly ILogger _logger;
    private readonly Lock _decodeLock = new();
    private readonly NativeCodecInterop.NativeDecodedFrameCallback _frameCallback;
    private GCHandle _selfHandle;
    private IntPtr _nativeHandle;
    private bool _disposed;

    private PooledDecodedFrame? _lastDecodedFrame;
    private readonly SortedDictionary<long, long> _receivedBySampleTime = new();
    private uint? _lastRtpTimestamp;
    private long _elapsedRtpTicks;

    public WindowsH264Decoder(bool preferHardwareAcceleration, ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _frameCallback = OnNativeDecodedFrame;
        _selfHandle = GCHandle.Alloc(this);

        var nameBuf = new char[128];
        int status = NativeCodecInterop.remotex_decoder_create(
            preferHardwareAcceleration ? 1 : 0,
            _frameCallback,
            GCHandle.ToIntPtr(_selfHandle),
            out IntPtr handle,
            out int isHardware,
            nameBuf,
            nameBuf.Length);

        if (status != 0 || handle == IntPtr.Zero)
        {
            if (_selfHandle.IsAllocated)
            {
                _selfHandle.Free();
            }

            string detail = NativeCodecInterop.GetLastErrorMessage();
            string msg = string.IsNullOrWhiteSpace(detail)
                ? $"Failed to initialize Windows H.264 decoder (native status={status})."
                : $"Failed to initialize Windows H.264 decoder (native status={status}): {detail}";
            throw new InvalidOperationException(msg);
        }

        _nativeHandle = handle;
        IsHardwareAccelerated = isHardware != 0;

        int nullIdx = Array.IndexOf(nameBuf, '\0');
        string rawName = nullIdx >= 0 ? new string(nameBuf, 0, nullIdx) : new string(nameBuf);
        AdapterName = string.IsNullOrWhiteSpace(rawName)
            ? (IsHardwareAccelerated ? "Media Foundation Hardware H.264 Decoder" : "Media Foundation Software H.264 Decoder")
            : rawName;

        _logger.LogInformation("Initialized Windows H.264 Decoder: {Adapter} (Hardware={IsHardware})",
            AdapterName, IsHardwareAccelerated);
    }

    public VideoCodecKind Codec => VideoCodecKind.H264;
    public bool IsHardwareAccelerated { get; }
    public string AdapterName { get; }

    public unsafe ValueTask<ICapturedFrame?> DecodeAsync(EncodedVideoPacket packet, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packet);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (packet.Payload.IsEmpty)
        {
            return ValueTask.FromResult<ICapturedFrame?>(null);
        }

        lock (_decodeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            uint rtpTimestamp = unchecked((uint)packet.TimestampRtp);
            if (_lastRtpTimestamp is uint previousRtp)
            {
                _elapsedRtpTicks += Math.Max(1, unchecked((int)(rtpTimestamp - previousRtp)));
            }
            _lastRtpTimestamp = rtpTimestamp;
            long timestampHns = _elapsedRtpTicks * 1000 / 9;
            if (packet.ReceivedTimestampTicks > 0)
            {
                if (_receivedBySampleTime.Count >= 64)
                {
                    _receivedBySampleTime.Remove(_receivedBySampleTime.First().Key);
                }
                _receivedBySampleTime[timestampHns] = packet.ReceivedTimestampTicks;
            }

            _lastDecodedFrame?.Dispose();
            _lastDecodedFrame = null;

            ReadOnlySpan<byte> span = packet.Payload.Span;
            fixed (byte* ptr = span)
            {
                int status = NativeCodecInterop.remotex_decoder_decode_h264(
                    _nativeHandle,
                    (IntPtr)ptr,
                    span.Length,
                    timestampHns);

                if (status != 0)
                {
                    _receivedBySampleTime.Remove(timestampHns);
                    _logger.LogWarning("Native H.264 decode returned status {Status}; awaiting next keyframe.", status);
                    _lastDecodedFrame?.Dispose();
                    _lastDecodedFrame = null;
                    return ValueTask.FromResult<ICapturedFrame?>(null);
                }
            }

            PooledDecodedFrame? result = _lastDecodedFrame;
            _lastDecodedFrame = null;
            return ValueTask.FromResult<ICapturedFrame?>(result);
        }
    }

    private static void OnNativeDecodedFrame(
        IntPtr userContext,
        IntPtr bgraData,
        int width,
        int height,
        int stride,
        long timestampHns,
        int isHardwareDecoded)
    {
        if (userContext == IntPtr.Zero || bgraData == IntPtr.Zero || width <= 0 || height <= 0)
        {
            return;
        }

        GCHandle handle = GCHandle.FromIntPtr(userContext);
        if (!handle.IsAllocated || handle.Target is not WindowsH264Decoder decoder || decoder._disposed)
        {
            return;
        }

        decoder._receivedBySampleTime.Remove(timestampHns, out long receivedAt);
        decoder._lastDecodedFrame?.Dispose();
        decoder._lastDecodedFrame = PooledDecodedFrame.CopyFromNative(
            bgraData,
            width,
            height,
            stride,
            DateTimeOffset.UtcNow,
            receivedAt);
    }

    public ValueTask DisposeAsync()
    {
        lock (_decodeLock)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            _receivedBySampleTime.Clear();
            _lastDecodedFrame?.Dispose();
            _lastDecodedFrame = null;

            if (_nativeHandle != IntPtr.Zero)
            {
                NativeCodecInterop.remotex_decoder_destroy(_nativeHandle);
                _nativeHandle = IntPtr.Zero;
            }

            if (_selfHandle.IsAllocated)
            {
                _selfHandle.Free();
            }
        }

        return ValueTask.CompletedTask;
    }
}
