using RemoteX.Domain.ValueObjects;

namespace RemoteX.Domain.Entities;

/// <summary>
/// Represents a user-saved remote device entry for quick connection in the My Devices view.
/// Saving a device does not grant unattended access; every session still requires explicit host approval.
/// </summary>
public sealed record KnownDeviceRecord(
    DeviceId DeviceId,
    string Label,
    string Notes,
    DateTimeOffset AddedAtUtc,
    DateTimeOffset? LastConnectedAtUtc = null);
