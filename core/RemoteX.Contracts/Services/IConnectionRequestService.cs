using RemoteX.Core.Results;
using RemoteX.Domain.Entities;

namespace RemoteX.Contracts.Services;

public sealed record ConnectionRequestEventArgs(ConnectionRequest Request);
public sealed record ConnectionSessionEventArgs(ConnectionSession Session);

/// <summary>
/// Orchestrates outgoing and incoming connection requests, explicit host approval, rejection, cancellation, expiry, and disconnection.
/// </summary>
public interface IConnectionRequestService : IAsyncDisposable
{
    ConnectionRequest? ActiveRequest { get; }
    ConnectionSession? ActiveSession { get; }

    event EventHandler<ConnectionRequestEventArgs>? IncomingRequestReceived;
    event EventHandler<ConnectionRequestEventArgs>? RequestUpdated;
    event EventHandler<ConnectionSessionEventArgs>? SessionStarted;
    event EventHandler<ConnectionSessionEventArgs>? SessionEnded;

    /// <summary>
    /// Initiates an outgoing connection request to a remote device ID (requiring a pairing code when specified).
    /// </summary>
    Task<OperationResult<ConnectionRequest>> RequestOutgoingConnectionAsync(
        string targetDeviceIdInput,
        string? pairingCodeInput,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Submits an incoming connection request from a remote peer for validation and explicit host consent.
    /// </summary>
    Task<OperationResult<ConnectionRequest>> ReceiveIncomingRequestAsync(
        string requesterDeviceIdInput,
        string? presentedPairingCode,
        RemoteDeviceInfo? requesterInfo = null,
        bool isMockSimulation = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Explicitly approves a pending incoming request, consuming any active single-use pairing code and starting a session.
    /// </summary>
    Task<OperationResult<ConnectionSession>> ApproveIncomingRequestAsync(
        Guid requestId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Rejects a pending incoming request.
    /// </summary>
    Task<OperationResult> RejectIncomingRequestAsync(
        Guid requestId,
        string? reason = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels an in-flight outgoing connection request before it is approved.
    /// </summary>
    Task<OperationResult> CancelOutgoingRequestAsync(
        Guid requestId,
        string? reason = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Immediately disconnects the active remote session.
    /// </summary>
    Task<OperationResult> DisconnectActiveSessionAsync(
        string? reason = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Evaluates pending requests against the current clock and expires any whose TTL has elapsed.
    /// </summary>
    Task ExpireStaleRequestsAsync(CancellationToken cancellationToken = default);
}
