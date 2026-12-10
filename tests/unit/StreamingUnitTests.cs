using RemoteX.Contracts.Engines;
using RemoteX.Domain.Enums;
using RemoteX.Input.Protocol;
using RemoteX.WebRTC;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class StreamingUnitTests
{
    [Fact]
    public void AdaptiveBitrateController_RequiresVideoDeliveryShortfallToActOnControlRtt()
    {
        var abr = new AdaptiveBitrateController(
            PreferredResolution.Fhd1080p, PreferredFrameRate.Fps30, VideoQualityPreset.HighQuality);
        var initial = new WebRtcPeerStatistics(65, 0, 5000, 5, "relay", IsTurnRelayActive: true);
        abr.Evaluate(new AbrTelemetryInput(initial, DecoderFps: 30, ReceiverRtpKbps: 4900));
        int bitrate = abr.CurrentBitrateKbps;

        var delayed = initial with { RoundTripTimeMs = 1400 };
        for (int i = 0; i < 5; i++)
            abr.Evaluate(new AbrTelemetryInput(delayed, DecoderFps: 30, ReceiverRtpKbps: 4900));

        Assert.Equal(PreferredResolution.Fhd1080p, abr.RecommendedResolution);
        Assert.Equal(1, abr.CurrentScaleFactor);
        Assert.True(abr.CurrentBitrateKbps >= bitrate);

        bitrate = abr.CurrentBitrateKbps;
        abr.Evaluate(new AbrTelemetryInput(delayed, DecoderFps: 15, ReceiverRtpKbps: 1800));
        Assert.True(abr.CurrentBitrateKbps < bitrate);
    }

    [Fact]
    public void AdaptiveBitrateController_HoldsFallbackUntilTheLinkQueueDrains()
    {
        var abr = new AdaptiveBitrateController(
            PreferredResolution.Fhd1080p, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced);
        var clear = new WebRtcPeerStatistics(67, 0, 5000, 5, "host");
        abr.Evaluate(new AbrTelemetryInput(clear, DecoderFps: 30, ReceiverRtpKbps: 4900));
        abr.ApplyUrgentCongestion(new VideoCongestionNotice(720, 35));

        var constrained = clear with { RoundTripTimeMs = 155, VideoBitrateKbps = 430 };
        for (int i = 0; i < 20; i++)
            abr.Evaluate(new AbrTelemetryInput(constrained, DecoderFps: 15, ReceiverRtpKbps: 420));
        Assert.Equal(0.5, abr.CurrentScaleFactor);

        for (int i = 0; i < 25 && abr.CurrentScaleFactor < 0.75; i++)
            abr.Evaluate(new AbrTelemetryInput(
                constrained with { RoundTripTimeMs = 70 }, DecoderFps: 15, ReceiverRtpKbps: 420));
        Assert.Equal(0.75, abr.CurrentScaleFactor);
    }

    [Fact]
    public void AdaptiveBitrateController_IgnoresSingleTransientSpike_BacksOffOnSustainedLoss_AndRampsOnHealthyLink()
    {
        var abr = new AdaptiveBitrateController(
            PreferredResolution.Fhd1080p,
            PreferredFrameRate.Fps60,
            VideoQualityPreset.Balanced);

        int initial = abr.CurrentBitrateKbps;
        Assert.Equal(60, abr.CurrentTargetFps);

        var moderateCongestion = new WebRtcPeerStatistics(
            RoundTripTimeMs: 140,
            PacketLossPercent: 2.2,
            VideoBitrateKbps: initial,
            DecodedFps: 50,
            SelectedCandidatePairType: "host");

        AdaptiveBitrateDecision first = abr.Evaluate(moderateCongestion);
        Assert.Equal(initial, first.TargetBitrateKbps);

        AdaptiveBitrateDecision second = abr.Evaluate(moderateCongestion);
        Assert.True(second.TargetBitrateKbps < initial);

        var severeCongestion = new WebRtcPeerStatistics(
            RoundTripTimeMs: 260,
            PacketLossPercent: 5.2,
            VideoBitrateKbps: second.TargetBitrateKbps,
            DecodedFps: 24,
            SelectedCandidatePairType: "relay");

        AdaptiveBitrateDecision severe = abr.Evaluate(severeCongestion);
        Assert.True(severe.TargetBitrateKbps < second.TargetBitrateKbps);
        Assert.Equal(30, severe.TargetFps);

        int reduced = severe.TargetBitrateKbps;
        var healthyStats = new WebRtcPeerStatistics(
            RoundTripTimeMs: 18,
            PacketLossPercent: 0.0,
            VideoBitrateKbps: reduced,
            DecodedFps: 60,
            SelectedCandidatePairType: "host");
        var healthy = abr.Evaluate(new AbrTelemetryInput(healthyStats, DecoderFps: 30, EncoderFps: 30));

        Assert.True(healthy.TargetBitrateKbps > reduced);
        Assert.Equal(30, healthy.TargetFps);
        for (int i = 0; i < 3; i++)
        {
            healthy = abr.Evaluate(new AbrTelemetryInput(healthyStats, DecoderFps: 30, EncoderFps: 30));
        }
        Assert.Equal(45, healthy.TargetFps);
        for (int i = 0; i < 4; i++)
        {
            healthy = abr.Evaluate(new AbrTelemetryInput(healthyStats, DecoderFps: 45, EncoderFps: 45));
        }
        Assert.Equal(60, healthy.TargetFps);
    }

    [Theory]
    [InlineData(PreferredResolution.Hd720p, 1200, 6000)]
    [InlineData(PreferredResolution.Fhd1080p, 2000, 12000)]
    [InlineData(PreferredResolution.Qhd1440p, 3500, 18000)]
    [InlineData(PreferredResolution.Uhd4K, 5000, 28000)]
    public void AdaptiveBitrateController_RespectsResolutionBounds(PreferredResolution res, int expectedMin, int expectedMax)
    {
        var abr = new AdaptiveBitrateController(res, PreferredFrameRate.Fps60, VideoQualityPreset.Balanced);
        Assert.InRange(abr.CurrentBitrateKbps, expectedMin, expectedMax);
    }

    [Theory]
    [InlineData(1920, 1080, PreferredResolution.Hd720p, 1280, 720)]
    [InlineData(1728, 1080, PreferredResolution.Hd720p, 1152, 720)]
    [InlineData(1920, 1080, PreferredResolution.Fhd1080p, 1920, 1080)]
    [InlineData(2560, 1440, PreferredResolution.Fhd1080p, 1920, 1080)]
    [InlineData(2560, 1440, PreferredResolution.Hd720p, 1280, 720)]
    [InlineData(1280, 720, PreferredResolution.Fhd1080p, 1280, 720)]
    [InlineData(1920, 1080, PreferredResolution.Auto, 1920, 1080)]
    public void ResolveTargetDimensions_ComputesExpectedEvenScaledSizes(
        int srcW,
        int srcH,
        PreferredResolution pref,
        int expectedW,
        int expectedH)
    {
        (int w, int h) = StreamingSessionCoordinator.ResolveTargetDimensions(srcW, srcH, pref);
        Assert.Equal(expectedW, w);
        Assert.Equal(expectedH, h);
    }

    [Fact]
    public void RequestKeyFrameControlSignal_RoundTripsCleanly()
    {
        Guid sessionId = Guid.NewGuid();
        byte[] packet = RemoteInputProtocol.EncodeControlSignal(
            RemoteInputMessageType.RequestKeyFrame,
            sessionId,
            sequence: 42,
            text: "IDR");

        Assert.True(RemoteInputProtocol.TryDecode(packet, out RemoteInputEnvelope? decoded, out InputRejectionReason err));
        Assert.Equal(InputRejectionReason.None, err);
        Assert.NotNull(decoded);
        Assert.Equal(RemoteInputMessageType.RequestKeyFrame, decoded!.Type);
        Assert.Equal(sessionId, decoded.SessionId);
        Assert.Equal(42UL, decoded.SequenceNumber);
        Assert.Equal("IDR", decoded.TextPayload);
    }

    [Fact]
    public void AdaptiveBitrateController_RespectsTurnRelayCeiling_AndStepsDown1080pTo720pWithHysteresis()
    {
        var abr = new AdaptiveBitrateController(
            PreferredResolution.Fhd1080p,
            PreferredFrameRate.Fps60,
            VideoQualityPreset.Balanced);

        Assert.InRange(abr.CurrentBitrateKbps, 6000, 9000);
        Assert.Equal(PreferredResolution.Fhd1080p, abr.RecommendedResolution);

        // Two severe TURN congestion windows step bitrate down and switch 1080p -> 720p + 30 FPS
        var severeTurn = new WebRtcPeerStatistics(
            RoundTripTimeMs: 410,
            PacketLossPercent: 6.2,
            VideoBitrateKbps: 2200,
            DecodedFps: 18,
            SelectedCandidatePairType: "relay",
            JitterMs: 52.0,
            IsTurnRelayActive: true);

        abr.Evaluate(new AbrTelemetryInput(severeTurn, EncoderQueueDepth: 2, DroppedFramesDelta: 5, DecoderFps: 18, EncoderFps: 30));
        AdaptiveBitrateDecision second = abr.Evaluate(
            new AbrTelemetryInput(severeTurn, EncoderQueueDepth: 2, DroppedFramesDelta: 5, DecoderFps: 18, EncoderFps: 30));

        Assert.Equal(PreferredResolution.Hd720p, second.RecommendedResolution);
        Assert.Equal(30, second.TargetFps);

        // Healthy windows immediately after step-down must NOT flap back to 1080p during hysteresis cooldown
        var healthyTurn = new WebRtcPeerStatistics(
            RoundTripTimeMs: 45,
            PacketLossPercent: 0.1,
            VideoBitrateKbps: 3900,
            DecodedFps: 30,
            SelectedCandidatePairType: "relay",
            JitterMs: 8.0,
            IsTurnRelayActive: true);

        AdaptiveBitrateDecision earlyHealthy = abr.Evaluate(
            new AbrTelemetryInput(healthyTurn, EncoderQueueDepth: 0, DroppedFramesDelta: 0, DecoderFps: 30, EncoderFps: 30));
        Assert.Equal(PreferredResolution.Hd720p, earlyHealthy.RecommendedResolution);

        // After >= 10 healthy cooldown windows with strong bitrate headroom, 1080p restores cleanly
        AdaptiveBitrateDecision finalHealthy = earlyHealthy;
        for (int i = 0; i < 12; i++)
        {
            finalHealthy = abr.Evaluate(
                new AbrTelemetryInput(healthyTurn, EncoderQueueDepth: 0, DroppedFramesDelta: 0, DecoderFps: 60, EncoderFps: 60));
        }

        Assert.Equal(PreferredResolution.Fhd1080p, finalHealthy.RecommendedResolution);
        Assert.Equal(60, finalHealthy.TargetFps);
        Assert.True(finalHealthy.TargetBitrateKbps <= 7650); // TURN ceiling ~85% of 9000 kbps
    }

    [Fact]
    public void AdaptiveBitrateController_SustainedCongestionFallsBelow720pAndRecoversGradually()
    {
        var abr = new AdaptiveBitrateController(
            PreferredResolution.Hd720p, PreferredFrameRate.Fps30, VideoQualityPreset.LowBandwidth);
        var constrained = new WebRtcPeerStatistics(100, 8, 290, 15, "srflx");
        AdaptiveBitrateDecision decision = abr.Evaluate(constrained);
        for (int i = 0; i < 10; i++)
        {
            decision = abr.Evaluate(constrained);
        }
        Assert.Equal(250, decision.TargetBitrateKbps);
        Assert.Equal(15, decision.TargetFps);
        Assert.Equal(0.5, decision.ResolutionScaleFactor);

        var healthy = constrained with { RoundTripTimeMs = 25, PacketLossPercent = 0, VideoBitrateKbps = 240 };
        decision = abr.Evaluate(healthy);
        Assert.Equal(15, decision.TargetFps);
        for (int i = 0; i < 30; i++)
        {
            decision = abr.Evaluate(healthy);
        }
        Assert.Equal(30, decision.TargetFps);
        Assert.Equal(1, decision.ResolutionScaleFactor);
    }

    [Fact]
    public void AdaptiveBitrateController_UsesDeliveryRateForFastFallbackDuringHeavyLoss()
    {
        var abr = new AdaptiveBitrateController(
            PreferredResolution.Fhd1080p, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced);
        var stats = new WebRtcPeerStatistics(170, 58, 4600, 0, "host");
        AdaptiveBitrateDecision decision = abr.Evaluate(new AbrTelemetryInput(stats, ReceiverRtpKbps: 680));

        Assert.Equal(442, decision.TargetBitrateKbps);
        Assert.Equal(PreferredResolution.Hd720p, decision.RecommendedResolution);
        Assert.Equal(0.5, decision.ResolutionScaleFactor);
        Assert.Equal(15, decision.TargetFps);
    }

    [Fact]
    public void AdaptiveBitrateController_DoesNotRampOnMissingNetworkFeedback()
    {
        var abr = new AdaptiveBitrateController(
            PreferredResolution.Hd720p, PreferredFrameRate.Fps30, VideoQualityPreset.Balanced);
        int initialBitrate = abr.CurrentBitrateKbps;
        var stats = new WebRtcPeerStatistics(0, 0, 0, 0, "unknown");
        Assert.Equal(initialBitrate, abr.Evaluate(new AbrTelemetryInput(stats, HasNetworkFeedback: false)).TargetBitrateKbps);
    }

    [Fact]
    public void AdaptiveBitrateController_TurnWaitsForMovingVideoBeforeRestoringResolution()
    {
        var abr = new AdaptiveBitrateController(
            PreferredResolution.Hd720p, PreferredFrameRate.Fps30, VideoQualityPreset.LowBandwidth);
        var busyRelay = new WebRtcPeerStatistics(505, 8, 350, 14, "relay", IsTurnRelayActive: true);
        for (int i = 0; i < 10; i++)
        {
            abr.Evaluate(new AbrTelemetryInput(busyRelay, DecoderFps: 14));
        }
        Assert.Equal(0.5, abr.CurrentScaleFactor);

        var clearRelay = busyRelay with { PacketLossPercent = 0 };
        for (int i = 0; i < 30; i++)
        {
            abr.Evaluate(new AbrTelemetryInput(clearRelay with { VideoBitrateKbps = 0 }));
        }
        Assert.Equal(250, abr.CurrentBitrateKbps);
        Assert.Equal(0.5, abr.CurrentScaleFactor);

        for (int i = 0; i < 30 && abr.CurrentScaleFactor < 0.75; i++)
        {
            abr.Evaluate(new AbrTelemetryInput(clearRelay, DecoderFps: 14));
        }
        Assert.Equal(0.75, abr.CurrentScaleFactor);
        Assert.Equal(20, abr.CurrentTargetFps);
    }

    [Fact]
    public void AdaptiveBitrateController_CutsFrameLoadWithoutReducingQualityOnCleanLink()
    {
        var abr = new AdaptiveBitrateController(
            PreferredResolution.Fhd1080p, PreferredFrameRate.Fps60, VideoQualityPreset.HighQuality);
        int bitrate = abr.CurrentBitrateKbps;
        var clean = new WebRtcPeerStatistics(60, 0, 8000, 0, "host");
        var overloaded = new AbrTelemetryInput(clean, EncoderQueueDepth: 2, DroppedFramesDelta: 9,
            DecoderFps: 30, EncoderFps: 55);

        Assert.Equal(60, abr.Evaluate(overloaded).TargetFps);
        AdaptiveBitrateDecision limited = abr.Evaluate(overloaded);
        Assert.Equal(45, limited.TargetFps);
        Assert.Equal(bitrate, limited.TargetBitrateKbps);
        Assert.Equal(PreferredResolution.Fhd1080p, limited.RecommendedResolution);

        var recovered = new AbrTelemetryInput(clean, DecoderFps: 44, EncoderFps: 45);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(45, abr.Evaluate(recovered).TargetFps);
        }
        Assert.Equal(60, abr.Evaluate(recovered).TargetFps);
    }

    [Fact]
    public void StreamQualityAndViewerTelemetrySignals_RoundTripCleanly()
    {
        Guid sessionId = Guid.NewGuid();
        byte[] qualityBytes = RemoteInputProtocol.EncodeControlSignal(
            RemoteInputMessageType.SelectStreamQuality,
            sessionId,
            sequence: 10,
            text: "Hd720p|Fps30|Balanced");

        Assert.True(RemoteInputProtocol.TryDecode(qualityBytes, out RemoteInputEnvelope? qEnv, out InputRejectionReason qErr));
        Assert.Equal(InputRejectionReason.None, qErr);
        Assert.Equal(RemoteInputMessageType.SelectStreamQuality, qEnv!.Type);
        Assert.Equal("Hd720p|Fps30|Balanced", qEnv.TextPayload);

        byte[] telemBytes = RemoteInputProtocol.EncodeControlSignal(
            RemoteInputMessageType.ViewerTelemetry,
            sessionId,
            sequence: 11,
            text: "29.8|1");

        Assert.True(RemoteInputProtocol.TryDecode(telemBytes, out RemoteInputEnvelope? tEnv, out InputRejectionReason tErr));
        Assert.Equal(InputRejectionReason.None, tErr);
        Assert.Equal(RemoteInputMessageType.ViewerTelemetry, tEnv!.Type);
        Assert.Equal("29.8|1", tEnv.TextPayload);
    }

    [Theory]
    [InlineData(650)]
    [InlineData(820)]
    public void AdaptiveBitrateController_HighQuality_PreservesFullResolutionOnSlowLink(int deliveredKbps)
    {
        var abr = new AdaptiveBitrateController(
            PreferredResolution.Fhd1080p,
            PreferredFrameRate.Fps60,
            VideoQualityPreset.HighQuality);

        AdaptiveBitrateDecision? urgent = abr.ApplyUrgentCongestion(new VideoCongestionNotice(deliveredKbps, 35));
        Assert.NotNull(urgent);
        Assert.Equal(1, urgent!.ResolutionScaleFactor);
        Assert.Equal(PreferredResolution.Fhd1080p, urgent.RecommendedResolution);
        Assert.InRange(urgent.TargetFps, 4, 6);

        var slowStats = new WebRtcPeerStatistics(180, 7.0, 500, 12, "host");
        AdaptiveBitrateDecision sustained = urgent;
        for (int i = 0; i < 10; i++)
        {
            sustained = abr.Evaluate(new AbrTelemetryInput(slowStats, DecoderFps: 12, EncoderFps: 12));
        }

        Assert.Equal(1, sustained.ResolutionScaleFactor);
        Assert.Equal(PreferredResolution.Fhd1080p, sustained.RecommendedResolution);
        Assert.InRange(sustained.TargetFps, 1, urgent.TargetFps);

        var clear = slowStats with { RoundTripTimeMs = 65, PacketLossPercent = 0, JitterMs = 0 };
        for (int i = 0; i < 40; i++)
        {
            double fps = abr.CurrentTargetFps;
            sustained = abr.Evaluate(new AbrTelemetryInput(clear, DecoderFps: fps, EncoderFps: fps));
        }
        Assert.True(sustained.TargetFps > urgent.TargetFps);
        Assert.Equal(PreferredResolution.Fhd1080p, sustained.RecommendedResolution);
    }

    [Fact]
    public void AdaptiveBitrateController_BalancedUrgentCongestion_NeverDropsToQuarterScale()
    {
        var abr = new AdaptiveBitrateController(
            PreferredResolution.Fhd1080p,
            PreferredFrameRate.Fps60,
            VideoQualityPreset.Balanced);

        AdaptiveBitrateDecision? urgent = abr.ApplyUrgentCongestion(new VideoCongestionNotice(700, 50));
        Assert.NotNull(urgent);
        Assert.True(urgent!.ResolutionScaleFactor >= 0.50);
        Assert.Equal(PreferredResolution.Hd720p, urgent.RecommendedResolution);
    }

    [Fact]
    public void AdaptiveBitrateController_Uhd4K_RepeatedZeroGapNotices_DoNotCollapse_AndRecoversWithWifiRtt()
    {
        var balanced4k = new AdaptiveBitrateController(
            PreferredResolution.Uhd4K, PreferredFrameRate.Fps60, VideoQualityPreset.Balanced);
        AdaptiveBitrateDecision? first = balanced4k.ApplyUrgentCongestion(new VideoCongestionNotice(461, 0));
        Assert.NotNull(first);
        Assert.Equal(900, first!.TargetBitrateKbps);
        Assert.Equal(PreferredResolution.Uhd4K, first.RecommendedResolution);
        Assert.Equal(1.0, first.ResolutionScaleFactor);
        Assert.Null(balanced4k.ApplyUrgentCongestion(new VideoCongestionNotice(520, 0)));

        var quality4k = new AdaptiveBitrateController(
            PreferredResolution.Uhd4K, PreferredFrameRate.Fps60, VideoQualityPreset.HighQuality);
        var clearBaseline = new WebRtcPeerStatistics(43, 0, 12000, 30, "host");
        quality4k.Evaluate(new AbrTelemetryInput(clearBaseline, DecoderFps: 30, EncoderFps: 30, ReceiverRtpKbps: 11800));
        AdaptiveBitrateDecision? drop = quality4k.ApplyUrgentCongestion(new VideoCongestionNotice(461, 0));
        Assert.NotNull(drop);
        Assert.Equal(1400, drop!.TargetBitrateKbps);
        Assert.Equal(PreferredResolution.Uhd4K, drop.RecommendedResolution);
        Assert.Equal(1.0, drop.ResolutionScaleFactor);
        Assert.Null(quality4k.ApplyUrgentCongestion(new VideoCongestionNotice(780, 0)));

        // Normal Wi-Fi RTT variance (135 ms vs 43 ms baseline) with 0% loss and full delivery must still recover
        int lowFps = drop.TargetFps;
        var wifiStats = new WebRtcPeerStatistics(135, 0, 1400, lowFps, "host");
        AdaptiveBitrateDecision recovered = drop;
        for (int i = 0; i < 12; i++)
        {
            recovered = quality4k.Evaluate(new AbrTelemetryInput(
                wifiStats with { VideoBitrateKbps = quality4k.CurrentBitrateKbps },
                DecoderFps: quality4k.CurrentTargetFps,
                EncoderFps: quality4k.CurrentTargetFps,
                ReceiverRtpKbps: quality4k.CurrentBitrateKbps));
        }

        Assert.True(recovered.TargetBitrateKbps > 3000, $"Expected 4K bitrate recovery, got {recovered.TargetBitrateKbps}");
        Assert.True(recovered.TargetFps > lowFps, $"Expected FPS recovery above {lowFps}, got {recovered.TargetFps}");
        Assert.Equal(PreferredResolution.Uhd4K, recovered.RecommendedResolution);
    }

    [Theory]
    [InlineData(PreferredResolution.Hd720p, PreferredResolution.Hd720p)]
    [InlineData(PreferredResolution.Fhd1080p, PreferredResolution.Fhd1080p)]
    [InlineData(PreferredResolution.Qhd1440p, PreferredResolution.Qhd1440p)]
    [InlineData(PreferredResolution.Uhd4K, PreferredResolution.Uhd4K)]
    [InlineData(PreferredResolution.Auto, PreferredResolution.Qhd1440p)]
    public void NormalizeRequestedResolution_Preserves2KAnd4KRequests(
        PreferredResolution requested, PreferredResolution expected)
    {
        Assert.Equal(expected, StreamingSessionCoordinator.NormalizeRequestedResolution(requested));
    }
}
