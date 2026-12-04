using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Services;
using RemoteX.Contracts.Transport;
using RemoteX.Core.Errors;
using RemoteX.Core.Results;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using RemoteX.Domain.ValueObjects;

namespace RemoteX.Application.Services;

/// <summary>
/// Manages incoming and outgoing remote session requests, explicit host consent,
/// single-use pairing code consumption, expiration, cancellation, and disconnection.
/// </summary>
public sealed class ConnectionRequestService : IConnectionRequestService
{
    private readonly IDeviceIdentityService _deviceIdentityService;
    private readonly IPairingCodeService _pairingCodeService;
    private readonly IConnectionStateService _connectionStateService;
    private readonly ISettingsService _settingsService;
    private readonly IRecentSessionService _recentSessionService;
    private readonly IConnectionTransport _transport;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ConnectionRequestService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private ConnectionRequest? _activeRequest;
    private ConnectionSession? _activeSession;
    private string? _pendingIncomingPairingCode;
    private CancellationTokenSource? _outgoingCts;

    public ConnectionRequestService(
        IDeviceIdentityService deviceIdentityService,
        IPairingCodeService pairingCodeService,
        IConnectionStateService connectionStateService,
        ISettingsService settingsService,
        IRecentSessionService recentSessionService,
        IConnectionTransport transport,
        TimeProvider timeProvider,
        ILogger<ConnectionRequestService> logger)
    {
        _deviceIdentityService = deviceIdentityService ?? throw new ArgumentNullException(nameof(deviceIdentityService));
        _pairingCodeService = pairingCodeService ?? throw new ArgumentNullException(nameof(pairingCodeService));
        _connectionStateService = connectionStateService ?? throw new ArgumentNullException(nameof(connectionStateService));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _recentSessionService = recentSessionService ?? throw new ArgumentNullException(nameof(recentSessionService));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public ConnectionRequest? ActiveRequest => _activeRequest;
    public ConnectionSession? ActiveSession => _activeSession;

    public event EventHandler<ConnectionRequestEventArgs>? IncomingRequestReceived;
    public event EventHandler<ConnectionRequestEventArgs>? RequestUpdated;
    public event EventHandler<ConnectionSessionEventArgs>? SessionStarted;
    public event EventHandler<ConnectionSessionEventArgs>? SessionEnded;

    public async Task<OperationResult<ConnectionRequest>> RequestOutgoingConnectionAsync(
        string targetDeviceIdInput,
        string? pairingCodeInput,
        CancellationToken cancellationToken = default)
    {
        if (!_deviceIdentityService.ValidateDeviceIdFormat(targetDeviceIdInput, out DeviceId targetDeviceId))
        {
            return OperationResult<ConnectionRequest>.Failure(
                ErrorCode.InvalidDeviceId,
                "Invalid target device ID format.",
                "Enter a valid 9-digit RemoteX Device ID (e.g. 482-910-374).");
        }

        if (string.IsNullOrWhiteSpace(pairingCodeInput))
        {
            return OperationResult<ConnectionRequest>.Failure(
                ErrorCode.PairingCodeMissing,
                "Pairing code is required to initiate a session.",
                "Enter the temporary access code shown on the remote device.");
        }

        if (!PairingCode.TryParse(pairingCodeInput, out PairingCode normalizedCode))
        {
            return OperationResult<ConnectionRequest>.Failure(
                ErrorCode.InvalidPairingCode,
                "Invalid pairing code format.",
                "Enter a valid 8-character access code (e.g. K7M9-P2XQ).");
        }

        var identityResult = await _deviceIdentityService.GetOrCreateIdentityAsync(cancellationToken).ConfigureAwait(false);
        if (identityResult.IsFailure || identityResult.Value is null)
        {
            return OperationResult<ConnectionRequest>.Failure(identityResult.Error!);
        }

        DeviceIdentity localIdentity = identityResult.Value;
        if (targetDeviceId == localIdentity.DeviceId)
        {
            return OperationResult<ConnectionRequest>.Failure(
                ErrorCode.SelfConnectionNotAllowed,
                "Cannot connect to the local Device ID.",
                "You cannot start a remote session to your own Device ID.");
        }

        ConnectionRequest request;
        CancellationTokenSource linkedCts;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeSession is not null)
            {
                return OperationResult<ConnectionRequest>.Failure(
                    ErrorCode.SessionAlreadyActive,
                    "An active remote session is already running.",
                    "Disconnect the current session before starting a new connection.");
            }

            if (_activeRequest is { IsTerminal: false })
            {
                return OperationResult<ConnectionRequest>.Failure(
                    ErrorCode.SessionAlreadyActive,
                    "Another connection request is already in progress.",
                    "Wait for or cancel the current connection request first.");
            }

            if (_connectionStateService.CurrentState != ConnectionState.Online)
            {
                return OperationResult<ConnectionRequest>.Failure(
                    ErrorCode.DeviceOffline,
                    $"Cannot connect while state is {_connectionStateService.CurrentState}.",
                    "RemoteX must be Online to initiate a remote connection.");
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            int requestTtlSeconds = _settingsService.CurrentSettings.Sanitize().RequestExpirationSeconds;

            request = new ConnectionRequest(
                Guid.NewGuid(),
                localIdentity.DeviceId,
                targetDeviceId,
                ConnectionDirection.Outgoing,
                now,
                now.AddSeconds(requestTtlSeconds),
                requesterInfo: new RemoteDeviceInfo(
                    localIdentity.DeviceId,
                    localIdentity.DeviceAlias,
                    OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux",
                    "0.1.0",
                    _transport.IsMockTransport),
                requiresPairingCode: true,
                isMockSimulation: _transport.IsMockTransport);

            _activeRequest = request;
            _outgoingCts?.Dispose();
            _outgoingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts = _outgoingCts;

            _connectionStateService.TransitionTo(ConnectionState.Connecting, $"Connecting to {targetDeviceId}");
            request.MarkAwaitingApproval();
            _connectionStateService.TransitionTo(ConnectionState.AwaitingApproval, $"Awaiting approval from {targetDeviceId}");
        }
        finally
        {
            _gate.Release();
        }

        RequestUpdated?.Invoke(this, new ConnectionRequestEventArgs(request));
        _logger.LogInformation("Submitted outgoing connection request {RequestId} to {TargetDeviceId}", request.RequestId, targetDeviceId);

        OperationResult<OutgoingTransportOutcome> transportResult;
        try
        {
            transportResult = await _transport.SendOutgoingRequestAsync(
                request,
                normalizedCode.ExposeFormatted(),
                linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            transportResult = OperationResult<OutgoingTransportOutcome>.Failure(
                ErrorCode.ConnectionRequestCancelled,
                "Outgoing connection request was cancelled.",
                "Connection attempt cancelled.");
        }

        ConnectionSession? startedSession = null;

        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (_activeRequest?.RequestId != request.RequestId)
            {
                return OperationResult<ConnectionRequest>.Failure(
                    ErrorCode.ConnectionRequestCancelled,
                    "Connection request is no longer active.",
                    "Connection request was cancelled.");
            }

            if (request.Status == ConnectionRequestStatus.Cancelled)
            {
                _activeRequest = null;
                ReturnToOnlineSafe("Outgoing request cancelled");
                return OperationResult<ConnectionRequest>.Failure(
                    ErrorCode.ConnectionRequestCancelled,
                    "Outgoing request cancelled.",
                    "Connection cancelled.");
            }

            if (transportResult.IsFailure || transportResult.Value is null)
            {
                AppError error = transportResult.Error ?? new AppError(ErrorCode.TransportFailure, "Connection failed.");
                if (error.Code == ErrorCode.ConnectionRequestCancelled)
                {
                    request.TryCancel(now, error.DisplayMessage);
                }
                else
                {
                    request.TryFail(now, error.DisplayMessage);
                }

                _activeRequest = null;
                ReturnToOnlineSafe(error.Message);
                RequestUpdated?.Invoke(this, new ConnectionRequestEventArgs(request));
                return OperationResult<ConnectionRequest>.Failure(error);
            }

            OutgoingTransportOutcome outcome = transportResult.Value;
            if (!outcome.Approved)
            {
                request.TryReject(now, outcome.Reason);
                _activeRequest = null;
                ReturnToOnlineSafe(outcome.Reason);
                RequestUpdated?.Invoke(this, new ConnectionRequestEventArgs(request));
                return OperationResult<ConnectionRequest>.Failure(
                    ErrorCode.ConnectionRequestRejected,
                    outcome.Reason,
                    outcome.Reason);
            }

            request.TryApprove(now);
            var approval = new ConnectionApproval(request.RequestId, targetDeviceId, now);
            startedSession = new ConnectionSession(
                Guid.NewGuid(),
                request.RequestId,
                localIdentity.DeviceId,
                targetDeviceId,
                ConnectionDirection.Outgoing,
                approval,
                now,
                now.AddHours(4),
                outcome.RemotePeerInfo,
                outcome.IsMockTransport);

            _activeSession = startedSession;
            _activeRequest = null;
            _connectionStateService.TransitionTo(ConnectionState.Connected, $"Connected to {targetDeviceId}");
        }
        finally
        {
            _gate.Release();
        }

        RequestUpdated?.Invoke(this, new ConnectionRequestEventArgs(request));
        if (startedSession is not null)
        {
            _logger.LogInformation("Outgoing session {SessionId} started with {RemoteDeviceId}", startedSession.SessionId, startedSession.RemoteDeviceId);
            SessionStarted?.Invoke(this, new ConnectionSessionEventArgs(startedSession));
        }

        return OperationResult<ConnectionRequest>.Success(request);
    }

    public async Task<OperationResult<ConnectionRequest>> ReceiveIncomingRequestAsync(
        string requesterDeviceIdInput,
        string? presentedPairingCode,
        RemoteDeviceInfo? requesterInfo = null,
        bool isMockSimulation = false,
        CancellationToken cancellationToken = default)
    {
        if (!_deviceIdentityService.ValidateDeviceIdFormat(requesterDeviceIdInput, out DeviceId requesterId))
        {
            return OperationResult<ConnectionRequest>.Failure(
                ErrorCode.InvalidDeviceId,
                "Incoming request contains an invalid Device ID.",
                "Rejected incoming connection with invalid Device ID.");
        }

        var identityResult = await _deviceIdentityService.GetOrCreateIdentityAsync(cancellationToken).ConfigureAwait(false);
        if (identityResult.IsFailure || identityResult.Value is null)
        {
            return OperationResult<ConnectionRequest>.Failure(identityResult.Error!);
        }

        DeviceIdentity localIdentity = identityResult.Value;
        if (requesterId == localIdentity.DeviceId)
        {
            return OperationResult<ConnectionRequest>.Failure(
                ErrorCode.SelfConnectionNotAllowed,
                "Rejected incoming self-connection request.",
                "Incoming request cannot originate from the local Device ID.");
        }

        // Validate pairing code up-front without consuming yet (consumed atomically on host Approve)
        OperationResult precheck = ValidateIncomingPairingCodeWithoutConsuming(presentedPairingCode);
        if (precheck.IsFailure)
        {
            return OperationResult<ConnectionRequest>.Failure(precheck.Error!);
        }

        ConnectionRequest request;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeSession is not null || _activeRequest is { IsTerminal: false })
            {
                return OperationResult<ConnectionRequest>.Failure(
                    ErrorCode.SessionAlreadyActive,
                    "Host is busy with another session or pending request.",
                    "Busy: another connection or request is already active.");
            }

            if (_connectionStateService.CurrentState != ConnectionState.Online)
            {
                return OperationResult<ConnectionRequest>.Failure(
                    ErrorCode.DeviceOffline,
                    "Host is not online to accept incoming requests.",
                    "Host must be Online to receive incoming connection requests.");
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            int ttlSeconds = _settingsService.CurrentSettings.Sanitize().RequestExpirationSeconds;

            request = new ConnectionRequest(
                Guid.NewGuid(),
                requesterId,
                localIdentity.DeviceId,
                ConnectionDirection.Incoming,
                now,
                now.AddSeconds(ttlSeconds),
                requesterInfo ?? new RemoteDeviceInfo(requesterId, $"Peer {requesterId}", "Windows 11", "0.1.0", isMockSimulation),
                requiresPairingCode: true,
                isMockSimulation: isMockSimulation);

            request.MarkAwaitingApproval();
            _activeRequest = request;
            _pendingIncomingPairingCode = presentedPairingCode;

            _connectionStateService.TransitionTo(ConnectionState.AwaitingApproval, $"Incoming request from {requesterId}");
        }
        finally
        {
            _gate.Release();
        }

        _logger.LogInformation("Received incoming connection request {RequestId} from {RequesterDeviceId}", request.RequestId, requesterId);
        IncomingRequestReceived?.Invoke(this, new ConnectionRequestEventArgs(request));
        RequestUpdated?.Invoke(this, new ConnectionRequestEventArgs(request));
        return OperationResult<ConnectionRequest>.Success(request);
    }

    public async Task<OperationResult<ConnectionSession>> ApproveIncomingRequestAsync(
        Guid requestId,
        CancellationToken cancellationToken = default)
    {
        ConnectionRequest? request;
        ConnectionSession? session = null;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeRequest is null || _activeRequest.RequestId != requestId)
            {
                return OperationResult<ConnectionSession>.Failure(
                    ErrorCode.ConnectionRequestNotFound,
                    "Connection request not found or already resolved.",
                    "This connection request is no longer active.");
            }

            request = _activeRequest;
            DateTimeOffset now = _timeProvider.GetUtcNow();

            if (request.IsExpired(now))
            {
                request.TryExpire(now);
                ClearPendingRequestInternal();
                ReturnToOnlineSafe("Incoming request expired before approval");
                RequestUpdated?.Invoke(this, new ConnectionRequestEventArgs(request));
                return OperationResult<ConnectionSession>.Failure(
                    ErrorCode.ConnectionRequestExpired,
                    "Incoming connection request expired.",
                    "The connection request expired before it was approved.");
            }

            if (request.RequiresPairingCode)
            {
                OperationResult consumeResult = _pairingCodeService.VerifyAndConsume(_pendingIncomingPairingCode);
                if (consumeResult.IsFailure)
                {
                    request.TryReject(now, consumeResult.Error!.DisplayMessage);
                    ClearPendingRequestInternal();
                    ReturnToOnlineSafe("Pairing code invalid or expired at approval");
                    RequestUpdated?.Invoke(this, new ConnectionRequestEventArgs(request));
                    return OperationResult<ConnectionSession>.Failure(consumeResult.Error!);
                }
            }

            if (!request.TryApprove(now))
            {
                return OperationResult<ConnectionSession>.Failure(
                    ErrorCode.InvalidStateTransition,
                    "Unable to approve request in its current state.",
                    "This connection request can no longer be approved.");
            }

            var identityResult = await _deviceIdentityService.GetOrCreateIdentityAsync(cancellationToken).ConfigureAwait(false);
            DeviceId localId = identityResult.Value?.DeviceId ?? request.TargetDeviceId;

            var approval = new ConnectionApproval(request.RequestId, localId, now);
            session = new ConnectionSession(
                Guid.NewGuid(),
                request.RequestId,
                localId,
                request.RequesterDeviceId,
                ConnectionDirection.Incoming,
                approval,
                now,
                now.AddHours(4),
                request.RequesterInfo,
                request.IsMockSimulation);

            _activeSession = session;
            ClearPendingRequestInternal();
            _connectionStateService.TransitionTo(ConnectionState.Connected, $"Host approved session with {request.RequesterDeviceId}");
        }
        finally
        {
            _gate.Release();
        }

        _logger.LogInformation("Host approved incoming request {RequestId}; session {SessionId} active", request.RequestId, session.SessionId);
        RequestUpdated?.Invoke(this, new ConnectionRequestEventArgs(request));
        SessionStarted?.Invoke(this, new ConnectionSessionEventArgs(session));
        return OperationResult<ConnectionSession>.Success(session);
    }

    public async Task<OperationResult> RejectIncomingRequestAsync(
        Guid requestId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ConnectionRequest? request;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeRequest is null || _activeRequest.RequestId != requestId)
            {
                return OperationResult.Failure(
                    ErrorCode.ConnectionRequestNotFound,
                    "Connection request not found.",
                    "This connection request is no longer active.");
            }

            request = _activeRequest;
            DateTimeOffset now = _timeProvider.GetUtcNow();
            request.TryReject(now, reason ?? "Rejected by host.");
            ClearPendingRequestInternal();
            ReturnToOnlineSafe("Incoming request rejected by host");
        }
        finally
        {
            _gate.Release();
        }

        _logger.LogInformation("Rejected incoming connection request {RequestId}", request.RequestId);
        RequestUpdated?.Invoke(this, new ConnectionRequestEventArgs(request));
        return OperationResult.Success();
    }

    public async Task<OperationResult> CancelOutgoingRequestAsync(
        Guid requestId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ConnectionRequest? request;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeRequest is null || _activeRequest.RequestId != requestId)
            {
                return OperationResult.Failure(
                    ErrorCode.ConnectionRequestNotFound,
                    "Outgoing request not found.",
                    "No matching outgoing connection request is active.");
            }

            request = _activeRequest;
            DateTimeOffset now = _timeProvider.GetUtcNow();
            request.TryCancel(now, reason ?? "Cancelled by user.");
            _outgoingCts?.Cancel();
            ClearPendingRequestInternal();
            ReturnToOnlineSafe("Outgoing request cancelled by user");
        }
        finally
        {
            _gate.Release();
        }

        _logger.LogInformation("Cancelled outgoing connection request {RequestId}", request.RequestId);
        RequestUpdated?.Invoke(this, new ConnectionRequestEventArgs(request));
        return OperationResult.Success();
    }

    public async Task<OperationResult> DisconnectActiveSessionAsync(
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ConnectionSession? endedSession;
        string finalReason = string.IsNullOrWhiteSpace(reason) ? "Disconnected by user." : reason;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeSession is null)
            {
                return OperationResult.Failure(
                    ErrorCode.NoActiveSession,
                    "No active session to disconnect.",
                    "There is no active remote session.");
            }

            endedSession = _activeSession;
            _connectionStateService.TransitionTo(ConnectionState.Disconnecting, finalReason);

            endedSession.End(_timeProvider.GetUtcNow(), finalReason);
            _activeSession = null;

            await _transport.NotifySessionEndedAsync(endedSession, finalReason, cancellationToken).ConfigureAwait(false);
            _connectionStateService.TransitionTo(ConnectionState.Online, "Session ended");
        }
        finally
        {
            _gate.Release();
        }

        var historyRecord = new RecentSessionRecord(
            endedSession.SessionId,
            endedSession.RemoteDeviceId,
            endedSession.RemoteDeviceInfo?.DisplayName ?? $"Device {endedSession.RemoteDeviceId}",
            endedSession.Direction,
            endedSession.StartedAtUtc,
            endedSession.EndedAtUtc ?? _timeProvider.GetUtcNow(),
            finalReason,
            endedSession.IsMockSession);

        await _recentSessionService.RecordAsync(historyRecord, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Disconnected session {SessionId} with {RemoteDeviceId}: {Reason}",
            endedSession.SessionId, endedSession.RemoteDeviceId, finalReason);

        SessionEnded?.Invoke(this, new ConnectionSessionEventArgs(endedSession));
        return OperationResult.Success();
    }

    public async Task ExpireStaleRequestsAsync(CancellationToken cancellationToken = default)
    {
        ConnectionRequest? expiredRequest = null;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeRequest is { IsTerminal: false } req)
            {
                DateTimeOffset now = _timeProvider.GetUtcNow();
                if (req.TryExpire(now))
                {
                    expiredRequest = req;
                    _outgoingCts?.Cancel();
                    ClearPendingRequestInternal();
                    ReturnToOnlineSafe("Connection request expired");
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        if (expiredRequest is not null)
        {
            _logger.LogInformation("Expired stale connection request {RequestId}", expiredRequest.RequestId);
            RequestUpdated?.Invoke(this, new ConnectionRequestEventArgs(expiredRequest));
        }
    }

    private OperationResult ValidateIncomingPairingCodeWithoutConsuming(string? presentedPairingCode)
    {
        if (string.IsNullOrWhiteSpace(presentedPairingCode))
        {
            return OperationResult.Failure(
                ErrorCode.PairingCodeMissing,
                "Incoming request missing pairing code.",
                "Access code is required for incoming connections.");
        }

        if (!PairingCode.TryParse(presentedPairingCode, out PairingCode candidate))
        {
            return OperationResult.Failure(
                ErrorCode.InvalidPairingCode,
                "Incoming pairing code format is invalid.",
                "The presented access code format is invalid.");
        }

        PairingCredential? active = _pairingCodeService.CurrentCredential;
        DateTimeOffset now = _timeProvider.GetUtcNow();

        if (active is null || active.IsExpired(now))
        {
            return OperationResult.Failure(
                ErrorCode.PairingCodeExpired,
                "No active unexpired pairing code.",
                "The temporary access code has expired.");
        }

        if (active.IsConsumed)
        {
            return OperationResult.Failure(
                ErrorCode.PairingCodeAlreadyUsed,
                "Pairing code already consumed.",
                "The single-use access code has already been used.");
        }

        if (!active.Code.ConstantTimeEquals(candidate))
        {
            return OperationResult.Failure(
                ErrorCode.InvalidPairingCode,
                "Incoming pairing code did not match active credential.",
                "Incorrect temporary access code.");
        }

        return OperationResult.Success();
    }

    private void ClearPendingRequestInternal()
    {
        _activeRequest = null;
        _pendingIncomingPairingCode = null;
    }

    private void ReturnToOnlineSafe(string reason)
    {
        if (_connectionStateService.CanTransitionTo(ConnectionState.Online))
        {
            _connectionStateService.TransitionTo(ConnectionState.Online, reason);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_activeSession is not null)
        {
            await DisconnectActiveSessionAsync("Application shutting down.").ConfigureAwait(false);
        }

        _outgoingCts?.Dispose();
        _gate.Dispose();
    }
}
