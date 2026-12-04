using Microsoft.Extensions.DependencyInjection;
using RemoteX.Codec.Audio;
using RemoteX.Codec.Windows;
using RemoteX.Contracts.Engines;

namespace RemoteX.Codec;

/// <summary>
/// Describes H.264 hardware/software codec adapters for the current platform.
/// </summary>
public sealed record CodecModuleInfo(
    VideoCodecKind InitialCodec,
    string HardwareEncoderTarget,
    string HardwareDecoderTarget,
    bool IsImplementedInCurrentMilestone);

public static class CodecModule
{
    public static CodecModuleInfo GetPlannedCodecInfo()
    {
        if (OperatingSystem.IsWindows())
        {
            return new CodecModuleInfo(
                VideoCodecKind.H264,
                "Windows Media Foundation (Hardware MFT / Software Fallback)",
                "Windows Media Foundation (Hardware D3D11VA / Software Fallback)",
                true);
        }

        if (OperatingSystem.IsMacOS())
        {
            return new CodecModuleInfo(VideoCodecKind.H264, "VideoToolbox", "VideoToolbox", false);
        }

        if (OperatingSystem.IsLinux())
        {
            return new CodecModuleInfo(VideoCodecKind.H264, "VA-API / NVENC", "VA-API / VDPAU", false);
        }

        return new CodecModuleInfo(VideoCodecKind.H264, "OpenH264 / Software Fallback", "Software Fallback", false);
    }

    public static IServiceCollection AddRemoteXCodecModule(this IServiceCollection services)
    {
        services.AddSingleton(GetPlannedCodecInfo());
        services.AddTransient<IAudioCodec, OpusAudioCodec>();
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IVideoCodecFactory, WindowsVideoCodecFactory>();
        }

        return services;
    }
}
