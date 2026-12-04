using System.Diagnostics;
using System.Security.Cryptography;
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
public sealed class FileTransferIntegrationTests
{
    private readonly ITestOutputHelper _output;

    public FileTransferIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private sealed class BenchInputDispatcher : INativeInputDispatcher
    {
        public int MouseMoves;
        public bool TryGetVirtualDesktop(out VirtualDesktopBounds bounds)
        {
            bounds = new VirtualDesktopBounds(0, 0, 1920, 1080);
            return true;
        }
        public int InjectMouseMove(VirtualDesktopBounds d, HostPixelPoint p)
        {
            Interlocked.Increment(ref MouseMoves);
            return 0;
        }
        public int InjectMouseButton(RemoteMouseButton b, bool p, VirtualDesktopBounds d, HostPixelPoint t) => 0;
        public int InjectScroll(int dx, int dy) => 0;
        public int InjectKey(ushort vk, ushort sc, bool p, bool ext) => 0;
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

    [Fact]
    public async Task WebRtcFileChannel_LargeBidirectionalTransfer_SupportsPauseResume_AndVerifiesSha256()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string root = Path.Combine(Path.GetTempPath(), $"RemoteX_FtInt_{Guid.NewGuid():N}");
        string hostDir = Path.Combine(root, "host");
        string viewerDir = Path.Combine(root, "viewer");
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

            var controlReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            viewerCoord.RemoteMonitorsUpdated += (_, _) => controlReady.TrySetResult(true);

            await hostCoord.StartHostStreamingAsync(
                hostSession, hostSig, primary,
                PreferredResolution.Hd720p, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced, [],
                maxFileTransferBytes: 64L * 1024 * 1024, fileTransferStagingRoot: hostDir);
            await viewerCoord.StartViewerStreamingAsync(
                viewerSession, viewerSig, [],
                maxFileTransferBytes: 64L * 1024 * 1024, fileTransferStagingRoot: viewerDir);

            await controlReady.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // 1. Host -> Viewer 2 MB transfer with mid-stream pause + resume (64+ chunks, multiple checkpoints)
            string src1 = Path.Combine(hostDir, "large_2mb.bin");
            string dst1 = Path.Combine(viewerDir, "downloads", "large_2mb.bin");
            byte[] bytes1 = RandomNumberGenerator.GetBytes(2 * 1024 * 1024 + 513);
            await File.WriteAllBytesAsync(src1, bytes1);
            string hash1 = Convert.ToHexString(SHA256.HashData(bytes1));

            var offer1Tcs = new TaskCompletionSource<IncomingFileOfferEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            var progressPastCheckpoint = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var done1Tcs = new TaskCompletionSource<FileTransferProgress>(TaskCreationOptions.RunContinuationsAsynchronously);

            viewerCoord.IncomingFileOfferReceived += (_, o) => offer1Tcs.TrySetResult(o);
            viewerCoord.FileTransferProgressChanged += (_, p) =>
            {
                if (p.State == FileTransferState.Transferring && p.BytesTransferred >= 512 * 1024)
                {
                    progressPastCheckpoint.TrySetResult(true);
                }
                if (p.State == FileTransferState.Completed)
                {
                    done1Tcs.TrySetResult(p);
                }
            };

            long t0 = Stopwatch.GetTimestamp();
            Guid tid1 = await hostCoord.OfferFileAsync(src1);
            IncomingFileOfferEventArgs offer1 = await offer1Tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("large_2mb.bin", offer1.SanitizedFileName);

            await viewerCoord.AcceptFileTransferAsync(tid1, dst1, overwrite: true);
            await progressPastCheckpoint.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await viewerCoord.PauseFileTransferAsync(tid1);
            await Task.Delay(100);
            await viewerCoord.ResumeFileTransferAsync(tid1);

            FileTransferProgress done1 = await done1Tcs.Task.WaitAsync(TimeSpan.FromSeconds(25));
            double sec1 = Stopwatch.GetElapsedTime(t0, Stopwatch.GetTimestamp()).TotalSeconds;
            Assert.Equal(bytes1.Length, done1.BytesTransferred);
            Assert.Equal(hash1, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(dst1))));
            _output.WriteLine($"Host->Viewer 2 MB w/ Pause+Resume completed in {sec1:F2}s ({bytes1.Length / (1024.0 * 1024.0 * sec1):F2} MB/s)");

            // 2. Viewer -> Host 1 MB bidirectional transfer
            string src2 = Path.Combine(viewerDir, "viewer_1mb.bin");
            string dst2 = Path.Combine(hostDir, "received", "viewer_1mb.bin");
            byte[] bytes2 = RandomNumberGenerator.GetBytes(1 * 1024 * 1024 + 99);
            await File.WriteAllBytesAsync(src2, bytes2);
            string hash2 = Convert.ToHexString(SHA256.HashData(bytes2));

            var offer2Tcs = new TaskCompletionSource<IncomingFileOfferEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            var done2Tcs = new TaskCompletionSource<FileTransferProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
            hostCoord.IncomingFileOfferReceived += (_, o) => offer2Tcs.TrySetResult(o);
            hostCoord.FileTransferProgressChanged += (_, p) =>
            {
                if (p.TransferId != tid1 && p.State == FileTransferState.Completed)
                {
                    done2Tcs.TrySetResult(p);
                }
            };

            Guid tid2 = await viewerCoord.OfferFileAsync(src2);
            IncomingFileOfferEventArgs offer2 = await offer2Tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("viewer_1mb.bin", offer2.SanitizedFileName);
            await hostCoord.AcceptFileTransferAsync(tid2, dst2, overwrite: true);

            FileTransferProgress done2 = await done2Tcs.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(bytes2.Length, done2.BytesTransferred);
            Assert.Equal(hash2, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(dst2))));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WebRtcFileChannel_LargeTransferUnderActiveVideoAndInput_PreservesM4Performance()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string root = Path.Combine(Path.GetTempPath(), $"RemoteX_FtM4Perf_{Guid.NewGuid():N}");
        string hostDir = Path.Combine(root, "host");
        string viewerDir = Path.Combine(root, "viewer");
        Directory.CreateDirectory(hostDir);
        Directory.CreateDirectory(viewerDir);

        try
        {
            var spy = new BenchInputDispatcher();
            await using ServiceProvider hostSp = CreateNodeProvider(hostDir, spy);
            await using ServiceProvider viewerSp = CreateNodeProvider(viewerDir, new BenchInputDispatcher());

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

            int decodedFrames = 0;
            var firstVideo = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var controlReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            viewerCoord.RemoteMonitorsUpdated += (_, _) => controlReady.TrySetResult(true);
            viewerCoord.RemoteFrameDecoded += (_, _) =>
            {
                Interlocked.Increment(ref decodedFrames);
                firstVideo.TrySetResult(true);
            };

            await hostCoord.StartHostStreamingAsync(
                hostSession, hostSig, primary,
                PreferredResolution.Hd720p, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced, [],
                maxFileTransferBytes: 64L * 1024 * 1024, fileTransferStagingRoot: hostDir);
            await viewerCoord.StartViewerStreamingAsync(
                viewerSession, viewerSig, [],
                maxFileTransferBytes: 64L * 1024 * 1024, fileTransferStagingRoot: viewerDir);

            await firstVideo.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await controlReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await hostCoord.GrantRemoteControlAsync("Concurrent M4+M5 test");

            string src = Path.Combine(hostDir, "concurrent_3mb.bin");
            string dst = Path.Combine(viewerDir, "concurrent_3mb.bin");
            byte[] fileData = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
            await File.WriteAllBytesAsync(src, fileData);
            string expectedSha = Convert.ToHexString(SHA256.HashData(fileData));

            var offerTcs = new TaskCompletionSource<IncomingFileOfferEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fileDoneTcs = new TaskCompletionSource<FileTransferProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
            viewerCoord.IncomingFileOfferReceived += (_, o) => offerTcs.TrySetResult(o);
            viewerCoord.FileTransferProgressChanged += (_, p) =>
            {
                if (p.State == FileTransferState.Completed)
                {
                    fileDoneTcs.TrySetResult(p);
                }
            };

            int videoStart = Volatile.Read(ref decodedFrames);
            long tStart = Stopwatch.GetTimestamp();

            Guid tid = await hostCoord.OfferFileAsync(src);
            await offerTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await viewerCoord.AcceptFileTransferAsync(tid, dst, overwrite: true);

            // Pump remote mouse moves while 3 MB transfers concurrently with live 720p30 H.264 video
            int movesSent = 0;
            while (!fileDoneTcs.Task.IsCompleted)
            {
                await viewerCoord.SendMouseMoveAsync(
                    new RemoteMouseMoveEvent(0.2 + ((movesSent % 10) * 0.05), 0.5, primary.MonitorId),
                    bypassRateLimit: true);
                movesSent++;
                await Task.Delay(80);
                if (Stopwatch.GetElapsedTime(tStart, Stopwatch.GetTimestamp()).TotalSeconds > 25)
                {
                    break;
                }
            }

            FileTransferProgress done = await fileDoneTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            double elapsed = Stopwatch.GetElapsedTime(tStart, Stopwatch.GetTimestamp()).TotalSeconds;
            double videoFpsDuringTransfer = (Volatile.Read(ref decodedFrames) - videoStart) / elapsed;

            _output.WriteLine(
                $"Concurrent 3 MB File + Video + Mouse: Elapsed={elapsed:F2}s, FileSpeed={fileData.Length / (1024.0 * 1024.0 * elapsed):F2} MB/s, " +
                $"VideoFPS={videoFpsDuringTransfer:F1}, MouseInjected={spy.MouseMoves}/{movesSent}");

            Assert.Equal(expectedSha, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(dst))));
            Assert.True(videoFpsDuringTransfer >= 18.0, $"Expected video FPS >= 18 during file transfer, got {videoFpsDuringTransfer:F1}");
            Assert.True(spy.MouseMoves >= Math.Max(5, movesSent / 2), $"Mouse input degraded during file transfer ({spy.MouseMoves}/{movesSent})");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
