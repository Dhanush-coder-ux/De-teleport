using RemoteX.Domain.Enums;
using RemoteX.Domain.ValueObjects;

namespace RemoteX.Domain.Entities;

/// <summary>
/// Represents an active or ended remote desktop session created from an approved <see cref="ConnectionRequest"/>.
/// </summary>
public sealed class ConnectionSession
{
    public ConnectionSession(
        Guid sessionId,
        Guid requestId,
        DeviceId localDeviceId,
        DeviceId remoteDeviceId,
        ConnectionDirection direction,
        ConnectionApproval approval,
        DateTimeOffset startedAtUtc,
        DateTimeOffset expiresAtUtc,
        RemoteDeviceInfo? remoteDeviceInfo = null,
        bool isMockSession = false,
        bool authorizedByAccessCode = false)
    {
        SessionId = sessionId;
        RequestId = requestId;
        LocalDeviceId = localDeviceId;
        RemoteDeviceId = remoteDeviceId;
        Direction = direction;
        Approval = approval;
        StartedAtUtc = startedAtUtc;
        ExpiresAtUtc = expiresAtUtc;
        RemoteDeviceInfo = remoteDeviceInfo;
        IsMockSession = isMockSession;
        AuthorizedByAccessCode = authorizedByAccessCode;
        Quality = isMockSession ? ConnectionQuality.Good : ConnectionQuality.Unknown;
    }

    public Guid SessionId { get; }
    public Guid RequestId { get; }
    public DeviceId LocalDeviceId { get; }
    public DeviceId RemoteDeviceId { get; }
    public ConnectionDirection Direction { get; }
    public ConnectionApproval Approval { get; }
    public DateTimeOffset StartedAtUtc { get; }
    public DateTimeOffset ExpiresAtUtc { get; }
    public RemoteDeviceInfo? RemoteDeviceInfo { get; }
    public bool IsMockSession { get; }
    public bool AuthorizedByAccessCode { get; }
    public bool ControlStopped { get; set; }
    public bool ClipboardStopped { get; set; }
    public bool AudioStopped { get; set; }
    public ConnectionQuality Quality { get; private set; }
    public DateTimeOffset? EndedAtUtc { get; private set; }
    public string? EndReason { get; private set; }

    public bool IsActive => EndedAtUtc is null;

    public TimeSpan GetDuration(DateTimeOffset utcNow)
        => (EndedAtUtc ?? utcNow) - StartedAtUtc;

    public void UpdateQuality(ConnectionQuality quality) => Quality = quality;

    public void End(DateTimeOffset utcNow, string reason)
    {
        if (EndedAtUtc is not null)
        {
            return;
        }

        EndedAtUtc = utcNow;
        EndReason = string.IsNullOrWhiteSpace(reason) ? "Session disconnected." : reason;
    }
}
