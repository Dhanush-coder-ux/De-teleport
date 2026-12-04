using System.Reflection;
using System.Runtime.InteropServices;
using RemoteX.Core.Interop;

namespace RemoteX.Input.Interop;

internal static class NativeInputInterop
{
    private const string LibraryName = "RemoteX.Native";

    static NativeInputInterop()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeInputInterop).Assembly, ResolveNativeLibrary);
    }

    private static IntPtr ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        => NativeLibraryLoader.Resolve(libraryName, LibraryName, typeof(NativeInputInterop).Assembly);

    internal static void EnsureLoaded()
        => NativeLibraryLoader.EnsureLoaded(LibraryName, typeof(NativeInputInterop).Assembly);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_input_get_virtual_desktop(
        out int outLeft,
        out int outTop,
        out int outWidth,
        out int outHeight);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_input_inject_mouse_move(
        int virtualLeft,
        int virtualTop,
        int virtualWidth,
        int virtualHeight,
        int targetPixelX,
        int targetPixelY);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_input_inject_mouse_button(
        int button,
        int isPressed,
        int virtualLeft,
        int virtualTop,
        int virtualWidth,
        int virtualHeight,
        int targetPixelX,
        int targetPixelY);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_input_inject_scroll(
        int deltaX,
        int deltaY);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_input_inject_key(
        ushort virtualKeyCode,
        ushort scanCode,
        int isPressed,
        int isExtended);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    internal static extern void remotex_capture_get_last_error(
        [Out] char[] buffer,
        int capacity);

    internal static string GetLastErrorMessage()
    {
        try
        {
            var buf = new char[512];
            remotex_capture_get_last_error(buf, buf.Length);
            int nullIdx = Array.IndexOf(buf, '\0');
            return nullIdx >= 0 ? new string(buf, 0, nullIdx) : new string(buf);
        }
        catch
        {
            return string.Empty;
        }
    }
}
