using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Engines;

namespace RemoteX.Transfer.Audio;

/// <summary>
/// Session-scoped coordinator for remote system audio streaming (Milestone 5 Phase 5C).
/// Always initializes to <see cref="RemoteAudioShareState.Disabled"/>, requires explicit Host session authorization,
/// encodes/decodes 48 kHz stereo Opus frames, enforces fail-closed gating on unauthorized/revoked RTP packets,
/// and stops WASAPI capture/playback immediately on revocation or session disconnect.
/// </summary>
public sealed class RemoteAudioCoordinator : IAsyncDisposable
{
    public const int TargetSampleRate = 48000;
    public const int TargetChannels = 2;
    public const int FrameDurationMs = 20;
    public const int MaxOpusPacketBytes = 1275;

    private readonly IAudioCaptureService _captureService;
    private readonly IAudioPlaybackService _playbackService;
    private readonly IAudioCodec _audioCodec;
    private readonly ILogger<RemoteAudioCoordinator> _logger;
    private readonly Lock _sync = new();

    private Guid _sessionId;
    private Guid? _authorizedSessionId;
    private bool _isHostRole;
    private Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? _sendControlPacketAsync;
    private Func<EncodedAudioPacket, CancellationToken, ValueTask>? _sendAudioPacketAsync;
    private AudioSessionValidator? _validator;
    private ulong _outboundControlSeq;
    private bool _isMuted;
    private double _volume = 1.0;
    private bool _disposed;

    private long _framesCaptured;
    private long _framesEncoded;
    private long _packetsSent;
    private long _packetsReceived;
    private long _framesDecoded;
    private long _framesPlayed;
    private long _packetsRejectedUnauthorized;
    private long _framesDroppedOverflow;

    public RemoteAudioCoordinator(
        IAudioCaptureService captureService,
        IAudioPlaybackService playbackService,
        IAudioCodec audioCodec,
        ILogger<RemoteAudioCoordinator> logger)
    {
        _captureService = captureService ?? throw new ArgumentNullException(nameof(captureService));
        _playbackService = playbackService ?? throw new ArgumentNullException(nameof(playbackService));
        _audioCodec = audioCodec ?? throw new ArgumentNullException(nameof(audioCodec));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _captureService.PcmFrameCaptured += OnLocalPcmFrameCaptured;
    }

    public RemoteAudioShareState PermissionState { get; private set; } = RemoteAudioShareState.Disabled;
    public bool IsMuted { get { lock (_sync) { return _isMuted; } } }
    public double Volume { get { lock (_sync) { return _volume; } } }

    public event EventHandler<RemoteAudioStateChangedEventArgs>? PermissionStateChanged;
    public event EventHandler<string>? PermissionRequested;

    /// <summary>
    /// Binds a streaming session without enabling audio. Sharing ALWAYS begins <see cref="RemoteAudioShareState.Disabled"/>.
    /// </summary>
    public void BindSession(
        Guid sessionId,
        bool isHostRole,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> sendControlPacketAsync,
        Func<EncodedAudioPacket, CancellationToken, ValueTask> sendAudioPacketAsync)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("Session ID must be non-empty.", nameof(sessionId));
        }

        ArgumentNullException.ThrowIfNull(sendControlPacketAsync);
        ArgumentNullException.ThrowIfNull(sendAudioPacketAsync);
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_sync)
        {
            _sessionId = sessionId;
            _authorizedSessionId = null;
            _isHostRole = isHostRole;
            _sendControlPacketAsync = sendControlPacketAsync;
            _sendAudioPacketAsync = sendAudioPacketAsync;
            _validator = new AudioSessionValidator(sessionId);
            _audioCodec.Reset();
        }

        _ = StopAudioIoSafeAsync();
        SetPermissionState(RemoteAudioShareState.Disabled, "Remote system audio disabled by default at session start.");
    }

    public bool IsSessionAuthorized(Guid sessionId)
    {
        lock (_sync)
        {
            return !_disposed &&
                   PermissionState == RemoteAudioShareState.Enabled &&
                   sessionId != Guid.Empty &&
                   _authorizedSessionId == sessionId;
        }
    }

    public async Task RequestAudioAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _sessionId == Guid.Empty)
        {
            return;
        }

        if (_isHostRole)
        {
            await GrantAudioAsync("Host enabled remote system audio.", cancellationToken).ConfigureAwait(false);
            return;
        }

        SetPermissionState(RemoteAudioShareState.Requested, "Waiting for host approval to stream system audio...");
        await SendControlAsync(AudioMessageType.PermissionRequest, "Viewer requests remote system audio.", cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task GrantAudioAsync(string reason = "Explicitly allowed by host.", CancellationToken cancellationToken = default)
    {
        if (_disposed || !_isHostRole || _sessionId == Guid.Empty)
        {
            return;
        }

        await AuthorizeAndStartHostAsync(_sessionId, reason, sendSignal: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task DenyAudioAsync(string reason = "Remote system audio request denied by host.", CancellationToken cancellationToken = default)
    {
        if (_disposed || !_isHostRole || _sessionId == Guid.Empty)
        {
            return;
        }

        await RevokeInternalAsync(_sessionId, reason, RemoteAudioShareState.Disabled, sendSignal: true, AudioMessageType.PermissionDeny, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RevokeAudioAsync(string reason = "Remote system audio stopped.", CancellationToken cancellationToken = default)
    {
        if (_disposed || _sessionId == Guid.Empty)
        {
            return;
        }

        await RevokeInternalAsync(_sessionId, reason, RemoteAudioShareState.Revoked, sendSignal: true, AudioMessageType.PermissionRevoke, cancellationToken)
            .ConfigureAwait(false);
    }

    public void RevokeImmediately(string reason)
    {
        lock (_sync)
        {
            _authorizedSessionId = null;
        }

        SetPermissionState(RemoteAudioShareState.Revoked, reason);
        _ = StopAudioIoSafeAsync();
    }

    public void SetMuted(bool muted)
    {
        lock (_sync)
        {
            _isMuted = muted;
        }

        _playbackService.SetMuted(muted);
    }

    public void SetVolume(double volume)
    {
        double clamped = Math.Clamp(volume, 0.0, 1.0);
        lock (_sync)
        {
            _volume = clamped;
        }

        _playbackService.SetVolume(clamped);
    }

    public async Task HandleIncomingControlPacketAsync(ReadOnlyMemory<byte> rawPayload, CancellationToken cancellationToken = default)
    {
        if (_disposed || !AudioProtocol.IsAudioControlPacket(rawPayload.Span))
        {
            return;
        }

        AudioSessionValidator? validator;
        Guid currentSessionId;
        bool isHost;
        lock (_sync)
        {
            validator = _validator;
            currentSessionId = _sessionId;
            isHost = _isHostRole;
        }

        if (!AudioProtocol.TryDecode(rawPayload.Span, out AudioControlEnvelope? env, out _) || env is null)
        {
            Interlocked.Increment(ref _packetsRejectedUnauthorized);
            return;
        }

        if (validator is null || validator.Validate(env) != AudioRejectionReason.None)
        {
            Interlocked.Increment(ref _packetsRejectedUnauthorized);
            return;
        }

        switch (env.Type)
        {
            case AudioMessageType.PermissionRequest when isHost:
                if (PermissionState != RemoteAudioShareState.Enabled)
                {
                    SetPermissionState(RemoteAudioShareState.Requested, env.Reason ?? "Viewer requested remote system audio.");
                    PermissionRequested?.Invoke(this, string.IsNullOrWhiteSpace(env.Reason)
                        ? "Viewer is requesting host system audio streaming."
                        : env.Reason);
                }
                break;

            case AudioMessageType.PermissionGrant when !isHost:
                await AuthorizeAndStartViewerAsync(
                    currentSessionId,
                    string.IsNullOrWhiteSpace(env.Reason) ? "Host enabled remote system audio." : env.Reason,
                    cancellationToken).ConfigureAwait(false);
                break;

            case AudioMessageType.PermissionDeny:
                await RevokeInternalAsync(
                    currentSessionId,
                    string.IsNullOrWhiteSpace(env.Reason) ? "Host denied remote audio request." : env.Reason,
                    RemoteAudioShareState.Disabled,
                    sendSignal: false,
                    AudioMessageType.PermissionDeny,
                    cancellationToken).ConfigureAwait(false);
                break;

            case AudioMessageType.PermissionRevoke:
                await RevokeInternalAsync(
                    currentSessionId,
                    string.IsNullOrWhiteSpace(env.Reason) ? "Remote system audio stopped by peer." : env.Reason,
                    RemoteAudioShareState.Revoked,
                    sendSignal: false,
                    AudioMessageType.PermissionRevoke,
                    cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    public void HandleIncomingAudioPacket(EncodedAudioPacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);

        Guid currentSession;
        bool authorized;
        lock (_sync)
        {
            currentSession = _sessionId;
            authorized = !_disposed &&
                         !_isHostRole &&
                         PermissionState == RemoteAudioShareState.Enabled &&
                         _authorizedSessionId == currentSession &&
                         currentSession != Guid.Empty;
        }

        if (!authorized || packet.Payload.IsEmpty || packet.Payload.Length > MaxOpusPacketBytes)
        {
            Interlocked.Increment(ref _packetsRejectedUnauthorized);
            return;
        }

        Interlocked.Increment(ref _packetsReceived);

        short[] pcmShorts = new short[TargetSampleRate / 50 * TargetChannels]; // 960 * 2 = 1920 samples (20 ms)
        try
        {
            int decodedPerChannel = _audioCodec.Decode(packet.Payload.Span, pcmShorts);
            if (decodedPerChannel <= 0)
            {
                return;
            }

            Interlocked.Increment(ref _framesDecoded);
            int totalShorts = decodedPerChannel * TargetChannels;
            ReadOnlySpan<byte> pcmBytes = MemoryMarshal.AsBytes(pcmShorts.AsSpan(0, totalShorts));
            _playbackService.SubmitPcmFrame(pcmBytes, TargetSampleRate, TargetChannels);
            Interlocked.Increment(ref _framesPlayed);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _framesDroppedOverflow);
            _logger.LogDebug(ex, "Opus decode failed for incoming audio frame.");
        }
    }

    public AudioSyncMetrics GetMetrics()
    {
        bool muted;
        double vol;
        lock (_sync)
        {
            muted = _isMuted;
            vol = _volume;
        }

        return new AudioSyncMetrics(
            Interlocked.Read(ref _framesCaptured),
            Interlocked.Read(ref _framesEncoded),
            Interlocked.Read(ref _packetsSent),
            Interlocked.Read(ref _packetsReceived),
            Interlocked.Read(ref _framesDecoded),
            Interlocked.Read(ref _framesPlayed),
            Interlocked.Read(ref _packetsRejectedUnauthorized),
            Interlocked.Read(ref _framesDroppedOverflow),
            muted,
            vol);
    }

    private void OnLocalPcmFrameCaptured(object? sender, AudioPcmFrameEventArgs e)
    {
        Func<EncodedAudioPacket, CancellationToken, ValueTask>? sendAudio;
        lock (_sync)
        {
            if (_disposed ||
                !_isHostRole ||
                PermissionState != RemoteAudioShareState.Enabled ||
                _authorizedSessionId != _sessionId ||
                _sessionId == Guid.Empty)
            {
                return;
            }

            sendAudio = _sendAudioPacketAsync;
        }

        if (sendAudio is null || e.PcmInterleavedS16.Length == 0)
        {
            return;
        }

        Interlocked.Increment(ref _framesCaptured);

        try
        {
            ReadOnlySpan<short> pcmShorts = MemoryMarshal.Cast<byte, short>(e.PcmInterleavedS16);
            byte[] encodedBuf = new byte[MaxOpusPacketBytes];
            int encodedLen = _audioCodec.Encode(pcmShorts, encodedBuf);
            if (encodedLen <= 0)
            {
                return;
            }

            Interlocked.Increment(ref _framesEncoded);
            uint rtpDuration = (uint)(TargetSampleRate / 50); // 960 RTP timestamp units for 20 ms @ 48 kHz
            var pkt = new EncodedAudioPacket(
                encodedBuf.AsMemory(0, encodedLen),
                rtpDuration,
                TargetSampleRate,
                TargetChannels,
                e.CapturedAtTicks);

            ValueTask vt = sendAudio(pkt, CancellationToken.None);
            if (!vt.IsCompletedSuccessfully)
            {
                _ = vt.AsTask();
            }

            Interlocked.Increment(ref _packetsSent);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _framesDroppedOverflow);
            _logger.LogDebug(ex, "Opus encode/send failure during audio capture.");
        }
    }

    private async Task AuthorizeAndStartHostAsync(Guid sessionId, string reason, bool sendSignal, CancellationToken ct)
    {
        try
        {
            _audioCodec.Reset();
            await _captureService.StartCaptureAsync(TargetSampleRate, TargetChannels, FrameDurationMs, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to start host WASAPI loopback capture.");
            await RevokeInternalAsync(
                sessionId,
                $"Host audio capture unavailable: {ex.Message}",
                RemoteAudioShareState.Revoked,
                sendSignal: true,
                AudioMessageType.PermissionRevoke,
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        lock (_sync)
        {
            if (_disposed || _sessionId != sessionId)
            {
                _ = _captureService.StopCaptureAsync(CancellationToken.None);
                return;
            }

            _authorizedSessionId = sessionId;
        }

        SetPermissionState(RemoteAudioShareState.Enabled, reason);
        if (sendSignal)
        {
            await SendControlAsync(AudioMessageType.PermissionGrant, reason, ct).ConfigureAwait(false);
        }
    }

    private async Task AuthorizeAndStartViewerAsync(Guid sessionId, string reason, CancellationToken ct)
    {
        try
        {
            _audioCodec.Reset();
            bool muted;
            double vol;
            lock (_sync)
            {
                muted = _isMuted;
                vol = _volume;
            }

            _playbackService.SetVolume(vol);
            _playbackService.SetMuted(muted);
            await _playbackService.StartPlaybackAsync(TargetSampleRate, TargetChannels, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to start viewer WASAPI audio playback.");
            await RevokeInternalAsync(
                sessionId,
                $"Viewer audio playback unavailable: {ex.Message}",
                RemoteAudioShareState.Revoked,
                sendSignal: true,
                AudioMessageType.PermissionRevoke,
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        lock (_sync)
        {
            if (_disposed || _sessionId != sessionId)
            {
                _ = _playbackService.StopPlaybackAsync(CancellationToken.None);
                return;
            }

            _authorizedSessionId = sessionId;
        }

        SetPermissionState(RemoteAudioShareState.Enabled, reason);
    }

    private async Task RevokeInternalAsync(
        Guid sessionId,
        string reason,
        RemoteAudioShareState newState,
        bool sendSignal,
        AudioMessageType signalType,
        CancellationToken ct)
    {
        lock (_sync)
        {
            if (_sessionId != sessionId)
            {
                return;
            }

            _authorizedSessionId = null;
        }

        SetPermissionState(newState, reason);
        await StopAudioIoSafeAsync().ConfigureAwait(false);

        if (sendSignal)
        {
            await SendControlAsync(signalType, reason, ct).ConfigureAwait(false);
        }
    }

    private async Task StopAudioIoSafeAsync()
    {
        try
        {
            if (_captureService.IsCapturing)
            {
                await _captureService.StopCaptureAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error stopping audio capture service.");
        }

        try
        {
            if (_playbackService.IsPlaying)
            {
                await _playbackService.StopPlaybackAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error stopping audio playback service.");
        }
    }

    private ValueTask SendControlAsync(AudioMessageType type, string reason, CancellationToken ct)
    {
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? sender;
        Guid sessionId;
        lock (_sync)
        {
            if (_disposed || _sessionId == Guid.Empty || _sendControlPacketAsync is null)
            {
                return ValueTask.CompletedTask;
            }

            sender = _sendControlPacketAsync;
            sessionId = _sessionId;
        }

        ulong seq = Interlocked.Increment(ref _outboundControlSeq);
        byte[] packet = AudioProtocol.EncodeControl(type, sessionId, seq, reason);
        return sender(packet, ct);
    }

    private void SetPermissionState(RemoteAudioShareState state, string reason)
    {
        PermissionState = state;
        PermissionStateChanged?.Invoke(this, new RemoteAudioStateChangedEventArgs(_sessionId, state, reason));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _captureService.PcmFrameCaptured -= OnLocalPcmFrameCaptured;

        lock (_sync)
        {
            _authorizedSessionId = null;
        }

        PermissionState = RemoteAudioShareState.Disabled;
        await StopAudioIoSafeAsync().ConfigureAwait(false);
        await _captureService.DisposeAsync().ConfigureAwait(false);
        await _playbackService.DisposeAsync().ConfigureAwait(false);
        _audioCodec.Dispose();
    }
}
