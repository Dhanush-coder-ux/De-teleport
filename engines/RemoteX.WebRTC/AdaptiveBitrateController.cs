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
    double EncoderFps = 0,
    bool HasNetworkFeedback = true,
    int ReceiverRtpKbps = 0);

/// <summary>
/// AIMD adaptive bitrate, frame-rate, and resolution controller for WAN/TURN and LAN WebRTC links.
/// Balances packet loss, RTT, jitter, queue depth, frame drops, and receiver decode throughput
/// with cooldown hysteresis to prevent bitrate or resolution oscillation.
/// </summary>
public sealed class AdaptiveBitrateController
{
    private readonly PreferredResolution _preferredResolution;
    private readonly VideoQualityPreset _qualityPreset;
    private readonly int _minBitrateKbps;
    private readonly int _maxBitrateKbps;
    private readonly int _turnMaxBitrateKbps;
    private readonly int _preferredMaxFps;
    private int _consecutiveCongestionWindows;
    private int _consecutiveHealthyWindows;
    private int _consecutiveProcessingPressureWindows;
    private const int WeakLinkMinimumKbps = 250;
    private int _resolutionCooldownWindows;
    private double _baselineRttMs;
    private int _urgentHoldWindows;

    public AdaptiveBitrateController(
        PreferredResolution resolution,
        PreferredFrameRate preferredFps,
        VideoQualityPreset qualityPreset)
    {
        _preferredResolution = resolution;
        _qualityPreset = qualityPreset;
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

    internal const double RecoveryScale = 0.50;
    internal const double HighQualityMinScale = 0.75;

    private double MinScaleFloor => _qualityPreset == VideoQualityPreset.HighQuality
        ? HighQualityMinScale
        : RecoveryScale;

    internal AdaptiveBitrateDecision? ApplyUrgentCongestion(VideoCongestionNotice notice)
    {
        // Avoid re-triggering a 0%-gap slow-access-unit drop while already scaled down.
        if (notice.GapPercent == 0 && CurrentScaleFactor < 1.0)
        {
            return null;
        }

        double ratio = notice.GapPercent == 0 ? 0.75 : 0.65;
        int budget = Math.Max(WeakLinkMinimumKbps, (int)(notice.ReceivedRtpKbps * ratio));
        if (budget >= CurrentBitrateKbps * 0.85)
        {
            return null;
        }

        CurrentBitrateKbps = budget;
        if (_preferredResolution is PreferredResolution.Hd720p or PreferredResolution.Fhd1080p)
        {
            if (notice.ReceivedRtpKbps <= 1_100)
            {
                if (_qualityPreset == VideoQualityPreset.HighQuality)
                {
                    // Quality mode preserves readable desktop detail by trading FPS before resolution.
                    int hqCap = Math.Max(450, Math.Min(850, (int)(notice.ReceivedRtpKbps * 0.78)));
                    CurrentBitrateKbps = Math.Min(CurrentBitrateKbps, hqCap);
                    RecommendedResolution = PreferredResolution.Hd720p;
                    CurrentScaleFactor = notice.ReceivedRtpKbps <= 700 ? HighQualityMinScale : 1.0;
                    CurrentTargetFps = notice.ReceivedRtpKbps <= 700 ? 12 : 15;
                    _resolutionCooldownWindows = 6;
                }
                else
                {
                    int cap = notice.ReceivedRtpKbps <= 650 ? 450 : Math.Min(750, (int)(notice.ReceivedRtpKbps * 0.72));
                    CurrentBitrateKbps = Math.Min(CurrentBitrateKbps, cap);
                    RecommendedResolution = PreferredResolution.Hd720p;
                    CurrentScaleFactor = RecoveryScale;
                    CurrentTargetFps = 15;
                    _resolutionCooldownWindows = 6;
                }
            }
        }

        _consecutiveHealthyWindows = 0;
        _consecutiveProcessingPressureWindows = 0;
        _urgentHoldWindows = 1;
        return new AdaptiveBitrateDecision(CurrentBitrateKbps, CurrentTargetFps, CurrentScaleFactor,
            notice.GapPercent == 0
                ? $"Urgent receiver congestion (slow access unit, delivered={notice.ReceivedRtpKbps}kbps)"
                : $"Urgent receiver congestion (gaps={notice.GapPercent}%, delivered={notice.ReceivedRtpKbps}kbps)",
            RecommendedResolution);
    }

    public AdaptiveBitrateDecision Evaluate(WebRtcPeerStatistics stats)
        => Evaluate(new AbrTelemetryInput(stats));

    public AdaptiveBitrateDecision Evaluate(AbrTelemetryInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Stats);

        if (_urgentHoldWindows > 0)
        {
            _urgentHoldWindows--;
            return new AdaptiveBitrateDecision(CurrentBitrateKbps, CurrentTargetFps, CurrentScaleFactor,
                "Holding recent receiver fallback", RecommendedResolution);
        }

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
        }

        double severeRttThreshold = _baselineRttMs > 0 ? Math.Max(_baselineRttMs + 160.0, _baselineRttMs * 1.50) : 520.0;
        double moderateRttThreshold = _baselineRttMs > 0 ? Math.Max(_baselineRttMs + 80.0, _baselineRttMs * 1.25) : (isTurn ? 340.0 : 280.0);

        if (_resolutionCooldownWindows > 0)
        {
            _resolutionCooldownWindows--;
        }

        bool decoderBehind = input.DecoderFps > 1.0 &&
                             input.EncoderFps > 8.0 &&
                             input.DecoderFps < (input.EncoderFps * 0.65);
        bool queueBackpressure = (input.EncoderQueueDepth >= 2 || stats.SendQueueDepth >= 2 || stats.SendQueueWaitMs > 50) &&
                                 input.DroppedFramesDelta >= 3;

        bool processingPressure = queueBackpressure || decoderBehind;
        _consecutiveProcessingPressureWindows = processingPressure ? _consecutiveProcessingPressureWindows + 1 : 0;

        // Network congestion reduces bitrate. Local frame pressure is handled separately.
        bool severeCongestion =
            stats.PacketLossPercent > 4.5 ||
            stats.RoundTripTimeMs > severeRttThreshold ||
            stats.JitterMs > (isTurn ? 45.0 : 50.0);

        if (severeCongestion)
        {
            _consecutiveCongestionWindows++;
            _consecutiveHealthyWindows = 0;

            double cutRatio = isTurn ? 0.68 : 0.72;
            CurrentBitrateKbps = Math.Max(WeakLinkMinimumKbps, (int)(CurrentBitrateKbps * cutRatio));
            CurrentTargetFps = Math.Min(CurrentTargetFps, 30);

            if (_preferredResolution == PreferredResolution.Fhd1080p &&
                RecommendedResolution != PreferredResolution.Hd720p &&
                (_consecutiveCongestionWindows >= 2 || CurrentBitrateKbps <= 2400))
            {
                RecommendedResolution = PreferredResolution.Hd720p;
                CurrentScaleFactor = 1.0;
                _resolutionCooldownWindows = 10;
            }
            // Gap rate alone includes reordering. Only make this fast cut when measured delivery
            // is also well below what the sender put on the wire.
            bool saturated = stats.PacketLossPercent >= 12 && input.ReceiverRtpKbps >= 120 &&
                             input.ReceiverRtpKbps * 1.5 < stats.VideoBitrateKbps;
            if (saturated)
            {
                CurrentBitrateKbps = Math.Min(CurrentBitrateKbps, Math.Max(WeakLinkMinimumKbps,
                    (int)(input.ReceiverRtpKbps * 0.65)));
                if (_preferredResolution is PreferredResolution.Hd720p or PreferredResolution.Fhd1080p &&
                    CurrentBitrateKbps <= 450)
                {
                    RecommendedResolution = PreferredResolution.Hd720p;
                    CurrentScaleFactor = Math.Max(MinScaleFloor, Math.Min(CurrentScaleFactor, 0.5));
                    CurrentTargetFps = _qualityPreset == VideoQualityPreset.HighQuality ? 12 : 15;
                    _resolutionCooldownWindows = 6;
                }
            }
            ApplyWeakLinkFallback();

            return new AdaptiveBitrateDecision(
                CurrentBitrateKbps,
                CurrentTargetFps,
                CurrentScaleFactor,
                $"Severe congestion back-off (loss={stats.PacketLossPercent:F1}%, rtt={stats.RoundTripTimeMs:F0}ms, jit={stats.JitterMs:F1}ms, recv={input.ReceiverRtpKbps}kbps, turn={isTurn})",
                RecommendedResolution);
        }

        // Moderate congestion: require 2 consecutive windows before trimming bitrate to ignore brief Wi-Fi jitter
        bool moderateCongestion =
            stats.PacketLossPercent > (isTurn ? 1.4 : 1.8) ||
            stats.RoundTripTimeMs > moderateRttThreshold ||
            stats.JitterMs > (isTurn ? 26.0 : 32.0);

        if (moderateCongestion)
        {
            _consecutiveCongestionWindows++;
            _consecutiveHealthyWindows = 0;

            if (_consecutiveCongestionWindows >= 2)
            {
                double trimRatio = isTurn ? 0.85 : 0.88;
                CurrentBitrateKbps = Math.Max(WeakLinkMinimumKbps, (int)(CurrentBitrateKbps * trimRatio));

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
                    CurrentScaleFactor = 1.0;
                    _resolutionCooldownWindows = 10;
                }
                ApplyWeakLinkFallback();
            }

            return new AdaptiveBitrateDecision(
                CurrentBitrateKbps,
                CurrentTargetFps,
                CurrentScaleFactor,
                $"Moderate congestion check (loss={stats.PacketLossPercent:F1}%, rtt={stats.RoundTripTimeMs:F0}ms, jit={stats.JitterMs:F1}ms, q={input.EncoderQueueDepth})",
                RecommendedResolution);
        }

        _consecutiveCongestionWindows = 0;

        if (processingPressure)
        {
            _consecutiveHealthyWindows = 0;
            if (_consecutiveProcessingPressureWindows >= 2 && CurrentTargetFps > 30)
            {
                CurrentTargetFps = Math.Max(30, CurrentTargetFps - 15);
                _consecutiveProcessingPressureWindows = 0;
            }

            return new AdaptiveBitrateDecision(CurrentBitrateKbps, CurrentTargetFps, CurrentScaleFactor,
                $"Processing pressure (encode={input.EncoderFps:F0}fps, decode={input.DecoderFps:F0}fps, drops={input.DroppedFramesDelta})",
                RecommendedResolution);
        }

        // Healthy link: additive ramp-up calibrated for Direct vs TURN Relay with hysteresis on resolution promotion
        bool healthy =
            input.HasNetworkFeedback &&
            (!isTurn || (input.DecoderFps > 0 && stats.VideoBitrateKbps > 0)) &&
            stats.PacketLossPercent < 0.8 &&
            stats.RoundTripTimeMs <= moderateRttThreshold &&
            stats.JitterMs < (isTurn ? 22.0 : 26.0) &&
            input.DroppedFramesDelta <= 1 &&
            !decoderBehind;

        if (healthy)
        {
            _consecutiveHealthyWindows++;
            int divisor = isTurn ? 12 : 8;
            int step = Math.Max(25, CurrentBitrateKbps / divisor);
            CurrentBitrateKbps = Math.Min(effectiveMaxKbps, CurrentBitrateKbps + step);

            if (CurrentTargetFps < _preferredMaxFps && CurrentScaleFactor == 1 && _consecutiveHealthyWindows >= 4 &&
                input.DecoderFps >= CurrentTargetFps * 0.85 && input.EncoderFps >= CurrentTargetFps * 0.85)
            {
                CurrentTargetFps = Math.Min(_preferredMaxFps, CurrentTargetFps + 15);
                _consecutiveHealthyWindows = 0;
            }

            if (CurrentScaleFactor < 1 && _resolutionCooldownWindows == 0 && _consecutiveHealthyWindows >= 5)
            {
                double restoredScale = isTurn
                    ? GetTurnRecoveryScale()
                    : CurrentScaleFactor < 0.75 && CurrentBitrateKbps >= 500 ? 0.75
                        : CurrentBitrateKbps >= Math.Min(_minBitrateKbps, 900) ? 1
                        : CurrentScaleFactor;

                if (restoredScale != CurrentScaleFactor)
                {
                    CurrentScaleFactor = restoredScale;
                    CurrentTargetFps = restoredScale == 1 ? Math.Min(_preferredMaxFps, 30) : restoredScale <= 0.5 ? 15 : 20;
                    _resolutionCooldownWindows = 8;
                }
            }

            if (CurrentScaleFactor == 1 && RecommendedResolution != _preferredResolution)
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

    private double GetTurnRecoveryScale() => CurrentScaleFactor switch
    {
        < 0.5 when CurrentBitrateKbps >= 500 => 0.5,
        >= 0.5 and < 0.75 when CurrentBitrateKbps >= 850 => 0.75,
        >= 0.75 when CurrentBitrateKbps >= 1200 => 1,
        _ => CurrentScaleFactor
    };

    private void ApplyWeakLinkFallback()
    {
        if (RecommendedResolution != PreferredResolution.Hd720p || _consecutiveCongestionWindows < 3)
        {
            return;
        }

        if (_qualityPreset == VideoQualityPreset.HighQuality)
        {
            // Keep at least 0.75x of 720p (e.g. 960x540) and step FPS down to keep desktop text sharp.
            double hqScale = CurrentBitrateKbps <= 900 ? HighQualityMinScale : 1.0;
            if (hqScale < CurrentScaleFactor)
            {
                CurrentScaleFactor = hqScale;
                CurrentTargetFps = CurrentBitrateKbps <= 550 ? 10 : 12;
                _resolutionCooldownWindows = 6;
            }
            else if (CurrentBitrateKbps <= 1200)
            {
                CurrentTargetFps = Math.Min(CurrentTargetFps, CurrentBitrateKbps <= 550 ? 10 : 15);
            }
            return;
        }

        double lowerScale = CurrentBitrateKbps <= 450 && _consecutiveCongestionWindows >= 5 ? 0.5
            : CurrentBitrateKbps <= 850 ? 0.75 : 1;
        if (lowerScale < CurrentScaleFactor)
        {
            CurrentScaleFactor = lowerScale;
            CurrentTargetFps = lowerScale == 0.5 ? 15 : 20;
            _resolutionCooldownWindows = 8;
        }
    }

}
