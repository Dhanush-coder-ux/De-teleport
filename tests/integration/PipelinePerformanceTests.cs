using System.Diagnostics;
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
using RemoteX.Input.Coordinates;
using RemoteX.Input.Windows;
using RemoteX.WebRTC;
using RemoteX.WebRTC.Signaling;
using Xunit;
using Xunit.Abstractions;

namespace RemoteX.IntegrationTests;

[Collection("WebRtcLiveStreaming")]
public sealed class PipelinePerformanceTests
{
    private readonly ITestOutputHelper _output;

    public PipelinePerformanceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private sealed class BenchmarkNativeInputDispatcher : INativeInputDispatcher
    {
        public int MouseMoveCount;

        public bool TryGetVirtualDesktop(out VirtualDesktopBounds bounds)
        {
            bounds = new VirtualDesktopBounds(0, 0, 1920, 1080);
            return true;
        }

        public int InjectMouseMove(VirtualDesktopBounds desktop, HostPixelPoint target)
        {
            Interlocked.Increment(ref MouseMoveCount);
            return 0;
        }

        public int InjectMouseButton(RemoteMouseButton button, bool isPressed, VirtualDesktopBounds desktop, HostPixelPoint target) => 0;
        public int InjectScroll(int deltaX, int deltaY) => 0;
        public int InjectKey(ushort virtualKeyCode, ushort scanCode, bool isPressed, bool isExtended) => 0;
        public string GetLastErrorMessage() => string.Empty;
    }

    private static ServiceProvider CreateNodeProvider(string dir, INativeInputDispatcher? spy = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services
            .AddRemoteXInfrastructure(o => o.DataDirectory = dir, enableFileLogging: false)
            .AddRemoteXApplication(useMockConnectionTransport: true)
            .AddRemoteXCaptureModule()
            .AddRemoteXInputModule()
            .AddRemoteXCodecModule()
            .AddRemoteXWebRtcModule();

        if (spy is not null)
        {
            services.AddTransient<IInputInjector>(sp =>
                new WindowsInputInjector(NullLogger<WindowsInputInjector>.Instance, spy));
        }

        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(PreferredResolution.Fhd1080p, PreferredFrameRate.Fps30, 1920, 1080, 16.0)]
    [InlineData(PreferredResolution.Fhd1080p, PreferredFrameRate.Fps60, 1920, 1080, 22.0)]
    [InlineData(PreferredResolution.Hd720p, PreferredFrameRate.Fps30, 1280, 720, 16.0)]
    [InlineData(PreferredResolution.Hd720p, PreferredFrameRate.Fps60, 1280, 720, 26.0)]
    public async Task EndToEnd_LiveVideoPipeline_MeetsThroughput_ReportsStages_AndPreservesInput(
        PreferredResolution resolution,
        PreferredFrameRate frameRate,
        int expectedMaxW,
        int expectedMaxH,
        double minimumDecodedFps)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string hostDir = Path.Combine(Path.GetTempPath(), $"RemoteX_PerfHost_{Guid.NewGuid():N}");
        string viewerDir = Path.Combine(Path.GetTempPath(), $"RemoteX_PerfViewer_{Guid.NewGuid():N}");
        Directory.CreateDirectory(hostDir);
        Directory.CreateDirectory(viewerDir);

        try
        {
            var inputSpy = new BenchmarkNativeInputDispatcher();
            await using ServiceProvider hostSp = CreateNodeProvider(hostDir, inputSpy);
            await using ServiceProvider viewerSp = CreateNodeProvider(viewerDir, new BenchmarkNativeInputDispatcher());

            await hostSp.GetRequiredService<ISettingsService>().LoadAsync();
            await viewerSp.GetRequiredService<ISettingsService>().LoadAsync();
            var hostIdentity = (await hostSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;
            var viewerIdentity = (await viewerSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;
            hostSp.GetRequiredService<IConnectionStateService>().TransitionTo(ConnectionState.Online, "Online");

            var hostRequests = hostSp.GetRequiredService<IConnectionRequestService>();
            hostRequests.IncomingRequestReceived += async (_, args) =>
                await hostRequests.ApproveIncomingRequestAsync(args.Request.RequestId);

            string code = hostSp.GetRequiredService<IPairingCodeService>().GetOrIssueActiveCredential().Value!.Code.ExposeFormatted();
            var server = hostSp.GetRequiredService<AuthenticatedLanSignalingServer>();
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

            Assert.True(viewerAuth.IsSuccess, viewerAuth.Error?.DisplayMessage);
            await using LanSignalingSession hostSig = await hostSigTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using LanSignalingSession viewerSig = viewerAuth.Value.Session;

            ConnectionSession hostSession = hostRequests.ActiveSession!;
            var viewerSession = new ConnectionSession(
                hostSession.SessionId,
                hostSession.SessionId,
                viewerIdentity.DeviceId,
                hostIdentity.DeviceId,
                ConnectionDirection.Outgoing,
                new ConnectionApproval(hostSession.SessionId, hostIdentity.DeviceId, DateTimeOffset.UtcNow),
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddHours(1));

            await using StreamingSessionCoordinator hostCoord = hostSp.GetRequiredService<StreamingSessionCoordinator>();
            await using StreamingSessionCoordinator viewerCoord = viewerSp.GetRequiredService<StreamingSessionCoordinator>();

            MonitorDescriptor primary = (await hostSp.GetRequiredService<IMonitorProvider>().GetMonitorsAsync()).First();
            (int expectedW, int expectedH) = StreamingSessionCoordinator.ResolveTargetDimensions(primary.Width, primary.Height, resolution);

            int decodedCount = 0;
            int lastDecodedW = 0;
            int lastDecodedH = 0;
            byte[][] sampleChecksums = new byte[2][];
            var firstFrameTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var controlOpenTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            viewerCoord.RemoteMonitorsUpdated += (_, _) => controlOpenTcs.TrySetResult(true);
            viewerCoord.RemoteFrameDecoded += (_, frame) =>
            {
                int n = Interlocked.Increment(ref decodedCount);
                Volatile.Write(ref lastDecodedW, frame.Width);
                Volatile.Write(ref lastDecodedH, frame.Height);
                if (n <= 2 && frame.PlaneData.Length >= 4096)
                {
                    sampleChecksums[n - 1] = frame.PlaneData.Span.Slice(0, 4096).ToArray();
                }
                firstFrameTcs.TrySetResult(true);
            };

            // Measure live capture -> encode -> WebRTC -> decode for 3 seconds after first frame
            await hostCoord.StartHostStreamingAsync(
                hostSession, hostSig, primary, resolution, frameRate, VideoQualityPreset.Balanced, []);
            await viewerCoord.StartViewerStreamingAsync(viewerSession, viewerSig, []);

            int encodedOrSentHint = 0;
            try
            {
                await firstFrameTcs.Task.WaitAsync(TimeSpan.FromSeconds(8));
                await controlOpenTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                StreamingTelemetrySnapshot? h = hostCoord.LatestTelemetry;
                StreamingTelemetrySnapshot? v = viewerCoord.LatestTelemetry;
                _output.WriteLine(
                    $"TIMEOUT diagnostic: decodedCount={decodedCount} | " +
                    $"Host(state={h?.ConnectionState}, capFps={h?.CaptureFps:F1}, encFps={h?.EncoderFps:F1}, rtpSend={h?.RtpSendFps:F1}, pktsSent={h?.PacketsSent}, capDrop={h?.CaptureDropped}, encDrop={h?.EncoderDropped}, seq={h?.LastFrameSequenceId}) | " +
                    $"Viewer(state={v?.ConnectionState}, rtpRecv={v?.RtpReceiveFps:F1}, decFps={v?.DecoderFps:F1}, pktsRecv={v?.PacketsReceived}, decDrop={v?.DecoderDropped}, seq={v?.LastFrameSequenceId})");
                throw;
            }
            _ = encodedOrSentHint;

            // Grant remote input and verify responsive mouse moves under active video load
            await hostCoord.GrantRemoteControlAsync("Perf benchmark input verification");
            int baseDecoded = Volatile.Read(ref decodedCount);
            long swStart = Stopwatch.GetTimestamp();

            for (int i = 0; i < 20; i++)
            {
                await viewerCoord.SendMouseMoveAsync(
                    new RemoteMouseMoveEvent(0.2 + (i * 0.02), 0.5, primary.MonitorId),
                    bypassRateLimit: true);
                await Task.Delay(150);
            }

            double elapsedSec = Stopwatch.GetElapsedTime(swStart, Stopwatch.GetTimestamp()).TotalSeconds;
            int windowDecoded = Volatile.Read(ref decodedCount) - baseDecoded;
            double measuredDecodeFps = windowDecoded / elapsedSec;

            StreamingTelemetrySnapshot? hostSnap = hostCoord.LatestTelemetry;
            StreamingTelemetrySnapshot? viewerSnap = viewerCoord.LatestTelemetry;

            _output.WriteLine(
                $"[{resolution} @ {frameRate}] MeasuredDecodedFPS={measuredDecodeFps:F1} ({windowDecoded} frames in {elapsedSec:F2}s) | " +
                $"DecodedSize={lastDecodedW}x{lastDecodedH} | MouseInjected={inputSpy.MouseMoveCount}");
            if (hostSnap is not null)
            {
                _output.WriteLine(
                    $"  Host: CapFPS={hostSnap.CaptureFps:F1} EncFPS={hostSnap.EncoderFps:F1} RTPSendFPS={hostSnap.RtpSendFps:F1} " +
                    $"Cap->Enc={hostSnap.CaptureToEncodeMs:F1}ms Enc={hostSnap.EncodeMs:F1}ms Q={hostSnap.QueueDepth} " +
                    $"Drop(C:{hostSnap.CaptureDropped}/E:{hostSnap.EncoderDropped}) Codec={hostSnap.CodecAdapterName} HW={hostSnap.IsHardwareAccelerated} GpuDirect={hostSnap.IsGpuDirectPathActive}");
            }
            if (viewerSnap is not null)
            {
                _output.WriteLine(
                    $"  Viewer: RTPRecvFPS={viewerSnap.RtpReceiveFps:F1} DecFPS={viewerSnap.DecoderFps:F1} " +
                    $"Dec={viewerSnap.DecodeMs:F1}ms Bitrate={viewerSnap.BitrateKbps}kbps RTT={viewerSnap.RoundTripTimeMs:F1}ms " +
                    $"Jit={viewerSnap.JitterMs:F2}ms Drop(T:{viewerSnap.TransportDropped}/D:{viewerSnap.DecoderDropped})");
            }

            Assert.Equal(expectedW, lastDecodedW);
            Assert.Equal(expectedH, lastDecodedH);
            Assert.True(lastDecodedW <= expectedMaxW && lastDecodedH <= expectedMaxH);
            Assert.True(measuredDecodeFps >= minimumDecodedFps,
                $"Expected >= {minimumDecodedFps:F1} decoded FPS for {resolution}@{frameRate}, got {measuredDecodeFps:F1}");
            Assert.NotNull(hostSnap);
            Assert.True(hostSnap!.EncoderFps > 0);
            Assert.NotNull(viewerSnap);
            Assert.True(viewerSnap!.DecoderFps > 0);
            Assert.True(inputSpy.MouseMoveCount >= 10, $"Expected responsive mouse injection under load, got {inputSpy.MouseMoveCount}");
            Assert.NotNull(sampleChecksums[0]);
            Assert.True(sampleChecksums[0].Any(b => b != 0), "Decoded frame must contain non-zero pixel data.");
        }
        finally
        {
            Directory.Delete(hostDir, recursive: true);
            Directory.Delete(viewerDir, recursive: true);
        }
    }

    [Fact]
    public async Task MidSession_QualitySwitch_TransitionsCleanlyBetween720pAnd1080p()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string hostDir = Path.Combine(Path.GetTempPath(), $"RemoteX_SwitchHost_{Guid.NewGuid():N}");
        string viewerDir = Path.Combine(Path.GetTempPath(), $"RemoteX_SwitchViewer_{Guid.NewGuid():N}");
        Directory.CreateDirectory(hostDir);
        Directory.CreateDirectory(viewerDir);

        try
        {
            await using ServiceProvider hostSp = CreateNodeProvider(hostDir);
            await using ServiceProvider viewerSp = CreateNodeProvider(viewerDir);

            await hostSp.GetRequiredService<ISettingsService>().LoadAsync();
            await viewerSp.GetRequiredService<ISettingsService>().LoadAsync();
            var hostIdentity = (await hostSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;
            var viewerIdentity = (await viewerSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;
            hostSp.GetRequiredService<IConnectionStateService>().TransitionTo(ConnectionState.Online, "Online");

            var hostRequests = hostSp.GetRequiredService<IConnectionRequestService>();
            hostRequests.IncomingRequestReceived += async (_, args) =>
                await hostRequests.ApproveIncomingRequestAsync(args.Request.RequestId);

            string code = hostSp.GetRequiredService<IPairingCodeService>().GetOrIssueActiveCredential().Value!.Code.ExposeFormatted();
            var server = hostSp.GetRequiredService<AuthenticatedLanSignalingServer>();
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

            Assert.True(viewerAuth.IsSuccess, viewerAuth.Error?.DisplayMessage);
            await using LanSignalingSession hostSig = await hostSigTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using LanSignalingSession viewerSig = viewerAuth.Value.Session;

            ConnectionSession hostSession = hostRequests.ActiveSession!;
            var viewerSession = new ConnectionSession(
                hostSession.SessionId,
                hostSession.SessionId,
                viewerIdentity.DeviceId,
                hostIdentity.DeviceId,
                ConnectionDirection.Outgoing,
                new ConnectionApproval(hostSession.SessionId, hostIdentity.DeviceId, DateTimeOffset.UtcNow),
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddHours(1));

            await using StreamingSessionCoordinator hostCoord = hostSp.GetRequiredService<StreamingSessionCoordinator>();
            await using StreamingSessionCoordinator viewerCoord = viewerSp.GetRequiredService<StreamingSessionCoordinator>();

            MonitorDescriptor primary = (await hostSp.GetRequiredService<IMonitorProvider>().GetMonitorsAsync()).First();
            (int w720, int h720) = StreamingSessionCoordinator.ResolveTargetDimensions(primary.Width, primary.Height, PreferredResolution.Hd720p);
            (int w1080, int h1080) = StreamingSessionCoordinator.ResolveTargetDimensions(primary.Width, primary.Height, PreferredResolution.Fhd1080p);

            var got720 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var got1080 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var switchedBack720 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var controlOpen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int phase = 0;

            viewerCoord.RemoteMonitorsUpdated += (_, _) => controlOpen.TrySetResult(true);
            viewerCoord.RemoteFrameDecoded += (_, frame) =>
            {
                int p = Volatile.Read(ref phase);
                if (p == 0 && frame.Width == w720 && frame.Height == h720) got720.TrySetResult(true);
                else if (p == 1 && frame.Width == w1080 && frame.Height == h1080) got1080.TrySetResult(true);
                else if (p == 2 && frame.Width == w720 && frame.Height == h720) switchedBack720.TrySetResult(true);
            };

            await hostCoord.StartHostStreamingAsync(
                hostSession, hostSig, primary, PreferredResolution.Hd720p, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced, []);
            await viewerCoord.StartViewerStreamingAsync(viewerSession, viewerSig, []);

            await got720.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await controlOpen.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Viewer requests switch from 720p -> 1080p mid-session
            Volatile.Write(ref phase, 1);
            await viewerCoord.RequestStreamQualityAsync(PreferredResolution.Fhd1080p, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced);
            await got1080.Task.WaitAsync(TimeSpan.FromSeconds(8));

            // Viewer switches back 1080p -> 720p mid-session
            Volatile.Write(ref phase, 2);
            await viewerCoord.RequestStreamQualityAsync(PreferredResolution.Hd720p, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced);
            await switchedBack720.Task.WaitAsync(TimeSpan.FromSeconds(8));

            _output.WriteLine($"Verified mid-session viewer-initiated resolution transitions: {w720}x{h720} -> {w1080}x{h1080} -> {w720}x{h720}");
        }
        finally
        {
            try { Directory.Delete(hostDir, recursive: true); } catch { /* ignore */ }
            try { Directory.Delete(viewerDir, recursive: true); } catch { /* ignore */ }
        }
    }
}
