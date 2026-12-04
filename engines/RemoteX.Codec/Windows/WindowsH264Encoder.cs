using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using RemoteX.Codec.Interop;
using RemoteX.Contracts.Engines;

namespace RemoteX.Codec.Windows;

/// <summary>
/// Windows Media Foundation H.264 encoder supporting hardware acceleration (NVENC/QuickSync/AMF via MFT),
/// D3D11 GPU texture input, automatic software fallback, dynamic bitrate updates, and keyframe forcing.
/// </summary>
public sealed class WindowsH264Encoder : IVideoEncoder, IGpuTextureEncoder
{
    private readonly ILogger _logger;
    private readonly Lock _encodeLock = new();
    private readonly NativeCodecInterop.NativeEncodedPacketCallback _packetCallback;
    private GCHandle _selfHandle;
    private IntPtr _nativeHandle;
    private bool _disposed;

    private readonly long _startTimestampTicks = Stopwatch.GetTimestamp();
    private long _lastInputCaptureTicks;
    private EncodedVideoPacket? _lastProducedPacket;

    public WindowsH264Encoder(VideoEncoderConfig configuration, ILogger logger)
    {
        Configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        if (configuration.Codec != VideoCodecKind.H264)
        {
            throw new NotSupportedException($"Only H.264 is supported by {nameof(WindowsH264Encoder)}.");
        }

        _packetCallback = OnNativeEncodedPacket;
        _selfHandle = GCHandle.Alloc(this);

        var nameBuf = new char[128];
        int status = NativeCodecInterop.remotex_encoder_create(
            configuration.Width,
            configuration.Height,
            configuration.TargetFps,
            configuration.TargetBitrateKbps,
            configuration.PreferHardwareAcceleration ? 1 : 0,
            _packetCallback,
            GCHandle.ToIntPtr(_selfHandle),
            out IntPtr handle,
            out int isHardware,
            out int isGpuDirect,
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
                ? $"Failed to initialize Windows H.264 encoder (native status={status})."
                : $"Failed to initialize Windows H.264 encoder (native status={status}): {detail}";
            throw new InvalidOperationException(msg);
        }

        _nativeHandle = handle;
        IsHardwareAccelerated = isHardware != 0;
        IsGpuDirectPathActive = isGpuDirect != 0;

        int nullIdx = Array.IndexOf(nameBuf, '\0');
        string rawName = nullIdx >= 0 ? new string(nameBuf, 0, nullIdx) : new string(nameBuf);
        AdapterName = string.IsNullOrWhiteSpace(rawName)
            ? (IsHardwareAccelerated ? "Media Foundation Hardware H.264" : "Media Foundation Software H.264")
            : rawName;

        _logger.LogInformation(
            "Initialized Windows H.264 Encoder: {Adapter} (Hardware={IsHardware}, GpuDirect={IsGpuDirect}, {Width}x{Height}@{Fps}fps, {Bitrate} kbps)",
            AdapterName,
            IsHardwareAccelerated,
            IsGpuDirectPathActive,
            configuration.Width,
            configuration.Height,
            configuration.TargetFps,
            configuration.TargetBitrateKbps);
    }

    public VideoEncoderConfig Configuration { get; private set; }
    public bool IsHardwareAccelerated { get; }
    public bool IsGpuDirectPathActive { get; private set; }
    public string AdapterName { get; }

    public unsafe ValueTask<EncodedVideoPacket?> EncodeAsync(ICapturedFrame frame, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        ReadOnlySpan<byte> span = frame.PlaneData.Span;
        if (span.Length < frame.Stride * frame.Height)
        {
            return ValueTask.FromResult<EncodedVideoPacket?>(null);
        }

        long captureTicks = Stopwatch.GetTimestamp();
        long timestampHns = ComputeMediaFoundationTimestampHns(captureTicks);

        lock (_encodeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _lastProducedPacket = null;
            _lastInputCaptureTicks = captureTicks;

            fixed (byte* ptr = span)
            {
                int status = NativeCodecInterop.remotex_encoder_encode_bgra(
                    _nativeHandle,
                    (IntPtr)ptr,
                    frame.Width,
                    frame.Height,
                    frame.Stride,
                    timestampHns);

                if (status != 0)
                {
                    _logger.LogWarning("Native H.264 encode_bgra returned status {Status}", status);
                    return ValueTask.FromResult<EncodedVideoPacket?>(null);
                }
            }

            if (frame.Width != Configuration.Width || frame.Height != Configuration.Height)
            {
                Configuration = Configuration with { Width = frame.Width, Height = frame.Height };
            }

            return ValueTask.FromResult(_lastProducedPacket);
        }
    }

    public ValueTask<EncodedVideoPacket?> EncodeD3D11TextureAsync(
        IntPtr d3d11Device,
        IntPtr d3d11Texture2D,
        int width,
        int height,
        long captureTimestampTicks,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        long timestampHns = ComputeMediaFoundationTimestampHns(captureTimestampTicks);

        lock (_encodeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _lastProducedPacket = null;
            _lastInputCaptureTicks = captureTimestampTicks;

            int status = NativeCodecInterop.remotex_encoder_encode_d3d11(
                _nativeHandle,
                d3d11Device,
                d3d11Texture2D,
                width,
                height,
                timestampHns);

            if (status != 0)
            {
                _logger.LogWarning("Native H.264 encode_d3d11 returned status {Status}", status);
                return ValueTask.FromResult<EncodedVideoPacket?>(null);
            }

            return ValueTask.FromResult(_lastProducedPacket);
        }
    }

    public void UpdateBitrate(int targetBitrateKbps)
    {
        if (_disposed)
        {
            return;
        }

        int clamped = Math.Clamp(targetBitrateKbps, 250, 50_000);
        lock (_encodeLock)
        {
            if (_disposed || _nativeHandle == IntPtr.Zero)
            {
                return;
            }

            Configuration = Configuration with { TargetBitrateKbps = clamped };
            NativeCodecInterop.remotex_encoder_update_bitrate(_nativeHandle, clamped);
        }
    }

    public void RequestKeyFrame()
    {
        if (_disposed)
        {
            return;
        }

        lock (_encodeLock)
        {
            if (_disposed || _nativeHandle == IntPtr.Zero)
            {
                return;
            }

            NativeCodecInterop.remotex_encoder_request_keyframe(_nativeHandle);
        }
    }

    private long ComputeMediaFoundationTimestampHns(long currentTicks)
    {
        long elapsed = Math.Max(0, currentTicks - _startTimestampTicks);
        return (long)((double)elapsed * 10_000_000.0 / Stopwatch.Frequency);
    }

    private static long HnsToRtp90Khz(long timestampHns)
        => (long)((double)timestampHns * 90_000.0 / 10_000_000.0);

    private static void OnNativeEncodedPacket(
        IntPtr userContext,
        IntPtr h264AnnexBData,
        int byteLength,
        long timestampHns,
        int isKeyFrame,
        int isHardwareEncoded,
        int isGpuDirectPath)
    {
        if (userContext == IntPtr.Zero || h264AnnexBData == IntPtr.Zero || byteLength <= 0)
        {
            return;
        }

        GCHandle handle = GCHandle.FromIntPtr(userContext);
        if (!handle.IsAllocated || handle.Target is not WindowsH264Encoder encoder || encoder._disposed)
        {
            return;
        }

        byte[] copy = new byte[byteLength];
        Marshal.Copy(h264AnnexBData, copy, 0, byteLength);

        if (isGpuDirectPath != 0)
        {
            encoder.IsGpuDirectPathActive = true;
        }

        var packet = new EncodedVideoPacket(
            copy,
            HnsToRtp90Khz(timestampHns),
            isKeyFrame != 0,
            VideoCodecKind.H264,
            encoder._lastInputCaptureTicks);

        // If an MFT emits multiple NAL segments per input frame, concatenate or keep latest complete frame
        if (encoder._lastProducedPacket is { } existing)
        {
            byte[] combined = new byte[existing.Payload.Length + copy.Length];
            existing.Payload.Span.CopyTo(combined);
            copy.CopyTo(combined, existing.Payload.Length);
            encoder._lastProducedPacket = packet with
            {
                Payload = combined,
                IsKeyFrame = existing.IsKeyFrame || packet.IsKeyFrame
            };
        }
        else
        {
            encoder._lastProducedPacket = packet;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_encodeLock)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            if (_nativeHandle != IntPtr.Zero)
            {
                NativeCodecInterop.remotex_encoder_destroy(_nativeHandle);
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
