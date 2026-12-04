using System.Runtime.InteropServices;

namespace RemoteX.Capture.Interop;

internal static class NativeAudioInterop
{
    private const string LibraryName = "RemoteX.Native";

    static NativeAudioInterop()
    {
        // Trigger NativeCaptureInterop's assembly-level DllImportResolver once.
        NativeCaptureInterop.EnsureLoaded();
    }

    internal static void EnsureLoaded()
        => NativeCaptureInterop.EnsureLoaded();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void NativeAudioPcmCallback(
        IntPtr pcmInterleaved,
        int framesPerChannel,
        int sampleRate,
        int channels,
        long timestampQpcTicks,
        IntPtr userData);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_audio_capture_create(
        int targetSampleRate,
        int targetChannels,
        int frameDurationMs,
        NativeAudioPcmCallback onPcmCaptured,
        IntPtr userData,
        out IntPtr outCaptureHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_audio_capture_start(IntPtr captureHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_audio_capture_stop(IntPtr captureHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern void remotex_audio_capture_destroy(IntPtr captureHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_audio_playback_create(
        int inputSampleRate,
        int inputChannels,
        out IntPtr outPlaybackHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_audio_playback_start(IntPtr playbackHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_audio_playback_submit(
        IntPtr playbackHandle,
        IntPtr pcmInterleaved,
        int framesPerChannel);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_audio_playback_set_volume(
        IntPtr playbackHandle,
        float volume,
        int muted);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern ulong remotex_audio_playback_get_dropped_frames(IntPtr playbackHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern int remotex_audio_playback_stop(IntPtr playbackHandle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.StdCall)]
    internal static extern void remotex_audio_playback_destroy(IntPtr playbackHandle);

    internal static string GetLastErrorMessage()
        => NativeCaptureInterop.GetLastErrorMessage();
}
