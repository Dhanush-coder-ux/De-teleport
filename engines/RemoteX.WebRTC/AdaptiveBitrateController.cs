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
    private bool IsUltraHighRes => _preferredResolution is PreferredResolution.Qhd1440p or PreferredResolution.Uhd4K;
    private int EffectiveWeakLinkMinimumKbps => PreserveResolution
        ? _preferredResolution switch
        {
            PreferredResolution.Uhd4K => 1400,
            PreferredResolution.Qhd1440p => 950,
            _ => 600
        }
        : _preferredResolution switch
        {
            PreferredResolution.Uhd4K => 900,
            PreferredResolution.Qhd1440p => 700,
            _ => WeakLinkMinimumKbps
        };
    private int _resolutionCooldownWindows;
    private double _baselineRttMs;
    private int _urgentHoldWindows;
    private long _lastSlowAuUrgentTicks;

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
            (PreferredResolution.Uhd4K, _, VideoQualityPreset.HighQuality) => (6000, 35000, 12000),
            (PreferredResolution.Uhd4K, _, _) => (3000, 20000, 9000),
            (PreferredResolution.Qhd1440p, PreferredFrameRate.Fps60, VideoQualityPreset.HighQuality) => (5500, 28000, 12000),
            (PreferredResolution.Qhd1440p, _, VideoQualityPreset.HighQuality) => (4500, 26000, 11000),
            (PreferredResolution.Qhd1440p, _, _) => (2500, 14000, 7500),

            (PreferredResolution.Hd720p, PreferredFrameRate.Fps60, VideoQualityPreset.LowBandwidth) => (1000, 4200, 3000),
            (PreferredResolution.Hd720p, PreferredFrameRate.Fps60, VideoQualityPreset.HighQuality) => (2000, 9000, 6500),
            (PreferredResolution.Hd720p, PreferredFrameRate.Fps60, _) => (1200, 5000, 3800),

            (PreferredResolution.Hd720p, _, VideoQualityPreset.LowBandwidth) => (750, 2800, 2000),
            (PreferredResolution.Hd720p, _, VideoQualityPreset.HighQuality) => (1500, 6500, 4500),
            (PreferredResolution.Hd720p, _, _) => (850, 3200, 2400),

            (_, PreferredFrameRate.Fps60, VideoQualityPreset.LowBandwidth) => (1600, 7500, 5800),
            (_, PreferredFrameRate.Fps60, VideoQualityPreset.HighQuality) => (3200, 18000, 11500),
            (_, PreferredFrameRate.Fps60, _) => (1800, 9000, 6800),

            (_, _, VideoQualityPreset.LowBandwidth) => (1200, 5200, 4000),
            (_, _, VideoQualityPreset.HighQuality) => (2400, 14000, 8500),
            _ => (1400, 6000, 4600)
        };

        double turnFactor = qualityPreset == VideoQualityPreset.HighQuality ? 0.92 : 0.85;
        int scaledTurn = Math.Max(_minBitrateKbps + 400, (int)Math.Round(_maxBitrateKbps * turnFactor));
        _turnMaxBitrateKbps = resolution switch
        {
            PreferredResolution.Uhd4K => Math.Min(12_000, scaledTurn),
            PreferredResolution.Qhd1440p => Math.Min(10_000, scaledTurn),
            _ => scaledTurn
        };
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
    internal const int LowBandwidthEncoderFps = 6;
    private bool PreserveResolution => _qualityPreset == VideoQualityPreset.HighQuality;

    internal AdaptiveBitrateDecision? ApplyUrgentCongestion(VideoCongestionNotice notice)
    {
        int minFloor = notice.GapPercent == 0 && PreserveResolution
            ? Math.Max(650, EffectiveWeakLinkMinimumKbps)
            : EffectiveWeakLinkMinimumKbps;

        // Avoid re-triggering a 0%-gap slow-access-unit drop while already scaled down or adapted.
        if (notice.GapPercent == 0 &&
            (CurrentScaleFactor < 1.0 ||
             ((PreserveResolution || IsUltraHighRes) &&
              (CurrentBitrateKbps <= Math.Max(minFloor, (int)(notice.ReceivedRtpKbps * 0.90)) ||
               (_lastSlowAuUrgentTicks != 0 &&
                System.Diagnostics.Stopwatch.GetElapsedTime(_lastSlowAuUrgentTicks).TotalMilliseconds < 1500)))))
        {
            return null;
        }

        double ratio = notice.GapPercent == 0 ? (PreserveResolution ? 0.80 : 0.75) : 0.65;
        int budget = Math.Max(minFloor, (int)(notice.ReceivedRtpKbps * ratio));
        if (budget >= CurrentBitrateKbps * 0.85)
        {
            return null;
        }

        if (notice.GapPercent == 0)
        {
            _lastSlowAuUrgentTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        CurrentBitrateKbps = budget;
        if (PreserveResolution)
        {
            CurrentTargetFps = Math.Min(CurrentTargetFps, GetQualityFpsForBitrate());
        }
        else if (_preferredResolution is PreferredResolution.Hd720p or PreferredResolution.Fhd1080p &&
                 notice.ReceivedRtpKbps <= 1_100)
        {
            int cap = notice.ReceivedRtpKbps <= 650 ? 450 : Math.Min(750, (int)(notice.ReceivedRtpKbps * 0.72));
            CurrentBitrateKbps = Math.Min(CurrentBitrateKbps, cap);
            RecommendedResolution = PreferredResolution.Hd720p;
            CurrentScaleFactor = RecoveryScale;
            CurrentTargetFps = 15;
            _resolutionCooldownWindows = 6;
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

        // Control RTT includes SCTP and local scheduling. Require a delivery shortfall before
        // interpreting an RTT increase as congestion on the video path.
        bool deliveryBehind = input.ReceiverRtpKbps > 0 && stats.VideoBitrateKbps > 0 &&
                              input.ReceiverRtpKbps < stats.VideoBitrateKbps * 0.75;
        bool severeCongestion =
            stats.PacketLossPercent > 4.5 ||
            (deliveryBehind && stats.RoundTripTimeMs > severeRttThreshold) ||
            stats.JitterMs > (isTurn ? 45.0 : 50.0);

        if (severeCongestion)
        {
            _consecutiveCongestionWindows++;
            _consecutiveHealthyWindows = 0;

            double cutRatio = isTurn ? 0.68 : 0.72;
            CurrentBitrateKbps = Math.Max(EffectiveWeakLinkMinimumKbps, (int)(CurrentBitrateKbps * cutRatio));
            CurrentTargetFps = Math.Min(CurrentTargetFps, 30);

            if (!PreserveResolution && _preferredResolution == PreferredResolution.Fhd1080p &&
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
                CurrentBitrateKbps = Math.Min(CurrentBitrateKbps, Math.Max(EffectiveWeakLinkMinimumKbps,
                    (int)(input.ReceiverRtpKbps * 0.65)));
                if (!PreserveResolution && _preferredResolution is PreferredResolution.Hd720p or PreferredResolution.Fhd1080p &&
                    CurrentBitrateKbps <= 450)
                {
                    RecommendedResolution = PreferredResolution.Hd720p;
                    CurrentScaleFactor = RecoveryScale;
                    CurrentTargetFps = 15;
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
            (deliveryBehind && stats.RoundTripTimeMs > moderateRttThreshold) ||
            stats.JitterMs > (isTurn ? 26.0 : 32.0);

        if (moderateCongestion)
        {
            _consecutiveCongestionWindows++;
            _consecutiveHealthyWindows = 0;

            if (_consecutiveCongestionWindows >= 2)
            {
                double trimRatio = isTurn ? 0.85 : 0.88;
                CurrentBitrateKbps = Math.Max(EffectiveWeakLinkMinimumKbps, (int)(CurrentBitrateKbps * trimRatio));

                if (CurrentTargetFps > 30 && (_consecutiveCongestionWindows >= 3 || decoderBehind || queueBackpressure))
                {
                    CurrentTargetFps = 30;
                }

                if (!PreserveResolution && _preferredResolution == PreferredResolution.Fhd1080p &&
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

        // A small fallback can arrive intact while the link's queue is still busy. Require RTT
        // to return near the route baseline before restoring scaled resolution.
        bool recoveringScale = CurrentScaleFactor < 1 || RecommendedResolution != _preferredResolution;
        bool activeVideo = stats.VideoBitrateKbps > 0 || input.DecoderFps > 0 || input.EncoderFps > 0;
        double recoveryRttThreshold = _baselineRttMs + Math.Max(40, _baselineRttMs * 0.15);
        bool canProbe = recoveringScale
            ? stats.RoundTripTimeMs <= recoveryRttThreshold
            : (!PreserveResolution || activeVideo) &&
              (!deliveryBehind || stats.RoundTripTimeMs <= moderateRttThreshold);
        bool healthy =
            input.HasNetworkFeedback &&
            (!isTurn || (input.DecoderFps > 0 && stats.VideoBitrateKbps > 0)) &&
            stats.PacketLossPercent < 0.8 &&
            canProbe &&
            stats.JitterMs < (isTurn ? 22.0 : 26.0) &&
            input.DroppedFramesDelta <= 1 &&
            !decoderBehind;

        if (healthy)
        {
            _consecutiveHealthyWindows++;
            int divisor = PreserveResolution ? (isTurn ? 6 : 4) : (isTurn ? 12 : 8);
            int minStep = PreserveResolution ? 100 : 25;
            int step = Math.Max(minStep, CurrentBitrateKbps / divisor);
            CurrentBitrateKbps = Math.Min(effectiveMaxKbps, CurrentBitrateKbps + step);

            if (CurrentTargetFps < _preferredMaxFps && CurrentScaleFactor == 1 && _consecutiveHealthyWindows >= 4 &&
                input.DecoderFps >= CurrentTargetFps * 0.85 && input.EncoderFps >= CurrentTargetFps * 0.85)
            {
                int restoredFps = PreserveResolution
                    ? Math.Min(GetQualityFpsForBitrate(), CurrentTargetFps + Math.Max(6, CurrentTargetFps))
                    : Math.Min(_preferredMaxFps, CurrentTargetFps + 15);
                if (restoredFps > CurrentTargetFps)
                {
                    CurrentTargetFps = restoredFps;
                    _consecutiveHealthyWindows = 0;
                }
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
        if (PreserveResolution)
        {
            CurrentTargetFps = Math.Min(CurrentTargetFps, GetQualityFpsForBitrate());
            return;
        }

        if (RecommendedResolution != PreferredResolution.Hd720p || _consecutiveCongestionWindows < 3)
        {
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

    private int GetQualityFpsForBitrate()
    {
        // Reserve more bits for each frame as its pixel count increases.
        int kilobitsPerFrame = _preferredResolution switch
        {
            PreferredResolution.Hd720p => 75,
            PreferredResolution.Qhd1440p => 100,
            PreferredResolution.Uhd4K => 135,
            _ => 125
        };
        return Math.Clamp(CurrentBitrateKbps / kilobitsPerFrame, 1, _preferredMaxFps);
    }
}
