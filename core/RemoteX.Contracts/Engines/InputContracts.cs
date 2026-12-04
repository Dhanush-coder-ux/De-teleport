namespace RemoteX.Contracts.Engines;

public enum RemoteMouseButton
{
    Left = 0,
    Right = 1,
    Middle = 2,
    XButton1 = 3,
    XButton2 = 4
}

public enum RemoteControlPermissionState
{
    Disabled = 0,
    Requested = 1,
    Enabled = 2,
    Revoked = 3
}

public sealed record RemoteMouseMoveEvent(
    double NormalizedX,
    double NormalizedY,
    string MonitorId);

public sealed record RemoteMouseButtonEvent(
    RemoteMouseButton Button,
    bool IsPressed,
    double NormalizedX,
    double NormalizedY,
    string MonitorId = "");

public sealed record RemoteScrollEvent(
    double DeltaX,
    double DeltaY,
    double NormalizedX = 0.5,
    double NormalizedY = 0.5,
    string MonitorId = "");

public sealed record RemoteKeyEvent(
    int VirtualKeyCode,
    bool IsPressed,
    bool Shift,
    bool Control,
    bool Alt,
    bool Meta,
    uint ScanCode = 0,
    bool IsExtended = false);

public sealed record RemoteControlPermissionStateChangedEventArgs(
    Guid SessionId,
    RemoteControlPermissionState State,
    string Reason);

public sealed record InputInjectionMetrics(
    long MouseMovesInjected,
    long MouseButtonsInjected,
    long ScrollEventsInjected,
    long KeyEventsInjected,
    long RejectedUnauthorized,
    long RejectedMalformed,
    long RejectedRateLimited,
    int HeldKeysCount,
    int HeldMouseButtonsCount);

/// <summary>
/// Authorized remote input injection contract (Milestone 4).
/// Input is disabled by default; implementations must refuse input injection
/// when no approved active session explicitly permits remote control.
/// </summary>
public interface IInputInjector : IAsyncDisposable
{
    string AdapterName { get; }
    bool IsSupportedOnCurrentPlatform { get; }

    void AuthorizeSession(Guid sessionId, string reason);
    void RevokeSession(Guid sessionId, string reason);
    bool IsSessionAuthorized(Guid sessionId);
    void SetMonitorLayout(IReadOnlyList<MonitorDescriptor> monitors, MonitorDescriptor? activeMonitor);
    InputInjectionMetrics GetMetrics();

    ValueTask InjectMouseMoveAsync(Guid sessionId, RemoteMouseMoveEvent moveEvent, CancellationToken cancellationToken = default);
    ValueTask InjectMouseButtonAsync(Guid sessionId, RemoteMouseButtonEvent buttonEvent, CancellationToken cancellationToken = default);
    ValueTask InjectScrollAsync(Guid sessionId, RemoteScrollEvent scrollEvent, CancellationToken cancellationToken = default);
    ValueTask InjectKeyAsync(Guid sessionId, RemoteKeyEvent keyEvent, CancellationToken cancellationToken = default);
    ValueTask ReleaseAllHeldInputsAsync(Guid sessionId, CancellationToken cancellationToken = default);
}
