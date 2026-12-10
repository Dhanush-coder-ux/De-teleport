using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RemoteX.Backend.Services;
using RemoteX.Contracts.Engines;
using RemoteX.Contracts.Services;
using RemoteX.Core.Errors;
using RemoteX.Core.Results;

namespace RemoteX.Backend.Signaling;

public sealed class BackendSignalingClient : IBackendSignalingClient
{
    private const int MaxReceiveBytes = 128 * 1024;

    private readonly IBackendApiClient _apiClient;
    private readonly IBackendDeviceService _deviceService;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<BackendSignalingClient> _logger;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, BackendSignalingChannel> _channels = new();

    private ClientWebSocket? _socket;
    private CancellationTokenSource? _sessionCts;
    private Task? _receiveLoopTask;
    private Task? _heartbeatLoopTask;
    private bool _manualDisconnect;
    private int _disposed;

    public BackendSignalingClient(
        IBackendApiClient apiClient,
        IBackendDeviceService deviceService,
        ILoggerFactory loggerFactory)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _deviceService = deviceService ?? throw new ArgumentNullException(nameof(deviceService));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _logger = loggerFactory.CreateLogger<BackendSignalingClient>();
    }

    public BackendConnectionState ConnectionState { get; private set; } = BackendConnectionState.Disconnected;

    public event EventHandler<BackendConnectionState>? ConnectionStateChanged;
    public event EventHandler<BackendIncomingInvite>? IncomingSessionInviteReceived;
    public event EventHandler<(Guid SessionId, string HostName)>? SessionAcceptedReceived;
    public event EventHandler<(Guid SessionId, string Reason)>? SessionRejectedReceived;
    public event EventHandler<(Guid SessionId, string Reason)>? SessionEndedReceived;
    public event EventHandler<(Guid? SessionId, string Code, string Message)>? SignalingErrorReceived;
    public event EventHandler<(Guid SessionId, string Sdp)>? OfferSdpReceived;
    public event EventHandler<(Guid SessionId, string Sdp)>? AnswerSdpReceived;
    public event EventHandler<(Guid SessionId, IceCandidateInfo Candidate)>? IceCandidateReceived;

    public async Task<OperationResult> ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed != 0)
        {
            return OperationResult.Failure(ErrorCode.TransportFailure, "Signaling client disposed.");
        }

        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (ConnectionState == BackendConnectionState.Connected && _socket?.State == WebSocketState.Open)
            {
                return OperationResult.Success();
            }

            _manualDisconnect = false;
            SetState(BackendConnectionState.Connecting);

            OperationResult openResult = await OpenSocketOnceAsync(cancellationToken).ConfigureAwait(false);
            if (openResult.IsFailure)
            {
                SetState(BackendConnectionState.Faulted);
                return openResult;
            }

            return OperationResult.Success();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SetState(BackendConnectionState.Disconnected);
            throw;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _manualDisconnect = true;
        await CloseSocketInternalAsync("Client disconnected.", cancellationToken).ConfigureAwait(false);
        SetState(BackendConnectionState.Disconnected);
    }

    public async Task<OperationResult> SendEnvelopeAsync(
        BackendSignalingEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        ClientWebSocket? ws = _socket;
        if (ws is null || ws.State != WebSocketState.Open)
        {
            return OperationResult.Failure(
                ErrorCode.TransportFailure,
                "WebSocket signaling is not connected.",
                "Not connected to centralized signaling server.",
                isTransient: true);
        }

        string json = JsonSerializer.Serialize(envelope, BackendJson.SnakeCaseOptions);
        byte[] bytes = Encoding.UTF8.GetBytes(json);

        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_socket?.State != WebSocketState.Open)
            {
                return OperationResult.Failure(ErrorCode.TransportFailure, "Signaling socket closed.", isTransient: true);
            }

            await _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
            return OperationResult.Success();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send WebSocket signaling envelope type {Type}", envelope.Type);
            return OperationResult.Failure(ErrorCode.TransportFailure, "WebSocket send failed.", isTransient: true);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    public ISignalingChannel CreateSessionChannel(Guid sessionId)
    {
        return _channels.GetOrAdd(sessionId, id =>
            new BackendSignalingChannel(this, id, () => _channels.TryRemove(id, out _)));
    }

    private async Task<OperationResult> OpenSocketOnceAsync(CancellationToken ct)
    {
        OperationResult<string> tokenRes = await _deviceService.GetValidDeviceTokenAsync(ct).ConfigureAwait(false);
        if (tokenRes.IsFailure || string.IsNullOrWhiteSpace(tokenRes.Value))
        {
            SetState(BackendConnectionState.Unauthorized);
            return OperationResult.Failure(tokenRes.Error!);
        }

        Uri wsUri = BuildWebSocketUri(_apiClient.BaseAddress);
        var ws = new ClientWebSocket();
        ws.Options.CollectHttpResponseDetails = true;
        ws.Options.SetRequestHeader("Authorization", $"Bearer {tokenRes.Value}");
        ws.Options.AddSubProtocol("remotex-v1");
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);

        try
        {
            await ws.ConnectAsync(wsUri, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ws.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            bool routeMissing = ws.HttpStatusCode == System.Net.HttpStatusCode.NotFound;
            ws.Dispose();
            _logger.LogWarning(ex, "WebSocket handshake failed for {Uri}", wsUri);
            return OperationResult.Failure(
                ErrorCode.TransportFailure,
                "WebSocket handshake failed.",
                routeMissing
                    ? "The server returned 404 for online signaling. Check WebSocket forwarding in its reverse proxy."
                    : $"Could not connect WebSocket signaling to {wsUri}.",
                isTransient: true);
        }

        _sessionCts?.Cancel();
        _sessionCts?.Dispose();
        _sessionCts = new CancellationTokenSource();
        _socket = ws;
        SetState(BackendConnectionState.Connected);

        _receiveLoopTask = Task.Run(() => RunReceiveLoopAsync(ws, _sessionCts.Token));
        _heartbeatLoopTask = Task.Run(() => RunHeartbeatLoopAsync(_sessionCts.Token));
        _logger.LogInformation("Connected to centralized WebSocket signaling at {Uri}", wsUri);
        return OperationResult.Success();
    }

    private async Task RunHeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                OperationResult pingRes = await SendEnvelopeAsync(
                    new BackendSignalingEnvelope { Type = "heartbeat.ping" },
                    ct).ConfigureAwait(false);
                if (pingRes.IsFailure && _socket?.State != WebSocketState.Open)
                {
                    _logger.LogWarning("Signaling heartbeat detected dead socket; aborting to trigger reconnect.");
                    try { _socket?.Abort(); } catch { /* ignore */ }
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }
    }

    private async Task RunReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        byte[] buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();

        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }
                    if (ms.Length + result.Count > MaxReceiveBytes)
                    {
                        throw new InvalidDataException("Incoming signaling message exceeds safety limit.");
                    }
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Text && ms.Length > 0)
                {
                    string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    DispatchIncomingJson(json);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Centralized WebSocket receive loop ended.");
        }

        if (!_manualDisconnect && _disposed == 0)
        {
            _ = Task.Run(ReconnectWithBackoffAsync);
        }
    }

    private async Task ReconnectWithBackoffAsync()
    {
        int[] delaysSec = [1, 2, 4, 8, 15];
        int attempt = 0;

        while (!_manualDisconnect && _disposed == 0)
        {
            SetState(BackendConnectionState.Reconnecting);
            int delay = delaysSec[Math.Min(attempt, delaysSec.Length - 1)];
            attempt++;

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delay)).ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            if (_manualDisconnect || _disposed != 0)
            {
                return;
            }

            await _connectGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_manualDisconnect || _disposed != 0)
                {
                    return;
                }
                if (_socket?.State == WebSocketState.Open)
                {
                    SetState(BackendConnectionState.Connected);
                    return;
                }

                OperationResult res = await OpenSocketOnceAsync(CancellationToken.None).ConfigureAwait(false);
                if (res.IsSuccess)
                {
                    return;
                }
            }
            finally
            {
                _connectGate.Release();
            }
        }
    }

    private void DispatchIncomingJson(string json)
    {
        BackendSignalingEnvelope? env;
        try
        {
            env = JsonSerializer.Deserialize<BackendSignalingEnvelope>(json, BackendJson.SnakeCaseOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ignored malformed backend signaling JSON.");
            return;
        }

        if (env is null)
        {
            return;
        }

        switch (env.Type)
        {
            case "session.invite" when env.SessionId is Guid sid:
            {
                Guid viewerId = TryGetGuid(env.Payload, "viewer_device_id");
                string viewerCode = TryGetString(env.Payload, "viewer_device_code") ?? "000-000-000";
                string viewerName = TryGetString(env.Payload, "viewer_name") ?? "Remote Viewer";
                DateTimeOffset expiresAt = TryGetDateTimeOffset(env.Payload, "expires_at") ?? DateTimeOffset.UtcNow.AddSeconds(45);
                string? accessCode = TryGetString(env.Payload, "access_code");
                IncomingSessionInviteReceived?.Invoke(this, new BackendIncomingInvite(sid, viewerId, viewerCode, viewerName, expiresAt, accessCode));
                break;
            }
            case "session.accept" when env.SessionId is Guid sid:
            {
                // The host starts negotiation immediately after accepting a valid access code.
                // Keep signaling that arrives before the viewer finishes creating its session.
                CreateSessionChannel(sid);
                string hostName = TryGetString(env.Payload, "host_name") ?? "Remote Host";
                SessionAcceptedReceived?.Invoke(this, (sid, hostName));
                break;
            }
            case "session.reject" when env.SessionId is Guid sid:
            {
                string reason = TryGetString(env.Payload, "reason") ?? "Session rejected by host.";
                SessionRejectedReceived?.Invoke(this, (sid, reason));
                break;
            }
            case "session.end" or "session.cancel" when env.SessionId is Guid sid:
            {
                string reason = TryGetString(env.Payload, "reason") ?? "Remote peer ended session.";
                SessionEndedReceived?.Invoke(this, (sid, reason));
                if (_channels.TryGetValue(sid, out BackendSignalingChannel? ch))
                {
                    ch.DispatchOrBufferDisconnect(reason);
                }
                break;
            }
            case "webrtc.offer" when env.SessionId is Guid sid:
            {
                string? sdp = TryGetString(env.Payload, "sdp");
                if (!string.IsNullOrWhiteSpace(sdp))
                {
                    OfferSdpReceived?.Invoke(this, (sid, sdp));
                    if (_channels.TryGetValue(sid, out BackendSignalingChannel? ch))
                    {
                        ch.DispatchOrBufferOffer(sdp);
                    }
                }
                break;
            }
            case "webrtc.answer" when env.SessionId is Guid sid:
            {
                string? sdp = TryGetString(env.Payload, "sdp");
                if (!string.IsNullOrWhiteSpace(sdp))
                {
                    AnswerSdpReceived?.Invoke(this, (sid, sdp));
                    if (_channels.TryGetValue(sid, out BackendSignalingChannel? ch))
                    {
                        ch.DispatchOrBufferAnswer(sdp);
                    }
                }
                break;
            }
            case "webrtc.ice_candidate" when env.SessionId is Guid sid:
            {
                string? candidate = TryGetString(env.Payload, "candidate");
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    string sdpMid = TryGetString(env.Payload, "sdp_mid") ?? "0";
                    int mLine = TryGetInt(env.Payload, "sdp_mline_index");
                    var info = new IceCandidateInfo(candidate, sdpMid, mLine);
                    IceCandidateReceived?.Invoke(this, (sid, info));
                    if (_channels.TryGetValue(sid, out BackendSignalingChannel? ch))
                    {
                        ch.DispatchOrBufferCandidate(info);
                    }
                }
                break;
            }
            case "session.error":
            {
                string code = TryGetString(env.Payload, "code") ?? "SIGNALING_ERROR";
                string msg = TryGetString(env.Payload, "message") ?? "Signaling error.";
                SignalingErrorReceived?.Invoke(this, (env.SessionId, code, msg));
                break;
            }
        }
    }

    private async Task CloseSocketInternalAsync(string reason, CancellationToken ct)
    {
        _sessionCts?.Cancel();
        ClientWebSocket? ws = Interlocked.Exchange(ref _socket, null);
        if (ws is not null)
        {
            try
            {
                if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, ct).ConfigureAwait(false);
                }
            }
            catch { /* ignore */ }
            finally { ws.Dispose(); }
        }

        if (_receiveLoopTask is not null)
        {
            try { await _receiveLoopTask.ConfigureAwait(false); } catch { /* ignore */ }
            _receiveLoopTask = null;
        }
        if (_heartbeatLoopTask is not null)
        {
            try { await _heartbeatLoopTask.ConfigureAwait(false); } catch { /* ignore */ }
            _heartbeatLoopTask = null;
        }
    }

    private void SetState(BackendConnectionState state)
    {
        if (ConnectionState != state)
        {
            ConnectionState = state;
            ConnectionStateChanged?.Invoke(this, state);
        }
    }

    private static Uri BuildWebSocketUri(Uri httpBase)
    {
        var builder = new UriBuilder(httpBase)
        {
            Scheme = httpBase.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? "wss" : "ws",
            Path = "/api/v1/signaling/ws",
            Query = string.Empty
        };
        return builder.Uri;
    }

    private static string? TryGetString(Dictionary<string, JsonElement> payload, string key)
        => payload.TryGetValue(key, out JsonElement elem) && elem.ValueKind == JsonValueKind.String ? elem.GetString() : null;

    private static int TryGetInt(Dictionary<string, JsonElement> payload, string key)
        => payload.TryGetValue(key, out JsonElement elem) && elem.TryGetInt32(out int v) ? v : 0;

    private static Guid TryGetGuid(Dictionary<string, JsonElement> payload, string key)
        => Guid.TryParse(TryGetString(payload, key), out Guid parsed) ? parsed : Guid.Empty;

    private static DateTimeOffset? TryGetDateTimeOffset(Dictionary<string, JsonElement> payload, string key)
        => DateTimeOffset.TryParse(TryGetString(payload, key), out DateTimeOffset dt) ? dt : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _manualDisconnect = true;
        await CloseSocketInternalAsync("Disposed.", CancellationToken.None).ConfigureAwait(false);
        _sessionCts?.Dispose();
        _connectGate.Dispose();
        _sendGate.Dispose();
    }
}

/// <summary>
/// Per-session adapter implementing <see cref="ISignalingChannel"/> over centralized WebSocket signaling,
/// preserving exact buffering/replay guarantees expected by <see cref="RemoteX.WebRTC.StreamingSessionCoordinator"/>.
/// </summary>
internal sealed class BackendSignalingChannel : ISignalingChannel
{
    private readonly BackendSignalingClient _client;
    private readonly Action _onDispose;
    private readonly object _lock = new();
    private readonly List<IceCandidateInfo> _bufferedCandidates = [];
    private string? _bufferedOffer;
    private string? _bufferedAnswer;
    private string? _bufferedDisconnectReason;
    private bool _signalsDeliveredOnce;
    private int _disposed;

    public BackendSignalingChannel(BackendSignalingClient client, Guid sessionId, Action onDispose)
    {
        _client = client;
        SessionId = sessionId;
        _onDispose = onDispose;
    }

    public Guid SessionId { get; }

    public event EventHandler<string>? OfferSdpReceived;
    public event EventHandler<string>? AnswerSdpReceived;
    public event EventHandler<IceCandidateInfo>? IceCandidateReceived;
    public event EventHandler<string>? RemoteDisconnected;

    public void ReplayPendingSignals()
    {
        string? offer;
        string? answer;
        List<IceCandidateInfo> candidates;
        string? disconnect;

        lock (_lock)
        {
            _signalsDeliveredOnce = true;
            offer = _bufferedOffer;
            _bufferedOffer = null;
            answer = _bufferedAnswer;
            _bufferedAnswer = null;
            candidates = [.. _bufferedCandidates];
            _bufferedCandidates.Clear();
            disconnect = _bufferedDisconnectReason;
            _bufferedDisconnectReason = null;
        }

        if (!string.IsNullOrWhiteSpace(offer)) OfferSdpReceived?.Invoke(this, offer);
        if (!string.IsNullOrWhiteSpace(answer)) AnswerSdpReceived?.Invoke(this, answer);
        foreach (IceCandidateInfo c in candidates) IceCandidateReceived?.Invoke(this, c);
        if (!string.IsNullOrWhiteSpace(disconnect)) RemoteDisconnected?.Invoke(this, disconnect);
    }

    public async Task SendOfferAsync(string sdp, CancellationToken ct = default)
        => await _client.SendEnvelopeAsync(new BackendSignalingEnvelope
        {
            Type = "webrtc.offer",
            SessionId = SessionId,
            Payload = new Dictionary<string, JsonElement>
            {
                ["sdp"] = JsonSerializer.SerializeToElement(sdp),
                ["sdp_type"] = JsonSerializer.SerializeToElement("offer")
            }
        }, ct).ConfigureAwait(false);

    public async Task SendAnswerAsync(string sdp, CancellationToken ct = default)
        => await _client.SendEnvelopeAsync(new BackendSignalingEnvelope
        {
            Type = "webrtc.answer",
            SessionId = SessionId,
            Payload = new Dictionary<string, JsonElement>
            {
                ["sdp"] = JsonSerializer.SerializeToElement(sdp),
                ["sdp_type"] = JsonSerializer.SerializeToElement("answer")
            }
        }, ct).ConfigureAwait(false);

    public async Task SendIceCandidateAsync(IceCandidateInfo candidate, CancellationToken ct = default)
        => await _client.SendEnvelopeAsync(new BackendSignalingEnvelope
        {
            Type = "webrtc.ice_candidate",
            SessionId = SessionId,
            Payload = new Dictionary<string, JsonElement>
            {
                ["candidate"] = JsonSerializer.SerializeToElement(candidate.Candidate),
                ["sdp_mid"] = JsonSerializer.SerializeToElement(candidate.SdpMid),
                ["sdp_mline_index"] = JsonSerializer.SerializeToElement(candidate.SdpMLineIndex)
            }
        }, ct).ConfigureAwait(false);

    public async Task SendSessionEndAsync(string reason, CancellationToken ct = default)
    {
        try
        {
            await _client.SendEnvelopeAsync(new BackendSignalingEnvelope
            {
                Type = "session.end",
                SessionId = SessionId,
                Payload = new Dictionary<string, JsonElement>
                {
                    ["reason"] = JsonSerializer.SerializeToElement(reason)
                }
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            // Ignore errors during disconnect
        }
    }

    internal void DispatchOrBufferOffer(string sdp)
    {
        bool dispatch;
        lock (_lock)
        {
            dispatch = _signalsDeliveredOnce && OfferSdpReceived is not null;
            if (!dispatch) _bufferedOffer = sdp;
        }
        if (dispatch) OfferSdpReceived?.Invoke(this, sdp);
    }

    internal void DispatchOrBufferAnswer(string sdp)
    {
        bool dispatch;
        lock (_lock)
        {
            dispatch = _signalsDeliveredOnce && AnswerSdpReceived is not null;
            if (!dispatch) _bufferedAnswer = sdp;
        }
        if (dispatch) AnswerSdpReceived?.Invoke(this, sdp);
    }

    internal void DispatchOrBufferCandidate(IceCandidateInfo candidate)
    {
        bool dispatch;
        lock (_lock)
        {
            dispatch = _signalsDeliveredOnce && IceCandidateReceived is not null;
            if (!dispatch) _bufferedCandidates.Add(candidate);
        }
        if (dispatch) IceCandidateReceived?.Invoke(this, candidate);
    }

    internal void DispatchOrBufferDisconnect(string reason)
    {
        bool dispatch;
        lock (_lock)
        {
            dispatch = RemoteDisconnected is not null;
            if (!dispatch) _bufferedDisconnectReason = reason;
        }
        if (dispatch) RemoteDisconnected?.Invoke(this, reason);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _onDispose();
        }
        return ValueTask.CompletedTask;
    }
}
