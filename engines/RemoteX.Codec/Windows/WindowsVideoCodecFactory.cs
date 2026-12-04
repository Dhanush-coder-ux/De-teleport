using Microsoft.Extensions.Logging;
using RemoteX.Codec.Interop;
using RemoteX.Contracts.Engines;

namespace RemoteX.Codec.Windows;

public sealed class WindowsVideoCodecFactory : IVideoCodecFactory
{
    private readonly ILoggerFactory _loggerFactory;

    public WindowsVideoCodecFactory(ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
    }

    public CodecCapabilities QueryCapabilities()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new CodecCapabilities(VideoCodecKind.H264, false, false, "Unsupported OS");
        }

        try
        {
            int status = NativeCodecInterop.remotex_codec_query_capabilities(out var caps);
            if (status != 0)
            {
                return new CodecCapabilities(VideoCodecKind.H264, false, false, "Media Foundation Query Failed");
            }

            return new CodecCapabilities(
                VideoCodecKind.H264,
                caps.HardwareEncodeAvailable != 0,
                caps.HardwareDecodeAvailable != 0,
                string.IsNullOrWhiteSpace(caps.EncoderName) ? "Windows Media Foundation H.264" : caps.EncoderName,
                string.IsNullOrWhiteSpace(caps.DecoderName) ? "Windows Media Foundation H.264 Decoder" : caps.DecoderName);
        }
        catch (DllNotFoundException ex)
        {
            _loggerFactory.CreateLogger<WindowsVideoCodecFactory>().LogError(ex, "Failed to load native codec library.");
            return new CodecCapabilities(VideoCodecKind.H264, false, false, $"RemoteX.Native.dll Load Failed: {ex.Message}");
        }
    }

    public IVideoEncoder CreateEncoder(VideoEncoderConfig configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new WindowsH264Encoder(configuration, _loggerFactory.CreateLogger<WindowsH264Encoder>());
    }

    public IVideoDecoder CreateDecoder(VideoCodecKind codec, bool preferHardwareAcceleration = true)
    {
        if (codec != VideoCodecKind.H264)
        {
            throw new NotSupportedException($"Codec {codec} is not supported yet; H.264 is required.");
        }

        return new WindowsH264Decoder(preferHardwareAcceleration, _loggerFactory.CreateLogger<WindowsH264Decoder>());
    }
}
