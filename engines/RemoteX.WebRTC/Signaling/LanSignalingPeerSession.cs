using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Engines;
using RemoteX.Contracts.Services;
using RemoteX.Core.Errors;
using RemoteX.Core.Results;
using RemoteX.Core.Security;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;

namespace RemoteX.WebRTC.Signaling;

/// <summary>
/// TLS-encrypted peer-to-peer LAN signaling channel enforcing single-use pairing code verification,
/// explicit host approval, and constant-time per-session authorization tokens before SDP/ICE exchange.
/// Never logs pairing codes or session auth tokens.
/// </summary>
public sealed class LanSignalingSession : ISignalingChannel
{
    private const int MaxFrameBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly SslStream _sslStream;
    private readonly TcpClient _tcpClient;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _readCts = new();
    private Task? _readLoopTask;
    private int _disposed;

    internal LanSignalingSession(
        TcpClient tcpClient,
        SslStream sslStream,
        Guid sessionId,
        string sessionAuthToken,
        ILogger logger)
    {
        _tcpClient = tcpClient;
        _sslStream = sslStream;
        SessionId = sessionId;
        _sessionAuthToken = sessionAuthToken;
        _logger = logger;
    }

    private readonly object _bufferLock = new();
    private string? _bufferedOffer;
    private string? _bufferedAnswer;
    private readonly List<IceCandidateInfo> _bufferedCandidates = [];
    private string? _bufferedDisconnectReason;
    private bool _signalsDeliveredOnce;

    private string _sessionAuthToken;
    public Guid SessionId { get; internal set; }

    public event EventHandler<string>? OfferSdpReceived;
    public event EventHandler<string>? AnswerSdpReceived;
    public event EventHandler<IceCandidateInfo>? IceCandidateReceived;
    public event EventHandler<string>? RemoteDisconnected;

    public void StartReadLoop()
    {
        _readLoopTask = Task.Run(() => ReadLoopAsync(_readCts.Token));
    }

    /// <summary>
    /// Delivers any SDP Offer, Answer, or ICE candidates that arrived before WebRTC signaling handlers subscribed.
    /// </summary>
    public void ReplayPendingSignals()
    {
        string? offer;
        string? answer;
        List<IceCandidateInfo> candidates;
        string? disconnect;

        lock (_bufferLock)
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

        if (!string.IsNullOrWhiteSpace(offer))
        {
            OfferSdpReceived?.Invoke(this, offer);
        }

        if (!string.IsNullOrWhiteSpace(answer))
        {
            AnswerSdpReceived?.Invoke(this, answer);
        }

        foreach (IceCandidateInfo c in candidates)
        {
            IceCandidateReceived?.Invoke(this, c);
        }

        if (!string.IsNullOrWhiteSpace(disconnect))
        {
            RemoteDisconnected?.Invoke(this, disconnect);
        }
    }

    internal bool VerifyToken(Guid sessionId, string? token)
        => sessionId == SessionId &&
           !string.IsNullOrEmpty(_sessionAuthToken) &&
           CryptoUtilities.FixedTimeEquals(_sessionAuthToken, token);

    public async Task SendOfferAsync(string sdp, CancellationToken ct = default)
        => await SendEnvelopeAsync(new LanSignalingEnvelope
        {
            Type = SignalingMessageType.OfferSdp,
            SessionId = SessionId,
            SessionAuthToken = _sessionAuthToken,
            Sdp = sdp
        }, ct).ConfigureAwait(false);

    public async Task SendAnswerAsync(string sdp, CancellationToken ct = default)
        => await SendEnvelopeAsync(new LanSignalingEnvelope
        {
            Type = SignalingMessageType.AnswerSdp,
            SessionId = SessionId,
            SessionAuthToken = _sessionAuthToken,
            Sdp = sdp
        }, ct).ConfigureAwait(false);

    public async Task SendIceCandidateAsync(IceCandidateInfo candidate, CancellationToken ct = default)
        => await SendEnvelopeAsync(new LanSignalingEnvelope
        {
            Type = SignalingMessageType.IceCandidate,
            SessionId = SessionId,
            SessionAuthToken = _sessionAuthToken,
            Candidate = candidate.Candidate,
            SdpMid = candidate.SdpMid,
            SdpMLineIndex = candidate.SdpMLineIndex
        }, ct).ConfigureAwait(false);

    public async Task SendSessionEndAsync(string reason, CancellationToken ct = default)
    {
        try
        {
            await SendEnvelopeAsync(new LanSignalingEnvelope
            {
                Type = SignalingMessageType.SessionEnd,
                SessionId = SessionId,
                SessionAuthToken = _sessionAuthToken,
                Reason = reason
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            // Ignore write errors during shutdown
        }
    }

    internal async Task SendEnvelopeAsync(LanSignalingEnvelope envelope, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WriteFrameAsync(_sslStream, envelope, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                LanSignalingEnvelope? msg = await ReadFrameAsync(_sslStream, ct).ConfigureAwait(false);
                if (msg is null)
                {
                    RemoteDisconnected?.Invoke(this, "Signaling connection closed by remote peer.");
                    break;
                }

                if (!VerifyToken(msg.SessionId, msg.SessionAuthToken))
                {
                    _logger.LogWarning("Rejected unauthenticated signaling message type {Type} on session {SessionId}", msg.Type, SessionId);
                    RemoteDisconnected?.Invoke(this, "Rejected unauthenticated signaling packet.");
                    break;
                }

                switch (msg.Type)
                {
                    case SignalingMessageType.OfferSdp when !string.IsNullOrWhiteSpace(msg.Sdp):
                        DispatchOrBufferOffer(msg.Sdp);
                        break;
                    case SignalingMessageType.AnswerSdp when !string.IsNullOrWhiteSpace(msg.Sdp):
                        DispatchOrBufferAnswer(msg.Sdp);
                        break;
                    case SignalingMessageType.IceCandidate when !string.IsNullOrWhiteSpace(msg.Candidate):
                        DispatchOrBufferCandidate(new IceCandidateInfo(msg.Candidate, msg.SdpMid ?? "0", msg.SdpMLineIndex));
                        break;
                    case SignalingMessageType.SessionEnd:
                        DispatchOrBufferDisconnect(msg.Reason ?? "Remote peer ended the session.");
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on dispose
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "LAN signaling channel ended for session {SessionId}", SessionId);
            DispatchOrBufferDisconnect("Signaling connection lost.");
        }
    }

    private void DispatchOrBufferOffer(string sdp)
    {
        bool dispatch;
        lock (_bufferLock)
        {
            dispatch = _signalsDeliveredOnce && OfferSdpReceived is not null;
            if (!dispatch)
            {
                _bufferedOffer = sdp;
            }
        }
        if (dispatch) OfferSdpReceived?.Invoke(this, sdp);
    }

    private void DispatchOrBufferAnswer(string sdp)
    {
        bool dispatch;
        lock (_bufferLock)
        {
            dispatch = _signalsDeliveredOnce && AnswerSdpReceived is not null;
            if (!dispatch)
            {
                _bufferedAnswer = sdp;
            }
        }
        if (dispatch) AnswerSdpReceived?.Invoke(this, sdp);
    }

    private void DispatchOrBufferCandidate(IceCandidateInfo candidate)
    {
        bool dispatch;
        lock (_bufferLock)
        {
            dispatch = _signalsDeliveredOnce && IceCandidateReceived is not null;
            if (!dispatch)
            {
                _bufferedCandidates.Add(candidate);
            }
        }
        if (dispatch) IceCandidateReceived?.Invoke(this, candidate);
    }

    private void DispatchOrBufferDisconnect(string reason)
    {
        bool dispatch;
        lock (_bufferLock)
        {
            dispatch = RemoteDisconnected is not null;
            if (!dispatch)
            {
                _bufferedDisconnectReason = reason;
            }
        }
        if (dispatch) RemoteDisconnected?.Invoke(this, reason);
    }

    internal static async Task WriteFrameAsync(Stream stream, LanSignalingEnvelope envelope, CancellationToken ct)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
        if (json.Length > MaxFrameBytes)
        {
            throw new InvalidOperationException("Signaling message exceeds maximum allowed frame size.");
        }

        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, json.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(json, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<LanSignalingEnvelope?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[4];
        int headerRead = await ReadExactAsync(stream, header, ct).ConfigureAwait(false);
        if (headerRead == 0)
        {
            return null;
        }

        int len = BinaryPrimitives.ReadInt32BigEndian(header);
        if (len <= 0 || len > MaxFrameBytes)
        {
            throw new InvalidDataException($"Invalid signaling frame length: {len}");
        }

        byte[] payload = new byte[len];
        int bodyRead = await ReadExactAsync(stream, payload, ct).ConfigureAwait(false);
        if (bodyRead < len)
        {
            return null;
        }

        return JsonSerializer.Deserialize<LanSignalingEnvelope>(payload, JsonOptions);
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return total;
            }
            total += read;
        }
        return total;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _readCts.Cancel();
        try { _sslStream.Dispose(); } catch { /* ignore */ }
        try { _tcpClient.Dispose(); } catch { /* ignore */ }

        if (_readLoopTask is not null)
        {
            try { await _readLoopTask.ConfigureAwait(false); } catch { /* ignore */ }
        }

        _readCts.Dispose();
        _writeGate.Dispose();
    }
}

/// <summary>
/// TLS listener accepting authenticated incoming LAN session requests and enforcing explicit host consent.
/// </summary>
public sealed class AuthenticatedLanSignalingServer : IAsyncDisposable
{
    public const int DefaultPort = 47920;

    private readonly IConnectionRequestService _requestService;
    private readonly IDeviceIdentityService _identityService;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<AuthenticatedLanSignalingServer> _logger;

    private TcpListener? _listener;
    private X509Certificate2? _certificate;
    private CancellationTokenSource? _acceptCts;
    private Task? _acceptTask;

    public AuthenticatedLanSignalingServer(
        IConnectionRequestService requestService,
        IDeviceIdentityService identityService,
        ILoggerFactory loggerFactory)
    {
        _requestService = requestService ?? throw new ArgumentNullException(nameof(requestService));
        _identityService = identityService ?? throw new ArgumentNullException(nameof(identityService));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _logger = loggerFactory.CreateLogger<AuthenticatedLanSignalingServer>();
    }

    public bool IsListening { get; private set; }
    public int ListeningPort { get; private set; }
    public string? CertificateFingerprintSha256 { get; private set; }

    public event EventHandler<LanSignalingSession>? AuthenticatedSessionReady;

    public void Start(int port = DefaultPort)
    {
        if (IsListening)
        {
            return;
        }

        _certificate = CreateEphemeralCertificate();
        CertificateFingerprintSha256 = FormatSha256Fingerprint(_certificate);
        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();
        ListeningPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        IsListening = true;

        _acceptCts = new CancellationTokenSource();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_acceptCts.Token));
        _logger.LogInformation(
            "Authenticated TLS LAN signaling server listening on port {Port} (CertSHA256={Fingerprint})",
            ListeningPort,
            CertificateFingerprintSha256);
    }

    public async Task StopAsync()
    {
        if (!IsListening)
        {
            return;
        }

        IsListening = false;
        _acceptCts?.Cancel();
        try { _listener?.Stop(); } catch { /* ignore */ }

        if (_acceptTask is not null)
        {
            try { await _acceptTask.ConfigureAwait(false); } catch { /* ignore */ }
        }

        _acceptCts?.Dispose();
        _acceptCts = null;
        _certificate?.Dispose();
        _certificate = null;
        _listener = null;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error accepting LAN signaling connection.");
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        SslStream? ssl = null;
        bool handedOff = false;

        try
        {
            if (_certificate is null)
            {
                return;
            }

            ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsServerAsync(
                _certificate,
                clientCertificateRequired: false,
                enabledSslProtocols: SslProtocols.Tls12 | SslProtocols.Tls13,
                checkCertificateRevocation: false).ConfigureAwait(false);

            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeCts.CancelAfter(TimeSpan.FromSeconds(15));

            LanSignalingEnvelope? authMsg = await LanSignalingSession.ReadFrameAsync(ssl, handshakeCts.Token).ConfigureAwait(false);
            if (authMsg is null || authMsg.Type != SignalingMessageType.AuthRequest)
            {
                return;
            }

            // Enforce TargetDeviceId matches this host's local identity
            var localIdentityRes = await _identityService.GetOrCreateIdentityAsync(ct).ConfigureAwait(false);
            if (localIdentityRes.IsFailure || localIdentityRes.Value is null ||
                !_identityService.ValidateDeviceIdFormat(authMsg.TargetDeviceId, out var requestedTargetId) ||
                requestedTargetId != localIdentityRes.Value.DeviceId)
            {
                await LanSignalingSession.WriteFrameAsync(ssl, new LanSignalingEnvelope
                {
                    Type = SignalingMessageType.AuthResponse,
                    Approved = false,
                    Reason = "Target Device ID does not match this host."
                }, ct).ConfigureAwait(false);
                return;
            }

            var peerInfo = new RemoteDeviceInfo(
                default,
                string.IsNullOrWhiteSpace(authMsg.RequesterName) ? $"Peer {authMsg.RequesterDeviceId}" : authMsg.RequesterName,
                authMsg.RequesterOs ?? "Windows",
                authMsg.RequesterAppVersion ?? "0.2.0",
                IsMockPeer: false);

            var reqResult = await _requestService.ReceiveIncomingRequestAsync(
                authMsg.RequesterDeviceId ?? string.Empty,
                authMsg.PairingCode,
                peerInfo,
                isMockSimulation: false,
                ct).ConfigureAwait(false);

            if (reqResult.IsFailure || reqResult.Value is null)
            {
                await LanSignalingSession.WriteFrameAsync(ssl, new LanSignalingEnvelope
                {
                    Type = SignalingMessageType.AuthResponse,
                    Approved = false,
                    Reason = reqResult.Error?.DisplayMessage ?? "Connection request rejected."
                }, ct).ConfigureAwait(false);
                return;
            }

            ConnectionRequest incomingRequest = reqResult.Value;
            var approvalTcs = new TaskCompletionSource<(bool Approved, Guid SessionId, string Reason)>(TaskCreationOptions.RunContinuationsAsynchronously);

            void OnReqUpdated(object? s, ConnectionRequestEventArgs args)
            {
                if (args.Request.RequestId == incomingRequest.RequestId && args.Request.IsTerminal && args.Request.Status != ConnectionRequestStatus.Approved)
                {
                    approvalTcs.TrySetResult((false, Guid.Empty, args.Request.StatusReason ?? "Request declined or expired."));
                }
            }

            void OnSessionStarted(object? s, ConnectionSessionEventArgs args)
            {
                if (args.Session.RequestId == incomingRequest.RequestId)
                {
                    approvalTcs.TrySetResult((true, args.Session.SessionId, "Explicitly approved by host."));
                }
            }

            _requestService.RequestUpdated += OnReqUpdated;
            _requestService.SessionStarted += OnSessionStarted;

            // Handle synchronous approval/rejection if resolved during IncomingRequestReceived
            if (incomingRequest.Status == ConnectionRequestStatus.Approved &&
                _requestService.ActiveSession is { } activeSession &&
                activeSession.RequestId == incomingRequest.RequestId)
            {
                approvalTcs.TrySetResult((true, activeSession.SessionId, "Explicitly approved by host."));
            }
            else if (incomingRequest.IsTerminal && incomingRequest.Status != ConnectionRequestStatus.Approved)
            {
                approvalTcs.TrySetResult((false, Guid.Empty, incomingRequest.StatusReason ?? "Request declined or expired."));
            }

            try
            {
                using var reg = ct.Register(() => approvalTcs.TrySetCanceled(ct));
                var (approved, sessionId, reason) = await approvalTcs.Task.ConfigureAwait(false);

                if (!approved)
                {
                    await LanSignalingSession.WriteFrameAsync(ssl, new LanSignalingEnvelope
                    {
                        Type = SignalingMessageType.AuthResponse,
                        Approved = false,
                        Reason = reason
                    }, ct).ConfigureAwait(false);
                    return;
                }

                string authToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                var localId = await _identityService.GetOrCreateIdentityAsync(ct).ConfigureAwait(false);

                await LanSignalingSession.WriteFrameAsync(ssl, new LanSignalingEnvelope
                {
                    Type = SignalingMessageType.AuthResponse,
                    Approved = true,
                    SessionId = sessionId,
                    SessionAuthToken = authToken,
                    Reason = reason,
                    HostDisplayName = localId.Value?.DeviceAlias ?? "RemoteX Host",
                    HostOs = OperatingSystem.IsWindows() ? "Windows" : "Desktop"
                }, ct).ConfigureAwait(false);

                var signalingSession = new LanSignalingSession(
                    client,
                    ssl,
                    sessionId,
                    authToken,
                    _loggerFactory.CreateLogger<LanSignalingSession>());
                signalingSession.StartReadLoop();
                handedOff = true;
                AuthenticatedSessionReady?.Invoke(this, signalingSession);
            }
            finally
            {
                _requestService.RequestUpdated -= OnReqUpdated;
                _requestService.SessionStarted -= OnSessionStarted;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "LAN signaling handshake failed.");
        }
        finally
        {
            if (!handedOff)
            {
                try { ssl?.Dispose(); } catch { /* ignore */ }
                try { client.Dispose(); } catch { /* ignore */ }
            }
        }
    }

    private static X509Certificate2 CreateEphemeralCertificate()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=RemoteX-LAN-Signaling", ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        foreach (LanInterfaceAddress iface in LanNetworkDiscovery.GetCandidateLanAddresses())
        {
            san.AddIpAddress(iface.Address);
        }
        try
        {
            string hostName = Dns.GetHostName();
            if (!string.IsNullOrWhiteSpace(hostName))
            {
                san.AddDnsName(hostName);
            }
        }
        catch { /* ignore DNS hostname failure */ }
        req.CertificateExtensions.Add(san.Build());

        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 cert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(24));
        byte[] pfx = cert.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
    }

    public static string FormatSha256Fingerprint(X509Certificate2 certificate)
    {
        string hex = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        return string.Join(':', Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2)));
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}

/// <summary>
/// Viewer-side TLS LAN signaling client.
/// </summary>
public static class AuthenticatedLanSignalingClient
{
    public static async Task<OperationResult<(LanSignalingSession Session, LanSignalingEnvelope AuthResponse)>> ConnectAndAuthenticateAsync(
        string host,
        int port,
        string requesterDeviceId,
        string requesterName,
        string targetDeviceId,
        string pairingCode,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken = default,
        string? expectedServerFingerprint = null)
    {
        var tcpClient = new TcpClient();
        SslStream? ssl = null;
        bool handedOff = false;

        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(TimeSpan.FromSeconds(10));
            await tcpClient.ConnectAsync(host, port, connectCts.Token).ConfigureAwait(false);

            ssl = new SslStream(
                tcpClient.GetStream(),
                leaveInnerStreamOpen: false,
                (_, certificate, _, sslPolicyErrors) => ValidateServerCertificate(certificate, sslPolicyErrors, expectedServerFingerprint));

            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                },
                connectCts.Token).ConfigureAwait(false);

            await LanSignalingSession.WriteFrameAsync(ssl, new LanSignalingEnvelope
            {
                Type = SignalingMessageType.AuthRequest,
                RequesterDeviceId = requesterDeviceId,
                TargetDeviceId = targetDeviceId,
                PairingCode = pairingCode,
                RequesterName = requesterName,
                RequesterOs = OperatingSystem.IsWindows() ? "Windows" : "Desktop",
                RequesterAppVersion = "0.3.0"
            }, cancellationToken).ConfigureAwait(false);

            LanSignalingEnvelope? response = await LanSignalingSession.ReadFrameAsync(ssl, cancellationToken).ConfigureAwait(false);
            if (response is null || response.Type != SignalingMessageType.AuthResponse)
            {
                return OperationResult<(LanSignalingSession, LanSignalingEnvelope)>.Failure(
                    ErrorCode.TransportFailure,
                    "Unexpected signaling response.",
                    "Host closed the connection before responding.");
            }

            if (!response.Approved || string.IsNullOrWhiteSpace(response.SessionAuthToken))
            {
                return OperationResult<(LanSignalingSession, LanSignalingEnvelope)>.Failure(
                    ErrorCode.ConnectionRequestRejected,
                    response.Reason ?? "Host rejected the connection.",
                    response.Reason ?? "Connection was declined by the remote host.");
            }

            var session = new LanSignalingSession(
                tcpClient,
                ssl,
                response.SessionId,
                response.SessionAuthToken,
                loggerFactory.CreateLogger<LanSignalingSession>());
            session.StartReadLoop();
            handedOff = true;

            return OperationResult<(LanSignalingSession, LanSignalingEnvelope)>.Success((session, response));
        }
        catch (OperationCanceledException)
        {
            return OperationResult<(LanSignalingSession, LanSignalingEnvelope)>.Failure(
                ErrorCode.ConnectionRequestCancelled,
                "LAN connection cancelled.",
                "Connection attempt was cancelled.");
        }
        catch (Exception ex)
        {
            return OperationResult<(LanSignalingSession, LanSignalingEnvelope)>.Failure(
                ErrorCode.TransportFailure,
                ex.Message,
                $"Could not reach {host}:{port} — {ex.Message}",
                isTransient: true);
        }
        finally
        {
            if (!handedOff)
            {
                try { ssl?.Dispose(); } catch { /* ignore */ }
                try { tcpClient.Dispose(); } catch { /* ignore */ }
            }
        }
    }

    internal static bool ValidateServerCertificate(
        X509Certificate? certificate,
        SslPolicyErrors sslPolicyErrors,
        string? expectedFingerprint)
    {
        if (certificate is null)
        {
            return false;
        }

        using var cert2 = new X509Certificate2(certificate);
        DateTime utcNow = DateTime.UtcNow;
        if (utcNow < cert2.NotBefore.ToUniversalTime() || utcNow > cert2.NotAfter.ToUniversalTime())
        {
            return false;
        }

        // Allow only trusted chain (None) or self-signed untrusted root (RemoteCertificateChainErrors).
        // Reject hostname/IP SAN mismatch when RemoteCertificateNameMismatch occurs unless pinned explicitly.
        bool hasAllowedPolicy = sslPolicyErrors == SslPolicyErrors.None ||
                                sslPolicyErrors == SslPolicyErrors.RemoteCertificateChainErrors;

        if (!string.IsNullOrWhiteSpace(expectedFingerprint))
        {
            string normalizedExpected = NormalizeHex(expectedFingerprint);
            string normalizedActual = cert2.GetCertHashString(HashAlgorithmName.SHA256).ToUpperInvariant();
            return CryptoUtilities.FixedTimeEquals(normalizedActual, normalizedExpected);
        }

        return hasAllowedPolicy;
    }

    private static string NormalizeHex(string input)
        => new(input.Where(Uri.IsHexDigit).Select(char.ToUpperInvariant).ToArray());
}
