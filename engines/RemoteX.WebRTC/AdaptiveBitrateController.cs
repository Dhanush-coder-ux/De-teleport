using RemoteX.Contracts.Engines;
using RemoteX.Domain.Enums;

namespace RemoteX.WebRTC;

public sealed record AdaptiveBitrateDecision(
    int TargetBitrateKbps,
    int TargetFps,
    double ResolutionScaleFactor,
    string Reason);

/// <summary>
/// AIMD adaptive bitrate and frame-rate/resolution controller driven by observed WebRTC RTCP/DataChannel telemetry.
/// </summary>
public sealed class AdaptiveBitrateController
{
    private readonly int _minBitrateKbps;
    private readonly int _maxBitrateKbps;
    private readonly int _preferredMaxFps;
    private int _consecutiveCongestionWindows;

    public AdaptiveBitrateController(
        PreferredResolution resolution,
        PreferredFrameRate preferredFps,
        VideoQualityPreset qualityPreset)
    {
        _preferredMaxFps = (int)preferredFps;

        (_minBitrateKbps, _maxBitrateKbps, int initialBitrate) = (resolution, qualityPreset) switch
        {
            (PreferredResolution.Uhd4K, VideoQualityPreset.HighQuality) => (4000, 28000, 16000),
            (PreferredResolution.Uhd4K, _) => (3000, 20000, 12000),
            (PreferredResolution.Qhd1440p, VideoQualityPreset.HighQuality) => (3000, 18000, 10000),
            (PreferredResolution.Qhd1440p, _) => (2500, 14000, 8000),
            (PreferredResolution.Hd720p, VideoQualityPreset.LowBandwidth) => (800, 3500, 2000),
            (PreferredResolution.Hd720p, VideoQualityPreset.HighQuality) => (1800, 9000, 5000),
            (PreferredResolution.Hd720p, _) => (1200, 6000, 3500),
            (_, VideoQualityPreset.LowBandwidth) => (1000, 4500, 2500),
            (_, VideoQualityPreset.HighQuality) => (2500, 16000, 8000),
            _ => (2000, 12000, 5000)
        };

        CurrentBitrateKbps = initialBitrate;
        CurrentTargetFps = _preferredMaxFps;
        CurrentScaleFactor = 1.0;
    }

    public int CurrentBitrateKbps { get; private set; }
    public int CurrentTargetFps { get; private set; }
    public double CurrentScaleFactor { get; private set; }

    public AdaptiveBitrateDecision Evaluate(WebRtcPeerStatistics stats)
    {
        ArgumentNullException.ThrowIfNull(stats);

        // Severe congestion: require sustained loss (> 4%) or extreme RTT (> 220ms)
        if (stats.PacketLossPercent > 4.0 || stats.RoundTripTimeMs > 220)
        {
            _consecutiveCongestionWindows++;
            CurrentBitrateKbps = Math.Max(_minBitrateKbps, (int)(CurrentBitrateKbps * 0.75));
            CurrentTargetFps = 30;
            CurrentScaleFactor = _consecutiveCongestionWindows >= 2 && CurrentBitrateKbps <= _minBitrateKbps ? 0.75 : 1.0;
            return new AdaptiveBitrateDecision(
                CurrentBitrateKbps,
                CurrentTargetFps,
                CurrentScaleFactor,
                $"Congestion back-off (loss={stats.PacketLossPercent:F1}%, rtt={stats.RoundTripTimeMs:F0}ms)");
        }

        // Moderate congestion: require 2 consecutive windows before trimming so single Wi-Fi bursts don't collapse bitrate
        if (stats.PacketLossPercent > 1.5 || stats.RoundTripTimeMs > 120)
        {
            _consecutiveCongestionWindows++;
            if (_consecutiveCongestionWindows >= 2)
            {
                CurrentBitrateKbps = Math.Max(_minBitrateKbps, (int)(CurrentBitrateKbps * 0.88));
            }

            return new AdaptiveBitrateDecision(
                CurrentBitrateKbps,
                CurrentTargetFps,
                CurrentScaleFactor,
                $"Moderate congestion check (loss={stats.PacketLossPercent:F1}%, rtt={stats.RoundTripTimeMs:F0}ms)");
        }

        _consecutiveCongestionWindows = 0;

        // Healthy link: additive ramp-up and restore target FPS/scale
        if (stats.PacketLossPercent < 0.5 && stats.RoundTripTimeMs < 80)
        {
            int step = Math.Max(300, CurrentBitrateKbps / 8);
            CurrentBitrateKbps = Math.Min(_maxBitrateKbps, CurrentBitrateKbps + step);
            CurrentTargetFps = _preferredMaxFps;
            CurrentScaleFactor = 1.0;
            return new AdaptiveBitrateDecision(
                CurrentBitrateKbps,
                CurrentTargetFps,
                CurrentScaleFactor,
                "Healthy link ramp-up");
        }

        return new AdaptiveBitrateDecision(
            CurrentBitrateKbps,
            CurrentTargetFps,
            CurrentScaleFactor,
            "Steady state");
    }
}
