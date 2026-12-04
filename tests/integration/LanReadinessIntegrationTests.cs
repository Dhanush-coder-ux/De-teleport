using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteX.Application;
using RemoteX.Capture;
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
public sealed class LanReadinessIntegrationTests
{
    private readonly ITestOutputHelper _output;

    public LanReadinessIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static ServiceProvider CreateProvider(string dir)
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
        return services.BuildServiceProvider();
    }

    [Fact]
    public void LanNetworkDiscovery_FindsRoutableLanIp_ExcludingVirtualAdapters()
    {
        IReadOnlyList<LanInterfaceAddress> candidates = LanNetworkDiscovery.GetCandidateLanAddresses();
        string primary = LanNetworkDiscovery.GetPrimaryLanIpv4OrLoopback();

        _output.WriteLine($"Primary LAN IP: {primary} (Total candidates: {candidates.Count})");
        foreach (LanInterfaceAddress c in candidates)
        {
            _output.WriteLine($"  - {c.InterfaceName} ({c.InterfaceType}) {c.Address} Gateway={c.HasDefaultGateway}");
            Assert.DoesNotContain("vEthernet", c.InterfaceName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("WSL", c.InterfaceName, StringComparison.OrdinalIgnoreCase);
            Assert.False(IPAddress.IsLoopback(c.Address));
        }

        Assert.False(string.IsNullOrWhiteSpace(primary));
    }

    [Fact]
    public async Task LanSignaling_EnforcesCustomPort_TlsFingerprintPinning_TargetDeviceId_AndHostConsent()
    {
        string hostDir = Path.Combine(Path.GetTempPath(), $"RemoteX_LanAuthHost_{Guid.NewGuid():N}");
        Directory.CreateDirectory(hostDir);

        try
        {
            await using ServiceProvider hostSp = CreateProvider(hostDir);
            await hostSp.GetRequiredService<ISettingsService>().LoadAsync();
            var hostIdentity = (await hostSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;
            var pairing = hostSp.GetRequiredService<IPairingCodeService>();
            hostSp.GetRequiredService<IConnectionStateService>().TransitionTo(ConnectionState.Online, "Online");

            var requests = hostSp.GetRequiredService<IConnectionRequestService>();
            var server = hostSp.GetRequiredService<AuthenticatedLanSignalingServer>();

            // Bind a custom non-default configurable port
            const int customPort = 47955;
            server.Start(customPort);
            Assert.True(server.IsListening);
            Assert.Equal(customPort, server.ListeningPort);
            Assert.False(string.IsNullOrWhiteSpace(server.CertificateFingerprintSha256));
            _output.WriteLine($"Listening on custom port {customPort}, Cert SHA-256={server.CertificateFingerprintSha256}");

            string lanIp = LanNetworkDiscovery.GetPrimaryLanIpv4OrLoopback();
            string code1 = pairing.GetOrIssueActiveCredential().Value!.Code.ExposeFormatted();

            // 1. Mismatched TLS fingerprint must fail TLS validation
            var mitmReject = await AuthenticatedLanSignalingClient.ConnectAndAuthenticateAsync(
                lanIp,
                customPort,
                "519-204-881",
                "Viewer",
                hostIdentity.DeviceId.Value,
                code1,
                NullLoggerFactory.Instance,
                expectedServerFingerprint: "00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF");
            Assert.True(mitmReject.IsFailure);

            // 2. Wrong target Device ID must be rejected
            var wrongTarget = await AuthenticatedLanSignalingClient.ConnectAndAuthenticateAsync(
                lanIp,
                customPort,
                "519-204-881",
                "Viewer",
                "999-888-777",
                code1,
                NullLoggerFactory.Instance,
                expectedServerFingerprint: server.CertificateFingerprintSha256);
            Assert.True(wrongTarget.IsFailure);

            // 3. Explicit host rejection must decline the viewer cleanly
            bool rejectNext = true;
            requests.IncomingRequestReceived += async (_, args) =>
            {
                if (rejectNext)
                {
                    await requests.RejectIncomingRequestAsync(args.Request.RequestId, "Host declined test.");
                }
                else
                {
                    await requests.ApproveIncomingRequestAsync(args.Request.RequestId);
                }
            };

            var hostRejected = await AuthenticatedLanSignalingClient.ConnectAndAuthenticateAsync(
                lanIp,
                customPort,
                "519-204-881",
                "Viewer",
                hostIdentity.DeviceId.Value,
                code1,
                NullLoggerFactory.Instance,
                expectedServerFingerprint: server.CertificateFingerprintSha256);
            Assert.True(hostRejected.IsFailure);

            // 4. Explicit host approval succeeds and consumes single-use pairing code
            rejectNext = false;
            var approved = await AuthenticatedLanSignalingClient.ConnectAndAuthenticateAsync(
                lanIp,
                customPort,
                "519-204-881",
                "Viewer",
                hostIdentity.DeviceId.Value,
                code1,
                NullLoggerFactory.Instance,
                expectedServerFingerprint: server.CertificateFingerprintSha256);
            Assert.True(approved.IsSuccess, approved.Error?.DisplayMessage);
            await approved.Value.Session.DisposeAsync();
            await requests.DisconnectActiveSessionAsync("Done");

            // 5. Reusing consumed single-use pairing code must fail
            var reuseAttempt = await AuthenticatedLanSignalingClient.ConnectAndAuthenticateAsync(
                lanIp,
                customPort,
                "519-204-881",
                "Viewer",
                hostIdentity.DeviceId.Value,
                code1,
                NullLoggerFactory.Instance,
                expectedServerFingerprint: server.CertificateFingerprintSha256);
            Assert.True(reuseAttempt.IsFailure);

            await server.StopAsync();
        }
        finally
        {
            try { Directory.Delete(hostDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task WebRtc_GathersLanIceHostCandidates()
    {
        await using var peer = new SIPSorceryWebRtcPeerTransport(NullLogger<SIPSorceryWebRtcPeerTransport>.Instance);
        var gathered = new List<IceCandidateInfo>();
        peer.LocalIceCandidateGenerated += (_, c) => gathered.Add(c);

        await peer.InitializeAsync([], WebRtcPeerRole.HostSender);
        string offer = await peer.CreateOfferSdpAsync();
        await Task.Delay(500);

        _output.WriteLine($"Gathered {gathered.Count} ICE candidate(s) (SDP len={offer.Length}):");
        foreach (IceCandidateInfo c in gathered)
        {
            _output.WriteLine($"  {c.Candidate}");
        }

        Assert.Contains(gathered, c => c.Candidate.Contains("typ host", StringComparison.OrdinalIgnoreCase));
        string primaryLan = LanNetworkDiscovery.GetPrimaryLanIpv4OrLoopback();
        if (primaryLan != "127.0.0.1")
        {
            Assert.Contains(gathered, c => c.Candidate.Contains(primaryLan, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task LanStreaming_DisconnectAndReconnect_WithFreshPairingCode_SucceedsAcrossTwoSequentialSessions()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string hostDir = Path.Combine(Path.GetTempPath(), $"RemoteX_ReconnHost_{Guid.NewGuid():N}");
        string viewerDir = Path.Combine(Path.GetTempPath(), $"RemoteX_ReconnViewer_{Guid.NewGuid():N}");
        Directory.CreateDirectory(hostDir);
        Directory.CreateDirectory(viewerDir);

        try
        {
            await using ServiceProvider hostSp = CreateProvider(hostDir);
            await using ServiceProvider viewerSp = CreateProvider(viewerDir);

            await hostSp.GetRequiredService<ISettingsService>().LoadAsync();
            var hostIdentity = (await hostSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;
            var viewerIdentity = (await viewerSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;
            var hostPairing = hostSp.GetRequiredService<IPairingCodeService>();
            hostSp.GetRequiredService<IConnectionStateService>().TransitionTo(ConnectionState.Online, "Host online");

            var hostRequests = hostSp.GetRequiredService<IConnectionRequestService>();
            var lanServer = hostSp.GetRequiredService<AuthenticatedLanSignalingServer>();
            var monitors = await hostSp.GetRequiredService<IMonitorProvider>().GetMonitorsAsync();
            MonitorDescriptor primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];

            hostRequests.IncomingRequestReceived += async (_, args) =>
            {
                await hostRequests.ApproveIncomingRequestAsync(args.Request.RequestId);
            };

            lanServer.Start(0);
            string lanIp = LanNetworkDiscovery.GetPrimaryLanIpv4OrLoopback();

            for (int attempt = 1; attempt <= 2; attempt++)
            {
                string code = hostPairing.RotateCredential().Value!.Code.ExposeFormatted();
                var hostSigTcs = new TaskCompletionSource<LanSignalingSession>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnHostSig(object? s, LanSignalingSession sig) => hostSigTcs.TrySetResult(sig);
                lanServer.AuthenticatedSessionReady += OnHostSig;

                try
                {
                    var auth = await AuthenticatedLanSignalingClient.ConnectAndAuthenticateAsync(
                        lanIp,
                        lanServer.ListeningPort,
                        viewerIdentity.DeviceId.Value,
                        $"Viewer Attempt {attempt}",
                        hostIdentity.DeviceId.Value,
                        code,
                        NullLoggerFactory.Instance,
                        expectedServerFingerprint: lanServer.CertificateFingerprintSha256);

                    Assert.True(auth.IsSuccess, $"Attempt {attempt} auth failed: {auth.Error?.DisplayMessage}");
                    await using LanSignalingSession viewerSig = auth.Value.Session;
                    await using LanSignalingSession hostSig = await hostSigTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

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

                    await using var hostCoord = hostSp.GetRequiredService<StreamingSessionCoordinator>();
                    await using var viewerCoord = viewerSp.GetRequiredService<StreamingSessionCoordinator>();

                    var gotFrame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    viewerCoord.RemoteFrameDecoded += (_, f) =>
                    {
                        if (f.Width > 0 && f.Height > 0) gotFrame.TrySetResult(true);
                    };

                    await viewerCoord.StartViewerStreamingAsync(viewerSession, viewerSig, []);
                    await hostCoord.StartHostStreamingAsync(
                        hostSession, hostSig, primary,
                        PreferredResolution.Fhd1080p, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced, []);

                    Task winner = await Task.WhenAny(gotFrame.Task, Task.Delay(TimeSpan.FromSeconds(8)));
                    Assert.Same(gotFrame.Task, winner);
                    _output.WriteLine($"Session #{attempt} on {lanIp}:{lanServer.ListeningPort} decoded live H.264 frame cleanly.");

                    await viewerSig.SendSessionEndAsync($"Reconnect test {attempt} complete");
                    await hostRequests.DisconnectActiveSessionAsync($"Disconnect {attempt}");
                }
                finally
                {
                    lanServer.AuthenticatedSessionReady -= OnHostSig;
                }
            }

            await lanServer.StopAsync();
        }
        finally
        {
            try { Directory.Delete(hostDir, recursive: true); } catch { /* ignore */ }
            try { Directory.Delete(viewerDir, recursive: true); } catch { /* ignore */ }
        }
    }
}
