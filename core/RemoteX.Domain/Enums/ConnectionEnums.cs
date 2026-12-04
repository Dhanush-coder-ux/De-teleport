namespace RemoteX.Domain.Enums;

/// <summary>
/// Canonical connection lifecycle states for a RemoteX endpoint.
/// </summary>
public enum ConnectionState
{
    Offline = 0,
    Online = 1,
    Connecting = 2,
    AwaitingApproval = 3,
    Connected = 4,
    Reconnecting = 5,
    Disconnecting = 6,
    Failed = 7
}

public enum ConnectionDirection
{
    Outgoing = 0,
    Incoming = 1
}

public enum ConnectionRequestStatus
{
    Pending = 0,
    AwaitingApproval = 1,
    Approved = 2,
    Rejected = 3,
    Cancelled = 4,
    Expired = 5,
    Failed = 6
}

public enum ConnectionQuality
{
    Unknown = 0,
    Excellent = 1,
    Good = 2,
    Fair = 3,
    Poor = 4
}

public enum PreferredResolution
{
    Auto = 0,
    Fhd1080p = 1,
    Qhd1440p = 2,
    Uhd4K = 3,
    Hd720p = 4
}

public enum PreferredFrameRate
{
    Fps30 = 30,
    Fps60 = 60
}

public enum VideoQualityPreset
{
    LowBandwidth = 0,
    Balanced = 1,
    HighQuality = 2
}

public enum AppThemePreference
{
    Light = 0,
    Dark = 1
}

public enum SignalingConnectionMode
{
    LanDirect = 0,
    CentralizedBackend = 1
}

public enum IceFallbackStrategy
{
    AutoDirectWithTurnFallback = 0,
    LanDirectOnly = 1,
    PreferTurnRelay = 2
}
