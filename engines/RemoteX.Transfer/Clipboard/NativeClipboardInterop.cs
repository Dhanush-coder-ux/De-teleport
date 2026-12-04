using System.Reflection;
using System.Runtime.InteropServices;
using RemoteX.Core.Interop;

namespace RemoteX.Transfer.Clipboard;

internal static class NativeClipboardInterop
{
    private const string LibraryName = "RemoteX.Native";

    static NativeClipboardInterop()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeClipboardInterop).Assembly, ResolveNativeLibrary);
    }

    private static IntPtr ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        => NativeLibraryLoader.Resolve(libraryName, LibraryName, typeof(NativeClipboardInterop).Assembly);

    internal static void EnsureLoaded()
        => NativeLibraryLoader.EnsureLoaded(LibraryName, typeof(NativeClipboardInterop).Assembly);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void NativeClipboardTextCallback(
        IntPtr utf8Data,
        int utf8ByteLength,
        uint sequenceNumber,
        IntPtr userData);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_clipboard_create(
        int maxTextBytes,
        NativeClipboardTextCallback onTextChanged,
        IntPtr userData,
        out IntPtr outMonitorHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_clipboard_start(IntPtr monitorHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_clipboard_stop(IntPtr monitorHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_clipboard_set_text(
        IntPtr monitorHandle,
        byte[] utf8Data,
        int utf8ByteLength,
        out uint outSequenceNumber);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern uint remotex_clipboard_get_sequence_number();

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern void remotex_clipboard_destroy(IntPtr monitorHandle);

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
