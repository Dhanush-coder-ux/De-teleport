using RemoteX.Contracts.Engines;

namespace RemoteX.Capture.Audio;

internal sealed class UnsupportedAudioCaptureService : IAudioCaptureService
{
    public string AdapterName => "Unsupported Platform Audio Capture";
    public bool IsSupportedOnCurrentPlatform => false;
    public bool IsCapturing => false;

    public event EventHandler<AudioPcmFrameEventArgs>? PcmFrameCaptured
    {
        add { }
        remove { }
    }

    public Task StartCaptureAsync(int sampleRate = 48000, int channels = 2, int frameDurationMs = 20, CancellationToken cancellationToken = default)
        => throw new PlatformNotSupportedException("Remote system audio capture is only implemented on Windows in Milestone 5.");

    public Task StopCaptureAsync(CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public ValueTask DisposeAsync()
        => ValueTask.CompletedTask;
}

internal sealed class UnsupportedAudioPlaybackService : IAudioPlaybackService
{
    public string AdapterName => "Unsupported Platform Audio Playback";
    public bool IsSupportedOnCurrentPlatform => false;
    public bool IsPlaying => false;
    public bool IsMuted => false;
    public double Volume => 1.0;

    public Task StartPlaybackAsync(int sampleRate = 48000, int channels = 2, CancellationToken cancellationToken = default)
        => throw new PlatformNotSupportedException("Remote system audio playback is only implemented on Windows in Milestone 5.");

    public void SubmitPcmFrame(ReadOnlySpan<byte> pcmInterleavedS16, int sampleRate, int channels)
    {
    }

    public void SetMuted(bool muted)
    {
    }

    public void SetVolume(double volume)
    {
    }

    public Task StopPlaybackAsync(CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public ValueTask DisposeAsync()
        => ValueTask.CompletedTask;
}
