using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteX.Application.Development;
using RemoteX.Application.Services;
using RemoteX.Contracts.Engines;
using RemoteX.Contracts.Storage;
using RemoteX.Core.Security;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using RemoteX.Domain.ValueObjects;
using RemoteX.Input.Protocol;
using RemoteX.Input.Windows;
using RemoteX.Transfer.Audio;
using RemoteX.Transfer.Clipboard;
using RemoteX.Transfer.Files;
using Xunit;

namespace RemoteX.SecurityTests;

public sealed class SecurityGuaranteesTests
{
    private sealed class SpyLogger<T> : ILogger<T>
    {
        public List<string> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add(formatter(state, exception));
    }

    private sealed class StubSettingsStore : ISettingsStore
    {
        private AppSettings? _settings = AppSettings.CreateDefaults();
        public Task<AppSettings?> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(_settings);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            _settings = settings;
            return Task.CompletedTask;
        }
    }

    private sealed class StubIdentityStore : IDeviceIdentityStore
    {
        private DeviceIdentity? _id;
        public Task<DeviceIdentity?> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(_id);
        public Task SaveAsync(DeviceIdentity identity, CancellationToken cancellationToken = default)
        {
            _id = identity;
            return Task.CompletedTask;
        }
    }

    private sealed class StubHistoryStore : IRecentSessionStore
    {
        public Task<IReadOnlyList<RecentSessionRecord>> LoadAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RecentSessionRecord>>([]);
        public Task SaveAsync(IReadOnlyList<RecentSessionRecord> records, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    [Fact]
    public void PairingCode_ToString_AlwaysRedactsSecret()
    {
        PairingCode code = PairingCode.GenerateRandom();
        string formatted = code.ExposeFormatted();
        string compact = code.ExposeCompact();

        Assert.Equal(SecretRedactor.RedactedPlaceholder, code.ToString());
        Assert.DoesNotContain(formatted, $"{code}", StringComparison.Ordinal);
        Assert.DoesNotContain(compact, $"{code}", StringComparison.Ordinal);
    }

    [Fact]
    public async Task PairingAndConnectionWorkflow_NeverLogsPairingSecret()
    {
        var pairingLogger = new SpyLogger<PairingCodeService>();
        var requestLogger = new SpyLogger<ConnectionRequestService>();

        var settings = new SettingsService(new StubSettingsStore(), NullLogger<SettingsService>.Instance);
        await settings.LoadAsync();

        var identity = new DeviceIdentityService(new StubIdentityStore(), TimeProvider.System, NullLogger<DeviceIdentityService>.Instance);
        await identity.GetOrCreateIdentityAsync();

        var pairing = new PairingCodeService(settings, TimeProvider.System, pairingLogger);
        var state = new ConnectionStateService(TimeProvider.System, NullLogger<ConnectionStateService>.Instance);
        state.TransitionTo(ConnectionState.Online, "Ready");

        var requests = new ConnectionRequestService(
            identity,
            pairing,
            state,
            settings,
            new RecentSessionService(new StubHistoryStore(), settings, NullLogger<RecentSessionService>.Instance),
            new MockConnectionService(NullLogger<MockConnectionService>.Instance) { SimulatedHandshakeDelay = TimeSpan.Zero },
            TimeProvider.System,
            requestLogger);

        var issued = pairing.GetOrIssueActiveCredential().Value!;
        string formattedSecret = issued.Code.ExposeFormatted();
        string compactSecret = issued.Code.ExposeCompact();

        var incoming = await requests.ReceiveIncomingRequestAsync("482-910-374", formattedSecret);
        Assert.True(incoming.IsSuccess);
        await requests.ApproveIncomingRequestAsync(incoming.Value!.RequestId);

        // Attempt reuse and mismatch
        pairing.VerifyAndConsume(formattedSecret);
        pairing.RotateCredential();

        IEnumerable<string> allLogs = pairingLogger.Entries.Concat(requestLogger.Entries);
        foreach (string entry in allLogs)
        {
            Assert.DoesNotContain(formattedSecret, entry, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(compactSecret, entry, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void AppSettings_Sanitize_EnforcesExplicitApprovalInMilestone1()
    {
        var unsafeAttempt = new AppSettings
        {
            RequireExplicitApproval = false,
            PairingCodeExpirationMinutes = 0,
            RequestExpirationSeconds = 1
        };

        var sanitized = unsafeAttempt.Sanitize();
        Assert.True(sanitized.RequireExplicitApproval);
        Assert.InRange(sanitized.PairingCodeExpirationMinutes, 1, 60);
        Assert.InRange(sanitized.RequestExpirationSeconds, 15, 120);
    }

    [Fact]
    public void DeviceId_GenerateRandom_IsNonDeterministicAcrossCalls()
    {
        var generated = Enumerable.Range(0, 20).Select(_ => DeviceId.GenerateRandom().Value).ToHashSet();
        Assert.True(generated.Count > 15);
    }

    [Fact]
    public async Task RemoteInput_IsDisabledByDefault_RequiresExplicitGrant_AndAuditsRevocation()
    {
        var auditLogger = new SpyLogger<WindowsInputInjector>();
        await using var injector = new WindowsInputInjector(auditLogger, new NoOpDispatcher());
        Guid approvedSession = Guid.NewGuid();
        Guid wrongSession = Guid.NewGuid();

        Assert.False(injector.IsSessionAuthorized(approvedSession));

        // 1. Input rejected while disabled by default
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            injector.InjectKeyAsync(approvedSession, new RemoteKeyEvent(0x41, true, false, false, false, false)).AsTask());

        // 2. Grant logs audit entry; different session ID still rejected
        injector.AuthorizeSession(approvedSession, "Host explicit allow");
        Assert.True(injector.IsSessionAuthorized(approvedSession));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            injector.InjectKeyAsync(wrongSession, new RemoteKeyEvent(0x41, true, false, false, false, false)).AsTask());

        // 3. Protocol validates session binding & prevents unauthorized replay
        byte[] forged = RemoteInputProtocol.EncodeKey(wrongSession, 1, new RemoteKeyEvent(0x41, true, false, false, false, false));
        Assert.True(RemoteInputProtocol.TryDecode(forged, out var decodedForged, out _));
        var validator = new RemoteInputSessionValidator(approvedSession);
        Assert.Equal(InputRejectionReason.WrongSession, validator.Validate(decodedForged!));

        // 4. Revocation logs audit entry and immediately blocks subsequent input
        injector.RevokeSession(approvedSession, "Host clicked Stop Remote Control");
        Assert.False(injector.IsSessionAuthorized(approvedSession));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            injector.InjectMouseButtonAsync(approvedSession, new RemoteMouseButtonEvent(RemoteMouseButton.Left, true, 0.5, 0.5)).AsTask());

        Assert.Contains(auditLogger.Entries, e => e.Contains("ENABLED", StringComparison.Ordinal));
        Assert.Contains(auditLogger.Entries, e => e.Contains("REVOKED", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClipboardSync_NeverLogsClipboardContent_RequiresPerSessionAuth_AndIgnoresSettingsAutoEnable()
    {
        var secretText = "SUPER_SECRET_PASSWORD_TOKEN_987654321";
        var hostLogger = new SpyLogger<ClipboardSyncCoordinator>();
        var viewerLogger = new SpyLogger<ClipboardSyncCoordinator>();
        var hostMon = new StubClipboardMonitor();
        var viewerMon = new StubClipboardMonitor();

        await using var hostCoord = new ClipboardSyncCoordinator(hostMon, hostLogger);
        await using var viewerCoord = new ClipboardSyncCoordinator(viewerMon, viewerLogger);

        // Even when settings allow clipboard & audio policy flags, new session MUST start Disabled
        var settings = (new AppSettings
        {
            AllowClipboardSync = true,
            AllowRemoteAudioSharing = true,
            MaxClipboardTextKb = 64
        }).Sanitize();

        Guid sessionId = Guid.NewGuid();
        Guid wrongSessionId = Guid.NewGuid();
        var sentPackets = new List<byte[]>();

        hostCoord.BindSession(sessionId, true, settings.MaxClipboardTextKb * 1024, (p, _) =>
        {
            sentPackets.Add(p.ToArray());
            return ValueTask.CompletedTask;
        });
        viewerCoord.BindSession(sessionId, false, settings.MaxClipboardTextKb * 1024, (_, _) => ValueTask.CompletedTask);

        Assert.Equal(ClipboardSyncState.Disabled, hostCoord.PermissionState);
        Assert.False(hostCoord.IsSessionAuthorized(sessionId));
        Assert.False(viewerCoord.IsSessionAuthorized(sessionId));

        // Unauthorized inbound clipboard packet must be rejected cleanly
        List<byte[]> unauthChunks = ClipboardProtocol.EncodeTextChunks(sessionId, () => 1, 1, System.Text.Encoding.UTF8.GetBytes(secretText), 64 * 1024);
        await hostCoord.HandleIncomingPacketAsync(unauthChunks[0]);
        Assert.Equal(1, hostCoord.GetMetrics().InboundRejectedUnauthorized);
        Assert.Equal(0, hostMon.WriteCount);

        // Grant for sessionId -> wrong session still rejected; valid text never appears in logs
        await hostCoord.GrantSyncAsync("Explicit per-session grant");
        List<byte[]> wrongChunks = ClipboardProtocol.EncodeTextChunks(wrongSessionId, () => 2, 2, System.Text.Encoding.UTF8.GetBytes(secretText), 64 * 1024);
        await hostCoord.HandleIncomingPacketAsync(wrongChunks[0]);
        Assert.Equal(2, hostCoord.GetMetrics().InboundRejectedUnauthorized);

        await hostCoord.HandleIncomingPacketAsync(unauthChunks[0].Length > 0
            ? ClipboardProtocol.EncodeTextChunks(sessionId, () => 3, 3, System.Text.Encoding.UTF8.GetBytes(secretText), 64 * 1024)[0]
            : unauthChunks[0]);
        Assert.Equal(1, hostMon.WriteCount);

        await hostCoord.ProcessLocalClipboardChangeAsync(
            new ClipboardTextCapturedEventArgs(secretText + "_2", "", 9, DateTimeOffset.UtcNow));

        // Oversize payload rejection also must never leak text in logs
        string tooLarge = new string('X', 70 * 1024) + secretText;
        await hostCoord.ProcessLocalClipboardChangeAsync(
            new ClipboardTextCapturedEventArgs(tooLarge, "", 10, DateTimeOffset.UtcNow));

        await hostCoord.RevokeSyncAsync("Revoked by host");
        Assert.False(hostCoord.IsSessionAuthorized(sessionId));

        foreach (string entry in hostLogger.Entries.Concat(viewerLogger.Entries))
        {
            Assert.DoesNotContain(secretText, entry, StringComparison.Ordinal);
        }
    }

    private sealed class StubClipboardMonitor : IClipboardMonitor
    {
        public string AdapterName => "Stub";
        public bool IsSupportedOnCurrentPlatform => true;
        public bool IsMonitoring { get; private set; }
        public int WriteCount { get; private set; }
        public event EventHandler<ClipboardTextCapturedEventArgs>? LocalClipboardTextChanged;

        public void TriggerCopy(string text)
            => LocalClipboardTextChanged?.Invoke(
                this,
                new ClipboardTextCapturedEventArgs(text, string.Empty, 1, DateTimeOffset.UtcNow));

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
            WriteCount++;
            return Task.FromResult(true);
        }

        public uint GetSequenceNumber() => 1;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task FileTransfer_RequiresExplicitAcceptance_RejectsTraversalAndTamper_AndPurgesStaging()
    {
        string root = Path.Combine(Path.GetTempPath(), $"RemoteX_SecFt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            await using var receiver = new FileTransferManager(NullLogger<FileTransferManager>.Instance);
            Guid sessionId = Guid.NewGuid();
            Guid wrongSessionId = Guid.NewGuid();
            string stagingRoot = Path.Combine(root, "staging");
            string destDir = Path.Combine(root, "dest");
            Directory.CreateDirectory(destDir);

            receiver.BindSession(sessionId, stagingRoot, 1024 * 1024, (_, _) => ValueTask.CompletedTask, (_, _) => Task.CompletedTask);

            // 1. Traversal filename must be rejected cleanly by protocol & policy
            Assert.False(SafeFilePathPolicy.TrySanitizeFileName(@"..\..\Windows\System32\evil.dll", out _));
            Assert.False(SafeFilePathPolicy.TrySanitizeFileName("CON.exe", out _));

            // 2. Unaccepted offer must NEVER write chunks or create staging files
            byte[] payload = RandomNumberGenerator.GetBytes(8192);
            byte[] sha = SHA256.HashData(payload);
            Guid tid = Guid.NewGuid();

            await receiver.HandleIncomingPacketAsync(
                FileTransferProtocol.EncodeOffer(sessionId, 1, tid, "unaccepted.bin", payload.Length, 4096, sha, 1024 * 1024));
            await receiver.HandleIncomingPacketAsync(
                FileTransferProtocol.EncodeChunk(sessionId, 2, tid, 0, payload.AsSpan(0, 4096)));

            Assert.Equal(1, receiver.GetMetrics().RejectedUnauthorized);
            Assert.False(Directory.Exists(stagingRoot) && Directory.GetFiles(stagingRoot, "*.part", SearchOption.AllDirectories).Length > 0);

            // 3. Wrong-session offer rejected
            await receiver.HandleIncomingPacketAsync(
                FileTransferProtocol.EncodeOffer(wrongSessionId, 3, Guid.NewGuid(), "wrong.bin", 100, 4096, sha, 1024 * 1024));
            Assert.Equal(2, receiver.GetMetrics().RejectedUnauthorized);

            // 4. Tampered bytes on accepted transfer must fail SHA-256 check, delete .part, and never commit destination
            string finalPath = Path.Combine(destDir, "tampered.bin");
            await receiver.AcceptFileAsync(tid, finalPath);
            byte[] corrupted = payload.ToArray();
            corrupted[10] ^= 0xAA;

            await receiver.HandleIncomingPacketAsync(FileTransferProtocol.EncodeChunk(sessionId, 4, tid, 0, corrupted.AsSpan(0, 4096)));
            await receiver.HandleIncomingPacketAsync(FileTransferProtocol.EncodeChunk(sessionId, 5, tid, 4096, corrupted.AsSpan(4096, 4096)));
            await receiver.HandleIncomingPacketAsync(FileTransferProtocol.EncodeComplete(sessionId, 6, tid, sha));

            Assert.False(File.Exists(finalPath));
            Assert.Empty(Directory.GetFiles(stagingRoot, "*.part", SearchOption.AllDirectories));
            Assert.Equal(1, receiver.GetMetrics().TransfersFailedHashOrSize);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RemoteAudio_DefaultOff_EnforcesPerSessionHostConsent_RejectsUnauthorizedRtp_AndStopsOnDisconnect()
    {
        Assert.False(new AppSettings().AllowRemoteAudioSharing);

        var hostCapture = new SpyAudioCaptureService();
        var viewerPlayback = new SpyAudioPlaybackService();
        using var hostCodec = new PassThroughTestCodec();
        using var viewerCodec = new PassThroughTestCodec();

        await using var host = new RemoteAudioCoordinator(
            hostCapture,
            new SpyAudioPlaybackService(),
            hostCodec,
            NullLogger<RemoteAudioCoordinator>.Instance);
        await using var viewer = new RemoteAudioCoordinator(
            new SpyAudioCaptureService(),
            viewerPlayback,
            viewerCodec,
            NullLogger<RemoteAudioCoordinator>.Instance);

        Guid sessionId = Guid.NewGuid();
        Guid wrongSessionId = Guid.NewGuid();

        host.BindSession(
            sessionId,
            isHostRole: true,
            (pkt, ct) => new ValueTask(viewer.HandleIncomingControlPacketAsync(pkt, ct)),
            (pkt, _) =>
            {
                viewer.HandleIncomingAudioPacket(pkt);
                return ValueTask.CompletedTask;
            });

        viewer.BindSession(
            sessionId,
            isHostRole: false,
            (pkt, ct) => new ValueTask(host.HandleIncomingControlPacketAsync(pkt, ct)),
            (_, _) => ValueTask.CompletedTask);

        // 1. Disabled by default at session start
        Assert.Equal(RemoteAudioShareState.Disabled, host.PermissionState);
        Assert.Equal(RemoteAudioShareState.Disabled, viewer.PermissionState);
        Assert.False(host.IsSessionAuthorized(sessionId));
        Assert.False(viewer.IsSessionAuthorized(sessionId));

        // 2. Spoofed wrong-session Grant & unapproved RTP audio frames must be rejected
        await viewer.HandleIncomingControlPacketAsync(
            AudioProtocol.EncodeControl(AudioMessageType.PermissionGrant, wrongSessionId, 1, "Spoofed grant"));
        Assert.Equal(RemoteAudioShareState.Disabled, viewer.PermissionState);
        Assert.False(viewerPlayback.IsPlaying);

        viewer.HandleIncomingAudioPacket(new EncodedAudioPacket(new byte[32], 960, 48000, 2, 0));
        Assert.Equal(2, viewer.GetMetrics().PacketsRejectedUnauthorized);
        Assert.Equal(0, viewerPlayback.SubmittedCount);

        // 3. Explicit host grant activates audio for this session only
        await host.GrantAudioAsync("Explicit host authorization");
        Assert.True(hostCapture.IsCapturing);
        Assert.True(viewerPlayback.IsPlaying);

        // 4. Stale/replayed control sequence must be rejected
        byte[] replayGrant = AudioProtocol.EncodeControl(AudioMessageType.PermissionGrant, sessionId, 1, "Replay");
        await viewer.HandleIncomingControlPacketAsync(replayGrant);
        Assert.Equal(3, viewer.GetMetrics().PacketsRejectedUnauthorized);

        // 5. Disconnect/revoke immediately stops capture and playback
        host.RevokeImmediately("Disconnect");
        viewer.RevokeImmediately("Disconnect");
        await Task.Delay(30);
        Assert.False(host.IsSessionAuthorized(sessionId));
        Assert.False(viewer.IsSessionAuthorized(sessionId));
        Assert.False(hostCapture.IsCapturing);
        Assert.False(viewerPlayback.IsPlaying);
    }

    private sealed class SpyAudioCaptureService : IAudioCaptureService
    {
        public string AdapterName => "SpyCapture";
        public bool IsSupportedOnCurrentPlatform => true;
        public bool IsCapturing { get; private set; }
        public event EventHandler<AudioPcmFrameEventArgs>? PcmFrameCaptured { add { } remove { } }
        public Task StartCaptureAsync(int sampleRate = 48000, int channels = 2, int frameDurationMs = 20, CancellationToken cancellationToken = default)
        {
            IsCapturing = true;
            return Task.CompletedTask;
        }
        public Task StopCaptureAsync(CancellationToken cancellationToken = default)
        {
            IsCapturing = false;
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            IsCapturing = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SpyAudioPlaybackService : IAudioPlaybackService
    {
        public string AdapterName => "SpyPlayback";
        public bool IsSupportedOnCurrentPlatform => true;
        public bool IsPlaying { get; private set; }
        public bool IsMuted { get; private set; }
        public double Volume { get; private set; } = 1.0;
        public int SubmittedCount { get; private set; }
        public Task StartPlaybackAsync(int sampleRate = 48000, int channels = 2, CancellationToken cancellationToken = default)
        {
            IsPlaying = true;
            return Task.CompletedTask;
        }
        public void SubmitPcmFrame(ReadOnlySpan<byte> pcmInterleavedS16, int sampleRate, int channels)
        {
            if (IsPlaying) SubmittedCount++;
        }
        public void SetMuted(bool muted) => IsMuted = muted;
        public void SetVolume(double volume) => Volume = volume;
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

    private sealed class PassThroughTestCodec : IAudioCodec
    {
        public string CodecName => "PassThroughTestCodec";
        public int SampleRate => 48000;
        public int Channels => 2;
        public int FrameSizePerChannel => 960;
        public int Encode(ReadOnlySpan<short> pcmInterleaved, Span<byte> opusOutput) => Math.Min(opusOutput.Length, 64);
        public int Decode(ReadOnlySpan<byte> opusPayload, Span<short> pcmOutput, bool decodeFec = false) => FrameSizePerChannel;
        public void Reset() { }
        public void Dispose() { }
    }

    private sealed class NoOpDispatcher : INativeInputDispatcher
    {
        public bool TryGetVirtualDesktop(out RemoteX.Input.Coordinates.VirtualDesktopBounds bounds)
        {
            bounds = new(0, 0, 1920, 1080);
            return true;
        }
        public int InjectMouseMove(RemoteX.Input.Coordinates.VirtualDesktopBounds d, RemoteX.Input.Coordinates.HostPixelPoint p) => 0;
        public int InjectMouseButton(RemoteMouseButton b, bool p, RemoteX.Input.Coordinates.VirtualDesktopBounds d, RemoteX.Input.Coordinates.HostPixelPoint t) => 0;
        public int InjectScroll(int dx, int dy) => 0;
        public int InjectKey(ushort vk, ushort sc, bool p, bool ext) => 0;
        public string GetLastErrorMessage() => string.Empty;
    }
}
