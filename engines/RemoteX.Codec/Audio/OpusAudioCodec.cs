using Concentus;
using Concentus.Enums;
using RemoteX.Contracts.Engines;

namespace RemoteX.Codec.Audio;

/// <summary>
/// Thread-safe Opus audio encoder/decoder using Concentus (48 kHz stereo, 20 ms / 960 samples per channel, in-band FEC).
/// </summary>
public sealed class OpusAudioCodec : IAudioCodec
{
    private readonly IOpusEncoder _encoder;
    private readonly IOpusDecoder _decoder;
    private readonly Lock _encodeSync = new();
    private readonly Lock _decodeSync = new();
    private bool _disposed;

    public OpusAudioCodec()
        : this(sampleRate: 48000, channels: 2, frameDurationMs: 20, bitrateBps: 64000)
    {
    }

    public OpusAudioCodec(int sampleRate, int channels, int frameDurationMs = 20, int bitrateBps = 64000)
    {
        if (sampleRate is not (8000 or 12000 or 16000 or 24000 or 48000))
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "Sample rate must be a valid Opus rate (e.g., 48000).");
        }

        if (channels is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(channels), "Opus codec supports mono or stereo audio.");
        }

        if (frameDurationMs is not (10 or 20))
        {
            throw new ArgumentOutOfRangeException(nameof(frameDurationMs), "Frame duration must be 10 ms or 20 ms.");
        }

        SampleRate = sampleRate;
        Channels = channels;
        FrameSizePerChannel = (sampleRate * frameDurationMs) / 1000;

        _encoder = OpusCodecFactory.CreateEncoder(sampleRate, channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        _encoder.Bitrate = Math.Clamp(bitrateBps, 16000, 192000);
        _encoder.Complexity = 5;
        _encoder.UseVBR = true;
        _encoder.UseConstrainedVBR = true;
        _encoder.UseInbandFEC = true;
        _encoder.PacketLossPercent = 5;

        _decoder = OpusCodecFactory.CreateDecoder(sampleRate, channels);
    }

    public string CodecName => "Opus (48 kHz Stereo, Concentus)";
    public int SampleRate { get; }
    public int Channels { get; }
    public int FrameSizePerChannel { get; }

    public int Encode(ReadOnlySpan<short> pcmInterleaved, Span<byte> opusOutput)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int requiredSamples = FrameSizePerChannel * Channels;
        if (pcmInterleaved.Length < requiredSamples)
        {
            throw new ArgumentException($"PCM buffer must contain at least {requiredSamples} interleaved samples.", nameof(pcmInterleaved));
        }

        if (opusOutput.IsEmpty)
        {
            throw new ArgumentException("Output Opus buffer cannot be empty.", nameof(opusOutput));
        }

        lock (_encodeSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _encoder.Encode(pcmInterleaved[..requiredSamples], FrameSizePerChannel, opusOutput, opusOutput.Length);
        }
    }

    public int Decode(ReadOnlySpan<byte> opusPayload, Span<short> pcmOutput, bool decodeFec = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int requiredSamples = FrameSizePerChannel * Channels;
        if (pcmOutput.Length < requiredSamples)
        {
            throw new ArgumentException($"PCM output buffer must fit at least {requiredSamples} interleaved samples.", nameof(pcmOutput));
        }

        lock (_decodeSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _decoder.Decode(opusPayload, pcmOutput, FrameSizePerChannel, decodeFec);
        }
    }

    public void Reset()
    {
        if (_disposed)
        {
            return;
        }

        lock (_encodeSync)
        {
            _encoder.ResetState();
        }

        lock (_decodeSync)
        {
            _decoder.ResetState();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        (_encoder as IDisposable)?.Dispose();
        (_decoder as IDisposable)?.Dispose();
    }
}
