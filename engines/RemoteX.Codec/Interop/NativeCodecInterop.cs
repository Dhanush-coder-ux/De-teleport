using System.Runtime.InteropServices;
using RemoteX.Core.Interop;

namespace RemoteX.Codec.Interop;

internal static class NativeCodecInterop
{
    private const string LibraryName = "RemoteX.Native";

    static NativeCodecInterop()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeCodecInterop).Assembly, ResolveNativeLibrary);
    }

    private static IntPtr ResolveNativeLibrary(string libraryName, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
        => NativeLibraryLoader.Resolve(libraryName, LibraryName, typeof(NativeCodecInterop).Assembly);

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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct NativeCodecCapabilities
    {
        public int HardwareEncodeAvailable;
        public int HardwareDecodeAvailable;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string EncoderName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DecoderName;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void NativeEncodedPacketCallback(
        IntPtr userContext,
        IntPtr h264AnnexBData,
        int byteLength,
        long timestampHns,
        int isKeyFrame,
        int isHardwareEncoded,
        int isGpuDirectPath);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void NativeDecodedFrameCallback(
        IntPtr userContext,
        IntPtr bgraData,
        int width,
        int height,
        int stride,
        long timestampHns,
        int isHardwareDecoded);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_codec_query_capabilities(out NativeCodecCapabilities outCaps);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    internal static extern int remotex_encoder_create(
        int width,
        int height,
        int fps,
        int bitrateKbps,
        int preferHardware,
        NativeEncodedPacketCallback onEncodedPacket,
        IntPtr userContext,
        out IntPtr outEncoderHandle,
        out int outIsHardware,
        out int outIsGpuDirectCapable,
        [Out] char[] outAdapterName,
        int adapterNameCapacity);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_encoder_encode_bgra(
        IntPtr encoderHandle,
        IntPtr bgraData,
        int width,
        int height,
        int stride,
        long timestampHns);

    internal static bool SupportsBgraScaling => NativeLibrary.TryGetExport(
        ResolveNativeLibrary(LibraryName, typeof(NativeCodecInterop).Assembly, null),
        nameof(remotex_encoder_encode_bgra_scaled), out _);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_encoder_encode_bgra_scaled(
        IntPtr encoderHandle,
        IntPtr bgraData,
        int width,
        int height,
        int stride,
        long timestampHns);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_encoder_encode_d3d11(
        IntPtr encoderHandle,
        IntPtr d3d11Device,
        IntPtr d3d11Texture2D,
        int width,
        int height,
        long timestampHns);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_encoder_update_bitrate(IntPtr encoderHandle, int bitrateKbps);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_encoder_request_keyframe(IntPtr encoderHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern void remotex_encoder_destroy(IntPtr encoderHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    internal static extern int remotex_decoder_create(
        int preferHardware,
        NativeDecodedFrameCallback onDecodedFrame,
        IntPtr userContext,
        out IntPtr outDecoderHandle,
        out int outIsHardware,
        [Out] char[] outAdapterName,
        int adapterNameCapacity);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_decoder_decode_h264(
        IntPtr decoderHandle,
        IntPtr h264AnnexBData,
        int byteLength,
        long timestampHns);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern void remotex_decoder_destroy(IntPtr decoderHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    internal static extern int remotex_recorder_create(
        string outputFilePath,
        int width,
        int height,
        int fps,
        int bitrateKbps,
        out IntPtr outRecorderHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_recorder_write_bgra(
        IntPtr recorderHandle,
        IntPtr bgraData,
        int width,
        int height,
        int stride,
        long timestampHns);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern void remotex_recorder_destroy(IntPtr recorderHandle);
}
