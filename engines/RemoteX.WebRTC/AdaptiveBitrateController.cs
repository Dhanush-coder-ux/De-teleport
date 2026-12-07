using RemoteX.Contracts.Engines;
using RemoteX.Domain.Enums;

namespace RemoteX.WebRTC;

public sealed record AdaptiveBitrateDecision(
    int TargetBitrateKbps,
    int TargetFps,
    double ResolutionScaleFactor,
    string Reason,
    PreferredResolution RecommendedResolution = PreferredResolution.Hd720p);

public sealed record AbrTelemetryInput(
    WebRtcPeerStatistics Stats,
    int EncoderQueueDepth = 0,
    long DroppedFramesDelta = 0,
    double DecoderFps = 0,
    double EncoderFps = 0);

/// <summary>
/// AIMD adaptive bitrate, frame-rate, and resolution controller for WAN/TURN and LAN WebRTC links.
/// Balances packet loss, RTT, jitter, queue depth, frame drops, and receiver decode throughput
/// with cooldown hysteresis to prevent bitrate or resolution oscillation.
/// </summary>
public sealed class AdaptiveBitrateController
{
    private readonly PreferredResolution _preferredResolution;
    private readonly int _minBitrateKbps;
    private readonly int _maxBitrateKbps;
    private readonly int _turnMaxBitrateKbps;
    private readonly int _preferredMaxFps;
    private int _consecutiveCongestionWindows;
    private int _consecutiveHealthyWindows;
    private int _resolutionCooldownWindows;
    private double _baselineRttMs;

    public AdaptiveBitrateController(
        PreferredResolution resolution,
        PreferredFrameRate preferredFps,
        VideoQualityPreset qualityPreset)
    {
        _preferredResolution = resolution;
        _preferredMaxFps = (int)preferredFps;

        // Starting and target bitrate bands aligned to WAN/TURN operating targets:
        //   720p 30 FPS: 2-3 Mbps | 720p 60 FPS: 3-5 Mbps
        //  1080p 30 FPS: 4-6 Mbps | 1080p 60 FPS: 6-9 Mbps
        (_minBitrateKbps, _maxBitrateKbps, int initialBitrate) = (resolution, preferredFps, qualityPreset) switch
        {
            (PreferredResolution.Uhd4K, _, VideoQualityPreset.HighQuality) => (4000, 28000, 14000),
            (PreferredResolution.Uhd4K, _, _) => (3000, 20000, 10000),
            (PreferredResolution.Qhd1440p, _, VideoQualityPreset.HighQuality) => (3000, 18000, 9000),
            (PreferredResolution.Qhd1440p, _, _) => (2500, 14000, 7500),

            (PreferredResolution.Hd720p, PreferredFrameRate.Fps60, VideoQualityPreset.LowBandwidth) => (1000, 4200, 3000),
            (PreferredResolution.Hd720p, PreferredFrameRate.Fps60, VideoQualityPreset.HighQuality) => (1400, 5500, 4600),
            (PreferredResolution.Hd720p, PreferredFrameRate.Fps60, _) => (1200, 5000, 3800),

            (PreferredResolution.Hd720p, _, VideoQualityPreset.LowBandwidth) => (750, 2800, 2000),
            (PreferredResolution.Hd720p, _, VideoQualityPreset.HighQuality) => (1000, 3600, 2900),
            (PreferredResolution.Hd720p, _, _) => (850, 3200, 2400),

            (_, PreferredFrameRate.Fps60, VideoQualityPreset.LowBandwidth) => (1600, 7500, 5800),
            (_, PreferredFrameRate.Fps60, VideoQualityPreset.HighQuality) => (2200, 9500, 8200),
            (_, PreferredFrameRate.Fps60, _) => (1800, 9000, 6800),

            (_, _, VideoQualityPreset.LowBandwidth) => (1200, 5200, 4000),
            (_, _, VideoQualityPreset.HighQuality) => (1600, 6500, 5600),
            _ => (1400, 6000, 4600)
        };

        _turnMaxBitrateKbps = Math.Max(_minBitrateKbps + 400, (int)Math.Round(_maxBitrateKbps * 0.85));
        CurrentBitrateKbps = initialBitrate;
        CurrentTargetFps = _preferredMaxFps;
        CurrentScaleFactor = 1.0;
        RecommendedResolution = resolution;
    }

    public int CurrentBitrateKbps { get; private set; }
    public int CurrentTargetFps { get; private set; }
    public double CurrentScaleFactor { get; private set; }
    public PreferredResolution RecommendedResolution { get; private set; }

    public AdaptiveBitrateDecision Evaluate(WebRtcPeerStatistics stats)
        => Evaluate(new AbrTelemetryInput(stats));

    public AdaptiveBitrateDecision Evaluate(AbrTelemetryInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Stats);

        WebRtcPeerStatistics stats = input.Stats;
        bool isTurn = stats.IsTurnRelayActive;
        int effectiveMaxKbps = isTurn ? _turnMaxBitrateKbps : _maxBitrateKbps;

        if (stats.RoundTripTimeMs > 0)
        {
            if (_baselineRttMs <= 0)
            {
                _baselineRttMs = stats.RoundTripTimeMs;
            }
            else if (stats.PacketLossPercent < 1.0 && stats.RoundTripTimeMs < _baselineRttMs)
            {
                _baselineRttMs = (_baselineRttMs * 0.7) + (stats.RoundTripTimeMs * 0.3);
            }
            else if (stats.PacketLossPercent < 0.8)
            {
                _baselineRttMs = (_baselineRttMs * 0.95) + (stats.RoundTripTimeMs * 0.05);
            }
        }

        double severeRttThreshold = _baselineRttMs > 0 ? Math.Max(520.0, _baselineRttMs * 1.95) : 520.0;
        double moderateRttThreshold = _baselineRttMs > 0 ? Math.Max(340.0, _baselineRttMs * 1.55) : (isTurn ? 340.0 : 280.0);

        if (_resolutionCooldownWindows > 0)
        {
            _resolutionCooldownWindows--;
        }

        bool decoderBehind = input.DecoderFps > 1.0 &&
                             input.EncoderFps > 8.0 &&
                             input.DecoderFps < (input.EncoderFps * 0.65);
        bool queueBackpressure = input.EncoderQueueDepth >= 2 && input.DroppedFramesDelta >= 3;

        // Severe congestion: sustained packet loss, severe bufferbloat above baseline RTT, extreme jitter, or pipeline overload
        bool severeCongestion =
            stats.PacketLossPercent > 4.5 ||
            stats.RoundTripTimeMs > severeRttThreshold ||
            stats.JitterMs > (isTurn ? 45.0 : 50.0) ||
            (input.EncoderQueueDepth >= 2 && input.DroppedFramesDelta >= 6);

        if (severeCongestion)
        {
            _consecutiveCongestionWindows++;
            _consecutiveHealthyWindows = 0;

            double cutRatio = isTurn ? 0.68 : 0.72;
            CurrentBitrateKbps = Math.Max(_minBitrateKbps, (int)(CurrentBitrateKbps * cutRatio));
            CurrentTargetFps = 30;

            if (_preferredResolution == PreferredResolution.Fhd1080p &&
                RecommendedResolution != PreferredResolution.Hd720p &&
                (_consecutiveCongestionWindows >= 2 || CurrentBitrateKbps <= 2400))
            {
                RecommendedResolution = PreferredResolution.Hd720p;
                CurrentScaleFactor = 0.67;
                _resolutionCooldownWindows = 10;
            }
            else if (RecommendedResolution == PreferredResolution.Hd720p)
            {
                CurrentScaleFactor = CurrentBitrateKbps <= _minBitrateKbps && _consecutiveCongestionWindows >= 3 ? 0.75 : 1.0;
            }
            else
            {
                CurrentScaleFactor = _consecutiveCongestionWindows >= 2 && CurrentBitrateKbps <= _minBitrateKbps ? 0.75 : 1.0;
            }

            return new AdaptiveBitrateDecision(
                CurrentBitrateKbps,
                CurrentTargetFps,
                CurrentScaleFactor,
                $"Severe congestion back-off (loss={stats.PacketLossPercent:F1}%, rtt={stats.RoundTripTimeMs:F0}ms, jit={stats.JitterMs:F1}ms, turn={isTurn})",
                RecommendedResolution);
        }

        // Moderate congestion: require 2 consecutive windows before trimming bitrate to ignore brief Wi-Fi jitter
        bool moderateCongestion =
            stats.PacketLossPercent > (isTurn ? 1.4 : 1.8) ||
            stats.RoundTripTimeMs > moderateRttThreshold ||
            stats.JitterMs > (isTurn ? 26.0 : 32.0) ||
            queueBackpressure ||
            decoderBehind;

        if (moderateCongestion)
        {
            _consecutiveCongestionWindows++;
            _consecutiveHealthyWindows = 0;

            if (_consecutiveCongestionWindows >= 2)
            {
                double trimRatio = isTurn ? 0.85 : 0.88;
                CurrentBitrateKbps = Math.Max(_minBitrateKbps, (int)(CurrentBitrateKbps * trimRatio));

                if (CurrentTargetFps > 30 && (_consecutiveCongestionWindows >= 3 || decoderBehind || queueBackpressure))
                {
                    CurrentTargetFps = 30;
                }

                if (_preferredResolution == PreferredResolution.Fhd1080p &&
                    RecommendedResolution != PreferredResolution.Hd720p &&
                    _consecutiveCongestionWindows >= 3 &&
                    CurrentBitrateKbps <= 2500)
                {
                    RecommendedResolution = PreferredResolution.Hd720p;
                    CurrentScaleFactor = 0.67;
                    _resolutionCooldownWindows = 10;
                }
            }

            return new AdaptiveBitrateDecision(
                CurrentBitrateKbps,
                CurrentTargetFps,
                CurrentScaleFactor,
                $"Moderate congestion check (loss={stats.PacketLossPercent:F1}%, rtt={stats.RoundTripTimeMs:F0}ms, jit={stats.JitterMs:F1}ms, q={input.EncoderQueueDepth})",
                RecommendedResolution);
        }

        _consecutiveCongestionWindows = 0;

        // Healthy link: additive ramp-up calibrated for Direct vs TURN Relay with hysteresis on resolution promotion
        bool healthy =
            stats.PacketLossPercent < 0.8 &&
            stats.RoundTripTimeMs <= moderateRttThreshold &&
            stats.JitterMs < (isTurn ? 22.0 : 26.0) &&
            input.DroppedFramesDelta <= 1 &&
            !decoderBehind;

        if (healthy)
        {
            _consecutiveHealthyWindows++;
            int divisor = isTurn ? 12 : 8;
            int minStep = isTurn ? 180 : 300;
            int step = Math.Max(minStep, CurrentBitrateKbps / divisor);
            CurrentBitrateKbps = Math.Min(effectiveMaxKbps, CurrentBitrateKbps + step);

            if (CurrentTargetFps < _preferredMaxFps && (_consecutiveHealthyWindows >= 3 || stats.PacketLossPercent < 0.3))
            {
                CurrentTargetFps = _preferredMaxFps;
            }

            if (RecommendedResolution != _preferredResolution)
            {
                // Require cooldown expiry + comfortable bitrate headroom before restoring 1080p
                if (_resolutionCooldownWindows == 0 &&
                    _consecutiveHealthyWindows >= 4 &&
                    stats.PacketLossPercent < 0.4 &&
                    stats.JitterMs < 16.0 &&
                    CurrentBitrateKbps >= 3800)
                {
                    RecommendedResolution = _preferredResolution;
                    CurrentScaleFactor = 1.0;
                    _resolutionCooldownWindows = 8;
                }
            }
            else
            {
                CurrentScaleFactor = 1.0;
            }

            return new AdaptiveBitrateDecision(
                CurrentBitrateKbps,
                CurrentTargetFps,
                CurrentScaleFactor,
                isTurn ? "Healthy TURN relay ramp-up" : "Healthy direct link ramp-up",
                RecommendedResolution);
        }

        _consecutiveHealthyWindows = 0;
        return new AdaptiveBitrateDecision(
            CurrentBitrateKbps,
            CurrentTargetFps,
            CurrentScaleFactor,
            "Steady state",
            RecommendedResolution);
    }
}
