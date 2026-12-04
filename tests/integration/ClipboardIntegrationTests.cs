using System.Security.Cryptography;
using System.Text;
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
using RemoteX.Transfer.Clipboard;
using RemoteX.WebRTC;
using RemoteX.WebRTC.Signaling;
using Xunit;

namespace RemoteX.IntegrationTests;

[Collection("WebRtcLiveStreaming")]
public sealed class ClipboardIntegrationTests
{
    private sealed class IsolatedClipboardMonitor : IClipboardMonitor
    {
        private uint _seq = 10;
        public string AdapterName => "IsolatedTestMonitor";
        public bool IsSupportedOnCurrentPlatform => true;
        public bool IsMonitoring { get; private set; }
        public string LatestText { get; private set; } = string.Empty;
        public List<string> AppliedTexts { get; } = [];
        public TaskCompletionSource<string>? NextAppliedTcs { get; set; }

        public event EventHandler<ClipboardTextCapturedEventArgs>? LocalClipboardTextChanged;

        public Task StartMonitoringAsync(int maxTextBytes, CancellationToken cancellationToken = default)
        {
            IsMonitoring = true;
            return Task.CompletedTask;
        }

        public Task StopMonitoringAsync(CancellationToken cancellationToken = default)
        {
            IsMonitoring = false;
            return Task.CompletedTask;
        }

        public Task<bool> TrySetClipboardTextAsync(string text, CancellationToken cancellationToken = default)
        {
            LatestText = text;
            AppliedTexts.Add(text);
            NextAppliedTcs?.TrySetResult(text);
            // Simulate Win32 WM_CLIPBOARDUPDATE echo after programmatic write
            if (IsMonitoring)
            {
                SimulateUserCopy(text);
            }
            return Task.FromResult(true);
        }

        public uint GetSequenceNumber() => _seq;

        public void SimulateUserCopy(string text)
        {
            if (!IsMonitoring)
            {
                return;
            }

            _seq++;
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            string hash = Convert.ToHexString(SHA256.HashData(utf8));
            LocalClipboardTextChanged?.Invoke(
                this,
                new ClipboardTextCapturedEventArgs(text, hash, _seq, DateTimeOffset.UtcNow));
        }

        public ValueTask DisposeAsync()
        {
            IsMonitoring = false;
            return ValueTask.CompletedTask;
        }
    }

    private static ServiceProvider CreateNodeProvider(string dir, IClipboardMonitor monitor)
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

        services.AddSingleton<IClipboardMonitor>(monitor);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task NativeWindowsClipboardMonitor_StartsListener_WritesText_IncrementsSequence_AndStopsCleanly()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using var monitor = new WindowsClipboardMonitor(NullLogger<WindowsClipboardMonitor>.Instance);
        Assert.True(monitor.IsSupportedOnCurrentPlatform);

        await monitor.StartMonitoringAsync(256 * 1024);
        Assert.True(monitor.IsMonitoring);

        uint beforeSeq = monitor.GetSequenceNumber();
        bool wrote = await monitor.TrySetClipboardTextAsync($"RemoteX_NativeClipboardCheck_{Guid.NewGuid():N}");
        Assert.True(wrote);
        uint afterSeq = monitor.GetSequenceNumber();
        Assert.True(afterSeq != beforeSeq, $"Expected sequence number change ({beforeSeq} -> {afterSeq}).");

        await monitor.StopMonitoringAsync();
        Assert.False(monitor.IsMonitoring);
    }

    [Fact]
    public async Task WebRtcDataChannel_ClipboardSync_IsDisabledByDefault_Bidirectional_LoopFree_AndStopsOnRevokeAndDisconnect()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string hostDir = Path.Combine(Path.GetTempPath(), $"RemoteX_ClipHost_{Guid.NewGuid():N}");
        string viewerDir = Path.Combine(Path.GetTempPath(), $"RemoteX_ClipViewer_{Guid.NewGuid():N}");
        Directory.CreateDirectory(hostDir);
        Directory.CreateDirectory(viewerDir);

        try
        {
            var hostMonitor = new IsolatedClipboardMonitor();
            var viewerMonitor = new IsolatedClipboardMonitor();
            await using ServiceProvider hostSp = CreateNodeProvider(hostDir, hostMonitor);
            await using ServiceProvider viewerSp = CreateNodeProvider(viewerDir, viewerMonitor);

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

                var controlOpenTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var hostRequestedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var viewerEnabledTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var viewerRevokedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                viewerCoord.RemoteMonitorsUpdated += (_, _) => controlOpenTcs.TrySetResult(true);
                hostCoord.ClipboardPermissionRequested += (_, _) => hostRequestedTcs.TrySetResult(true);
                viewerCoord.ClipboardPermissionStateChanged += (_, e) =>
                {
                    if (e.State == ClipboardSyncState.Enabled) viewerEnabledTcs.TrySetResult(true);
                    if (e.State == ClipboardSyncState.Revoked) viewerRevokedTcs.TrySetResult(true);
                };

                await hostCoord.StartHostStreamingAsync(
                    hostSession, hostSig, primary,
                    PreferredResolution.Hd720p, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced, [],
                    maxClipboardTextBytes: 128 * 1024);
                await viewerCoord.StartViewerStreamingAsync(viewerSession, viewerSig, [], maxClipboardTextBytes: 128 * 1024);
                await controlOpenTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Every new session / reconnect MUST initialize ClipboardPermissionState to Disabled
                Assert.Equal(ClipboardSyncState.Disabled, hostCoord.ClipboardPermissionState);
                Assert.Equal(ClipboardSyncState.Disabled, viewerCoord.ClipboardPermissionState);
                Assert.False(hostMonitor.IsMonitoring);
                Assert.False(viewerMonitor.IsMonitoring);

                if (attempt == 1)
                {
                    // Viewer requests -> Host explicitly approves
                    await viewerCoord.RequestClipboardSyncAsync();
                    await hostRequestedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await hostCoord.GrantClipboardSyncAsync("Host approved session clipboard");
                    await viewerEnabledTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

                    // Host -> Viewer sync (plus simulated Win32 echo on viewer must NOT loop back!)
                    var viewerGotHostText = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    viewerMonitor.NextAppliedTcs = viewerGotHostText;
                    hostMonitor.SimulateUserCopy("Host-to-Viewer Hello!");

                    string receivedOnViewer = await viewerGotHostText.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Equal("Host-to-Viewer Hello!", receivedOnViewer);
                    await Task.Delay(150);
                    Assert.Empty(hostMonitor.AppliedTexts); // Loop guard blocked echo!

                    // Viewer -> Host large multi-chunk UTF-8 text (64 KB)
                    string largeViewerText = string.Concat(Enumerable.Repeat("M5_Chunked_Clipboard_✓_0123456789\n", 1800));
                    var hostGotLargeText = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    hostMonitor.NextAppliedTcs = hostGotLargeText;
                    viewerMonitor.SimulateUserCopy(largeViewerText);

                    string receivedOnHost = await hostGotLargeText.Task.WaitAsync(TimeSpan.FromSeconds(8));
                    Assert.Equal(largeViewerText, receivedOnHost);

                    // Host revokes immediately -> Viewer transitions to Revoked & stops listening
                    await hostCoord.RevokeClipboardSyncAsync("Host stopped clipboard sync");
                    await viewerRevokedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.False(hostMonitor.IsMonitoring);
                    Assert.False(viewerMonitor.IsMonitoring);

                    // Post-revoke changes do nothing
                    hostMonitor.SimulateUserCopy("Should not send");
                    Assert.Single(viewerMonitor.AppliedTexts);
                }

                await hostRequests.DisconnectActiveSessionAsync("Session cycle complete");
            }
        }
        finally
        {
            Directory.Delete(hostDir, recursive: true);
            Directory.Delete(viewerDir, recursive: true);
        }
    }
}
