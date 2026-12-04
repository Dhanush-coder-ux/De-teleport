namespace RemoteX.Contracts.Engines;

/// <summary>
/// Per-session authorization state for remote system audio streaming (Milestone 5 Phase 5C).
/// Always initializes to <see cref="Disabled"/> on every new or reconnected session.
/// </summary>
public enum RemoteAudioShareState
{
    Disabled = 0,
    Requested = 1,
    Enabled = 2,
    Revoked = 3
}

public sealed record RemoteAudioStateChangedEventArgs(
    Guid SessionId,
    RemoteAudioShareState State,
    string Reason);

public sealed record AudioPcmFrameEventArgs(
    byte[] PcmInterleavedS16,
    int SampleRate,
    int Channels,
    int FramesPerChannel,
    long CapturedAtTicks);

public sealed record EncodedAudioPacket(
    ReadOnlyMemory<byte> Payload,
    uint DurationRtpUnits,
    int SampleRate,
    int Channels,
    long CapturedAtTicks);

public sealed record AudioSyncMetrics(
    long FramesCaptured,
    long FramesEncoded,
    long PacketsSent,
    long PacketsReceived,
    long FramesDecoded,
    long FramesPlayed,
    long PacketsRejectedUnauthorized,
    long FramesDroppedOverflow,
    bool IsMuted,
    double Volume);

/// <summary>
/// OS-level system loopback audio capture adapter (Windows WASAPI loopback in shared mode).
/// </summary>
public interface IAudioCaptureService : IAsyncDisposable
{
    string AdapterName { get; }
    bool IsSupportedOnCurrentPlatform { get; }
    bool IsCapturing { get; }

    event EventHandler<AudioPcmFrameEventArgs>? PcmFrameCaptured;

    Task StartCaptureAsync(int sampleRate = 48000, int channels = 2, int frameDurationMs = 20, CancellationToken cancellationToken = default);
    Task StopCaptureAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// OS-level low-latency stereo PCM audio playback adapter (Windows WASAPI shared-mode render).
/// </summary>
public interface IAudioPlaybackService : IAsyncDisposable
{
    string AdapterName { get; }
    bool IsSupportedOnCurrentPlatform { get; }
    bool IsPlaying { get; }
    bool IsMuted { get; }
    double Volume { get; }

    Task StartPlaybackAsync(int sampleRate = 48000, int channels = 2, CancellationToken cancellationToken = default);
    void SubmitPcmFrame(ReadOnlySpan<byte> pcmInterleavedS16, int sampleRate, int channels);
    void SetMuted(bool muted);
    void SetVolume(double volume);
    Task StopPlaybackAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Bidirectional Opus audio encoder/decoder operating on 48 kHz interleaved 16-bit PCM frames.
/// </summary>
public interface IAudioCodec : IDisposable
{
    string CodecName { get; }
    int SampleRate { get; }
    int Channels { get; }
    int FrameSizePerChannel { get; }

    int Encode(ReadOnlySpan<short> pcmInterleaved, Span<byte> opusOutput);
    int Decode(ReadOnlySpan<byte> opusPayload, Span<short> pcmOutput, bool decodeFec = false);
    void Reset();
}
