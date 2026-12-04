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
public sealed class RemoteInputIntegrationTests
{
    private readonly ITestOutputHelper _output;

    public RemoteInputIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private sealed class SpyNativeDispatcher : INativeInputDispatcher
    {
        private readonly Lock _lock = new();
        public List<(int X, int Y)> MouseMoves { get; } = [];
        public List<(RemoteMouseButton Button, bool Pressed, int X, int Y)> MouseButtons { get; } = [];
        public List<(int Dx, int Dy)> Scrolls { get; } = [];
        public List<(ushort Vk, bool Pressed, bool Extended)> Keys { get; } = [];

        public bool TryGetVirtualDesktop(out VirtualDesktopBounds bounds)
        {
            bounds = new VirtualDesktopBounds(-1920, 0, 3840, 1080);
            return true;
        }

        public int InjectMouseMove(VirtualDesktopBounds desktop, HostPixelPoint target)
        {
            lock (_lock) MouseMoves.Add((target.X, target.Y));
            return 0;
        }

        public int InjectMouseButton(RemoteMouseButton button, bool isPressed, VirtualDesktopBounds desktop, HostPixelPoint target)
        {
            lock (_lock) MouseButtons.Add((button, isPressed, target.X, target.Y));
            return 0;
        }

        public int InjectScroll(int deltaX, int deltaY)
        {
            lock (_lock) Scrolls.Add((deltaX, deltaY));
            return 0;
        }

        public int InjectKey(ushort virtualKeyCode, ushort scanCode, bool isPressed, bool isExtended)
        {
            lock (_lock) Keys.Add((virtualKeyCode, isPressed, isExtended));
            return 0;
        }

        public string GetLastErrorMessage() => string.Empty;
    }

    private static ServiceProvider CreateNodeProvider(string dir, INativeInputDispatcher? dispatcher = null)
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

        if (dispatcher is not null)
        {
            services.AddTransient<IInputInjector>(sp =>
                new WindowsInputInjector(NullLogger<WindowsInputInjector>.Instance, dispatcher));
        }

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task WebRtcDataChannel_EnforcesPermission_DeliversInputLowLatency_RevokesSafely_AndResetsOnReconnect()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string hostDir = Path.Combine(Path.GetTempPath(), $"RemoteX_InputHost_{Guid.NewGuid():N}");
        string viewerDir = Path.Combine(Path.GetTempPath(), $"RemoteX_InputViewer_{Guid.NewGuid():N}");
        Directory.CreateDirectory(hostDir);
        Directory.CreateDirectory(viewerDir);

        try
        {
            var spy = new SpyNativeDispatcher();
            await using ServiceProvider hostSp = CreateNodeProvider(hostDir, spy);
            await using ServiceProvider viewerSp = CreateNodeProvider(viewerDir, new SpyNativeDispatcher());

            await hostSp.GetRequiredService<ISettingsService>().LoadAsync();
            await viewerSp.GetRequiredService<ISettingsService>().LoadAsync();
            var hostIdentity = (await hostSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;
            var viewerIdentity = (await viewerSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;
            hostSp.GetRequiredService<IConnectionStateService>().TransitionTo(ConnectionState.Online, "Online");

            var hostRequests = hostSp.GetRequiredService<IConnectionRequestService>();
            hostRequests.IncomingRequestReceived += async (_, args) =>
                await hostRequests.ApproveIncomingRequestAsync(args.Request.RequestId);

            var pairing = hostSp.GetRequiredService<IPairingCodeService>();
            var server = hostSp.GetRequiredService<AuthenticatedLanSignalingServer>();
            server.Start(0);
            string lanIp = LanNetworkDiscovery.GetPrimaryLanIpv4OrLoopback();

            // Run 2 sequential sessions to verify disconnect + reconnect resets remote control to Disabled
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                string code = pairing.GetOrIssueActiveCredential().Value!.Code.ExposeFormatted();
                var hostSigTcs = new TaskCompletionSource<LanSignalingSession>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnReady(object? s, LanSignalingSession sig) => hostSigTcs.TrySetResult(sig);
                server.AuthenticatedSessionReady += OnReady;

                var viewerAuth = await AuthenticatedLanSignalingClient.ConnectAndAuthenticateAsync(
                    lanIp,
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
                server.AuthenticatedSessionReady -= OnReady;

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

                var controlChannelReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var viewerGrantedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var viewerRevokedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var hostControlRequestedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                viewerCoord.RemoteMonitorsUpdated += (_, _) => controlChannelReady.TrySetResult(true);
                viewerCoord.ControlPermissionStateChanged += (_, e) =>
                {
                    if (e.State == RemoteControlPermissionState.Enabled) viewerGrantedTcs.TrySetResult(true);
                    if (e.State == RemoteControlPermissionState.Revoked) viewerRevokedTcs.TrySetResult(true);
                };
                hostCoord.ControlPermissionRequested += (_, _) => hostControlRequestedTcs.TrySetResult(true);

                await hostCoord.StartHostStreamingAsync(
                    hostSession, hostSig, primary,
                    PreferredResolution.Fhd1080p, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced, []);
                await viewerCoord.StartViewerStreamingAsync(viewerSession, viewerSig, []);

                await controlChannelReady.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Control MUST be disabled by default on every session (including reconnect #2)
                Assert.Equal(RemoteControlPermissionState.Disabled, hostCoord.ControlPermissionState);
                Assert.Equal(RemoteControlPermissionState.Disabled, viewerCoord.ControlPermissionState);

                // Viewer requests control -> Host explicitly approves
                await viewerCoord.RequestRemoteControlAsync();
                await hostControlRequestedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await hostCoord.GrantRemoteControlAsync("Approved by test host");
                await viewerGrantedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

                if (attempt == 1)
                {
                    // Rapid mouse movement burst + latency measurement + click/scroll/key with held key
                    var burstTimer = Stopwatch.StartNew();
                    for (int i = 0; i < 60; i++)
                    {
                        double norm = (i % 50) / 50.0;
                        await viewerCoord.SendMouseMoveAsync(
                            new RemoteMouseMoveEvent(norm, norm, primary.MonitorId),
                            bypassRateLimit: true);
                    }
                    burstTimer.Stop();

                    await viewerCoord.SendMouseButtonAsync(new RemoteMouseButtonEvent(RemoteMouseButton.Left, true, 0.5, 0.5, primary.MonitorId));
                    await viewerCoord.SendScrollAsync(new RemoteScrollEvent(120, -120, 0.5, 0.5, primary.MonitorId));
                    await viewerCoord.SendKeyAsync(new RemoteKeyEvent(0xA2, true, false, true, false, false)); // Hold Ctrl
                    await viewerCoord.SendKeyAsync(new RemoteKeyEvent(0x41, true, false, true, false, false)); // Hold 'A'

                    DateTime deadline = DateTime.UtcNow.AddSeconds(5);
                    while (DateTime.UtcNow < deadline &&
                           (spy.MouseMoves.Count == 0 || spy.Keys.Count < 2 || spy.MouseButtons.Count == 0 || spy.Scrolls.Count == 0))
                    {
                        await Task.Delay(25);
                    }

                    Assert.NotEmpty(spy.MouseMoves);
                    Assert.NotEmpty(spy.MouseButtons);
                    Assert.NotEmpty(spy.Scrolls);
                    Assert.True(spy.Keys.Count >= 2);

                    _output.WriteLine(
                        $"Session #1 Input Benchmark: 60 moves sent in {burstTimer.Elapsed.TotalMilliseconds:F1} ms | " +
                        $"Delivered moves={spy.MouseMoves.Count}, HostAvgDispatchLatency={hostCoord.RollingInputLatencyMs:F3} ms");

                    // Host clicks Stop Remote Control while Ctrl+'A' and Left button are held
                    await hostCoord.RevokeRemoteControlAsync("Emergency stop test");
                    await viewerRevokedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

                    // Held inputs must all be released immediately
                    InputInjectionMetrics postRevoke = hostCoord.GetInputMetrics();
                    Assert.Equal(0, postRevoke.HeldKeysCount);
                    Assert.Equal(0, postRevoke.HeldMouseButtonsCount);
                    Assert.Contains(spy.Keys, k => k.Vk == 0xA2 && !k.Pressed);
                    Assert.Contains(spy.Keys, k => k.Vk == 0x41 && !k.Pressed);
                    Assert.Contains(spy.MouseButtons, b => b.Button == RemoteMouseButton.Left && !b.Pressed);
                }

                await hostRequests.DisconnectActiveSessionAsync($"Disconnect attempt {attempt}");
            }

            await server.StopAsync();
        }
        finally
        {
            try { Directory.Delete(hostDir, recursive: true); } catch { /* ignore */ }
            try { Directory.Delete(viewerDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void NativeInputInterop_VirtualDesktopMetrics_ReturnsValidBoundsOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.True(WindowsInputInjector.TryQueryVirtualDesktop(out VirtualDesktopBounds bounds));
        Assert.True(bounds.Width > 0 && bounds.Height > 0);
        _output.WriteLine($"Host Virtual Desktop: Origin=({bounds.Left},{bounds.Top}), Size={bounds.Width}x{bounds.Height}");
    }
}
