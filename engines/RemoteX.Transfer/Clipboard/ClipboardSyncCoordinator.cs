using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Engines;

namespace RemoteX.Transfer.Clipboard;

/// <summary>
/// Session-scoped bidirectional clipboard coordinator (Milestone 5 Phase 5A).
/// Always initializes to <see cref="ClipboardSyncState.Disabled"/>, requires explicit Host session authorization,
/// prevents feedback loops (SHA-256 + suppression window + Win32 sequence guard), enforces byte & rate caps,
/// and never logs clipboard text content.
/// </summary>
public sealed class ClipboardSyncCoordinator : IAsyncDisposable
{
    private readonly IClipboardMonitor _monitor;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ClipboardSyncCoordinator> _logger;
    private readonly Lock _sync = new();

    private Guid _sessionId;
    private Guid? _authorizedSessionId;
    private bool _isHostRole;
    private int _maxTextBytes = 256 * 1024;
    private bool _localMonitoringPaused;
    private Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? _sendPacketAsync;
    private ClipboardSessionValidator? _validator;

    // Loop-prevention & deduplication state
    private string? _lastSyncedSha256Hex;
    private string? _suppressOutboundSha256Hex;
    private DateTimeOffset _suppressUntilUtc;

    // Inbound chunk reassembly state (one active transfer at a time, bounded to _maxTextBytes)
    private ulong _activeInboundTransferId;
    private byte[]? _inboundBuffer;
    private byte[]? _expectedSha256;
    private int _inboundTotalBytes;
    private int _inboundReceivedBytes;
    private DateTimeOffset _inboundStartedUtc;

    // Outbound rate limiting & sequence state
    private ulong _outboundSequence;
    private ulong _outboundTransferId;
    private readonly Queue<DateTimeOffset> _outboundWindow = new();

    // Telemetry counters (metadata only)
    private long _outboundSent;
    private long _outboundSkippedDuplicate;
    private long _outboundSkippedLoopGuard;
    private long _outboundRejectedSizeOrRate;
    private long _inboundApplied;
    private long _inboundSkippedDuplicate;
    private long _inboundRejectedUnauthorized;
    private long _inboundRejectedMalformed;
    private bool _disposed;

    public ClipboardSyncCoordinator(
        IClipboardMonitor monitor,
        ILogger<ClipboardSyncCoordinator> logger,
        TimeProvider? timeProvider = null)
    {
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _monitor.LocalClipboardTextChanged += OnLocalClipboardChanged;
    }

    public ClipboardSyncState PermissionState { get; private set; } = ClipboardSyncState.Disabled;
    public bool IsLocalSyncEnabled => !_localMonitoringPaused && PermissionState == ClipboardSyncState.Enabled;

    public event EventHandler<ClipboardSyncStateChangedEventArgs>? PermissionStateChanged;
    public event EventHandler<string>? PermissionRequested;
    public event EventHandler<string>? RemoteClipboardApplied;

    /// <summary>
    /// Binds a session without enabling clipboard synchronization.
    /// Sharing ALWAYS starts <see cref="ClipboardSyncState.Disabled"/> regardless of saved settings.
    /// </summary>
    public void BindSession(
        Guid sessionId,
        bool isHostRole,
        int maxTextBytes,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> sendPacketAsync)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("Session ID must be non-empty.", nameof(sessionId));
        }

        ArgumentNullException.ThrowIfNull(sendPacketAsync);
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_sync)
        {
            _sessionId = sessionId;
            _authorizedSessionId = null;
            _isHostRole = isHostRole;
            _maxTextBytes = Math.Clamp(maxTextBytes, 16 * 1024, ClipboardProtocol.HardCeilingTextBytes);
            _sendPacketAsync = sendPacketAsync;
            _validator = new ClipboardSessionValidator(sessionId, maxUpdatesPerSecond: 10, _timeProvider);
            _localMonitoringPaused = false;
            _lastSyncedSha256Hex = null;
            _suppressOutboundSha256Hex = null;
            ResetInboundAssemblyLocked();
        }

        SetPermissionState(ClipboardSyncState.Disabled, "Clipboard synchronization disabled by default at session start.");
    }

    public bool IsSessionAuthorized(Guid sessionId)
    {
        lock (_sync)
        {
            return !_disposed &&
                   PermissionState == ClipboardSyncState.Enabled &&
                   sessionId != Guid.Empty &&
                   _authorizedSessionId == sessionId;
        }
    }

    public async Task RequestRemoteSyncAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _sessionId == Guid.Empty)
        {
            return;
        }

        if (_isHostRole)
        {
            await GrantSyncAsync("Host enabled clipboard synchronization.", cancellationToken).ConfigureAwait(false);
            return;
        }

        SetPermissionState(ClipboardSyncState.Requested, "Waiting for host authorization to sync clipboard...");
        await SendControlAsync(ClipboardMessageType.PermissionRequest, "Viewer requests clipboard sync.", cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task GrantSyncAsync(string reason = "Explicitly approved by host.", CancellationToken cancellationToken = default)
    {
        if (_disposed || !_isHostRole || _sessionId == Guid.Empty)
        {
            return;
        }

        await AuthorizeAndStartAsync(_sessionId, reason, sendSignal: true, ClipboardMessageType.PermissionGrant, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task DenySyncAsync(string reason = "Clipboard sync denied by host.", CancellationToken cancellationToken = default)
    {
        if (_disposed || !_isHostRole || _sessionId == Guid.Empty)
        {
            return;
        }

        await RevokeInternalAsync(_sessionId, reason, ClipboardSyncState.Disabled, sendSignal: true, ClipboardMessageType.PermissionDeny, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RevokeSyncAsync(string reason = "Clipboard synchronization stopped.", CancellationToken cancellationToken = default)
    {
        if (_disposed || _sessionId == Guid.Empty)
        {
            return;
        }

        ClipboardMessageType signal = ClipboardMessageType.PermissionRevoke;
        await RevokeInternalAsync(_sessionId, reason, ClipboardSyncState.Revoked, sendSignal: true, signal, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task SetLocalPauseAsync(bool paused, CancellationToken cancellationToken = default)
    {
        bool shouldStart = false;
        bool shouldStop = false;
        int maxBytes;

        lock (_sync)
        {
            if (_disposed || _localMonitoringPaused == paused)
            {
                return;
            }

            _localMonitoringPaused = paused;
            maxBytes = _maxTextBytes;
            if (PermissionState == ClipboardSyncState.Enabled && _authorizedSessionId == _sessionId)
            {
                shouldStart = !paused;
                shouldStop = paused;
            }
        }

        if (shouldStop)
        {
            await _monitor.StopMonitoringAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (shouldStart)
        {
            await _monitor.StartMonitoringAsync(maxBytes, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Immediately disables session clipboard synchronization synchronously without waiting for I/O
    /// (safe for disconnect / teardown paths).
    /// </summary>
    public void RevokeImmediately(string reason)
    {
        lock (_sync)
        {
            _authorizedSessionId = null;
            _suppressOutboundSha256Hex = null;
            _lastSyncedSha256Hex = null;
            ResetInboundAssemblyLocked();
        }

        SetPermissionState(ClipboardSyncState.Revoked, reason);
        _ = _monitor.StopMonitoringAsync(CancellationToken.None);
        _logger.LogInformation("Clipboard sync REVOKED synchronously: {Reason}", reason);
    }

    public async Task HandleIncomingPacketAsync(ReadOnlyMemory<byte> rawPayload, CancellationToken cancellationToken = default)
    {
        if (_disposed || !ClipboardProtocol.IsClipboardPacket(rawPayload.Span))
        {
            return;
        }

        int maxBytes;
        ClipboardSessionValidator? validator;
        lock (_sync)
        {
            maxBytes = _maxTextBytes;
            validator = _validator;
        }

        if (!ClipboardProtocol.TryDecode(rawPayload.Span, maxBytes, out ClipboardEnvelope? env, out ClipboardRejectionReason decodeErr) ||
            env is null)
        {
            RecordDecodeRejection(decodeErr);
            return;
        }

        if (validator is null)
        {
            Interlocked.Increment(ref _inboundRejectedUnauthorized);
            return;
        }

        ClipboardRejectionReason valErr = validator.Validate(env);
        if (valErr != ClipboardRejectionReason.None)
        {
            RecordDecodeRejection(valErr);
            return;
        }

        switch (env.Type)
        {
            case ClipboardMessageType.PermissionRequest when _isHostRole:
                if (PermissionState != ClipboardSyncState.Enabled)
                {
                    SetPermissionState(ClipboardSyncState.Requested, env.Reason ?? "Viewer requested clipboard sync.");
                    PermissionRequested?.Invoke(this, env.Reason ?? "Remote peer requested clipboard synchronization.");
                }
                break;

            case ClipboardMessageType.PermissionGrant when !_isHostRole:
                await AuthorizeAndStartAsync(
                    env.SessionId,
                    env.Reason ?? "Host authorized clipboard sync.",
                    sendSignal: false,
                    ClipboardMessageType.PermissionGrant,
                    cancellationToken).ConfigureAwait(false);
                break;

            case ClipboardMessageType.PermissionDeny when !_isHostRole:
                await RevokeInternalAsync(
                    env.SessionId,
                    env.Reason ?? "Host denied clipboard sync.",
                    ClipboardSyncState.Disabled,
                    sendSignal: false,
                    ClipboardMessageType.PermissionDeny,
                    cancellationToken).ConfigureAwait(false);
                break;

            case ClipboardMessageType.PermissionRevoke:
                await RevokeInternalAsync(
                    env.SessionId,
                    env.Reason ?? "Clipboard sync revoked by peer.",
                    ClipboardSyncState.Revoked,
                    sendSignal: false,
                    ClipboardMessageType.PermissionRevoke,
                    cancellationToken).ConfigureAwait(false);
                break;

            case ClipboardMessageType.TextChunk:
                await HandleInboundTextChunkAsync(env, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    public ClipboardSyncMetrics GetMetrics()
    {
        lock (_sync)
        {
            return new ClipboardSyncMetrics(
                Interlocked.Read(ref _outboundSent),
                Interlocked.Read(ref _outboundSkippedDuplicate),
                Interlocked.Read(ref _outboundSkippedLoopGuard),
                Interlocked.Read(ref _outboundRejectedSizeOrRate),
                Interlocked.Read(ref _inboundApplied),
                Interlocked.Read(ref _inboundSkippedDuplicate),
                Interlocked.Read(ref _inboundRejectedUnauthorized),
                Interlocked.Read(ref _inboundRejectedMalformed),
                _maxTextBytes);
        }
    }

    private async Task AuthorizeAndStartAsync(
        Guid sessionId,
        string reason,
        bool sendSignal,
        ClipboardMessageType signalType,
        CancellationToken ct)
    {
        int maxBytes;
        bool shouldStartMonitor;
        lock (_sync)
        {
            if (_disposed || sessionId == Guid.Empty || sessionId != _sessionId)
            {
                return;
            }

            _authorizedSessionId = sessionId;
            maxBytes = _maxTextBytes;
            shouldStartMonitor = !_localMonitoringPaused;
            ResetInboundAssemblyLocked();
        }

        if (shouldStartMonitor)
        {
            await _monitor.StartMonitoringAsync(maxBytes, ct).ConfigureAwait(false);
        }

        SetPermissionState(ClipboardSyncState.Enabled, reason);
        _logger.LogInformation("Clipboard sync ENABLED for session {SessionId} ({Reason})", sessionId, reason);

        if (sendSignal)
        {
            await SendControlAsync(signalType, reason, ct).ConfigureAwait(false);
        }
    }

    private async Task RevokeInternalAsync(
        Guid sessionId,
        string reason,
        ClipboardSyncState newState,
        bool sendSignal,
        ClipboardMessageType signalType,
        CancellationToken ct)
    {
        lock (_sync)
        {
            if (sessionId != _sessionId)
            {
                return;
            }

            _authorizedSessionId = null;
            _suppressOutboundSha256Hex = null;
            _lastSyncedSha256Hex = null;
            ResetInboundAssemblyLocked();
        }

        await _monitor.StopMonitoringAsync(ct).ConfigureAwait(false);
        SetPermissionState(newState, reason);
        _logger.LogInformation("Clipboard sync REVOKED/DISABLED for session {SessionId} ({Reason})", sessionId, reason);

        if (sendSignal)
        {
            try
            {
                await SendControlAsync(signalType, reason, ct).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort notice if DataChannel is already closing
            }
        }
    }

    private void OnLocalClipboardChanged(object? sender, ClipboardTextCapturedEventArgs e)
    {
        _ = ProcessLocalClipboardChangeAsync(e);
    }

    /// <summary>
    /// Processes a local clipboard change directly (used by monitor events and deterministic verification).
    /// </summary>
    public async Task ProcessLocalClipboardChangeAsync(ClipboardTextCapturedEventArgs e, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(e.Text);
        string shaHex = string.IsNullOrEmpty(e.Sha256Hex)
            ? Convert.ToHexString(SHA256.HashData(utf8))
            : e.Sha256Hex;

        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? sender;
        Guid sessionId;
        int maxBytes;
        ulong transferId;
        List<byte[]> packets;

        lock (_sync)
        {
            if (_disposed ||
                PermissionState != ClipboardSyncState.Enabled ||
                _authorizedSessionId != _sessionId ||
                _localMonitoringPaused ||
                _sendPacketAsync is null)
            {
                return;
            }

            maxBytes = _maxTextBytes;
            if (utf8.Length > maxBytes)
            {
                Interlocked.Increment(ref _outboundRejectedSizeOrRate);
                _logger.LogWarning("Skipped oversized local clipboard text ({Bytes} bytes > {Max} limit).", utf8.Length, maxBytes);
                return;
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();

            // Layer 1 & 2 loop prevention: suppress immediate echo of text just written from remote peer
            if (_suppressOutboundSha256Hex is not null &&
                string.Equals(_suppressOutboundSha256Hex, shaHex, StringComparison.OrdinalIgnoreCase) &&
                now <= _suppressUntilUtc)
            {
                _suppressOutboundSha256Hex = null;
                Interlocked.Increment(ref _outboundSkippedLoopGuard);
                return;
            }

            // SHA-256 deduplication: do not resend identical content already synced
            if (_lastSyncedSha256Hex is not null &&
                string.Equals(_lastSyncedSha256Hex, shaHex, StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _outboundSkippedDuplicate);
                return;
            }

            // Outbound sliding-window rate limit (10 updates/sec)
            DateTimeOffset cutoff = now.AddSeconds(-1);
            while (_outboundWindow.Count > 0 && _outboundWindow.Peek() < cutoff)
            {
                _outboundWindow.Dequeue();
            }

            if (_outboundWindow.Count >= 10)
            {
                Interlocked.Increment(ref _outboundRejectedSizeOrRate);
                return;
            }

            _outboundWindow.Enqueue(now);
            _lastSyncedSha256Hex = shaHex;
            sender = _sendPacketAsync;
            sessionId = _sessionId;
            transferId = ++_outboundTransferId;
            packets = ClipboardProtocol.EncodeTextChunks(
                sessionId,
                () => ++_outboundSequence,
                transferId,
                utf8,
                maxBytes);
        }

        try
        {
            foreach (byte[] pkt in packets)
            {
                await sender(pkt, ct).ConfigureAwait(false);
            }

            Interlocked.Increment(ref _outboundSent);
            _logger.LogInformation(
                "Sent clipboard sync ({Bytes} bytes, Chunks={Chunks}, HashPrefix={HashPrefix}) for session {SessionId}.",
                utf8.Length,
                packets.Count,
                shaHex[..Math.Min(8, shaHex.Length)],
                sessionId);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // Ignore transient shutdown/disconnect send failure
        }
    }

    private async Task HandleInboundTextChunkAsync(ClipboardEnvelope env, CancellationToken ct)
    {
        byte[]? completedBytes = null;
        string? completedShaHex = null;

        lock (_sync)
        {
            if (_disposed ||
                PermissionState != ClipboardSyncState.Enabled ||
                _authorizedSessionId != env.SessionId)
            {
                Interlocked.Increment(ref _inboundRejectedUnauthorized);
                return;
            }

            if (env.TotalUtf8Bytes <= 0 || env.TotalUtf8Bytes > _maxTextBytes || env.Sha256Digest is not { Length: 32 })
            {
                Interlocked.Increment(ref _inboundRejectedMalformed);
                return;
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            bool expiredExisting = _inboundBuffer is not null && (now - _inboundStartedUtc).TotalSeconds > 10;
            if (_inboundBuffer is null || expiredExisting || _activeInboundTransferId != env.TextTransferId)
            {
                // Require clean chunk start at offset 0 for a new transfer
                if (env.ChunkOffset != 0)
                {
                    Interlocked.Increment(ref _inboundRejectedMalformed);
                    return;
                }

                _activeInboundTransferId = env.TextTransferId;
                _inboundTotalBytes = env.TotalUtf8Bytes;
                _inboundBuffer = new byte[env.TotalUtf8Bytes];
                _expectedSha256 = env.Sha256Digest;
                _inboundReceivedBytes = 0;
                _inboundStartedUtc = now;
            }
            else if (env.TotalUtf8Bytes != _inboundTotalBytes ||
                     !env.Sha256Digest.AsSpan().SequenceEqual(_expectedSha256))
            {
                ResetInboundAssemblyLocked();
                Interlocked.Increment(ref _inboundRejectedMalformed);
                return;
            }

            // Enforce monotonic sequential chunk assembly
            if (env.ChunkOffset != _inboundReceivedBytes ||
                env.ChunkOffset + env.ChunkBytes.Length > _inboundTotalBytes)
            {
                ResetInboundAssemblyLocked();
                Interlocked.Increment(ref _inboundRejectedMalformed);
                return;
            }

            env.ChunkBytes.Span.CopyTo(_inboundBuffer.AsSpan(env.ChunkOffset));
            _inboundReceivedBytes += env.ChunkBytes.Length;

            if (_inboundReceivedBytes < _inboundTotalBytes)
            {
                return;
            }

            completedBytes = _inboundBuffer;
            byte[] expectedHash = _expectedSha256!;
            ResetInboundAssemblyLocked();

            byte[] actualHash = SHA256.HashData(completedBytes);
            if (!actualHash.AsSpan().SequenceEqual(expectedHash))
            {
                Interlocked.Increment(ref _inboundRejectedMalformed);
                _logger.LogWarning("Rejected clipboard sync payload due to SHA-256 integrity mismatch.");
                return;
            }

            if (!Utf8.IsValid(completedBytes))
            {
                Interlocked.Increment(ref _inboundRejectedMalformed);
                return;
            }

            completedShaHex = Convert.ToHexString(actualHash);
            if (_lastSyncedSha256Hex is not null &&
                string.Equals(_lastSyncedSha256Hex, completedShaHex, StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _inboundSkippedDuplicate);
                return;
            }

            // Arm loop guard BEFORE touching the OS clipboard so the immediate WM_CLIPBOARDUPDATE echo is ignored
            _suppressOutboundSha256Hex = completedShaHex;
            _suppressUntilUtc = now.AddMilliseconds(750);
            _lastSyncedSha256Hex = completedShaHex;
        }

        string text = Encoding.UTF8.GetString(completedBytes);
        bool applied = await _monitor.TrySetClipboardTextAsync(text, ct).ConfigureAwait(false);
        if (applied)
        {
            Interlocked.Increment(ref _inboundApplied);
            _logger.LogInformation(
                "Applied remote clipboard sync ({Bytes} bytes, HashPrefix={HashPrefix}) for session {SessionId}.",
                completedBytes.Length,
                completedShaHex[..Math.Min(8, completedShaHex.Length)],
                env.SessionId);
            RemoteClipboardApplied?.Invoke(this, completedShaHex[..Math.Min(8, completedShaHex.Length)]);
        }
    }

    private ValueTask SendControlAsync(ClipboardMessageType type, string reason, CancellationToken ct)
    {
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? sender;
        byte[] packet;
        lock (_sync)
        {
            if (_sendPacketAsync is null || _sessionId == Guid.Empty)
            {
                return ValueTask.CompletedTask;
            }

            sender = _sendPacketAsync;
            packet = ClipboardProtocol.EncodeControlSignal(type, _sessionId, ++_outboundSequence, reason);
        }

        return sender(packet, ct);
    }

    private void RecordDecodeRejection(ClipboardRejectionReason reason)
    {
        switch (reason)
        {
            case ClipboardRejectionReason.Unauthorized or ClipboardRejectionReason.WrongSession:
                Interlocked.Increment(ref _inboundRejectedUnauthorized);
                break;
            case ClipboardRejectionReason.PayloadTooLarge or ClipboardRejectionReason.RateLimited:
                Interlocked.Increment(ref _inboundRejectedMalformed);
                break;
            default:
                Interlocked.Increment(ref _inboundRejectedMalformed);
                break;
        }
    }

    private void SetPermissionState(ClipboardSyncState state, string reason)
    {
        PermissionState = state;
        PermissionStateChanged?.Invoke(this, new ClipboardSyncStateChangedEventArgs(_sessionId, state, reason));
    }

    private void ResetInboundAssemblyLocked()
    {
        _activeInboundTransferId = 0;
        _inboundBuffer = null;
        _expectedSha256 = null;
        _inboundTotalBytes = 0;
        _inboundReceivedBytes = 0;
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _authorizedSessionId = null;
            _sendPacketAsync = null;
            ResetInboundAssemblyLocked();
        }

        PermissionState = ClipboardSyncState.Disabled;
        _monitor.LocalClipboardTextChanged -= OnLocalClipboardChanged;
        await _monitor.DisposeAsync().ConfigureAwait(false);
    }
}
