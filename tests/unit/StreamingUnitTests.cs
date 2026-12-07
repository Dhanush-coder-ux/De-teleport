using RemoteX.Contracts.Engines;
using RemoteX.Domain.Enums;
using RemoteX.Input.Protocol;
using RemoteX.WebRTC;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class StreamingUnitTests
{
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
        var healthy = abr.Evaluate(new WebRtcPeerStatistics(
            RoundTripTimeMs: 18,
            PacketLossPercent: 0.0,
            VideoBitrateKbps: reduced,
            DecodedFps: 60,
            SelectedCandidatePairType: "host"));

        Assert.True(healthy.TargetBitrateKbps > reduced);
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
}
