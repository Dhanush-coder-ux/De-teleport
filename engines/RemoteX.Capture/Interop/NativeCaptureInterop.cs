using System.Runtime.InteropServices;
using RemoteX.Contracts.Engines;
using RemoteX.Core.Interop;

namespace RemoteX.Capture.Interop;

internal static class NativeCaptureInterop
{
    private const string LibraryName = "RemoteX.Native";

    static NativeCaptureInterop()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeCaptureInterop).Assembly, ResolveNativeLibrary);
    }

    internal static void EnsureLoaded()
        => NativeLibraryLoader.EnsureLoaded(LibraryName, typeof(NativeCaptureInterop).Assembly);

    private static IntPtr ResolveNativeLibrary(string libraryName, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
        => NativeLibraryLoader.Resolve(libraryName, LibraryName, typeof(NativeCaptureInterop).Assembly);

    internal enum NativeStatus : int
    {
        Ok = 0,
        InvalidArg = 1,
        Unsupported = 2,
        AccessDenied = 3,
        MonitorNotFound = 4,
        DisplayDisconnected = 5,
        DeviceLost = 6,
        AlreadyRunning = 7,
        NotRunning = 8,
        Internal = 9
    }

    internal enum NativeBackend : int
    {
        Auto = 0,
        Wgc = 1,
        Dxgi = 2
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct NativeMonitorInfo
    {
        public ulong HMonitor;
        public int Left;
        public int Top;
        public int Width;
        public int Height;
        public int IsPrimary;
        public double ScaleFactor;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string MonitorId;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string FriendlyName;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void NativeFrameCallback(
        IntPtr userContext,
        IntPtr bgraData,
        int width,
        int height,
        int stride,
        long qpcTimestamp,
        int backendUsed);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void NativeGpuFrameCallback(
        IntPtr userContext,
        IntPtr d3d11Device,
        IntPtr d3d11Texture2D,
        int width,
        int height,
        long qpcTimestamp,
        int backendUsed);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    internal delegate void NativeStatusCallback(
        IntPtr userContext,
        int statusCode,
        [MarshalAs(UnmanagedType.LPWStr)] string? message);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_capture_is_wgc_supported();

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_enumerate_monitors(
        [Out] NativeMonitorInfo[]? buffer,
        int capacity,
        out int outCount);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_capture_create(
        ulong hmonitor,
        int targetFps,
        int captureCursor,
        int preferredBackend,
        NativeFrameCallback onFrame,
        NativeStatusCallback onStatus,
        IntPtr userContext,
        out IntPtr outSessionHandle,
        out int outSelectedBackend);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_capture_set_gpu_callback(
        IntPtr sessionHandle,
        NativeGpuFrameCallback? onGpuFrame,
        IntPtr gpuUserContext,
        int suppressCpuReadbackWhenGpuAttached);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern void remotex_capture_release_gpu_frame(IntPtr d3d11Texture2D);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_capture_start(IntPtr sessionHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_capture_stop(IntPtr sessionHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern void remotex_capture_destroy(IntPtr sessionHandle);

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

    internal static CaptureErrorCode MapStatus(int statusCode) => (NativeStatus)statusCode switch
    {
        NativeStatus.Unsupported => CaptureErrorCode.UnsupportedHardware,
        NativeStatus.AccessDenied => CaptureErrorCode.AccessDenied,
        NativeStatus.MonitorNotFound => CaptureErrorCode.MonitorNotFound,
        NativeStatus.DisplayDisconnected => CaptureErrorCode.DisplayDisconnected,
        NativeStatus.DeviceLost => CaptureErrorCode.DeviceLost,
        NativeStatus.AlreadyRunning => CaptureErrorCode.AlreadyRunning,
        _ => CaptureErrorCode.Unknown
    };

    internal static CaptureException CreateException(int statusCode, string fallbackMessage)
    {
        string detail = GetLastErrorMessage();
        string message = string.IsNullOrWhiteSpace(detail) ? fallbackMessage : $"{fallbackMessage}: {detail}";
        return new CaptureException(MapStatus(statusCode), message);
    }
}
