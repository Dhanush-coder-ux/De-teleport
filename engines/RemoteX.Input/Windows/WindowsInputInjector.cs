using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Engines;
using RemoteX.Input.Coordinates;
using RemoteX.Input.Interop;

namespace RemoteX.Input.Windows;

public interface INativeInputDispatcher
{
    bool TryGetVirtualDesktop(out VirtualDesktopBounds bounds);
    int InjectMouseMove(VirtualDesktopBounds desktop, HostPixelPoint target);
    int InjectMouseButton(RemoteMouseButton button, bool isPressed, VirtualDesktopBounds desktop, HostPixelPoint target);
    int InjectScroll(int deltaX, int deltaY);
    int InjectKey(ushort virtualKeyCode, ushort scanCode, bool isPressed, bool isExtended);
    string GetLastErrorMessage();
}

internal sealed class Win32NativeInputDispatcher : INativeInputDispatcher
{
    public static readonly Win32NativeInputDispatcher Instance = new();

    public bool TryGetVirtualDesktop(out VirtualDesktopBounds bounds)
    {
        bounds = default;
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        if (NativeInputInterop.remotex_input_get_virtual_desktop(out int left, out int top, out int width, out int height) == 0 &&
            width > 0 && height > 0)
        {
            bounds = new VirtualDesktopBounds(left, top, width, height);
            return true;
        }

        return false;
    }

    public int InjectMouseMove(VirtualDesktopBounds desktop, HostPixelPoint target)
        => NativeInputInterop.remotex_input_inject_mouse_move(desktop.Left, desktop.Top, desktop.Width, desktop.Height, target.X, target.Y);

    public int InjectMouseButton(RemoteMouseButton button, bool isPressed, VirtualDesktopBounds desktop, HostPixelPoint target)
        => NativeInputInterop.remotex_input_inject_mouse_button(
            (int)button, isPressed ? 1 : 0, desktop.Left, desktop.Top, desktop.Width, desktop.Height, target.X, target.Y);

    public int InjectScroll(int deltaX, int deltaY)
        => NativeInputInterop.remotex_input_inject_scroll(deltaX, deltaY);

    public int InjectKey(ushort virtualKeyCode, ushort scanCode, bool isPressed, bool isExtended)
        => NativeInputInterop.remotex_input_inject_key(virtualKeyCode, scanCode, isPressed ? 1 : 0, isExtended ? 1 : 0);

    public string GetLastErrorMessage() => NativeInputInterop.GetLastErrorMessage();
}

/// <summary>
/// Authorized Windows <see cref="IInputInjector"/> backed by Win32 <c>SendInput</c> inside <c>RemoteX.Native.dll</c>.
/// Remote input is strictly disabled by default, requires explicit session authorization, tracks all held
/// keys/mouse buttons, and releases all held inputs immediately when revoked, disconnected, or disposed.
/// </summary>
public sealed class WindowsInputInjector : IInputInjector
{
    private readonly ILogger<WindowsInputInjector> _logger;
    private readonly INativeInputDispatcher _dispatcher;
    private readonly Lock _sync = new();
    private readonly HashSet<(int VkCode, bool IsExtended)> _heldKeys = [];
    private readonly HashSet<RemoteMouseButton> _heldButtons = [];

    private IReadOnlyList<MonitorDescriptor> _monitors = Array.Empty<MonitorDescriptor>();
    private MonitorDescriptor? _activeMonitor;
    private Guid? _authorizedSessionId;
    private HostPixelPoint _lastPointerPixel;
    private bool _hasLastPointer;
    private bool _disposed;

    private long _mouseMovesInjected;
    private long _mouseButtonsInjected;
    private long _scrollEventsInjected;
    private long _keyEventsInjected;
    private long _rejectedUnauthorized;
    private long _rejectedMalformed;
    private long _rejectedRateLimited;

    public WindowsInputInjector(ILogger<WindowsInputInjector> logger)
        : this(logger, Win32NativeInputDispatcher.Instance)
    {
    }

    public WindowsInputInjector(ILogger<WindowsInputInjector> logger, INativeInputDispatcher dispatcher)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public string AdapterName => "Windows Native Input (SendInput)";
    public bool IsSupportedOnCurrentPlatform => OperatingSystem.IsWindows();

    public static bool TryQueryVirtualDesktop(out VirtualDesktopBounds bounds)
        => Win32NativeInputDispatcher.Instance.TryGetVirtualDesktop(out bounds);

    public void AuthorizeSession(Guid sessionId, string reason)
    {
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("Session ID must not be empty.", nameof(sessionId));
        }

        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_dispatcher == Win32NativeInputDispatcher.Instance && OperatingSystem.IsWindows())
        {
            NativeInputInterop.EnsureLoaded();
        }

        lock (_sync)
        {
            _authorizedSessionId = sessionId;
        }

        _logger.LogInformation(
            "AUDIT: Remote input ENABLED for session {SessionId}. Reason: {Reason}",
            sessionId,
            reason);
    }

    public void RevokeSession(Guid sessionId, string reason)
    {
        bool wasAuthorized;
        lock (_sync)
        {
            wasAuthorized = _authorizedSessionId.HasValue && (sessionId == Guid.Empty || _authorizedSessionId == sessionId);
            _authorizedSessionId = null;
            ReleaseHeldInputsCoreLocked();
        }

        if (wasAuthorized)
        {
            _logger.LogWarning(
                "AUDIT: Remote input REVOKED for session {SessionId}. Reason: {Reason}",
                sessionId,
                reason);
        }
    }

    public bool IsSessionAuthorized(Guid sessionId)
    {
        if (sessionId == Guid.Empty || _disposed)
        {
            return false;
        }

        lock (_sync)
        {
            return _authorizedSessionId == sessionId;
        }
    }

    public void SetMonitorLayout(IReadOnlyList<MonitorDescriptor> monitors, MonitorDescriptor? activeMonitor)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        lock (_sync)
        {
            _monitors = monitors.ToArray();
            _activeMonitor = activeMonitor ?? _monitors.FirstOrDefault(m => m.IsPrimary) ?? _monitors.FirstOrDefault();
        }
    }

    public InputInjectionMetrics GetMetrics()
    {
        lock (_sync)
        {
            return new InputInjectionMetrics(
                _mouseMovesInjected,
                _mouseButtonsInjected,
                _scrollEventsInjected,
                _keyEventsInjected,
                _rejectedUnauthorized,
                _rejectedMalformed,
                _rejectedRateLimited,
                _heldKeys.Count,
                _heldButtons.Count);
        }
    }

    public void RecordProtocolRejection(bool rateLimited)
    {
        lock (_sync)
        {
            if (rateLimited)
            {
                _rejectedRateLimited++;
            }
            else
            {
                _rejectedMalformed++;
            }
        }
    }

    public ValueTask InjectMouseMoveAsync(Guid sessionId, RemoteMouseMoveEvent moveEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(moveEvent);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureAuthorized(sessionId);

        if (!double.IsFinite(moveEvent.NormalizedX) || !double.IsFinite(moveEvent.NormalizedY))
        {
            IncrementMalformedAndThrow("Mouse coordinates must be finite.");
        }

        HostPixelPoint point;
        VirtualDesktopBounds desktop;

        lock (_sync)
        {
            desktop = GetEffectiveVirtualDesktopLocked();
            MonitorDescriptor target = DisplayCoordinateMapper.ResolveTargetMonitor(moveEvent.MonitorId, _monitors, _activeMonitor);
            point = DisplayCoordinateMapper.MapNormalizedToHostPixel(moveEvent.NormalizedX, moveEvent.NormalizedY, target, desktop);
            _lastPointerPixel = point;
            _hasLastPointer = true;
        }

        if (OperatingSystem.IsWindows() || _dispatcher != Win32NativeInputDispatcher.Instance)
        {
            int status = _dispatcher.InjectMouseMove(desktop, point);
            ThrowIfNativeFailed(status, "MouseMove");
        }

        lock (_sync)
        {
            _mouseMovesInjected++;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask InjectMouseButtonAsync(Guid sessionId, RemoteMouseButtonEvent buttonEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(buttonEvent);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureAuthorized(sessionId);

        if (!Enum.IsDefined(buttonEvent.Button) ||
            !double.IsFinite(buttonEvent.NormalizedX) || !double.IsFinite(buttonEvent.NormalizedY))
        {
            IncrementMalformedAndThrow("Invalid mouse button event.");
        }

        HostPixelPoint point;
        VirtualDesktopBounds desktop;

        lock (_sync)
        {
            desktop = GetEffectiveVirtualDesktopLocked();
            MonitorDescriptor target = DisplayCoordinateMapper.ResolveTargetMonitor(buttonEvent.MonitorId, _monitors, _activeMonitor);
            point = DisplayCoordinateMapper.MapNormalizedToHostPixel(buttonEvent.NormalizedX, buttonEvent.NormalizedY, target, desktop);
            _lastPointerPixel = point;
            _hasLastPointer = true;

            if (buttonEvent.IsPressed)
            {
                _heldButtons.Add(buttonEvent.Button);
            }
            else
            {
                _heldButtons.Remove(buttonEvent.Button);
            }
        }

        if (OperatingSystem.IsWindows() || _dispatcher != Win32NativeInputDispatcher.Instance)
        {
            int status = _dispatcher.InjectMouseButton(buttonEvent.Button, buttonEvent.IsPressed, desktop, point);
            ThrowIfNativeFailed(status, "MouseButton");
        }

        lock (_sync)
        {
            _mouseButtonsInjected++;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask InjectScrollAsync(Guid sessionId, RemoteScrollEvent scrollEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scrollEvent);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureAuthorized(sessionId);

        if (!double.IsFinite(scrollEvent.DeltaX) || !double.IsFinite(scrollEvent.DeltaY))
        {
            IncrementMalformedAndThrow("Scroll delta must be finite.");
        }

        int dx = (int)Math.Round(Math.Clamp(scrollEvent.DeltaX, -120_000, 120_000));
        int dy = (int)Math.Round(Math.Clamp(scrollEvent.DeltaY, -120_000, 120_000));

        if ((OperatingSystem.IsWindows() || _dispatcher != Win32NativeInputDispatcher.Instance) && (dx != 0 || dy != 0))
        {
            int status = _dispatcher.InjectScroll(dx, dy);
            ThrowIfNativeFailed(status, "MouseScroll");
        }

        lock (_sync)
        {
            _scrollEventsInjected++;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask InjectKeyAsync(Guid sessionId, RemoteKeyEvent keyEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keyEvent);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureAuthorized(sessionId);

        if (keyEvent.VirtualKeyCode is <= 0 or > 0xFE)
        {
            IncrementMalformedAndThrow($"Invalid Windows virtual key code: {keyEvent.VirtualKeyCode}.");
        }

        var keyTuple = (keyEvent.VirtualKeyCode, keyEvent.IsExtended);
        lock (_sync)
        {
            if (keyEvent.IsPressed)
            {
                _heldKeys.Add(keyTuple);
            }
            else
            {
                _heldKeys.Remove(keyTuple);
            }
        }

        if (OperatingSystem.IsWindows() || _dispatcher != Win32NativeInputDispatcher.Instance)
        {
            int status = _dispatcher.InjectKey(
                (ushort)keyEvent.VirtualKeyCode,
                (ushort)Math.Clamp(keyEvent.ScanCode, 0u, ushort.MaxValue),
                keyEvent.IsPressed,
                keyEvent.IsExtended);
            ThrowIfNativeFailed(status, "KeyInput");
        }

        lock (_sync)
        {
            _keyEventsInjected++;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask ReleaseAllHeldInputsAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            ReleaseHeldInputsCoreLocked();
        }

        return ValueTask.CompletedTask;
    }

    private void ReleaseHeldInputsCoreLocked()
    {
        if (_heldKeys.Count == 0 && _heldButtons.Count == 0)
        {
            return;
        }

        VirtualDesktopBounds desktop = GetEffectiveVirtualDesktopLocked();
        HostPixelPoint releasePoint = _hasLastPointer
            ? _lastPointerPixel
            : new HostPixelPoint(desktop.Left + (desktop.Width / 2), desktop.Top + (desktop.Height / 2));

        foreach (RemoteMouseButton btn in _heldButtons.ToArray())
        {
            if (OperatingSystem.IsWindows() || _dispatcher != Win32NativeInputDispatcher.Instance)
            {
                _ = _dispatcher.InjectMouseButton(btn, isPressed: false, desktop, releasePoint);
            }
        }
        _heldButtons.Clear();

        foreach ((int vk, bool ext) in _heldKeys.ToArray())
        {
            if (OperatingSystem.IsWindows() || _dispatcher != Win32NativeInputDispatcher.Instance)
            {
                _ = _dispatcher.InjectKey((ushort)vk, 0, isPressed: false, ext);
            }
        }
        _heldKeys.Clear();

        _logger.LogInformation("Released all remotely held keys and mouse buttons.");
    }

    private VirtualDesktopBounds GetEffectiveVirtualDesktopLocked()
    {
        if (_dispatcher != Win32NativeInputDispatcher.Instance || OperatingSystem.IsWindows())
        {
            try
            {
                if (_dispatcher.TryGetVirtualDesktop(out VirtualDesktopBounds bounds) &&
                    bounds.Width > 0 && bounds.Height > 0)
                {
                    return bounds;
                }
            }
            catch (DllNotFoundException)
            {
                // Fall back to configured monitor layout when running without native DLL in unit tests
            }
        }

        return DisplayCoordinateMapper.ComputeVirtualDesktopBounds(_monitors);
    }

    private void EnsureAuthorized(Guid sessionId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_sync)
        {
            if (sessionId != Guid.Empty && _authorizedSessionId == sessionId)
            {
                return;
            }

            _rejectedUnauthorized++;
        }

        throw new UnauthorizedAccessException(
            $"Remote input rejected: session {sessionId} does not have explicit host control permission.");
    }

    private void IncrementMalformedAndThrow(string message)
    {
        lock (_sync)
        {
            _rejectedMalformed++;
        }

        throw new ArgumentException(message);
    }

    private void ThrowIfNativeFailed(int status, string operation)
    {
        if (status == 0)
        {
            return;
        }

        string detail = _dispatcher.GetLastErrorMessage();
        string full = string.IsNullOrWhiteSpace(detail)
            ? $"Native input {operation} failed (status={status})."
            : detail;

        if (status == 3) // REMOTEX_ERR_ACCESS_DENIED (UIPI / elevated target)
        {
            throw new UnauthorizedAccessException(full);
        }

        throw new InvalidOperationException(full);
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            _authorizedSessionId = null;
            ReleaseHeldInputsCoreLocked();
        }

        return ValueTask.CompletedTask;
    }
}
