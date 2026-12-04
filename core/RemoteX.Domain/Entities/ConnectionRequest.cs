using RemoteX.Domain.Enums;
using RemoteX.Domain.ValueObjects;

namespace RemoteX.Domain.Entities;

/// <summary>
/// Represents an incoming or outgoing remote session request requiring explicit host consent.
/// </summary>
public sealed class ConnectionRequest
{
    public ConnectionRequest(
        Guid requestId,
        DeviceId requesterDeviceId,
        DeviceId targetDeviceId,
        ConnectionDirection direction,
        DateTimeOffset createdAtUtc,
        DateTimeOffset expiresAtUtc,
        RemoteDeviceInfo? requesterInfo = null,
        bool requiresPairingCode = true,
        bool isMockSimulation = false)
    {
        RequestId = requestId;
        RequesterDeviceId = requesterDeviceId;
        TargetDeviceId = targetDeviceId;
        Direction = direction;
        CreatedAtUtc = createdAtUtc;
        ExpiresAtUtc = expiresAtUtc;
        RequesterInfo = requesterInfo;
        RequiresPairingCode = requiresPairingCode;
        IsMockSimulation = isMockSimulation;
        Status = ConnectionRequestStatus.Pending;
    }

    public Guid RequestId { get; }
    public DeviceId RequesterDeviceId { get; }
    public DeviceId TargetDeviceId { get; }
    public ConnectionDirection Direction { get; }
    public DateTimeOffset CreatedAtUtc { get; }
    public DateTimeOffset ExpiresAtUtc { get; }
    public RemoteDeviceInfo? RequesterInfo { get; }
    public bool RequiresPairingCode { get; }
    public bool IsMockSimulation { get; }
    public ConnectionRequestStatus Status { get; private set; }
    public string? StatusReason { get; private set; }
    public DateTimeOffset? ResolvedAtUtc { get; private set; }

    public bool IsTerminal => Status is ConnectionRequestStatus.Approved
        or ConnectionRequestStatus.Rejected
        or ConnectionRequestStatus.Cancelled
        or ConnectionRequestStatus.Expired
        or ConnectionRequestStatus.Failed;

    public bool IsExpired(DateTimeOffset utcNow) => utcNow >= ExpiresAtUtc;

    public TimeSpan GetRemainingTime(DateTimeOffset utcNow)
    {
        TimeSpan remaining = ExpiresAtUtc - utcNow;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    public void MarkAwaitingApproval()
    {
        if (Status == ConnectionRequestStatus.Pending)
        {
            Status = ConnectionRequestStatus.AwaitingApproval;
        }
    }

    public bool TryApprove(DateTimeOffset utcNow)
    {
        if (IsTerminal || IsExpired(utcNow))
        {
            return false;
        }

        Status = ConnectionRequestStatus.Approved;
        ResolvedAtUtc = utcNow;
        StatusReason = "Explicitly approved by host.";
        return true;
    }

    public bool TryReject(DateTimeOffset utcNow, string reason)
    {
        if (IsTerminal)
        {
            return false;
        }

        Status = ConnectionRequestStatus.Rejected;
        ResolvedAtUtc = utcNow;
        StatusReason = string.IsNullOrWhiteSpace(reason) ? "Rejected by host." : reason;
        return true;
    }

    public bool TryCancel(DateTimeOffset utcNow, string reason)
    {
        if (IsTerminal)
        {
            return false;
        }

        Status = ConnectionRequestStatus.Cancelled;
        ResolvedAtUtc = utcNow;
        StatusReason = string.IsNullOrWhiteSpace(reason) ? "Cancelled by requester." : reason;
        return true;
    }

    public bool TryExpire(DateTimeOffset utcNow)
    {
        if (IsTerminal || !IsExpired(utcNow))
        {
            return false;
        }

        Status = ConnectionRequestStatus.Expired;
        ResolvedAtUtc = utcNow;
        StatusReason = "Connection request expired before approval.";
        return true;
    }

    public bool TryFail(DateTimeOffset utcNow, string reason)
    {
        if (IsTerminal)
        {
            return false;
        }

        Status = ConnectionRequestStatus.Failed;
        ResolvedAtUtc = utcNow;
        StatusReason = string.IsNullOrWhiteSpace(reason) ? "Connection request failed." : reason;
        return true;
    }
}
