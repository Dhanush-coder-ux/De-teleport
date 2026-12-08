namespace RemoteX.Contracts.Engines;

public enum VideoCodecKind
{
    H264 = 0,
    Vp8 = 1,
    Vp9 = 2,
    Av1 = 3
}

public sealed record VideoEncoderConfig(
    VideoCodecKind Codec,
    int Width,
    int Height,
    int TargetFps,
    int TargetBitrateKbps,
    bool PreferHardwareAcceleration = true);

public sealed record EncodedVideoPacket(
    ReadOnlyMemory<byte> Payload,
    long TimestampRtp,
    bool IsKeyFrame,
    VideoCodecKind Codec,
    long CaptureTimestampTicks = 0,
    long ReceivedTimestampTicks = 0);

public sealed record CodecCapabilities(
    VideoCodecKind Codec,
    bool HardwareEncodeSupported,
    bool HardwareDecodeSupported,
    string AdapterDescription,
    string DecoderDescription = "");

/// <summary>
/// Hardware-accelerated or software video encoder abstraction (Milestone 3).
/// </summary>
public interface IVideoEncoder : IAsyncDisposable
{
    VideoEncoderConfig Configuration { get; }
    bool IsHardwareAccelerated { get; }
    bool IsGpuDirectPathActive { get; }
    string AdapterName { get; }

    ValueTask<EncodedVideoPacket?> EncodeAsync(ICapturedFrame frame, CancellationToken cancellationToken = default);
    void UpdateBitrate(int targetBitrateKbps);
    void RequestKeyFrame();
}

public interface IStandbyVideoEncoder
{
    void PrimeForRecovery();
}

public interface IConfiguredSizeVideoEncoder
{
    bool CanScaleBgra { get; }
    ValueTask<EncodedVideoPacket?> EncodeAtConfiguredSizeAsync(ICapturedFrame frame, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional GPU-native frame input supported by hardware encoders when paired with D3D11 capture.
/// </summary>
public interface IGpuTextureEncoder
{
    ValueTask<EncodedVideoPacket?> EncodeD3D11TextureAsync(
        IntPtr d3d11Device,
        IntPtr d3d11Texture2D,
        int width,
        int height,
        long captureTimestampTicks,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Video decoder abstraction for the remote viewer (Milestone 3).
/// </summary>
public interface IVideoDecoder : IAsyncDisposable
{
    VideoCodecKind Codec { get; }
    bool IsHardwareAccelerated { get; }
    string AdapterName { get; }

    ValueTask<ICapturedFrame?> DecodeAsync(EncodedVideoPacket packet, CancellationToken cancellationToken = default);
}

/// <summary>
/// Factory for creating platform video encoders and decoders and querying hardware capabilities.
/// </summary>
public interface IVideoCodecFactory
{
    CodecCapabilities QueryCapabilities();
    IVideoEncoder CreateEncoder(VideoEncoderConfig configuration);
    IVideoDecoder CreateDecoder(VideoCodecKind codec, bool preferHardwareAcceleration = true);
}
