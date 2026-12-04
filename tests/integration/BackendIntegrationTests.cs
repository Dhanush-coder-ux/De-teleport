using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RemoteX.Application;
using RemoteX.Backend;
using RemoteX.Capture;
using RemoteX.Codec;
using RemoteX.Contracts.Engines;
using RemoteX.Contracts.Services;
using RemoteX.Core.Results;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using RemoteX.Domain.ValueObjects;
using RemoteX.Infrastructure;
using RemoteX.Input;
using RemoteX.WebRTC;
using RemoteX.WebRTC.Signaling;
using Xunit;
using Xunit.Abstractions;

namespace RemoteX.IntegrationTests;

[Collection("WebRtcLiveStreaming")]
public sealed class BackendIntegrationTests
{
    private readonly ITestOutputHelper _output;

    public BackendIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static ServiceProvider CreateBackendCapableProvider(string dir, string baseUrl)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddRemoteXInfrastructure(o => o.DataDirectory = dir, enableFileLogging: false)
            .AddRemoteXApplication(useMockConnectionTransport: true)
            .AddRemoteXCaptureModule()
            .AddRemoteXInputModule()
            .AddRemoteXCodecModule()
            .AddRemoteXWebRtcModule()
            .AddRemoteXBackendModule();

        var sp = services.BuildServiceProvider();
        sp.GetRequiredService<IBackendApiClient>().SetBaseUrl(baseUrl);
        return sp;
    }

    [Fact]
    public async Task CentralizedBackendSignaling_CoordinatesHostApproval_AndStreamsLiveH264VideoOverWebRtc()
    {
        string baseUrl = Environment.GetEnvironmentVariable("REMOTEX_BACKEND_TEST_URL") ?? "http://127.0.0.1:8000";
        using (var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(2) })
        {
            HttpResponseMessage? health = null;
            try
            {
                health = await probe.GetAsync($"{baseUrl.TrimEnd('/')}/api/v1/health/ready");
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Centralized backend server at {baseUrl} is unreachable ({ex.Message}). Start it with 'docker compose up -d'.",
                    ex);
            }

            Assert.True(health.IsSuccessStatusCode, $"Backend /health/ready returned {(int)health.StatusCode}");
        }

        string root = Path.Combine(Path.GetTempPath(), $"remotex-m6-e2e-{Guid.NewGuid():N}");
        string hostDir = Path.Combine(root, "host");
        string viewerDir = Path.Combine(root, "viewer");
        Directory.CreateDirectory(hostDir);
        Directory.CreateDirectory(viewerDir);

        try
        {
            await using ServiceProvider hostSp = CreateBackendCapableProvider(hostDir, baseUrl);
            await using ServiceProvider viewerSp = CreateBackendCapableProvider(viewerDir, baseUrl);

            var hostAuth = hostSp.GetRequiredService<IBackendAuthenticationService>();
            var viewerAuth = viewerSp.GetRequiredService<IBackendAuthenticationService>();
            var hostDevs = hostSp.GetRequiredService<IBackendDeviceService>();
            var viewerDevs = viewerSp.GetRequiredService<IBackendDeviceService>();
            var hostSessions = hostSp.GetRequiredService<IBackendSessionService>();
            var viewerSessions = viewerSp.GetRequiredService<IBackendSessionService>();
            var hostWs = hostSp.GetRequiredService<IBackendSignalingClient>();
            var viewerWs = viewerSp.GetRequiredService<IBackendSignalingClient>();

            string suffix = Guid.NewGuid().ToString("N")[..8];
            Assert.True((await hostAuth.RegisterAsync($"m6host-{suffix}@example.com", "StrongPassword#2026")).IsSuccess);
            Assert.True((await viewerAuth.RegisterAsync($"m6viewer-{suffix}@example.com", "StrongPassword#2026")).IsSuccess);

            var hostId = (await hostSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;
            var viewerId = (await viewerSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;

            var hostReg = await hostDevs.RegisterCurrentDeviceAsync("M6-Host", $"fp-h-{suffix}", "Windows", hostId.DeviceId.Value);
            var viewerReg = await viewerDevs.RegisterCurrentDeviceAsync("M6-Viewer", $"fp-v-{suffix}", "Windows", viewerId.DeviceId.Value);
            Assert.True(hostReg.IsSuccess);
            Assert.True(viewerReg.IsSuccess);

            Assert.True((await hostWs.ConnectAsync()).IsSuccess);
            Assert.True((await viewerWs.ConnectAsync()).IsSuccess);

            var inviteTcs = new TaskCompletionSource<BackendIncomingInvite>(TaskCreationOptions.RunContinuationsAsynchronously);
            var acceptedTcs = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            hostWs.IncomingSessionInviteReceived += (_, inv) => inviteTcs.TrySetResult(inv);
            viewerWs.SessionAcceptedReceived += (_, acc) => acceptedTcs.TrySetResult(acc.SessionId);

            // Viewer creates session targeting Host over centralized REST API
            OperationResult<BackendSessionDto> created = await viewerSessions.CreateSessionAsync(
                viewerReg.Value!.Device.Id,
                hostDeviceCode: hostReg.Value!.Device.DeviceCode);
            Assert.True(created.IsSuccess, created.Error?.DisplayMessage);
            Guid sessionId = created.Value!.Id;

            BackendIncomingInvite invite = await inviteTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(sessionId, invite.SessionId);

            // Host explicitly accepts
            OperationResult<BackendSessionDto> accepted = await hostSessions.AcceptSessionAsync(sessionId, hostReg.Value.Device.Id);
            Assert.True(accepted.IsSuccess, accepted.Error?.DisplayMessage);
            Assert.Equal(sessionId, await acceptedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            await using ISignalingChannel hostSig = hostWs.CreateSessionChannel(sessionId);
            await using ISignalingChannel viewerSig = viewerWs.CreateSessionChannel(sessionId);

            var hostSession = new ConnectionSession(
                sessionId, sessionId, hostId.DeviceId, viewerId.DeviceId, ConnectionDirection.Incoming,
                new ConnectionApproval(sessionId, hostId.DeviceId, DateTimeOffset.UtcNow),
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));
            var viewerSession = new ConnectionSession(
                sessionId, sessionId, viewerId.DeviceId, hostId.DeviceId, ConnectionDirection.Outgoing,
                new ConnectionApproval(sessionId, hostId.DeviceId, DateTimeOffset.UtcNow),
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));

            await using StreamingSessionCoordinator hostCoord = hostSp.GetRequiredService<StreamingSessionCoordinator>();
            await using StreamingSessionCoordinator viewerCoord = viewerSp.GetRequiredService<StreamingSessionCoordinator>();

            int decodedCount = 0;
            var firstFrameTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            viewerCoord.RemoteFrameDecoded += (_, _) =>
            {
                Interlocked.Increment(ref decodedCount);
                firstFrameTcs.TrySetResult(true);
            };

            MonitorDescriptor primary = (await hostSp.GetRequiredService<IMonitorProvider>().GetMonitorsAsync()).First();
            await hostCoord.StartHostStreamingAsync(
                hostSession, hostSig, primary, PreferredResolution.Hd720p, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced, []);
            await viewerCoord.StartViewerStreamingAsync(viewerSession, viewerSig, []);

            await firstFrameTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            _output.WriteLine($"M6 Centralized Backend E2E decoded H.264 frames={Volatile.Read(ref decodedCount)}");
            Assert.True(Volatile.Read(ref decodedCount) >= 1);

            await viewerSessions.EndSessionAsync(sessionId, viewerReg.Value.Device.Id, "M6 E2E complete");
            await hostWs.DisconnectAsync();
            await viewerWs.DisconnectAsync();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CentralizedBackend_RetrievesDynamicTurnCredentials_AndConnectsThroughCoturnRelay()
    {
        string baseUrl = Environment.GetEnvironmentVariable("REMOTEX_BACKEND_TEST_URL") ?? "http://127.0.0.1:8000";
        using (var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(2) })
        {
            HttpResponseMessage health = await probe.GetAsync($"{baseUrl.TrimEnd('/')}/api/v1/health/ready");
            Assert.True(health.IsSuccessStatusCode, $"Backend /health/ready returned {(int)health.StatusCode}");
        }

        string root = Path.Combine(Path.GetTempPath(), $"remotex-m7-turn-{Guid.NewGuid():N}");
        string hostDir = Path.Combine(root, "host");
        string viewerDir = Path.Combine(root, "viewer");
        Directory.CreateDirectory(hostDir);
        Directory.CreateDirectory(viewerDir);

        try
        {
            await using ServiceProvider hostSp = CreateBackendCapableProvider(hostDir, baseUrl);
            await using ServiceProvider viewerSp = CreateBackendCapableProvider(viewerDir, baseUrl);

            // Force TURN relay policy to exercise real coturn UDP relay allocation & forwarding
            await hostSp.GetRequiredService<ISettingsService>().UpdateAsync(s => s with
            {
                SignalingMode = SignalingConnectionMode.CentralizedBackend,
                IceFallbackStrategy = IceFallbackStrategy.PreferTurnRelay,
                EnableTurnFallback = true
            });
            await viewerSp.GetRequiredService<ISettingsService>().UpdateAsync(s => s with
            {
                SignalingMode = SignalingConnectionMode.CentralizedBackend,
                IceFallbackStrategy = IceFallbackStrategy.PreferTurnRelay,
                EnableTurnFallback = true
            });

            var hostAuth = hostSp.GetRequiredService<IBackendAuthenticationService>();
            var viewerAuth = viewerSp.GetRequiredService<IBackendAuthenticationService>();
            var hostDevs = hostSp.GetRequiredService<IBackendDeviceService>();
            var viewerDevs = viewerSp.GetRequiredService<IBackendDeviceService>();
            var hostSessions = hostSp.GetRequiredService<IBackendSessionService>();
            var viewerSessions = viewerSp.GetRequiredService<IBackendSessionService>();
            var hostIceSvc = hostSp.GetRequiredService<IIceConfigurationService>();
            var viewerIceSvc = viewerSp.GetRequiredService<IIceConfigurationService>();
            var hostWs = hostSp.GetRequiredService<IBackendSignalingClient>();
            var viewerWs = viewerSp.GetRequiredService<IBackendSignalingClient>();

            string suffix = Guid.NewGuid().ToString("N")[..8];
            Assert.True((await hostAuth.RegisterAsync($"m7host-{suffix}@example.com", "StrongPassword#2026")).IsSuccess);
            Assert.True((await viewerAuth.RegisterAsync($"m7viewer-{suffix}@example.com", "StrongPassword#2026")).IsSuccess);

            var hostId = (await hostSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;
            var viewerId = (await viewerSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;

            var hostReg = await hostDevs.RegisterCurrentDeviceAsync("M7-Host", $"fp-m7h-{suffix}", "Windows", hostId.DeviceId.Value);
            var viewerReg = await viewerDevs.RegisterCurrentDeviceAsync("M7-Viewer", $"fp-m7v-{suffix}", "Windows", viewerId.DeviceId.Value);
            Assert.True(hostReg.IsSuccess && viewerReg.IsSuccess);

            Assert.True((await hostWs.ConnectAsync()).IsSuccess);
            Assert.True((await viewerWs.ConnectAsync()).IsSuccess);

            var inviteTcs = new TaskCompletionSource<BackendIncomingInvite>(TaskCreationOptions.RunContinuationsAsynchronously);
            var acceptedTcs = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            hostWs.IncomingSessionInviteReceived += (_, inv) => inviteTcs.TrySetResult(inv);
            viewerWs.SessionAcceptedReceived += (_, acc) => acceptedTcs.TrySetResult(acc.SessionId);

            OperationResult<BackendSessionDto> created = await viewerSessions.CreateSessionAsync(
                viewerReg.Value!.Device.Id,
                hostDeviceCode: hostReg.Value!.Device.DeviceCode);
            Assert.True(created.IsSuccess, created.Error?.DisplayMessage);
            Guid sessionId = created.Value!.Id;

            await inviteTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True((await hostSessions.AcceptSessionAsync(sessionId, hostReg.Value.Device.Id)).IsSuccess);
            await acceptedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            IReadOnlyList<IceServerConfiguration> hostIce = await hostIceSvc.ResolveSessionIceServersAsync(sessionId);
            IReadOnlyList<IceServerConfiguration> viewerIce = await viewerIceSvc.ResolveSessionIceServersAsync(sessionId);
            Assert.Contains(hostIce, s => s.ForceRelayOnly && s.Urls.Any(u => u.StartsWith("turn:", StringComparison.OrdinalIgnoreCase)));
            Assert.Contains(viewerIce, s => s.ForceRelayOnly && s.Urls.Any(u => u.StartsWith("turn:", StringComparison.OrdinalIgnoreCase)));

            await using ISignalingChannel hostSig = hostWs.CreateSessionChannel(sessionId);
            await using ISignalingChannel viewerSig = viewerWs.CreateSessionChannel(sessionId);

            var hostSession = new ConnectionSession(
                sessionId, sessionId, hostId.DeviceId, viewerId.DeviceId, ConnectionDirection.Incoming,
                new ConnectionApproval(sessionId, hostId.DeviceId, DateTimeOffset.UtcNow),
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));
            var viewerSession = new ConnectionSession(
                sessionId, sessionId, viewerId.DeviceId, hostId.DeviceId, ConnectionDirection.Outgoing,
                new ConnectionApproval(sessionId, hostId.DeviceId, DateTimeOffset.UtcNow),
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));

            await using StreamingSessionCoordinator hostCoord = hostSp.GetRequiredService<StreamingSessionCoordinator>();
            await using StreamingSessionCoordinator viewerCoord = viewerSp.GetRequiredService<StreamingSessionCoordinator>();

            int decodedCount = 0;
            var firstFrameTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var connectedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            viewerCoord.RemoteFrameDecoded += (_, _) =>
            {
                Interlocked.Increment(ref decodedCount);
                firstFrameTcs.TrySetResult(true);
            };
            viewerCoord.ConnectionStateChanged += (_, st) =>
            {
                if (st == WebRtcConnectionState.Connected)
                {
                    connectedTcs.TrySetResult(true);
                }
            };

            MonitorDescriptor primary = (await hostSp.GetRequiredService<IMonitorProvider>().GetMonitorsAsync()).First();
            await hostCoord.StartHostStreamingAsync(
                hostSession, hostSig, primary, PreferredResolution.Hd720p, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced, hostIce);
            await viewerCoord.StartViewerStreamingAsync(viewerSession, viewerSig, viewerIce);

            await connectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await firstFrameTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await Task.Delay(1200);

            StreamingTelemetrySnapshot? snap = viewerCoord.LatestTelemetry;
            _output.WriteLine($"M7 TURN Relay E2E: Decoded={Volatile.Read(ref decodedCount)}, CandDetail={snap?.SelectedCandidatePairDetail}, Relay={snap?.IsTurnRelayActive}, SetupMs={snap?.ConnectionEstablishmentMs:F1}");
            Assert.True(Volatile.Read(ref decodedCount) >= 1);
            Assert.NotNull(snap);
            Assert.True(snap!.IsTurnRelayActive, $"Expected TURN relay active when PreferTurnRelay enforced, got '{snap.SelectedCandidatePairDetail}'.");

            await viewerSessions.EndSessionAsync(sessionId, viewerReg.Value.Device.Id, "M7 TURN test complete");
            await hostWs.DisconnectAsync();
            await viewerWs.DisconnectAsync();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
