using Avalonia.Input;
using RemoteX.Contracts.Engines;

namespace RemoteX.Desktop.Input;

/// <summary>
/// Translates Avalonia keyboard and pointer events into Windows-compatible <see cref="RemoteKeyEvent"/>
/// and <see cref="RemoteMouseButton"/> payloads.
/// </summary>
public static class AvaloniaKeyTranslator
{
    public static bool TryTranslateKey(
        Key key,
        KeyModifiers modifiers,
        bool isPressed,
        out RemoteKeyEvent? remoteKey)
    {
        if (!TryMapToVirtualKey(key, out int vk, out bool isExtended))
        {
            remoteKey = null;
            return false;
        }

        remoteKey = new RemoteKeyEvent(
            VirtualKeyCode: vk,
            IsPressed: isPressed,
            Shift: modifiers.HasFlag(KeyModifiers.Shift) || vk is 0xA0 or 0xA1 or 0x10,
            Control: modifiers.HasFlag(KeyModifiers.Control) || vk is 0xA2 or 0xA3 or 0x11,
            Alt: modifiers.HasFlag(KeyModifiers.Alt) || vk is 0xA4 or 0xA5 or 0x12,
            Meta: modifiers.HasFlag(KeyModifiers.Meta) || vk is 0x5B or 0x5C,
            ScanCode: 0,
            IsExtended: isExtended);
        return true;
    }

    public static bool TryMapToVirtualKey(Key key, out int virtualKeyCode, out bool isExtended)
    {
        isExtended = false;

        if (key is >= Key.A and <= Key.Z)
        {
            virtualKeyCode = 0x41 + (key - Key.A);
            return true;
        }

        if (key is >= Key.D0 and <= Key.D9)
        {
            virtualKeyCode = 0x30 + (key - Key.D0);
            return true;
        }

        if (key is >= Key.NumPad0 and <= Key.NumPad9)
        {
            virtualKeyCode = 0x60 + (key - Key.NumPad0);
            return true;
        }

        if (key is >= Key.F1 and <= Key.F24)
        {
            virtualKeyCode = 0x70 + (key - Key.F1);
            return true;
        }

        switch (key)
        {
            case Key.Back: virtualKeyCode = 0x08; return true;
            case Key.Tab: virtualKeyCode = 0x09; return true;
            case Key.Clear: virtualKeyCode = 0x0C; return true;
            case Key.Enter: virtualKeyCode = 0x0D; return true;
            case Key.Pause: virtualKeyCode = 0x13; return true;
            case Key.CapsLock: virtualKeyCode = 0x14; return true;
            case Key.Escape: virtualKeyCode = 0x1B; return true;
            case Key.Space: virtualKeyCode = 0x20; return true;
            case Key.PageUp: virtualKeyCode = 0x21; isExtended = true; return true;
            case Key.PageDown: virtualKeyCode = 0x22; isExtended = true; return true;
            case Key.End: virtualKeyCode = 0x23; isExtended = true; return true;
            case Key.Home: virtualKeyCode = 0x24; isExtended = true; return true;
            case Key.Left: virtualKeyCode = 0x25; isExtended = true; return true;
            case Key.Up: virtualKeyCode = 0x26; isExtended = true; return true;
            case Key.Right: virtualKeyCode = 0x27; isExtended = true; return true;
            case Key.Down: virtualKeyCode = 0x28; isExtended = true; return true;
            case Key.PrintScreen: virtualKeyCode = 0x2C; isExtended = true; return true;
            case Key.Insert: virtualKeyCode = 0x2D; isExtended = true; return true;
            case Key.Delete: virtualKeyCode = 0x2E; isExtended = true; return true;
            case Key.LWin: virtualKeyCode = 0x5B; isExtended = true; return true;
            case Key.RWin: virtualKeyCode = 0x5C; isExtended = true; return true;
            case Key.Apps: virtualKeyCode = 0x5D; isExtended = true; return true;
            case Key.Multiply: virtualKeyCode = 0x6A; return true;
            case Key.Add: virtualKeyCode = 0x6B; return true;
            case Key.Separator: virtualKeyCode = 0x6C; return true;
            case Key.Subtract: virtualKeyCode = 0x6D; return true;
            case Key.Decimal: virtualKeyCode = 0x6E; return true;
            case Key.Divide: virtualKeyCode = 0x6F; isExtended = true; return true;
            case Key.NumLock: virtualKeyCode = 0x90; isExtended = true; return true;
            case Key.Scroll: virtualKeyCode = 0x91; return true;
            case Key.LeftShift: virtualKeyCode = 0xA0; return true;
            case Key.RightShift: virtualKeyCode = 0xA1; return true;
            case Key.LeftCtrl: virtualKeyCode = 0xA2; return true;
            case Key.RightCtrl: virtualKeyCode = 0xA3; isExtended = true; return true;
            case Key.LeftAlt: virtualKeyCode = 0xA4; return true;
            case Key.RightAlt: virtualKeyCode = 0xA5; isExtended = true; return true;
            case Key.OemSemicolon: virtualKeyCode = 0xBA; return true;
            case Key.OemPlus: virtualKeyCode = 0xBB; return true;
            case Key.OemComma: virtualKeyCode = 0xBC; return true;
            case Key.OemMinus: virtualKeyCode = 0xBD; return true;
            case Key.OemPeriod: virtualKeyCode = 0xBE; return true;
            case Key.OemQuestion: virtualKeyCode = 0xBF; return true;
            case Key.OemTilde: virtualKeyCode = 0xC0; return true;
            case Key.OemOpenBrackets: virtualKeyCode = 0xDB; return true;
            case Key.OemPipe: virtualKeyCode = 0xDC; return true;
            case Key.OemCloseBrackets: virtualKeyCode = 0xDD; return true;
            case Key.OemQuotes: virtualKeyCode = 0xDE; return true;
            case Key.Oem8: virtualKeyCode = 0xDF; return true;
            case Key.OemBackslash: virtualKeyCode = 0xE2; return true;
            default:
                virtualKeyCode = 0;
                return false;
        }
    }

    public static bool TryMapPointerUpdateKind(PointerUpdateKind kind, out RemoteMouseButton button, out bool isPressed)
    {
        switch (kind)
        {
            case PointerUpdateKind.LeftButtonPressed: button = RemoteMouseButton.Left; isPressed = true; return true;
            case PointerUpdateKind.LeftButtonReleased: button = RemoteMouseButton.Left; isPressed = false; return true;
            case PointerUpdateKind.RightButtonPressed: button = RemoteMouseButton.Right; isPressed = true; return true;
            case PointerUpdateKind.RightButtonReleased: button = RemoteMouseButton.Right; isPressed = false; return true;
            case PointerUpdateKind.MiddleButtonPressed: button = RemoteMouseButton.Middle; isPressed = true; return true;
            case PointerUpdateKind.MiddleButtonReleased: button = RemoteMouseButton.Middle; isPressed = false; return true;
            case PointerUpdateKind.XButton1Pressed: button = RemoteMouseButton.XButton1; isPressed = true; return true;
            case PointerUpdateKind.XButton1Released: button = RemoteMouseButton.XButton1; isPressed = false; return true;
            case PointerUpdateKind.XButton2Pressed: button = RemoteMouseButton.XButton2; isPressed = true; return true;
            case PointerUpdateKind.XButton2Released: button = RemoteMouseButton.XButton2; isPressed = false; return true;
            default:
                button = default;
                isPressed = false;
                return false;
        }
    }
}
