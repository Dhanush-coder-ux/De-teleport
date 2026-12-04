using Avalonia.Input;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteX.Contracts.Engines;
using RemoteX.Desktop.Input;
using RemoteX.Input.Coordinates;
using RemoteX.Input.Protocol;
using RemoteX.Input.Windows;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class RemoteInputUnitTests
{
    private sealed class RecordingNativeDispatcher : INativeInputDispatcher
    {
        public VirtualDesktopBounds VirtualBounds { get; set; } = new(-1920, -1080, 5760, 2160);
        public List<(int X, int Y)> MouseMoves { get; } = [];
        public List<(RemoteMouseButton Button, bool Pressed, int X, int Y)> MouseButtons { get; } = [];
        public List<(int Dx, int Dy)> Scrolls { get; } = [];
        public List<(ushort Vk, bool Pressed, bool Extended)> Keys { get; } = [];

        public bool TryGetVirtualDesktop(out VirtualDesktopBounds bounds)
        {
            bounds = VirtualBounds;
            return true;
        }

        public int InjectMouseMove(VirtualDesktopBounds desktop, HostPixelPoint target)
        {
            MouseMoves.Add((target.X, target.Y));
            return 0;
        }

        public int InjectMouseButton(RemoteMouseButton button, bool isPressed, VirtualDesktopBounds desktop, HostPixelPoint target)
        {
            MouseButtons.Add((button, isPressed, target.X, target.Y));
            return 0;
        }

        public int InjectScroll(int deltaX, int deltaY)
        {
            Scrolls.Add((deltaX, deltaY));
            return 0;
        }

        public int InjectKey(ushort virtualKeyCode, ushort scanCode, bool isPressed, bool isExtended)
        {
            Keys.Add((virtualKeyCode, isPressed, isExtended));
            return 0;
        }

        public string GetLastErrorMessage() => string.Empty;
    }

    [Fact]
    public void Protocol_RoundTripsMouseMove_Buttons_Scroll_AndKeysWithModifiers()
    {
        Guid sid = Guid.NewGuid();

        byte[] moveRaw = RemoteInputProtocol.EncodeMouseMove(sid, 1, new RemoteMouseMoveEvent(0.25, 0.75, @"\\.\DISPLAY2"));
        Assert.True(RemoteInputProtocol.TryDecode(moveRaw, out var moveEnv, out var moveErr));
        Assert.Equal(InputRejectionReason.None, moveErr);
        Assert.Equal(0.25, moveEnv!.MouseMove!.NormalizedX, 6);
        Assert.Equal(0.75, moveEnv.MouseMove.NormalizedY, 6);
        Assert.Equal(@"\\.\DISPLAY2", moveEnv.MouseMove.MonitorId);

        foreach (RemoteMouseButton btn in Enum.GetValues<RemoteMouseButton>())
        {
            foreach (bool pressed in new[] { true, false })
            {
                byte[] btnRaw = RemoteInputProtocol.EncodeMouseButton(sid, 2, new RemoteMouseButtonEvent(btn, pressed, 0.5, 0.5, @"\\.\DISPLAY1"));
                Assert.True(RemoteInputProtocol.TryDecode(btnRaw, out var btnEnv, out _));
                Assert.Equal(btn, btnEnv!.MouseButton!.Button);
                Assert.Equal(pressed, btnEnv.MouseButton.IsPressed);
            }
        }

        byte[] scrollRaw = RemoteInputProtocol.EncodeScroll(sid, 3, new RemoteScrollEvent(120, -240, 0.4, 0.6, @"\\.\DISPLAY1"));
        Assert.True(RemoteInputProtocol.TryDecode(scrollRaw, out var scrollEnv, out _));
        Assert.Equal(120, scrollEnv!.MouseScroll!.DeltaX);
        Assert.Equal(-240, scrollEnv.MouseScroll.DeltaY);

        byte[] keyRaw = RemoteInputProtocol.EncodeKey(sid, 4, new RemoteKeyEvent(0x41, true, Shift: true, Control: true, Alt: false, Meta: false, IsExtended: false));
        Assert.True(RemoteInputProtocol.TryDecode(keyRaw, out var keyEnv, out _));
        Assert.Equal(0x41, keyEnv!.Key!.VirtualKeyCode);
        Assert.True(keyEnv.Key.IsPressed);
        Assert.True(keyEnv.Key.Shift);
        Assert.True(keyEnv.Key.Control);
        Assert.False(keyEnv.Key.Alt);
    }

    [Fact]
    public void Protocol_RejectsMalformed_Oversized_WrongSession_Replay_AndRateLimited()
    {
        Guid validSid = Guid.NewGuid();
        Guid wrongSid = Guid.NewGuid();
        var validator = new RemoteInputSessionValidator(validSid, maxMouseMovesPerSecond: 10, maxControlEventsPerSecond: 10);

        Assert.False(RemoteInputProtocol.TryDecode("SHORT"u8, out _, out var err1));
        Assert.Equal(InputRejectionReason.Malformed, err1);

        byte[] oversized = new byte[RemoteInputProtocol.MaxMonitorSyncBytes + 10];
        Assert.False(RemoteInputProtocol.TryDecode(oversized, out _, out _));

        // Corrupt normalized coordinate (NaN)
        byte[] badCoord = RemoteInputProtocol.EncodeMouseMove(validSid, 1, new RemoteMouseMoveEvent(0.5, 0.5, "m"));
        BitConverter.GetBytes(double.NaN).CopyTo(badCoord, RemoteInputProtocol.HeaderSize);
        Assert.False(RemoteInputProtocol.TryDecode(badCoord, out _, out _));

        // Wrong session rejected
        byte[] wrongSessionPkt = RemoteInputProtocol.EncodeMouseMove(wrongSid, 1, new RemoteMouseMoveEvent(0.5, 0.5, "m"));
        Assert.True(RemoteInputProtocol.TryDecode(wrongSessionPkt, out var wrongEnv, out _));
        Assert.Equal(InputRejectionReason.WrongSession, validator.Validate(wrongEnv!));

        // Stale/replay sequence rejected (1 valid move consumes 1/10 quota)
        byte[] seq10 = RemoteInputProtocol.EncodeMouseMove(validSid, 10, new RemoteMouseMoveEvent(0.5, 0.5, "m"));
        Assert.True(RemoteInputProtocol.TryDecode(seq10, out var env10, out _));
        Assert.Equal(InputRejectionReason.None, validator.Validate(env10!));

        byte[] staleSeq9 = RemoteInputProtocol.EncodeMouseMove(validSid, 9, new RemoteMouseMoveEvent(0.5, 0.5, "m"));
        Assert.True(RemoteInputProtocol.TryDecode(staleSeq9, out var env9, out _));
        Assert.Equal(InputRejectionReason.StaleOrDuplicateSequence, validator.Validate(env9!));

        // Rate limiting: remaining 9 valid moves succeed, 11th total move within 1s triggers RateLimited
        for (ulong s = 11; s <= 19; s++)
        {
            byte[] okPkt = RemoteInputProtocol.EncodeMouseMove(validSid, s, new RemoteMouseMoveEvent(0.5, 0.5, "m"));
            RemoteInputProtocol.TryDecode(okPkt, out var okEnv, out _);
            Assert.Equal(InputRejectionReason.None, validator.Validate(okEnv!));
        }

        byte[] burstPkt = RemoteInputProtocol.EncodeMouseMove(validSid, 20, new RemoteMouseMoveEvent(0.5, 0.5, "m"));
        RemoteInputProtocol.TryDecode(burstPkt, out var burstEnv, out _);
        Assert.Equal(InputRejectionReason.RateLimited, validator.Validate(burstEnv!));
    }

    [Fact]
    public void CoordinateMapper_HandlesAspectRatioLetterbox_NegativeMultiMonitor_AndDisplayChanges()
    {
        // 16:9 frame (1920x1080) inside 1000x800 viewer box:
        // scale = 1000/1920 = 0.520833..., rendered = 1000x562.5, top offset = (800-562.5)/2 = 118.75
        Assert.True(DisplayCoordinateMapper.TryMapViewerPointerToNormalized(
            500, 118.75 + (562.5 / 2.0), 1000, 800, 1920, 1080,
            out double nx, out double ny, out bool inArea));
        Assert.True(inArea);
        Assert.InRange(nx, 0.499, 0.501);
        Assert.InRange(ny, 0.499, 0.501);

        // Pointer in top letterbox bar reports outside area and clamps Y to 0.0
        Assert.True(DisplayCoordinateMapper.TryMapViewerPointerToNormalized(
            250, 10, 1000, 800, 1920, 1080,
            out double _, out double topClampedY, out bool inTopBar));
        Assert.False(inTopBar);
        Assert.Equal(0.0, topClampedY);

        // Multi-monitor layout with left monitor at negative X (-1920, 0) and top monitor at negative Y (0, -1440)
        var leftMon = new MonitorDescriptor(@"\\.\DISPLAY_LEFT", "Left", 1920, 1080, -1920, 0, false, 1.0);
        var topMon = new MonitorDescriptor(@"\\.\DISPLAY_TOP", "Top 4K", 3840, 2160, 0, -2160, false, 1.5);
        var primary = new MonitorDescriptor(@"\\.\DISPLAY1", "Primary", 2560, 1440, 0, 0, true, 1.25);

        VirtualDesktopBounds bounds = DisplayCoordinateMapper.ComputeVirtualDesktopBounds([leftMon, topMon, primary]);
        Assert.Equal(-1920, bounds.Left);
        Assert.Equal(-2160, bounds.Top);
        Assert.Equal(5760, bounds.Width);
        Assert.Equal(3600, bounds.Height);

        HostPixelPoint leftCenter = DisplayCoordinateMapper.MapNormalizedToHostPixel(0.5, 0.5, leftMon, bounds);
        Assert.True(leftCenter.X < 0);
        Assert.InRange(leftCenter.X, -961, -959);

        HostPixelPoint topOrigin = DisplayCoordinateMapper.MapNormalizedToHostPixel(0.0, 0.0, topMon, bounds);
        Assert.Equal(0, topOrigin.X);
        Assert.Equal(-2160, topOrigin.Y);
    }

    [Fact]
    public void AvaloniaKeyTranslator_MapsModifiers_Function_AndNavigationKeys()
    {
        Assert.True(AvaloniaKeyTranslator.TryTranslateKey(Key.F5, KeyModifiers.Control | KeyModifiers.Shift, true, out var f5));
        Assert.Equal(0x74, f5!.VirtualKeyCode);
        Assert.True(f5.Control);
        Assert.True(f5.Shift);
        Assert.True(f5.IsPressed);

        Assert.True(AvaloniaKeyTranslator.TryTranslateKey(Key.Left, KeyModifiers.None, true, out var left));
        Assert.Equal(0x25, left!.VirtualKeyCode);
        Assert.True(left.IsExtended);

        Assert.True(AvaloniaKeyTranslator.TryTranslateKey(Key.LWin, KeyModifiers.Meta, true, out var lwin));
        Assert.Equal(0x5B, lwin!.VirtualKeyCode);
        Assert.True(lwin.IsExtended);
    }

    [Fact]
    public async Task WindowsInputInjector_EnforcesAuthorization_TracksHeldKeys_AndReleasesAllOnRevokeAndDispose()
    {
        var dispatcher = new RecordingNativeDispatcher();
        await using var injector = new WindowsInputInjector(NullLogger<WindowsInputInjector>.Instance, dispatcher);
        Guid sessionId = Guid.NewGuid();

        var monitors = new[]
        {
            new MonitorDescriptor(@"\\.\DISPLAY_LEFT", "Left", 1920, 1080, -1920, 0, false, 1.0),
            new MonitorDescriptor(@"\\.\DISPLAY1", "Primary", 1920, 1080, 0, 0, true, 1.0)
        };
        injector.SetMonitorLayout(monitors, monitors[0]);

        // Disabled by default -> rejects unauthorized injection
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            injector.InjectMouseMoveAsync(sessionId, new RemoteMouseMoveEvent(0.5, 0.5, @"\\.\DISPLAY_LEFT")).AsTask());
        Assert.Equal(1, injector.GetMetrics().RejectedUnauthorized);
        Assert.Empty(dispatcher.MouseMoves);

        // Authorize -> injects mapped negative coordinates and tracks held keys/buttons
        injector.AuthorizeSession(sessionId, "Unit test");
        await injector.InjectMouseMoveAsync(sessionId, new RemoteMouseMoveEvent(0.5, 0.5, @"\\.\DISPLAY_LEFT"));
        Assert.Single(dispatcher.MouseMoves);
        Assert.True(dispatcher.MouseMoves[0].X < 0);

        await injector.InjectMouseButtonAsync(sessionId, new RemoteMouseButtonEvent(RemoteMouseButton.Left, true, 0.5, 0.5, @"\\.\DISPLAY_LEFT"));
        await injector.InjectKeyAsync(sessionId, new RemoteKeyEvent(0xA2, true, false, true, false, false)); // LCtrl down
        await injector.InjectKeyAsync(sessionId, new RemoteKeyEvent(0x41, true, false, true, false, false)); // 'A' down
        Assert.Equal(2, injector.GetMetrics().HeldKeysCount);
        Assert.Equal(1, injector.GetMetrics().HeldMouseButtonsCount);

        // Revoke -> releases all held keys & buttons automatically and blocks further input
        injector.RevokeSession(sessionId, "Emergency stop");
        Assert.Equal(0, injector.GetMetrics().HeldKeysCount);
        Assert.Equal(0, injector.GetMetrics().HeldMouseButtonsCount);
        Assert.Contains(dispatcher.MouseButtons, b => b.Button == RemoteMouseButton.Left && !b.Pressed);
        Assert.Contains(dispatcher.Keys, k => k.Vk == 0xA2 && !k.Pressed);
        Assert.Contains(dispatcher.Keys, k => k.Vk == 0x41 && !k.Pressed);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            injector.InjectKeyAsync(sessionId, new RemoteKeyEvent(0x41, true, false, false, false, false)).AsTask());
    }
}
