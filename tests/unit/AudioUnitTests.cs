using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteX.Codec.Audio;
using RemoteX.Contracts.Engines;
using RemoteX.Transfer.Audio;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class AudioUnitTests
{
    private sealed class FakeAudioCapture : IAudioCaptureService
    {
        public string AdapterName => "FakeCapture";
        public bool IsSupportedOnCurrentPlatform => true;
        public bool IsCapturing { get; private set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }

        public event EventHandler<AudioPcmFrameEventArgs>? PcmFrameCaptured;

        public Task StartCaptureAsync(int sampleRate = 48000, int channels = 2, int frameDurationMs = 20, CancellationToken cancellationToken = default)
        {
            IsCapturing = true;
            StartCount++;
            return Task.CompletedTask;
        }

        public Task StopCaptureAsync(CancellationToken cancellationToken = default)
        {
            if (IsCapturing)
            {
                IsCapturing = false;
                StopCount++;
            }
            return Task.CompletedTask;
        }

        public void EmitSineFrame(double phaseStart, int sampleRate = 48000, int channels = 2, int frameMs = 20)
        {
            if (!IsCapturing)
            {
                return;
            }

            int frames = (sampleRate * frameMs) / 1000;
            short[] pcm = new short[frames * channels];
            for (int i = 0; i < frames; i++)
            {
                double t = phaseStart + (double)i / sampleRate;
                short val = (short)(Math.Sin(2.0 * Math.PI * 440.0 * t) * 12000.0);
                pcm[i * 2] = val;
                if (channels == 2)
                {
                    pcm[i * 2 + 1] = val;
                }
            }

            byte[] bytes = MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray();
            PcmFrameCaptured?.Invoke(this, new AudioPcmFrameEventArgs(bytes, sampleRate, channels, frames, 0));
        }

        public ValueTask DisposeAsync()
        {
            IsCapturing = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeAudioPlayback : IAudioPlaybackService
    {
        public string AdapterName => "FakePlayback";
        public bool IsSupportedOnCurrentPlatform => true;
        public bool IsPlaying { get; private set; }
        public bool IsMuted { get; private set; }
        public double Volume { get; private set; } = 1.0;
        public List<byte[]> SubmittedFrames { get; } = [];
        public int StopCount { get; private set; }

        public Task StartPlaybackAsync(int sampleRate = 48000, int channels = 2, CancellationToken cancellationToken = default)
        {
            IsPlaying = true;
            return Task.CompletedTask;
        }

        public void SubmitPcmFrame(ReadOnlySpan<byte> pcmInterleavedS16, int sampleRate, int channels)
        {
            if (IsPlaying)
            {
                SubmittedFrames.Add(pcmInterleavedS16.ToArray());
            }
        }

        public void SetMuted(bool muted) => IsMuted = muted;
        public void SetVolume(double volume) => Volume = Math.Clamp(volume, 0.0, 1.0);

        public Task StopPlaybackAsync(CancellationToken cancellationToken = default)
        {
            if (IsPlaying)
            {
                IsPlaying = false;
                StopCount++;
            }
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsPlaying = false;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public void AudioProtocol_RoundTripsControlPackets_AndRejectsMalformedOrReplayed()
    {
        Guid sid = Guid.NewGuid();
        Guid wrongSid = Guid.NewGuid();
        var validator = new AudioSessionValidator(sid);

        byte[] pkt = AudioProtocol.EncodeControl(AudioMessageType.PermissionRequest, sid, 1, "Requesting audio");
        Assert.True(AudioProtocol.IsAudioControlPacket(pkt));
        Assert.True(AudioProtocol.TryDecode(pkt, out AudioControlEnvelope? env, out AudioRejectionReason err));
        Assert.NotNull(env);
        Assert.Equal(AudioRejectionReason.None, err);
        Assert.Equal(AudioMessageType.PermissionRequest, env!.Type);
        Assert.Equal(sid, env.SessionId);
        Assert.Equal(1UL, env.SequenceNumber);
        Assert.Equal("Requesting audio", env.Reason);
        Assert.Equal(AudioRejectionReason.None, validator.Validate(env));

        // Replay must fail
        Assert.Equal(AudioRejectionReason.StaleOrDuplicateSequence, validator.Validate(env));

        // Wrong session must fail
        byte[] wrongPkt = AudioProtocol.EncodeControl(AudioMessageType.PermissionGrant, wrongSid, 2, "Spoof");
        Assert.True(AudioProtocol.TryDecode(wrongPkt, out AudioControlEnvelope? wrongEnv, out _));
        Assert.Equal(AudioRejectionReason.WrongSession, validator.Validate(wrongEnv!));

        // Corrupted magic / truncated rejected
        byte[] corrupt = pkt.ToArray();
        corrupt[0] = (byte)'X';
        Assert.False(AudioProtocol.TryDecode(corrupt, out _, out _));
        Assert.False(AudioProtocol.TryDecode(pkt.AsSpan(0, 12), out _, out _));
    }

    [Fact]
    public void OpusAudioCodec_EncodesAndDecodesStereoSineWave_PreservesAudioEnergy()
    {
        using var codec = new OpusAudioCodec();
        Assert.Equal(48000, codec.SampleRate);
        Assert.Equal(2, codec.Channels);
        Assert.Equal(960, codec.FrameSizePerChannel);

        short[] input = new short[codec.FrameSizePerChannel * codec.Channels];
        byte[] encoded = new byte[1275];
        short[] decoded = new short[codec.FrameSizePerChannel * codec.Channels];

        int lastEncodedLen = 0;
        for (int frame = 0; frame < 5; frame++)
        {
            double phase0 = frame * 0.02;
            for (int i = 0; i < codec.FrameSizePerChannel; i++)
            {
                short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * (phase0 + i / 48000.0)) * 16000.0);
                input[i * 2] = sample;
                input[i * 2 + 1] = sample;
            }

            lastEncodedLen = codec.Encode(input, encoded);
            Assert.InRange(lastEncodedLen, 20, 1275);
            Assert.True(lastEncodedLen < input.Length * sizeof(short));

            int decodedSamples = codec.Decode(encoded.AsSpan(0, lastEncodedLen), decoded);
            Assert.Equal(codec.FrameSizePerChannel, decodedSamples);
        }

        double energy = 0;
        for (int i = 0; i < decoded.Length; i++)
        {
            energy += Math.Abs((double)decoded[i]);
        }

        Assert.True(energy / decoded.Length > 1000.0, $"Expected audible decoded sine energy, got mean={energy / decoded.Length:F1}");

        codec.Reset();
        int resetEncoded = codec.Encode(input, encoded);
        Assert.InRange(resetEncoded, 10, 1275);
    }

    [Fact]
    public async Task RemoteAudioCoordinator_DefaultOff_EnforcesHostConsent_SupportsMuteVolume_AndStopsOnRevoke()
    {
        var hostCap = new FakeAudioCapture();
        var hostPlay = new FakeAudioPlayback();
        var viewerCap = new FakeAudioCapture();
        var viewerPlay = new FakeAudioPlayback();

        using var hostCodec = new OpusAudioCodec();
        using var viewerCodec = new OpusAudioCodec();

        await using var host = new RemoteAudioCoordinator(hostCap, hostPlay, hostCodec, NullLogger<RemoteAudioCoordinator>.Instance);
        await using var viewer = new RemoteAudioCoordinator(viewerCap, viewerPlay, viewerCodec, NullLogger<RemoteAudioCoordinator>.Instance);

        Guid sid = Guid.NewGuid();
        int viewerPromptCount = 0;
        host.PermissionRequested += (_, _) => viewerPromptCount++;

        host.BindSession(
            sid,
            isHostRole: true,
            (pkt, ct) => new ValueTask(viewer.HandleIncomingControlPacketAsync(pkt, ct)),
            (audioPkt, _) =>
            {
                viewer.HandleIncomingAudioPacket(audioPkt);
                return ValueTask.CompletedTask;
            });

        viewer.BindSession(
            sid,
            isHostRole: false,
            (pkt, ct) => new ValueTask(host.HandleIncomingControlPacketAsync(pkt, ct)),
            (_, _) => ValueTask.CompletedTask);

        // Must initialize disabled by default
        Assert.Equal(RemoteAudioShareState.Disabled, host.PermissionState);
        Assert.Equal(RemoteAudioShareState.Disabled, viewer.PermissionState);
        Assert.False(hostCap.IsCapturing);
        Assert.False(viewerPlay.IsPlaying);

        // Unauthorized RTP packet must be dropped without reaching playback
        viewer.HandleIncomingAudioPacket(new EncodedAudioPacket(new byte[] { 1, 2, 3, 4 }, 960, 48000, 2, 0));
        Assert.Equal(1, viewer.GetMetrics().PacketsRejectedUnauthorized);
        Assert.Empty(viewerPlay.SubmittedFrames);

        // Viewer requests -> Host sees request -> Host approves
        await viewer.RequestAudioAsync();
        Assert.Equal(1, viewerPromptCount);
        Assert.Equal(RemoteAudioShareState.Requested, viewer.PermissionState);
        Assert.False(hostCap.IsCapturing);

        await host.GrantAudioAsync("Approved in unit test");
        Assert.Equal(RemoteAudioShareState.Enabled, host.PermissionState);
        Assert.Equal(RemoteAudioShareState.Enabled, viewer.PermissionState);
        Assert.True(hostCap.IsCapturing);
        Assert.True(viewerPlay.IsPlaying);

        // Stream 10 Opus frames (200 ms) from Host -> Viewer
        for (int f = 0; f < 10; f++)
        {
            hostCap.EmitSineFrame(f * 0.02);
        }

        Assert.Equal(10, host.GetMetrics().FramesCaptured);
        Assert.Equal(10, host.GetMetrics().PacketsSent);
        Assert.Equal(10, viewer.GetMetrics().PacketsReceived);
        Assert.Equal(10, viewer.GetMetrics().FramesDecoded);
        Assert.Equal(10, viewerPlay.SubmittedFrames.Count);

        // Local mute and volume updates apply directly to viewer playback
        viewer.SetMuted(true);
        viewer.SetVolume(0.35);
        Assert.True(viewerPlay.IsMuted);
        Assert.Equal(0.35, viewerPlay.Volume, precision: 2);

        // Host revokes immediately -> stops capture & playback on both ends
        await host.RevokeAudioAsync("Revoked by host");
        Assert.Equal(RemoteAudioShareState.Revoked, host.PermissionState);
        Assert.Equal(RemoteAudioShareState.Revoked, viewer.PermissionState);
        Assert.False(hostCap.IsCapturing);
        Assert.False(viewerPlay.IsPlaying);

        // Further audio packets must be dropped
        viewer.HandleIncomingAudioPacket(new EncodedAudioPacket(new byte[] { 5, 6, 7 }, 960, 48000, 2, 0));
        Assert.Equal(2, viewer.GetMetrics().PacketsRejectedUnauthorized);
        Assert.Equal(10, viewerPlay.SubmittedFrames.Count);
    }
}
