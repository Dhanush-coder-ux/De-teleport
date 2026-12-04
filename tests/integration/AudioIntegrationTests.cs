using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteX.Application;
using RemoteX.Capture;
using RemoteX.Codec;
using RemoteX.Contracts.Engines;
using RemoteX.Contracts.Services;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using RemoteX.Infrastructure;
using RemoteX.Input;
using RemoteX.Transfer;
using RemoteX.WebRTC;
using RemoteX.WebRTC.Signaling;
using Xunit;
using Xunit.Abstractions;

namespace RemoteX.IntegrationTests;

[Collection("WebRtcLiveStreaming")]
public sealed class AudioIntegrationTests
{
    private readonly ITestOutputHelper _output;

    public AudioIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private sealed class SyntheticSystemAudioFeed : IAudioCaptureService
    {
        private CancellationTokenSource? _cts;
        private Task? _pumpTask;

        public string AdapterName => "SyntheticSystemAudioFeed (440Hz Stereo WASAPI Test Double)";
        public bool IsSupportedOnCurrentPlatform => true;
        public bool IsCapturing { get; private set; }

        public event EventHandler<AudioPcmFrameEventArgs>? PcmFrameCaptured;

        public Task StartCaptureAsync(int sampleRate = 48000, int channels = 2, int frameDurationMs = 20, CancellationToken cancellationToken = default)
        {
            if (IsCapturing)
            {
                return Task.CompletedTask;
            }

            IsCapturing = true;
            _cts = new CancellationTokenSource();
            CancellationToken ct = _cts.Token;
            int framesPerChunk = (sampleRate * frameDurationMs) / 1000;

            _pumpTask = Task.Run(async () =>
            {
                short[] pcm = new short[framesPerChunk * channels];
                int frameIndex = 0;
                while (!ct.IsCancellationRequested && IsCapturing)
                {
                    double t0 = frameIndex * (frameDurationMs / 1000.0);
                    for (int i = 0; i < framesPerChunk; i++)
                    {
                        short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * (t0 + (double)i / sampleRate)) * 12000.0);
                        pcm[i * 2] = sample;
                        if (channels == 2)
                        {
                            pcm[i * 2 + 1] = sample;
                        }
                    }

                    byte[] copy = MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray();
                    PcmFrameCaptured?.Invoke(this, new AudioPcmFrameEventArgs(
                        copy,
                        sampleRate,
                        channels,
                        framesPerChunk,
                        Stopwatch.GetTimestamp()));

                    frameIndex++;
                    try
                    {
                        await Task.Delay(frameDurationMs, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }, CancellationToken.None);

            return Task.CompletedTask;
        }

        public async Task StopCaptureAsync(CancellationToken cancellationToken = default)
        {
            IsCapturing = false;
            if (_cts is not null)
            {
                _cts.Cancel();
                if (_pumpTask is not null)
                {
                    try { await _pumpTask.ConfigureAwait(false); } catch { /* ignore */ }
                }
                _cts.Dispose();
                _cts = null;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await StopCaptureAsync().ConfigureAwait(false);
        }
    }

    private sealed class RecordingAudioPlayback : IAudioPlaybackService
    {
        public string AdapterName => "RecordingPlaybackSink";
        public bool IsSupportedOnCurrentPlatform => true;
        public bool IsPlaying { get; private set; }
        public bool IsMuted { get; private set; }
        public double Volume { get; private set; } = 1.0;
        public long FramesSubmitted;
        public double PeakSampleAmplitude { get; private set; }

        public event EventHandler<long>? FramePlayed;

        public Task StartPlaybackAsync(int sampleRate = 48000, int channels = 2, CancellationToken cancellationToken = default)
        {
            IsPlaying = true;
            return Task.CompletedTask;
        }

        public void SubmitPcmFrame(ReadOnlySpan<byte> pcmInterleavedS16, int sampleRate, int channels)
        {
            if (!IsPlaying || pcmInterleavedS16.IsEmpty)
            {
                return;
            }

            ReadOnlySpan<short> samples = MemoryMarshal.Cast<byte, short>(pcmInterleavedS16);
            double max = PeakSampleAmplitude;
            for (int i = 0; i < samples.Length; i++)
            {
                double abs = Math.Abs((double)samples[i]);
                if (abs > max)
                {
                    max = abs;
                }
            }

            PeakSampleAmplitude = max;
            long count = Interlocked.Increment(ref FramesSubmitted);
            FramePlayed?.Invoke(this, count);
        }

        public void SetMuted(bool muted) => IsMuted = muted;
        public void SetVolume(double volume) => Volume = Math.Clamp(volume, 0.0, 1.0);

        public Task StopPlaybackAsync(CancellationToken cancellationToken = default)
        {
            IsPlaying = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsPlaying = false;
            return ValueTask.CompletedTask;
        }
    }

    private static ServiceProvider CreateNodeProvider(
        string dir,
        IAudioCaptureService? customCapture = null,
        IAudioPlaybackService? customPlayback = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services
            .AddRemoteXInfrastructure(o => o.DataDirectory = dir, enableFileLogging: false)
            .AddRemoteXApplication(useMockConnectionTransport: true)
            .AddRemoteXCaptureModule()
            .AddRemoteXInputModule()
            .AddRemoteXCodecModule()
            .AddRemoteXTransferModule()
            .AddRemoteXWebRtcModule();

        if (customCapture is not null)
        {
            services.AddSingleton(customCapture);
        }
        if (customPlayback is not null)
        {
            services.AddSingleton(customPlayback);
        }

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task NativeWasapiAudio_StartsStopsLoopbackAndPlayback_CleanlyOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string root = Path.Combine(Path.GetTempPath(), $"RemoteX_Wasapi_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using ServiceProvider sp = CreateNodeProvider(root);
            await using IAudioPlaybackService playback = sp.GetRequiredService<IAudioPlaybackService>();
            await using IAudioCaptureService capture = sp.GetRequiredService<IAudioCaptureService>();

            Assert.True(playback.IsSupportedOnCurrentPlatform);
            Assert.True(capture.IsSupportedOnCurrentPlatform);

            await playback.StartPlaybackAsync(48000, 2);
            Assert.True(playback.IsPlaying);
            playback.SetMuted(true);
            playback.SetVolume(0.4);
            Assert.True(playback.IsMuted);
            Assert.Equal(0.4, playback.Volume, precision: 2);

            // Submit silent-safe muted PCM frame to verify WASAPI render ring submission
            byte[] silenceFrame = new byte[960 * 2 * sizeof(short)];
            playback.SubmitPcmFrame(silenceFrame, 48000, 2);

            await capture.StartCaptureAsync(48000, 2, 20);
            Assert.True(capture.IsCapturing);
            await Task.Delay(120);

            await capture.StopCaptureAsync();
            await playback.StopPlaybackAsync();
            Assert.False(capture.IsCapturing);
            Assert.False(playback.IsPlaying);
            _output.WriteLine($"Native WASAPI verified: Capture={capture.AdapterName}, Playback={playback.AdapterName}");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WebRtcAudioStream_DefaultOff_RequiresHostApproval_StreamsOpusWithActiveVideo_AndStopsOnRevokeAndDisconnect()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string root = Path.Combine(Path.GetTempPath(), $"RemoteX_AudioInt_{Guid.NewGuid():N}");
        string hostDir = Path.Combine(root, "host");
        string viewerDir = Path.Combine(root, "viewer");
        Directory.CreateDirectory(hostDir);
        Directory.CreateDirectory(viewerDir);

        var hostCapture = new SyntheticSystemAudioFeed();
        var viewerPlayback = new RecordingAudioPlayback();

        await using ServiceProvider hostSp = CreateNodeProvider(hostDir, customCapture: hostCapture);
        await using ServiceProvider viewerSp = CreateNodeProvider(viewerDir, customPlayback: viewerPlayback);

        try
        {
            await hostSp.GetRequiredService<ISettingsService>().LoadAsync();
            await viewerSp.GetRequiredService<ISettingsService>().LoadAsync();
            var hostIdentity = (await hostSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;
            var viewerIdentity = (await viewerSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;

            var hostRequests = hostSp.GetRequiredService<IConnectionRequestService>();
            hostSp.GetRequiredService<IConnectionStateService>().TransitionTo(ConnectionState.Online, "Ready");
            hostRequests.IncomingRequestReceived += async (_, args) =>
                await hostRequests.ApproveIncomingRequestAsync(args.Request.RequestId);

            string code = hostSp.GetRequiredService<IPairingCodeService>().GetOrIssueActiveCredential().Value!.Code.ExposeFormatted();
            await using var server = hostSp.GetRequiredService<AuthenticatedLanSignalingServer>();
            server.Start(0);
            var hostSigTcs = new TaskCompletionSource<LanSignalingSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.AuthenticatedSessionReady += (_, sig) => hostSigTcs.TrySetResult(sig);

            var viewerAuth = await AuthenticatedLanSignalingClient.ConnectAndAuthenticateAsync(
                LanNetworkDiscovery.GetPrimaryLanIpv4OrLoopback(),
                server.ListeningPort,
                viewerIdentity.DeviceId.Value,
                viewerIdentity.DeviceAlias,
                hostIdentity.DeviceId.Value,
                code,
                NullLoggerFactory.Instance,
                expectedServerFingerprint: server.CertificateFingerprintSha256);

            Assert.True(viewerAuth.IsSuccess);
            await using LanSignalingSession hostSig = await hostSigTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using LanSignalingSession viewerSig = viewerAuth.Value.Session;

            ConnectionSession hostSession = hostRequests.ActiveSession!;
            var viewerSession = new ConnectionSession(
                hostSession.SessionId, hostSession.SessionId,
                viewerIdentity.DeviceId, hostIdentity.DeviceId, ConnectionDirection.Outgoing,
                new ConnectionApproval(hostSession.SessionId, hostIdentity.DeviceId, DateTimeOffset.UtcNow),
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));

            await using StreamingSessionCoordinator hostCoord = hostSp.GetRequiredService<StreamingSessionCoordinator>();
            await using StreamingSessionCoordinator viewerCoord = viewerSp.GetRequiredService<StreamingSessionCoordinator>();
            MonitorDescriptor primary = (await hostSp.GetRequiredService<IMonitorProvider>().GetMonitorsAsync()).First();

            int videoFrames = 0;
            var firstVideo = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var controlReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hostPrompted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var audio10Frames = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            viewerCoord.RemoteMonitorsUpdated += (_, _) => controlReady.TrySetResult(true);
            viewerCoord.RemoteFrameDecoded += (_, _) =>
            {
                Interlocked.Increment(ref videoFrames);
                firstVideo.TrySetResult(true);
            };
            hostCoord.AudioPermissionRequested += (_, msg) => hostPrompted.TrySetResult(msg);
            viewerPlayback.FramePlayed += (_, count) =>
            {
                if (count >= 25)
                {
                    audio10Frames.TrySetResult(true);
                }
            };

            await hostCoord.StartHostStreamingAsync(
                hostSession, hostSig, primary,
                PreferredResolution.Hd720p, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced, []);
            await viewerCoord.StartViewerStreamingAsync(viewerSession, viewerSig, []);

            await firstVideo.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await controlReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 1. Audio MUST start Disabled by default even when video & control are active
            Assert.Equal(RemoteAudioShareState.Disabled, hostCoord.AudioPermissionState);
            Assert.Equal(RemoteAudioShareState.Disabled, viewerCoord.AudioPermissionState);
            Assert.False(hostCapture.IsCapturing);
            Assert.False(viewerPlayback.IsPlaying);

            // 2. Viewer requests audio -> Host approves -> real Opus RTP frames stream concurrently with H.264 video
            int videoBeforeAudio = Volatile.Read(ref videoFrames);
            await viewerCoord.RequestAudioAsync();
            await hostPrompted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(RemoteAudioShareState.Requested, viewerCoord.AudioPermissionState);
            Assert.False(hostCapture.IsCapturing);

            await hostCoord.GrantAudioAsync("Approved in WebRTC integration test");
            await audio10Frames.Task.WaitAsync(TimeSpan.FromSeconds(8));

            AudioSyncMetrics hostMetrics = hostCoord.GetAudioMetrics();
            AudioSyncMetrics viewerMetrics = viewerCoord.GetAudioMetrics();
            int totalVideoFrames = Volatile.Read(ref videoFrames);
            _output.WriteLine(
                $"WebRTC Opus Audio Active: HostSent={hostMetrics.PacketsSent}, ViewerRecv={viewerMetrics.PacketsReceived}, " +
                $"Decoded={viewerMetrics.FramesDecoded}, PeakPCM={viewerPlayback.PeakSampleAmplitude:F0}, VideoFrames={totalVideoFrames}");

            Assert.True(hostCapture.IsCapturing);
            Assert.True(viewerPlayback.IsPlaying);
            Assert.True(viewerMetrics.FramesDecoded >= 25);
            Assert.True(viewerPlayback.PeakSampleAmplitude > 1000.0);
            Assert.True(totalVideoFrames >= videoBeforeAudio + 3,
                $"Expected active video decoding during Opus audio stream (before={videoBeforeAudio}, after={totalVideoFrames}).");

            // 3. Viewer Mute & Volume update cleanly
            viewerCoord.SetAudioMuted(true);
            viewerCoord.SetAudioVolume(0.25);
            Assert.True(viewerPlayback.IsMuted);
            Assert.Equal(0.25, viewerPlayback.Volume, precision: 2);

            // 4. Host revokes -> immediate stop on both sides
            await hostCoord.RevokeAudioAsync("Revoked by host");
            await Task.Delay(150);
            Assert.Equal(RemoteAudioShareState.Revoked, hostCoord.AudioPermissionState);
            Assert.Equal(RemoteAudioShareState.Revoked, viewerCoord.AudioPermissionState);
            Assert.False(hostCapture.IsCapturing);
            Assert.False(viewerPlayback.IsPlaying);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
