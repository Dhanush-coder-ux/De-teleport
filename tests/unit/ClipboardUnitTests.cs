using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteX.Contracts.Engines;
using RemoteX.Transfer.Clipboard;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class ClipboardUnitTests
{
    private sealed class FakeClipboardMonitor : IClipboardMonitor
    {
        private uint _seq = 1;
        public string AdapterName => "FakeMonitor";
        public bool IsSupportedOnCurrentPlatform => true;
        public bool IsMonitoring { get; private set; }
        public string LastWrittenText { get; private set; } = string.Empty;
        public int WriteCount { get; private set; }
        public bool EchoOnWrite { get; set; } = true;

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
            LastWrittenText = text;
            WriteCount++;
            _seq++;

            if (EchoOnWrite && IsMonitoring)
            {
                RaiseLocalCopy(text);
            }

            return Task.FromResult(true);
        }

        public uint GetSequenceNumber() => _seq;

        public void RaiseLocalCopy(string text)
        {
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

    [Fact]
    public void ClipboardProtocol_RoundTripsControlSignals_AndLargeChunkedText()
    {
        Guid sessionId = Guid.NewGuid();
        ulong seq = 0;

        byte[] grant = ClipboardProtocol.EncodeControlSignal(
            ClipboardMessageType.PermissionGrant,
            sessionId,
            ++seq,
            "Host approved");

        Assert.True(ClipboardProtocol.TryDecode(grant, 256 * 1024, out ClipboardEnvelope? grantEnv, out ClipboardRejectionReason err));
        Assert.Equal(ClipboardRejectionReason.None, err);
        Assert.Equal(ClipboardMessageType.PermissionGrant, grantEnv!.Type);
        Assert.Equal("Host approved", grantEnv.Reason);

        string bigText = string.Concat(Enumerable.Repeat("RemoteX_Clipboard_UTF8_Line_✓_\n", 2500));
        byte[] utf8 = Encoding.UTF8.GetBytes(bigText);
        Assert.True(utf8.Length > ClipboardProtocol.MaxChunkBytes * 3);

        List<byte[]> chunks = ClipboardProtocol.EncodeTextChunks(sessionId, () => ++seq, 77, utf8, 256 * 1024);
        Assert.True(chunks.Count >= 4);

        var reassembled = new byte[utf8.Length];
        foreach (byte[] pkt in chunks)
        {
            Assert.True(ClipboardProtocol.TryDecode(pkt, 256 * 1024, out ClipboardEnvelope? env, out ClipboardRejectionReason cErr));
            Assert.Equal(ClipboardRejectionReason.None, cErr);
            env!.ChunkBytes.Span.CopyTo(reassembled.AsSpan(env.ChunkOffset));
        }

        Assert.Equal(bigText, Encoding.UTF8.GetString(reassembled));
    }

    [Fact]
    public void ClipboardProtocol_RejectsOversized_WrongSession_Replay_AndRateLimited()
    {
        Guid session = Guid.NewGuid();
        Guid wrongSession = Guid.NewGuid();
        ulong seq = 0;

        byte[] utf8 = Encoding.UTF8.GetBytes(new string('A', 20_000));
        List<byte[]> oversized = ClipboardProtocol.EncodeTextChunks(session, () => ++seq, 1, utf8, 64 * 1024);
        Assert.False(ClipboardProtocol.TryDecode(oversized[0], 16 * 1024, out _, out ClipboardRejectionReason overErr));
        Assert.Equal(ClipboardRejectionReason.PayloadTooLarge, overErr);

        var validator = new ClipboardSessionValidator(session, maxUpdatesPerSecond: 3);
        byte[] wrongPkt = ClipboardProtocol.EncodeControlSignal(ClipboardMessageType.PermissionRequest, wrongSession, 1);
        Assert.True(ClipboardProtocol.TryDecode(wrongPkt, 64 * 1024, out ClipboardEnvelope? wrongEnv, out _));
        Assert.Equal(ClipboardRejectionReason.WrongSession, validator.Validate(wrongEnv!));

        byte[] ok1 = ClipboardProtocol.EncodeControlSignal(ClipboardMessageType.PermissionRequest, session, 10);
        Assert.True(ClipboardProtocol.TryDecode(ok1, 64 * 1024, out ClipboardEnvelope? env1, out _));
        Assert.Equal(ClipboardRejectionReason.None, validator.Validate(env1!));
        Assert.Equal(ClipboardRejectionReason.StaleOrDuplicateSequence, validator.Validate(env1!));

        // 4 unique transfers in < 1 second exceeds maxUpdatesPerSecond = 3
        for (ulong i = 1; i <= 4; i++)
        {
            List<byte[]> c = ClipboardProtocol.EncodeTextChunks(session, () => 10 + i, 100 + i, "hello"u8, 64 * 1024);
            Assert.True(ClipboardProtocol.TryDecode(c[0], 64 * 1024, out ClipboardEnvelope? cEnv, out _));
            ClipboardRejectionReason r = validator.Validate(cEnv!);
            Assert.Equal(i <= 3 ? ClipboardRejectionReason.None : ClipboardRejectionReason.RateLimited, r);
        }
    }

    [Fact]
    public async Task ClipboardSyncCoordinator_PreventsLoops_Deduplicates_AndStopsOnRevoke()
    {
        Guid sessionId = Guid.NewGuid();
        var hostMonitor = new FakeClipboardMonitor();
        var viewerMonitor = new FakeClipboardMonitor();

        await using var hostCoord = new ClipboardSyncCoordinator(hostMonitor, NullLogger<ClipboardSyncCoordinator>.Instance);
        await using var viewerCoord = new ClipboardSyncCoordinator(viewerMonitor, NullLogger<ClipboardSyncCoordinator>.Instance);

        var hostToViewerPackets = new List<byte[]>();
        var viewerToHostPackets = new List<byte[]>();

        hostCoord.BindSession(sessionId, isHostRole: true, maxTextBytes: 64 * 1024, async (pkt, ct) =>
        {
            byte[] copy = pkt.ToArray();
            hostToViewerPackets.Add(copy);
            await viewerCoord.HandleIncomingPacketAsync(copy, ct);
        });

        viewerCoord.BindSession(sessionId, isHostRole: false, maxTextBytes: 64 * 1024, async (pkt, ct) =>
        {
            byte[] copy = pkt.ToArray();
            viewerToHostPackets.Add(copy);
            await hostCoord.HandleIncomingPacketAsync(copy, ct);
        });

        // Disabled by default: local clipboard changes must NOT transmit
        Assert.Equal(ClipboardSyncState.Disabled, hostCoord.PermissionState);
        Assert.Equal(ClipboardSyncState.Disabled, viewerCoord.PermissionState);
        await hostCoord.ProcessLocalClipboardChangeAsync(
            new ClipboardTextCapturedEventArgs("blocked-before-auth", "", 1, DateTimeOffset.UtcNow));
        Assert.Empty(hostToViewerPackets);

        // Explicit Host authorization enables both peers
        await hostCoord.GrantSyncAsync("User clicked Enable Clipboard");
        Assert.Equal(ClipboardSyncState.Enabled, hostCoord.PermissionState);
        Assert.Equal(ClipboardSyncState.Enabled, viewerCoord.PermissionState);
        Assert.True(hostMonitor.IsMonitoring);
        Assert.True(viewerMonitor.IsMonitoring);

        hostToViewerPackets.Clear();
        viewerToHostPackets.Clear();

        // Host copies text -> Viewer receives & writes to OS clipboard -> EchoOnWrite triggers LocalClipboardTextChanged -> loop guard blocks echo!
        byte[] sampleUtf8 = "Hello RemoteX M5!"u8.ToArray();
        string sampleHash = Convert.ToHexString(SHA256.HashData(sampleUtf8));
        await hostCoord.ProcessLocalClipboardChangeAsync(
            new ClipboardTextCapturedEventArgs("Hello RemoteX M5!", sampleHash, 2, DateTimeOffset.UtcNow));

        // Let any async echo complete
        await Task.Delay(50);

        Assert.Single(hostToViewerPackets);
        Assert.Equal("Hello RemoteX M5!", viewerMonitor.LastWrittenText);
        Assert.Empty(viewerToHostPackets); // Feedback loop completely prevented!
        Assert.Equal(1, viewerCoord.GetMetrics().OutboundSkippedLoopGuard);

        // Duplicate local copy must NOT retransmit
        await hostCoord.ProcessLocalClipboardChangeAsync(
            new ClipboardTextCapturedEventArgs("Hello RemoteX M5!", sampleHash, 3, DateTimeOffset.UtcNow));
        Assert.Single(hostToViewerPackets);
        Assert.Equal(1, hostCoord.GetMetrics().OutboundSkippedDuplicate);

        // Host immediate revoke stops monitoring and blocks further sync
        await hostCoord.RevokeSyncAsync("Revoked by host");
        Assert.Equal(ClipboardSyncState.Revoked, hostCoord.PermissionState);
        Assert.Equal(ClipboardSyncState.Revoked, viewerCoord.PermissionState);
        Assert.False(hostMonitor.IsMonitoring);
        Assert.False(viewerMonitor.IsMonitoring);

        await viewerCoord.ProcessLocalClipboardChangeAsync(
            new ClipboardTextCapturedEventArgs("After revoke", "", 4, DateTimeOffset.UtcNow));
        Assert.Empty(viewerToHostPackets);
    }

    [Fact]
    public async Task ClipboardSyncCoordinator_RejectsTamperedSha256Hash()
    {
        Guid sessionId = Guid.NewGuid();
        var hostMonitor = new FakeClipboardMonitor();
        var viewerMonitor = new FakeClipboardMonitor();
        await using var hostCoord = new ClipboardSyncCoordinator(hostMonitor, NullLogger<ClipboardSyncCoordinator>.Instance);
        await using var viewerCoord = new ClipboardSyncCoordinator(viewerMonitor, NullLogger<ClipboardSyncCoordinator>.Instance);

        hostCoord.BindSession(sessionId, true, 64 * 1024, (pkt, ct) => viewerCoord.HandleIncomingPacketAsync(pkt.ToArray(), ct) is Task t ? new ValueTask(t) : ValueTask.CompletedTask);
        viewerCoord.BindSession(sessionId, false, 64 * 1024, (_, _) => ValueTask.CompletedTask);
        await hostCoord.GrantSyncAsync();

        List<byte[]> chunks = ClipboardProtocol.EncodeTextChunks(sessionId, () => 99, 55, "Genuine"u8, 64 * 1024);
        // Flip a payload byte in chunk without updating SHA-256
        chunks[0][^1] ^= 0xFF;

        await viewerCoord.HandleIncomingPacketAsync(chunks[0]);
        Assert.Equal(0, viewerMonitor.WriteCount);
        Assert.Equal(1, viewerCoord.GetMetrics().InboundRejectedMalformed);
    }
}
