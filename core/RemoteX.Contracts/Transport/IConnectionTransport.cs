using RemoteX.Core.Results;
using RemoteX.Domain.Entities;

namespace RemoteX.Contracts.Transport;

/// <summary>
/// Outcome returned by a connection transport when submitting an outgoing request.
/// </summary>
public sealed record OutgoingTransportOutcome(
    bool Approved,
    string Reason,
    RemoteDeviceInfo? RemotePeerInfo = null,
    bool IsMockTransport = false);

/// <summary>
/// Abstraction over the signaling/peer connection transport.
/// Milestone 1 uses <c>MockConnectionService</c> for local workflow verification;
/// Milestones 3 and 6 swap in WebRTC + FastAPI signaling without altering application logic.
/// </summary>
public interface IConnectionTransport
{
    bool IsMockTransport { get; }

    Task<OperationResult<OutgoingTransportOutcome>> SendOutgoingRequestAsync(
        ConnectionRequest request,
        string? pairingCodeInput,
        CancellationToken cancellationToken = default);

    Task<OperationResult> NotifySessionEndedAsync(
        ConnectionSession session,
        string reason,
        CancellationToken cancellationToken = default);
}
