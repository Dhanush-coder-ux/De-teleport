using RemoteX.Domain.Enums;
using RemoteX.Domain.ValueObjects;

namespace RemoteX.Domain.Entities;

/// <summary>
/// Persisted summary of a completed or attempted remote session.
/// </summary>
public sealed record RecentSessionRecord(
    Guid SessionId,
    DeviceId RemoteDeviceId,
    string RemoteDisplayName,
    ConnectionDirection Direction,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset EndedAtUtc,
    string Outcome,
    bool WasMockSession = false)
{
    public TimeSpan Duration => EndedAtUtc > StartedAtUtc ? EndedAtUtc - StartedAtUtc : TimeSpan.Zero;
}
