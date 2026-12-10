using System.Text.Json.Serialization;
using RemoteX.Contracts.Engines;

namespace RemoteX.WebRTC.Signaling;

public enum SignalingMessageType
{
    AuthRequest = 1,
    AuthResponse = 2,
    OfferSdp = 3,
    AnswerSdp = 4,
    IceCandidate = 5,
    SessionEnd = 6,
    Error = 7
}

public sealed record LanSignalingEnvelope
{
    public required SignalingMessageType Type { get; init; }
    public Guid SessionId { get; init; }
    public string? SessionAuthToken { get; init; }

    // AuthRequest
    public string? RequesterDeviceId { get; init; }
    public string? TargetDeviceId { get; init; }
    public string? PairingCode { get; init; }
    public string? RequesterName { get; init; }
    public string? RequesterOs { get; init; }
    public string? RequesterAppVersion { get; init; }

    // AuthResponse
    public bool Approved { get; init; }
    public string? Reason { get; init; }
    public string? HostDisplayName { get; init; }
    public string? HostOs { get; init; }

    // SDP & ICE
    public string? Sdp { get; init; }
    public string? Candidate { get; init; }
    public string? SdpMid { get; init; }
    public int SdpMLineIndex { get; init; }
}

public sealed record StreamingTelemetrySnapshot(
    WebRtcConnectionState ConnectionState,
    int Width,
    int Height,
    double ActualFps,
    int BitrateKbps,
    double PacketLossPercent,
    double RoundTripTimeMs,
    double EndToEndLatencyMs,
    string CodecAdapterName,
    bool IsHardwareAccelerated,
    bool IsGpuDirectPathActive,
    string IceCandidateType,
    double CaptureFps = 0,
    double EncoderFps = 0,
    double RtpSendFps = 0,
    double RtpReceiveFps = 0,
    double DecoderFps = 0,
    double RenderFps = 0,
    double CaptureToEncodeMs = 0,
    double EncodeMs = 0,
    double NetworkTransitMs = 0,
    double DecodeMs = 0,
    double RenderMs = 0,
    int QueueDepth = 0,
    long CaptureDropped = 0,
    long EncoderDropped = 0,
    long TransportDropped = 0,
    long DecoderDropped = 0,
    long RenderDropped = 0,
    double JitterMs = 0,
    long PacketsSent = 0,
    long PacketsReceived = 0,
    long LastFrameSequenceId = 0,
    WebRtcIceGatheringState IceGatheringState = WebRtcIceGatheringState.New,
    WebRtcIceConnectionState IceConnectionState = WebRtcIceConnectionState.New,
    string SelectedCandidatePairDetail = "unknown",
    double ConnectionEstablishmentMs = 0,
    bool IsTurnRelayActive = false,
    bool HasVideoReceptionReport = false,
    bool HasRtpJitter = false,
    double ReceiveToDecodeMs = 0,
    double ReceiveToRenderMs = 0,
    double DecodeQueueWaitMs = 0,
    int SourceWidth = 0,
    int SourceHeight = 0,
    int EncoderTargetKbps = 0,
    int EncoderConfiguredKbps = 0,
    int ActiveTargetFps = 0,
    int SendQueueDepth = 0,
    double SendQueueWaitMs = 0,
    long PacketGaps = 0,
    long RtcpNacksSent = 0,
    long RtcpNacksReceived = 0,
    long RtcpKeyFrameRequestsReceived = 0,
    double EncoderInputFps = 0,
    double DecoderInputFps = 0,
    double PreprocessMs = 0,
    int ReceivedRtpKbps = 0,
    double? RecentVideoGapPercent = null,
    long PacingSkipped = 0,
    double? RtcpJitterMs = null,
    double? RtcpRoundTripTimeMs = null);
