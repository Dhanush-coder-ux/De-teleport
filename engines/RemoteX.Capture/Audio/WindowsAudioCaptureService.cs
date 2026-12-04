using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using RemoteX.Capture.Interop;
using RemoteX.Contracts.Engines;

namespace RemoteX.Capture.Audio;

/// <summary>
/// Windows WASAPI shared-mode system loopback capture adapter backed by <c>RemoteX.Native.dll</c>.
/// Captures host playback audio and resamples/downmixes to interleaved 16-bit PCM frames (default 48 kHz stereo, 20 ms).
/// </summary>
public sealed class WindowsAudioCaptureService : IAudioCaptureService
{
    private readonly ILogger<WindowsAudioCaptureService> _logger;
    private readonly Lock _sync = new();

    private NativeAudioInterop.NativeAudioPcmCallback? _callbackDelegate;
    private IntPtr _nativeHandle;
    private int _sampleRate = 48000;
    private int _channels = 2;
    private int _frameDurationMs = 20;
    private bool _disposed;

    public WindowsAudioCaptureService(ILogger<WindowsAudioCaptureService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string AdapterName => "Windows WASAPI Loopback Capture (Shared Mode)";
    public bool IsSupportedOnCurrentPlatform => OperatingSystem.IsWindows();
    public bool IsCapturing { get; private set; }

    public event EventHandler<AudioPcmFrameEventArgs>? PcmFrameCaptured;

    public Task StartCaptureAsync(
        int sampleRate = 48000,
        int channels = 2,
        int frameDurationMs = 20,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WASAPI loopback capture is only supported on Windows.");
        }

        if (sampleRate is not (48000 or 24000 or 16000))
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "Sample rate must be 48000, 24000, or 16000 Hz.");
        }

        if (channels is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(channels), "Channels must be 1 or 2.");
        }

        if (frameDurationMs is not (10 or 20))
        {
            throw new ArgumentOutOfRangeException(nameof(frameDurationMs), "Frame duration must be 10 ms or 20 ms.");
        }

        lock (_sync)
        {
            if (IsCapturing)
            {
                return Task.CompletedTask;
            }

            NativeAudioInterop.EnsureLoaded();

            if (_nativeHandle == IntPtr.Zero ||
                _sampleRate != sampleRate ||
                _channels != channels ||
                _frameDurationMs != frameDurationMs)
            {
                DestroyNativeHandleLocked();
                _sampleRate = sampleRate;
                _channels = channels;
                _frameDurationMs = frameDurationMs;
                _callbackDelegate = OnNativePcmCaptured;

                int createStatus = NativeAudioInterop.remotex_audio_capture_create(
                    sampleRate,
                    channels,
                    frameDurationMs,
                    _callbackDelegate,
                    IntPtr.Zero,
                    out IntPtr handle);

                if (createStatus != (int)NativeCaptureInterop.NativeStatus.Ok || handle == IntPtr.Zero)
                {
                    throw NativeCaptureInterop.CreateException(createStatus, "Failed to create WASAPI loopback capture instance.");
                }

                _nativeHandle = handle;
            }

            int startStatus = NativeAudioInterop.remotex_audio_capture_start(_nativeHandle);
            if (startStatus != (int)NativeCaptureInterop.NativeStatus.Ok &&
                startStatus != (int)NativeCaptureInterop.NativeStatus.AlreadyRunning)
            {
                throw NativeCaptureInterop.CreateException(startStatus, "Failed to start WASAPI loopback audio capture.");
            }

            IsCapturing = true;
            _logger.LogInformation("Started {Adapter} ({Rate} Hz, {Channels} ch, {FrameMs} ms).",
                AdapterName, _sampleRate, _channels, _frameDurationMs);
        }

        return Task.CompletedTask;
    }

    public Task StopCaptureAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            if (!IsCapturing && _nativeHandle == IntPtr.Zero)
            {
                return Task.CompletedTask;
            }

            if (_nativeHandle != IntPtr.Zero)
            {
                NativeAudioInterop.remotex_audio_capture_stop(_nativeHandle);
            }

            IsCapturing = false;
            _logger.LogInformation("Stopped {Adapter}.", AdapterName);
        }

        return Task.CompletedTask;
    }

    private void OnNativePcmCaptured(
        IntPtr pcmInterleaved,
        int framesPerChannel,
        int sampleRate,
        int channels,
        long timestampQpcTicks,
        IntPtr userData)
    {
        if (_disposed || !IsCapturing || pcmInterleaved == IntPtr.Zero || framesPerChannel <= 0)
        {
            return;
        }

        int byteCount = framesPerChannel * channels * sizeof(short);
        if (byteCount <= 0 || byteCount > 64 * 1024)
        {
            return;
        }

        var copy = new byte[byteCount];
        Marshal.Copy(pcmInterleaved, copy, 0, byteCount);

        PcmFrameCaptured?.Invoke(this, new AudioPcmFrameEventArgs(
            copy,
            sampleRate,
            channels,
            framesPerChannel,
            timestampQpcTicks));
    }

    private void DestroyNativeHandleLocked()
    {
        if (_nativeHandle != IntPtr.Zero)
        {
            NativeAudioInterop.remotex_audio_capture_stop(_nativeHandle);
            NativeAudioInterop.remotex_audio_capture_destroy(_nativeHandle);
            _nativeHandle = IntPtr.Zero;
        }

        IsCapturing = false;
        _callbackDelegate = null;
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
            DestroyNativeHandleLocked();
        }

        return ValueTask.CompletedTask;
    }
}
