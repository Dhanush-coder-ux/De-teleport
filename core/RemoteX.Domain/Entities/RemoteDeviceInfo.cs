using RemoteX.Domain.ValueObjects;

namespace RemoteX.Domain.Entities;

/// <summary>
/// Non-sensitive metadata describing a peer RemoteX endpoint.
/// </summary>
public sealed record RemoteDeviceInfo(
    DeviceId DeviceId,
    string DisplayName,
    string OperatingSystem,
    string AppVersion,
    bool IsMockPeer = false);
