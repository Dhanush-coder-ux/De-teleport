using System.Buffers;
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
using RemoteX.Transfer;
using RemoteX.WebRTC;
using RemoteX.WebRTC.Signaling;
using Xunit;
using Xunit.Abstractions;

namespace RemoteX.IntegrationTests;

[Collection("WebRtcLiveStreaming")]
public sealed class MultiMonitorIntegrationTests
{
    private readonly ITestOutputHelper _output;

    public MultiMonitorIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private sealed class DynamicMultiMonitorProvider : IMonitorProvider
    {
        private readonly Lock _sync = new();
        private readonly List<MonitorDescriptor> _monitors;

        public DynamicMultiMonitorProvider(IEnumerable<MonitorDescriptor> initial)
        {
            _monitors = initial.ToList();
        }

        public void AddMonitor(MonitorDescriptor monitor)
        {
            lock (_sync)
            {
                _monitors.Add(monitor);
            }
        }

        public Task<IReadOnlyList<MonitorDescriptor>> GetMonitorsAsync(CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                return Task.FromResult<IReadOnlyList<MonitorDescriptor>>(_monitors.ToArray());
            }
        }
    }

    private sealed class SyntheticFrame : ICapturedFrame
    {
        private byte[]? _buffer;
        private readonly int _length;

        public SyntheticFrame(int width, int height, byte r, byte g, byte b)
        {
            Width = width;
            Height = height;
            Stride = width * 4;
            _length = Stride * height;
            _buffer = ArrayPool<byte>.Shared.Rent(_length);
            for (int i = 0; i < _length; i += 4)
            {
                _buffer[i] = b;
                _buffer[i + 1] = g;
                _buffer[i + 2] = r;
                _buffer[i + 3] = 255;
            }
            CapturedAtUtc = DateTimeOffset.UtcNow;
        }

        public int Width { get; }
        public int Height { get; }
        public int Stride { get; }
        public FramePixelFormat PixelFormat => FramePixelFormat.Bgra32;
        public DateTimeOffset CapturedAtUtc { get; }

        public ReadOnlyMemory<byte> PlaneData
        {
            get
            {
                byte[]? buf = Volatile.Read(ref _buffer);
                ObjectDisposedException.ThrowIf(buf is null, this);
                return new ReadOnlyMemory<byte>(buf, 0, _length);
            }
        }

        public void Dispose()
        {
            byte[]? buf = Interlocked.Exchange(ref _buffer, null);
            if (buf is not null)
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }

    private sealed class SyntheticMonitorCaptureSession : IScreenCaptureSession
    {
        private CancellationTokenSource? _cts;
        private Task? _loopTask;

        public SyntheticMonitorCaptureSession(MonitorDescriptor monitor)
        {
            Monitor = monitor;
        }

        public MonitorDescriptor Monitor { get; }
        public bool IsRunning { get; private set; }
        public CaptureMetrics Metrics => new(30, 0, 0, TimeSpan.FromMilliseconds(1));

        public event EventHandler<ICapturedFrame>? FrameArrived;

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            IsRunning = true;
            _cts = new CancellationTokenSource();
            CancellationToken ct = _cts.Token;
            bool isSecondary = !Monitor.IsPrimary;

            _loopTask = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && IsRunning)
                {
                    var frame = new SyntheticFrame(
                        Monitor.Width,
                        Monitor.Height,
                        r: isSecondary ? (byte)32 : (byte)200,
                        g: isSecondary ? (byte)180 : (byte)90,
                        b: isSecondary ? (byte)220 : (byte)40);
                    FrameArrived?.Invoke(this, frame);
                    try { await Task.Delay(33, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }, CancellationToken.None);

            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            IsRunning = false;
            if (_cts is not null)
            {
                _cts.Cancel();
                if (_loopTask is not null)
                {
                    try { await _loopTask.ConfigureAwait(false); } catch { /* ignore */ }
                }
                _cts.Dispose();
                _cts = null;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync().ConfigureAwait(false);
        }
    }

    private sealed class SyntheticMultiMonitorCaptureService : IScreenCaptureService
    {
        private readonly IMonitorProvider _monitorProvider;
        public int CreateSessionCount;

        public SyntheticMultiMonitorCaptureService(IMonitorProvider monitorProvider)
        {
            _monitorProvider = monitorProvider;
        }

        public string AdapterName => "SyntheticMultiMonitorCapture";
        public bool IsSupportedOnCurrentPlatform => true;

        public async Task<IScreenCaptureSession> CreateSessionAsync(CaptureSessionOptions options, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<MonitorDescriptor> monitors = await _monitorProvider.GetMonitorsAsync(cancellationToken).ConfigureAwait(false);
            MonitorDescriptor monitor = monitors.FirstOrDefault(m =>
                string.Equals(m.MonitorId, options.MonitorId, StringComparison.OrdinalIgnoreCase)) ?? monitors[0];
            Interlocked.Increment(ref CreateSessionCount);
            return new SyntheticMonitorCaptureSession(monitor);
        }
    }

    private sealed class RecordingInputDispatcher : INativeInputDispatcher
    {
        public readonly List<HostPixelPoint> Moves = [];
        private readonly Lock _lock = new();

        public bool TryGetVirtualDesktop(out VirtualDesktopBounds bounds)
        {
            bounds = new VirtualDesktopBounds(0, 0, 3200, 1080);
            return true;
        }

        public int InjectMouseMove(VirtualDesktopBounds desktop, HostPixelPoint target)
        {
            lock (_lock)
            {
                Moves.Add(target);
            }
            return 0;
        }

        public int InjectMouseButton(RemoteMouseButton button, bool isPressed, VirtualDesktopBounds desktop, HostPixelPoint target) => 0;
        public int InjectScroll(int deltaX, int deltaY) => 0;
        public int InjectKey(ushort virtualKeyCode, ushort scanCode, bool isPressed, bool isExtended) => 0;
        public string GetLastErrorMessage() => string.Empty;
    }

    private static ServiceProvider CreateNodeProvider(
        string dir,
        IMonitorProvider? customMonitorProvider = null,
        IScreenCaptureService? customCaptureService = null,
        INativeInputDispatcher? customDispatcher = null)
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

        if (customMonitorProvider is not null)
        {
            services.AddSingleton(customMonitorProvider);
        }
        else
        {
            services.AddSingleton<IMonitorProvider>(new DynamicMultiMonitorProvider([new("LOCAL", "Local", 1280, 720, 0, 0, true)]));
        }

        if (customCaptureService is not null)
        {
            services.AddSingleton(customCaptureService);
        }
        else
        {
            services.AddSingleton<IScreenCaptureService>(sp =>
                new SyntheticMultiMonitorCaptureService(sp.GetRequiredService<IMonitorProvider>()));
        }

        if (customDispatcher is not null)
        {
            services.AddSingleton<IInputInjector>(sp =>
                new WindowsInputInjector(NullLogger<WindowsInputInjector>.Instance, customDispatcher));
        }

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task WebRtcMultiMonitor_SwitchesDisplaysDynamically_ReconfiguresResolution_MapsInput_AndSyncsHotplug()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string root = Path.Combine(Path.GetTempPath(), $"RemoteX_MultiMon_{Guid.NewGuid():N}");
        string hostDir = Path.Combine(root, "host");
        string viewerDir = Path.Combine(root, "viewer");
        Directory.CreateDirectory(hostDir);
        Directory.CreateDirectory(viewerDir);

        var mon1 = new MonitorDescriptor(@"\\.\DISPLAY1", "Primary 1080p", 1920, 1080, 0, 0, true, 1.0);
        var mon2 = new MonitorDescriptor(@"\\.\DISPLAY2", "Secondary 720p", 1280, 720, 1920, 0, false, 1.0);
        var hostMonitors = new DynamicMultiMonitorProvider([mon1, mon2]);
        var hostCapture = new SyntheticMultiMonitorCaptureService(hostMonitors);
        var inputDispatcher = new RecordingInputDispatcher();

        await using ServiceProvider hostSp = CreateNodeProvider(hostDir, hostMonitors, hostCapture, inputDispatcher);
        await using ServiceProvider viewerSp = CreateNodeProvider(viewerDir);

        try
        {
            await hostSp.GetRequiredService<ISettingsService>().LoadAsync();
            await viewerSp.GetRequiredService<ISettingsService>().LoadAsync();
            var hostId = (await hostSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;
            var viewerId = (await viewerSp.GetRequiredService<IDeviceIdentityService>().GetOrCreateIdentityAsync()).Value!;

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
                viewerId.DeviceId.Value,
                viewerId.DeviceAlias,
                hostId.DeviceId.Value,
                code,
                NullLoggerFactory.Instance,
                expectedServerFingerprint: server.CertificateFingerprintSha256);

            Assert.True(viewerAuth.IsSuccess);
            await using LanSignalingSession hostSig = await hostSigTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using LanSignalingSession viewerSig = viewerAuth.Value.Session;

            ConnectionSession hostSession = hostRequests.ActiveSession!;
            var viewerSession = new ConnectionSession(
                hostSession.SessionId, hostSession.SessionId,
                viewerId.DeviceId, hostId.DeviceId, ConnectionDirection.Outgoing,
                new ConnectionApproval(hostSession.SessionId, hostId.DeviceId, DateTimeOffset.UtcNow),
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1));

            await using StreamingSessionCoordinator hostCoord = hostSp.GetRequiredService<StreamingSessionCoordinator>();
            await using StreamingSessionCoordinator viewerCoord = viewerSp.GetRequiredService<StreamingSessionCoordinator>();

            var initial1080pTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var switched720pTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var initialSyncTcs = new TaskCompletionSource<(IReadOnlyList<MonitorDescriptor>, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var switchedSyncTcs = new TaskCompletionSource<(IReadOnlyList<MonitorDescriptor>, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hotplugSyncTcs = new TaskCompletionSource<(IReadOnlyList<MonitorDescriptor>, string)>(TaskCreationOptions.RunContinuationsAsynchronously);

            int expectSwitchedFrame = 0;
            viewerCoord.RemoteFrameDecoded += (_, frame) =>
            {
                if (frame.Width == 1920 && frame.Height == 1080)
                {
                    initial1080pTcs.TrySetResult(true);
                }
                if (Volatile.Read(ref expectSwitchedFrame) == 1 && frame.Width == 1280 && frame.Height == 720)
                {
                    switched720pTcs.TrySetResult(true);
                }
            };
            viewerCoord.RemoteMonitorsUpdated += (_, update) =>
            {
                if (update.Monitors.Count == 2 && update.ActiveMonitorId == mon1.MonitorId)
                {
                    initialSyncTcs.TrySetResult(update);
                }
                else if (update.Monitors.Count == 2 && update.ActiveMonitorId == mon2.MonitorId)
                {
                    switchedSyncTcs.TrySetResult(update);
                }
                else if (update.Monitors.Count == 3)
                {
                    hotplugSyncTcs.TrySetResult(update);
                }
            };

            await hostCoord.StartHostStreamingAsync(
                hostSession, hostSig, mon1,
                PreferredResolution.Fhd1080p, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced, []);
            await viewerCoord.StartViewerStreamingAsync(viewerSession, viewerSig, []);

            (IReadOnlyList<MonitorDescriptor> initMons, string initActive) = await initialSyncTcs.Task.WaitAsync(TimeSpan.FromSeconds(6));
            await initial1080pTcs.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(2, initMons.Count);
            Assert.Equal(mon1.MonitorId, initActive);
            Assert.Equal(1, Volatile.Read(ref hostCapture.CreateSessionCount));

            // 1. Idempotency: re-selecting already active DISPLAY1 must NOT tear down capture/encoder
            await hostCoord.SwitchHostMonitorAsync(mon1);
            await viewerCoord.SendSelectMonitorAsync(mon1.MonitorId);
            await Task.Delay(120);
            Assert.Equal(1, Volatile.Read(ref hostCapture.CreateSessionCount));

            // 2. Dynamic switch from 1920x1080 Primary -> 1280x720 Secondary initiated from Viewer
            Volatile.Write(ref expectSwitchedFrame, 1);
            await viewerCoord.SendSelectMonitorAsync(mon2.MonitorId);

            (IReadOnlyList<MonitorDescriptor> swMons, string swActive) = await switchedSyncTcs.Task.WaitAsync(TimeSpan.FromSeconds(6));
            await switched720pTcs.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(mon2.MonitorId, swActive);
            Assert.Equal(2, swMons.Count);
            Assert.Equal(2, Volatile.Read(ref hostCapture.CreateSessionCount));

            // 3. Input coordinates sent onto DISPLAY2 must map to DISPLAY2's pixel origin (Left=1920 => center=2560,360)
            var controlGrantedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            viewerCoord.ControlPermissionStateChanged += (_, args) =>
            {
                if (args.State == RemoteControlPermissionState.Enabled)
                {
                    controlGrantedTcs.TrySetResult(true);
                }
            };
            await hostCoord.GrantRemoteControlAsync("Verify multi-monitor input mapping");
            await controlGrantedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await viewerCoord.SendMouseMoveAsync(new RemoteMouseMoveEvent(0.5, 0.5, mon2.MonitorId), bypassRateLimit: true);
            await Task.Delay(200);
            Assert.NotEmpty(inputDispatcher.Moves);
            HostPixelPoint lastMove = inputDispatcher.Moves[^1];
            Assert.InRange(lastMove.X, 2558, 2562);
            Assert.InRange(lastMove.Y, 358, 362);

            // 4. Hot-plug 3rd display + Viewer RequestMonitorSync updates layout dynamically
            var mon3 = new MonitorDescriptor(@"\\.\DISPLAY3", "Hotplug 1080p", 1920, 1080, 3200, 0, false, 1.0);
            hostMonitors.AddMonitor(mon3);
            await viewerCoord.SendRequestMonitorSyncAsync();
            (IReadOnlyList<MonitorDescriptor> hpMons, _) = await hotplugSyncTcs.Task.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.Equal(3, hpMons.Count);

            _output.WriteLine(
                $"Multi-Monitor Verified: Switched 1920x1080 -> 1280x720 (SessionsCreated={hostCapture.CreateSessionCount}), " +
                $"Mon2Mouse=({lastMove.X},{lastMove.Y}), HotplugDisplays={hpMons.Count}");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
