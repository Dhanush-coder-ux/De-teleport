using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using RemoteX.Capture.Interop;
using RemoteX.Contracts.Engines;

namespace RemoteX.Capture.Audio;

/// <summary>
/// Windows WASAPI low-latency shared-mode PCM audio renderer backed by <c>RemoteX.Native.dll</c>.
/// Supports jitter-buffered playback, non-blocking submission, local mute, and smooth volume scaling.
/// </summary>
public sealed class WindowsAudioPlaybackService : IAudioPlaybackService
{
    private readonly ILogger<WindowsAudioPlaybackService> _logger;
    private readonly Lock _sync = new();

    private IntPtr _nativeHandle;
    private int _sampleRate = 48000;
    private int _channels = 2;
    private bool _disposed;

    public WindowsAudioPlaybackService(ILogger<WindowsAudioPlaybackService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string AdapterName => "Windows WASAPI Audio Renderer (Shared Mode)";
    public bool IsSupportedOnCurrentPlatform => OperatingSystem.IsWindows();
    public bool IsPlaying { get; private set; }
    public bool IsMuted { get; private set; }
    public double Volume { get; private set; } = 1.0;

    public Task StartPlaybackAsync(int sampleRate = 48000, int channels = 2, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("WASAPI audio playback is only supported on Windows.");
        }

        if (sampleRate is not (48000 or 24000 or 16000))
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "Sample rate must be 48000, 24000, or 16000 Hz.");
        }

        if (channels is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(channels), "Channels must be 1 or 2.");
        }

        lock (_sync)
        {
            if (IsPlaying)
            {
                return Task.CompletedTask;
            }

            NativeAudioInterop.EnsureLoaded();

            if (_nativeHandle == IntPtr.Zero || _sampleRate != sampleRate || _channels != channels)
            {
                DestroyNativeHandleLocked();
                _sampleRate = sampleRate;
                _channels = channels;

                int createStatus = NativeAudioInterop.remotex_audio_playback_create(sampleRate, channels, out IntPtr handle);
                if (createStatus != (int)NativeCaptureInterop.NativeStatus.Ok || handle == IntPtr.Zero)
                {
                    throw NativeCaptureInterop.CreateException(createStatus, "Failed to create WASAPI audio playback instance.");
                }

                _nativeHandle = handle;
            }

            NativeAudioInterop.remotex_audio_playback_set_volume(_nativeHandle, (float)Volume, IsMuted ? 1 : 0);

            int startStatus = NativeAudioInterop.remotex_audio_playback_start(_nativeHandle);
            if (startStatus != (int)NativeCaptureInterop.NativeStatus.Ok &&
                startStatus != (int)NativeCaptureInterop.NativeStatus.AlreadyRunning)
            {
                throw NativeCaptureInterop.CreateException(startStatus, "Failed to start WASAPI audio playback.");
            }

            IsPlaying = true;
            _logger.LogInformation("Started {Adapter} ({Rate} Hz, {Channels} ch).", AdapterName, _sampleRate, _channels);
        }

        return Task.CompletedTask;
    }

    public unsafe void SubmitPcmFrame(ReadOnlySpan<byte> pcmInterleavedS16, int sampleRate, int channels)
    {
        if (_disposed || pcmInterleavedS16.IsEmpty || sampleRate != _sampleRate || channels != _channels)
        {
            return;
        }

        int bytesPerFrame = channels * sizeof(short);
        int frames = pcmInterleavedS16.Length / bytesPerFrame;
        if (frames <= 0)
        {
            return;
        }

        IntPtr handle;
        lock (_sync)
        {
            if (!IsPlaying || _nativeHandle == IntPtr.Zero)
            {
                return;
            }

            handle = _nativeHandle;
        }

        fixed (byte* ptr = pcmInterleavedS16)
        {
            NativeAudioInterop.remotex_audio_playback_submit(handle, (IntPtr)ptr, frames);
        }
    }

    public void SetMuted(bool muted)
    {
        lock (_sync)
        {
            IsMuted = muted;
            if (_nativeHandle != IntPtr.Zero)
            {
                NativeAudioInterop.remotex_audio_playback_set_volume(_nativeHandle, (float)Volume, muted ? 1 : 0);
            }
        }
    }

    public void SetVolume(double volume)
    {
        double clamped = Math.Clamp(volume, 0.0, 1.0);
        lock (_sync)
        {
            Volume = clamped;
            if (_nativeHandle != IntPtr.Zero)
            {
                NativeAudioInterop.remotex_audio_playback_set_volume(_nativeHandle, (float)clamped, IsMuted ? 1 : 0);
            }
        }
    }

    public Task StopPlaybackAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            if (!IsPlaying && _nativeHandle == IntPtr.Zero)
            {
                return Task.CompletedTask;
            }

            if (_nativeHandle != IntPtr.Zero)
            {
                NativeAudioInterop.remotex_audio_playback_stop(_nativeHandle);
            }

            IsPlaying = false;
            _logger.LogInformation("Stopped {Adapter}.", AdapterName);
        }

        return Task.CompletedTask;
    }

    private void DestroyNativeHandleLocked()
    {
        if (_nativeHandle != IntPtr.Zero)
        {
            NativeAudioInterop.remotex_audio_playback_stop(_nativeHandle);
            NativeAudioInterop.remotex_audio_playback_destroy(_nativeHandle);
            _nativeHandle = IntPtr.Zero;
        }

        IsPlaying = false;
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
