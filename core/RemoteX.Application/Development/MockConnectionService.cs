using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Transport;
using RemoteX.Core.Errors;
using RemoteX.Core.Results;
using RemoteX.Domain.Entities;

namespace RemoteX.Application.Development;

/// <summary>
/// Configurable Milestone 1 development mock transport.
/// Simulates signaling handshake delays and approval/rejection outcomes without simulating fake remote video frames.
/// Production networking in Milestones 3 and 6 replaces this class via <see cref="IConnectionTransport"/>.
/// </summary>
public sealed class MockConnectionService : IConnectionTransport
{
    private readonly ILogger<MockConnectionService> _logger;

    public MockConnectionService(ILogger<MockConnectionService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool IsMockTransport => true;

    /// <summary>
    /// Configurable handshake delay for UI progress testing and fast deterministic unit tests.
    /// </summary>
    public TimeSpan SimulatedHandshakeDelay { get; set; } = TimeSpan.FromMilliseconds(900);

    /// <summary>
    /// Allows tests or dev workflows to simulate remote peer rejection.
    /// </summary>
    public bool SimulatePeerRejection { get; set; }

    public async Task<OperationResult<OutgoingTransportOutcome>> SendOutgoingRequestAsync(
        ConnectionRequest request,
        string? pairingCodeInput,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        _logger.LogInformation(
            "[DEV MOCK TRANSPORT] Simulating outgoing signaling handshake for request {RequestId} to {TargetDeviceId}",
            request.RequestId,
            request.TargetDeviceId);

        if (SimulatedHandshakeDelay > TimeSpan.Zero)
        {
            await Task.Delay(SimulatedHandshakeDelay, cancellationToken).ConfigureAwait(false);
        }

        if (SimulatePeerRejection)
        {
            return OperationResult<OutgoingTransportOutcome>.Success(
                new OutgoingTransportOutcome(
                    Approved: false,
                    Reason: "Remote host declined the connection request (Mock Transport).",
                    IsMockTransport: true));
        }

        // Special deterministic test ID suffix "000" simulates remote rejection in manual testing
        if (request.TargetDeviceId.Value.EndsWith("-000", StringComparison.Ordinal))
        {
            return OperationResult<OutgoingTransportOutcome>.Success(
                new OutgoingTransportOutcome(
                    Approved: false,
                    Reason: "Remote peer rejected the connection request (mock rule: ID ending in -000).",
                    IsMockTransport: true));
        }

        // Special deterministic test ID suffix "999" simulates unreachable/offline remote peer
        if (request.TargetDeviceId.Value.EndsWith("-999", StringComparison.Ordinal))
        {
            return OperationResult<OutgoingTransportOutcome>.Failure(
                ErrorCode.DeviceOffline,
                "Mock peer offline (-999).",
                "Target device is offline or unreachable (mock rule: ID ending in -999).");
        }

        var peerInfo = new RemoteDeviceInfo(
            request.TargetDeviceId,
            $"Remote Peer ({request.TargetDeviceId})",
            "Windows 11 (Mock Peer)",
            "0.1.0",
            IsMockPeer: true);

        return OperationResult<OutgoingTransportOutcome>.Success(
            new OutgoingTransportOutcome(
                Approved: true,
                Reason: "Approved via development mock signaling transport.",
                RemotePeerInfo: peerInfo,
                IsMockTransport: true));
    }

    public Task<OperationResult> NotifySessionEndedAsync(
        ConnectionSession session,
        string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        _logger.LogInformation(
            "[DEV MOCK TRANSPORT] Session {SessionId} terminated: {Reason}",
            session.SessionId,
            reason);

        return Task.FromResult(OperationResult.Success());
    }
}
