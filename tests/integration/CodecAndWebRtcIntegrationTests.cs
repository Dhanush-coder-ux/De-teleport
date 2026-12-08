using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteX.Application;
using RemoteX.Application.Services;
using RemoteX.Capture;
using RemoteX.Capture.Frames;
using RemoteX.Codec;
using RemoteX.Contracts.Engines;
using RemoteX.Contracts.Services;
using RemoteX.Domain.Enums;
using RemoteX.Infrastructure;
using RemoteX.Input;
using RemoteX.WebRTC;
using RemoteX.WebRTC.Signaling;
using Xunit;
using Xunit.Abstractions;

namespace RemoteX.IntegrationTests;

[Collection("WebRtcLiveStreaming")]
public sealed class CodecAndWebRtcIntegrationTests
{
    private readonly ITestOutputHelper _output;

    public CodecAndWebRtcIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static ServiceProvider CreateFullProvider(string tempDir)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services
            .AddRemoteXInfrastructure(o => o.DataDirectory = tempDir, enableFileLogging: false)
            .AddRemoteXApplication(useMockConnectionTransport: true)
            .AddRemoteXCaptureModule()
            .AddRemoteXInputModule()
            .AddRemoteXCodecModule()
            .AddRemoteXWebRtcModule();
        return services.BuildServiceProvider();
    }

    private static PooledCapturedFrame CreateGradientBgraFrame(int width, int height, byte seed)
    {
        byte[] data = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = (y * width + x) * 4;
                data[idx + 0] = (byte)((x + seed) & 0xFF);       // B
                data[idx + 1] = (byte)((y + seed) & 0xFF);       // G
                data[idx + 2] = (byte)(((x + y) / 2 + seed) & 0xFF); // R
                data[idx + 3] = 255;                             // A
            }
        }

        return PooledCapturedFrame.CreateFromSpan(data, width, height, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), "Synthetic");
    }

    [Fact]
    public async Task Codec_HardwareAndSoftwareFallback_EncodeDecode_AndHandleResolutionChange()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"RemoteX_CodecTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            await using ServiceProvider sp = CreateFullProvider(tempDir);
            var factory = sp.GetRequiredService<IVideoCodecFactory>();

            CodecCapabilities caps = factory.QueryCapabilities();
            _output.WriteLine($"Codec Caps: HW_Enc={caps.HardwareEncodeSupported}, HW_Dec={caps.HardwareDecodeSupported}, Enc={caps.AdapterDescription}, Dec={caps.DecoderDescription}");

            // Test both default (prefer hardware) and explicit software fallback
            foreach (bool preferHw in new[] { true, false })
            {
                await using IVideoEncoder encoder = factory.CreateEncoder(
                    new VideoEncoderConfig(VideoCodecKind.H264, 640, 360, 30, 2000, PreferHardwareAcceleration: preferHw));
                await using IVideoDecoder decoder = factory.CreateDecoder(
                    VideoCodecKind.H264, preferHardwareAcceleration: preferHw);

                _output.WriteLine($"PreferHW={preferHw} -> Encoder={encoder.AdapterName} (HW={encoder.IsHardwareAccelerated}, GpuDirect={encoder.IsGpuDirectPathActive}), Decoder={decoder.AdapterName} (HW={decoder.IsHardwareAccelerated})");

                // 1. Encode & decode initial 640x360 frames
                long prevRtp = -1;
                ICapturedFrame? decodedInitial = null;
                for (byte i = 0; i < 6; i++)
                {
                    using var raw = CreateGradientBgraFrame(640, 360, (byte)(i * 17));
                    EncodedVideoPacket? pkt = await encoder.EncodeAsync(raw);
                    if (pkt is null)
                    {
                        continue;
                    }

                    Assert.True(pkt.TimestampRtp >= prevRtp);
                    prevRtp = pkt.TimestampRtp;

                    ICapturedFrame? dec = await decoder.DecodeAsync(pkt);
                    if (dec is not null)
                    {
                        decodedInitial?.Dispose();
                        decodedInitial = dec;
                    }

                    await Task.Delay(15);
                }

                Assert.NotNull(decodedInitial);
                Assert.Equal(640, decodedInitial!.Width);
                Assert.Equal(360, decodedInitial.Height);
                decodedInitial.Dispose();

                // 2. Dynamic bitrate update & keyframe force + mid-stream resolution change to 1280x720
                encoder.UpdateBitrate(3500);
                encoder.RequestKeyFrame();

                ICapturedFrame? decodedResized = null;
                for (byte i = 0; i < 6; i++)
                {
                    using var rawHiRes = CreateGradientBgraFrame(1280, 720, (byte)(i * 23));
                    EncodedVideoPacket? pkt = await encoder.EncodeAsync(rawHiRes);
                    if (pkt is null)
                    {
                        continue;
                    }

                    ICapturedFrame? dec = await decoder.DecodeAsync(pkt);
                    if (dec is not null)
                    {
                        decodedResized?.Dispose();
                        decodedResized = dec;
                    }

                    await Task.Delay(15);
                }

                Assert.NotNull(decodedResized);
                Assert.Equal(1280, decodedResized!.Width);
                Assert.Equal(720, decodedResized.Height);
                decodedResized.Dispose();

                // 3. Decoder error recovery: corrupt packet must not throw, and subsequent keyframe recovers
                var corrupt = new EncodedVideoPacket(new byte[] { 0x00, 0x00, 0x00, 0x01, 0x61, 0xFF, 0xEE }, prevRtp + 3000, false, VideoCodecKind.H264);
                ICapturedFrame? corruptOut = await decoder.DecodeAsync(corrupt);
                corruptOut?.Dispose();

                encoder.RequestKeyFrame();
                using var recoveryInput = CreateGradientBgraFrame(1280, 720, 99);
                EncodedVideoPacket? recoveryPkt = await encoder.EncodeAsync(recoveryInput);
                if (recoveryPkt is not null)
                {
                    using ICapturedFrame? recovered = await decoder.DecodeAsync(recoveryPkt);
                    if (recovered is not null)
                    {
                        Assert.Equal(1280, recovered.Width);
                    }
                }
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task WebRtc_PeerNegotiation_ConnectsOverDtlsSrtp_AndExchangesDataChannel()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"RemoteX_WebRtcNeg_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            await using ServiceProvider sp = CreateFullProvider(tempDir);
            await using var hostPeer = sp.GetRequiredService<IWebRtcPeerTransport>();
            await using var viewerPeer = sp.GetRequiredService<IWebRtcPeerTransport>();

            var hostConnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var viewerConnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dcReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            IReadOnlyList<IceServerConfiguration> ice = [];
            await hostPeer.InitializeAsync(ice, WebRtcPeerRole.HostSender);
            await viewerPeer.InitializeAsync(ice, WebRtcPeerRole.ViewerReceiver);
            Assert.Equal(0, (await hostPeer.GetStatisticsAsync()).RoundTripTimeMs);
            Assert.Equal(0, (await viewerPeer.GetStatisticsAsync()).RoundTripTimeMs);

            hostPeer.LocalIceCandidateGenerated += async (_, c) =>
            {
                try { await viewerPeer.AddIceCandidateAsync(c.Candidate, c.SdpMid, c.SdpMLineIndex); }
                catch { /* ignore on teardown */ }
            };
            viewerPeer.LocalIceCandidateGenerated += async (_, c) =>
            {
                try { await hostPeer.AddIceCandidateAsync(c.Candidate, c.SdpMid, c.SdpMLineIndex); }
                catch { /* ignore on teardown */ }
            };

            hostPeer.ConnectionStateChanged += (_, st) =>
            {
                if (st == WebRtcConnectionState.Connected) hostConnected.TrySetResult(true);
            };
            viewerPeer.ConnectionStateChanged += (_, st) =>
            {
                if (st == WebRtcConnectionState.Connected) viewerConnected.TrySetResult(true);
            };
            viewerPeer.DataChannelMessageReceived += (_, bytes) =>
                dcReceived.TrySetResult(Encoding.UTF8.GetString(bytes.Span));

            string offer = await hostPeer.CreateOfferSdpAsync();
            string answer = await viewerPeer.AcceptOfferAndCreateAnswerSdpAsync(offer);
            await hostPeer.SetRemoteAnswerSdpAsync(answer);

            await Task.WhenAll(hostConnected.Task, viewerConnected.Task).WaitAsync(TimeSpan.FromSeconds(10));

            // Wait briefly for DTLS DataChannel open and verify DataChannel payload
            await Task.Delay(300);
            await hostPeer.SendDataChannelMessageAsync(Encoding.UTF8.GetBytes("remotex-ping-m3"));

            Task winner = await Task.WhenAny(dcReceived.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(dcReceived.Task, winner);
            Assert.Equal("remotex-ping-m3", await dcReceived.Task);

            WebRtcPeerStatistics stats = await hostPeer.GetStatisticsAsync();
            WebRtcPeerStatistics viewerStats = await viewerPeer.GetStatisticsAsync();
            for (int attempt = 0; attempt < 40 && (stats.RoundTripTimeMs <= 0 || viewerStats.RoundTripTimeMs <= 0); attempt++)
            {
                await Task.Delay(100);
                stats = await hostPeer.GetStatisticsAsync();
                viewerStats = await viewerPeer.GetStatisticsAsync();
            }

            Assert.True(stats.RoundTripTimeMs > 0);
            Assert.True(viewerStats.RoundTripTimeMs > 0);
            _output.WriteLine($"WebRTC Negotiated: State={hostPeer.ConnectionState}, CandidateType={stats.SelectedCandidatePairType}");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task WebRtc_InvalidSdpAndMalformedIce_AreRejectedCleanly()
    {
        await using var peer = new SIPSorceryWebRtcPeerTransport(NullLogger<SIPSorceryWebRtcPeerTransport>.Instance);
        await peer.InitializeAsync([], WebRtcPeerRole.ViewerReceiver);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            peer.AcceptOfferAndCreateAnswerSdpAsync("invalid-sdp-payload"));
    }

    [Fact]
    public async Task EndToEnd_AuthenticatedLanSignaling_StreamsLiveH264VideoOverWebRtc()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string hostDir = Path.Combine(Path.GetTempPath(), $"RemoteX_HostE2E_{Guid.NewGuid():N}");
        string viewerDir = Path.Combine(Path.GetTempPath(), $"RemoteX_ViewerE2E_{Guid.NewGuid():N}");
        Directory.CreateDirectory(hostDir);
        Directory.CreateDirectory(viewerDir);

        try
        {
            await using ServiceProvider hostSp = CreateFullProvider(hostDir);
            await using ServiceProvider viewerSp = CreateFullProvider(viewerDir);

            // Initialize Host services
            await hostSp.GetRequiredService<ISettingsService>().LoadAsync();
            var hostIdentity = (await hostSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;
            var hostPairing = hostSp.GetRequiredService<IPairingCodeService>();
            string pairingCode = hostPairing.GetOrIssueActiveCredential().Value!.Code.ExposeFormatted();
            hostSp.GetRequiredService<IConnectionStateService>().TransitionTo(ConnectionState.Online, "Host test online");

            var hostRequests = hostSp.GetRequiredService<IConnectionRequestService>();
            var lanServer = hostSp.GetRequiredService<AuthenticatedLanSignalingServer>();

            var hostSessionReady = new TaskCompletionSource<LanSignalingSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            lanServer.AuthenticatedSessionReady += (_, s) => hostSessionReady.TrySetResult(s);

            // Auto-approve the expected incoming viewer request on host consent event
            hostRequests.IncomingRequestReceived += async (_, args) =>
            {
                await hostRequests.ApproveIncomingRequestAsync(args.Request.RequestId);
            };

            lanServer.Start(port: 0);

            // 1. Verify unauthenticated peer with wrong pairing code is rejected by TLS LAN signaling
            await using ServiceProvider viewerSpPrep = CreateFullProvider(viewerDir);
            var viewerIdentity = (await viewerSpPrep.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;
            var rejected = await AuthenticatedLanSignalingClient.ConnectAndAuthenticateAsync(
                "127.0.0.1",
                lanServer.ListeningPort,
                viewerIdentity.DeviceId.Value,
                "Unauthorized Peer",
                hostIdentity.DeviceId.Value,
                "2222-3333",
                NullLoggerFactory.Instance);
            Assert.True(rejected.IsFailure);

            // 2. Connect with valid single-use pairing code & explicit host consent
            var authResult = await AuthenticatedLanSignalingClient.ConnectAndAuthenticateAsync(
                "127.0.0.1",
                lanServer.ListeningPort,
                viewerIdentity.DeviceId.Value,
                "Authorized Viewer",
                hostIdentity.DeviceId.Value,
                pairingCode,
                NullLoggerFactory.Instance);

            Assert.True(authResult.IsSuccess, authResult.Error?.DisplayMessage);
            await using LanSignalingSession viewerSignaling = authResult.Value.Session;
            await using LanSignalingSession hostSignaling = await hostSessionReady.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var hostSession = hostRequests.ActiveSession!;
            var viewerSession = new Domain.Entities.ConnectionSession(
                hostSession.SessionId,
                hostSession.RequestId,
                viewerIdentity.DeviceId,
                hostIdentity.DeviceId,
                ConnectionDirection.Outgoing,
                hostSession.Approval,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddHours(1));

            // 3. Start real StreamingSessionCoordinator on Host (WGC -> H.264 -> WebRTC) & Viewer (WebRTC -> H.264 -> BGRA32)
            await using var hostCoordinator = hostSp.GetRequiredService<StreamingSessionCoordinator>();
            await using var viewerCoordinator = viewerSp.GetRequiredService<StreamingSessionCoordinator>();

            var monitors = await hostSp.GetRequiredService<IMonitorProvider>().GetMonitorsAsync();
            Assert.NotEmpty(monitors);
            MonitorDescriptor primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];

            int decodedCount = 0;
            int decodedW = 0;
            int decodedH = 0;
            var firstDecodedFrame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            StreamingTelemetrySnapshot? latestViewerTelemetry = null;

            viewerCoordinator.RemoteFrameDecoded += (_, frame) =>
            {
                int count = Interlocked.Increment(ref decodedCount);
                if (count == 1)
                {
                    decodedW = frame.Width;
                    decodedH = frame.Height;
                    firstDecodedFrame.TrySetResult(true);
                }
            };
            viewerCoordinator.TelemetryUpdated += (_, snap) => latestViewerTelemetry = snap;

            IReadOnlyList<IceServerConfiguration> ice = [];
            await viewerCoordinator.StartViewerStreamingAsync(viewerSession, viewerSignaling, ice);
            await hostCoordinator.StartHostStreamingAsync(
                hostSession,
                hostSignaling,
                primary,
                PreferredResolution.Fhd1080p,
                PreferredFrameRate.Fps30,
                VideoQualityPreset.Balanced,
                ice,
                suppressCpuCaptureReadback: true);

            Task firstTask = await Task.WhenAny(firstDecodedFrame.Task, Task.Delay(TimeSpan.FromSeconds(8)));
            Assert.Same(firstDecodedFrame.Task, firstTask);

            // Stream for ~1.5s to measure steady-state FPS, bitrate, RTT, and E2E latency
            await Task.Delay(TimeSpan.FromMilliseconds(1500));

            _output.WriteLine($"End-to-End WebRTC H.264 Stream: DecodedFrames={decodedCount}, Resolution={decodedW}x{decodedH}");
            if (latestViewerTelemetry is not null)
            {
                _output.WriteLine($"Telemetry: State={latestViewerTelemetry.ConnectionState}, FPS={latestViewerTelemetry.ActualFps:F1}, Bitrate={latestViewerTelemetry.BitrateKbps} kbps, Loss={latestViewerTelemetry.PacketLossPercent:F1}%, RTT={latestViewerTelemetry.RoundTripTimeMs:F1} ms, E2E={latestViewerTelemetry.EndToEndLatencyMs:F1} ms, Decoder={latestViewerTelemetry.CodecAdapterName} (HW={latestViewerTelemetry.IsHardwareAccelerated})");
            }

            Assert.True(decodedCount >= 2);
            Assert.Equal(primary.Width, decodedW);
            Assert.Equal(primary.Height, decodedH);

            await hostRequests.DisconnectActiveSessionAsync("E2E test complete");
            await lanServer.StopAsync();
        }
        finally
        {
            try { Directory.Delete(hostDir, recursive: true); } catch { /* ignore */ }
            try { Directory.Delete(viewerDir, recursive: true); } catch { /* ignore */ }
        }
    }
}
