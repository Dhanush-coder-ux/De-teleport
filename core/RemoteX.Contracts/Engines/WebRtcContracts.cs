namespace RemoteX.Contracts.Engines;

public enum WebRtcPeerRole
{
    HostSender = 0,
    ViewerReceiver = 1
}

public enum WebRtcConnectionState
{
    New = 0,
    Connecting = 1,
    Connected = 2,
    Disconnected = 3,
    Failed = 4,
    Closed = 5
}

public enum WebRtcIceGatheringState
{
    New = 0,
    Gathering = 1,
    Complete = 2
}

public enum WebRtcIceConnectionState
{
    New = 0,
    Checking = 1,
    Connected = 2,
    Completed = 3,
    Disconnected = 4,
    Failed = 5,
    Closed = 6
}

public sealed record IceCandidateInfo(
    string Candidate,
    string SdpMid,
    int SdpMLineIndex);

public sealed record IceServerConfiguration(
    IReadOnlyList<string> Urls,
    string? Username = null,
    string? Credential = null,
    bool ForceRelayOnly = false);

public sealed record WebRtcPeerStatistics(
    double RoundTripTimeMs,
    double PacketLossPercent,
    int VideoBitrateKbps,
    double DecodedFps,
    string SelectedCandidatePairType,
    double RtpSendFps = 0,
    double RtpReceiveFps = 0,
    long PacketsSent = 0,
    long PacketsReceived = 0,
    long FramesDropped = 0,
    double JitterMs = 0,
    WebRtcIceGatheringState IceGatheringState = WebRtcIceGatheringState.New,
    WebRtcIceConnectionState IceConnectionState = WebRtcIceConnectionState.New,
    string SelectedCandidatePairDetail = "unknown",
    double ConnectionEstablishmentMs = 0,
    bool IsTurnRelayActive = false,
    bool HasVideoReceptionReport = false,
    bool HasRtpJitter = false,
    int SendQueueDepth = 0,
    double SendQueueWaitMs = 0,
    long PacketGaps = 0,
    long RtcpNacksSent = 0,
    long RtcpNacksReceived = 0,
    long RtcpKeyFrameRequestsReceived = 0,
    int ReceivedRtpKbps = 0,
    double? RecentVideoGapPercent = null,
    double? RtcpJitterMs = null,
    double? RtcpRoundTripTimeMs = null);

public enum WebRtcDataChannelKind
{
    ReliableOrdered = 0,
    LowLatencyUnordered = 1,
    BulkFileTransfer = 2
}

public sealed record VideoCongestionNotice(int ReceivedRtpKbps, int GapPercent);

/// <summary>
/// WebRTC peer connection abstraction (Milestones 3–4) supporting DTLS-SRTP media and dual DataChannels
/// (reliable ordered control/keys/buttons + low-latency unordered pointer updates).
/// </summary>
public interface IWebRtcPeerTransport : IAsyncDisposable
{
    string EngineName { get; }
    bool IsConnected { get; }
    WebRtcConnectionState ConnectionState { get; }
    WebRtcIceGatheringState IceGatheringState { get; }
    WebRtcIceConnectionState IceConnectionState { get; }
    bool IsControlChannelOpen { get; }
    bool IsFileChannelOpen { get; }
    bool IsAudioNegotiated { get; }

    event EventHandler<IceCandidateInfo>? LocalIceCandidateGenerated;
    event EventHandler<WebRtcConnectionState>? ConnectionStateChanged;
    event EventHandler<EncodedVideoPacket>? VideoPacketReceived;
    event EventHandler<EncodedAudioPacket>? AudioPacketReceived;
    event EventHandler? KeyFrameRequested;
    event EventHandler<VideoCongestionNotice>? UrgentVideoCongestion { add { } remove { } }
    event EventHandler<ReadOnlyMemory<byte>>? DataChannelMessageReceived;
    event EventHandler<bool>? ControlChannelStateChanged;
    event EventHandler<bool>? FileChannelStateChanged;

    Task InitializeAsync(
        IReadOnlyList<IceServerConfiguration> iceServers,
        WebRtcPeerRole role = WebRtcPeerRole.HostSender,
        CancellationToken cancellationToken = default);

    Task<string> CreateOfferSdpAsync(CancellationToken cancellationToken = default);
    Task<string> AcceptOfferAndCreateAnswerSdpAsync(string remoteOfferSdp, CancellationToken cancellationToken = default);
    Task SetRemoteAnswerSdpAsync(string remoteAnswerSdp, CancellationToken cancellationToken = default);
    Task AddIceCandidateAsync(string candidate, string sdpMid, int sdpMLineIndex, CancellationToken cancellationToken = default);
    ValueTask SendVideoPacketAsync(EncodedVideoPacket packet, CancellationToken cancellationToken = default);
    ValueTask SendAudioPacketAsync(EncodedAudioPacket packet, CancellationToken cancellationToken = default);
    ValueTask SendDataChannelMessageAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default);
    ValueTask SendDataChannelMessageAsync(
        ReadOnlyMemory<byte> payload,
        WebRtcDataChannelKind channelKind,
        CancellationToken cancellationToken = default);
    Task<WebRtcPeerStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default);
    void RequestKeyFrameOverRtcp();
    void SetVideoTargetBitrate(int targetBitrateKbps) { }
    void ResetVideoPredictionChain(TimeSpan drainBeforeRecovery = default) { }
    bool CanAcceptVideoFrame => true;
    long GetFileChannelBufferedAmount();
    Task WaitForFileChannelBelowWatermarkAsync(long maxBufferedBytes, CancellationToken cancellationToken = default);
}

/// <summary>
/// Transport-agnostic WebRTC signaling session contract shared by TLS LAN direct signaling
/// and centralized WebSocket backend signaling without altering streaming pipelines.
/// </summary>
public interface ISignalingChannel : IAsyncDisposable
{
    Guid SessionId { get; }

    event EventHandler<string>? OfferSdpReceived;
    event EventHandler<string>? AnswerSdpReceived;
    event EventHandler<IceCandidateInfo>? IceCandidateReceived;
    event EventHandler<string>? RemoteDisconnected;

    void ReplayPendingSignals();
    Task SendOfferAsync(string sdp, CancellationToken ct = default);
    Task SendAnswerAsync(string sdp, CancellationToken ct = default);
    Task SendIceCandidateAsync(IceCandidateInfo candidate, CancellationToken ct = default);
    Task SendSessionEndAsync(string reason, CancellationToken ct = default);
}
