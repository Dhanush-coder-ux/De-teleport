using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Engines;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace RemoteX.WebRTC;

/// <summary>
/// Production WebRTC peer transport backed by SIPSorcery (<c>RTCPeerConnection</c>) with DTLS-SRTP encryption,
/// STUN/TURN ICE support, H.264 RTP packetization/reassembly, RTCP telemetry, and DataChannel support.
/// </summary>
public sealed class SIPSorceryWebRtcPeerTransport : IWebRtcPeerTransport
{
    // 13-byte DataChannel latency probe header: magic(4) + kind(1: 1=ping, 2=pong) + stopwatchTicks(8)
    private static readonly byte[] ProbeMagic = [0xFE, 0x52, 0x58, 0x01];

    private readonly ILogger<SIPSorceryWebRtcPeerTransport> _logger;
    private readonly Lock _sync = new();
    private readonly Lock _dcSendLock = new();
    private readonly Queue<RTCIceCandidateInit> _pendingRemoteCandidates = new();

    private RTCPeerConnection? _peerConnection;
    private RTCDataChannel? _controlChannel;
    private RTCDataChannel? _mouseChannel;
    private RTCDataChannel? _fileChannel;
    private WebRtcPeerRole _role;
    private bool _remoteDescriptionSet;
    private bool _disposed;

    private long _lastSentRtpTimestamp = -1;
    private long _bytesSentWindow;
    private long _bytesReceivedWindow;
    private long _lastStatsTimestampTicks = Stopwatch.GetTimestamp();
    private long _connectStartedTicks = Stopwatch.GetTimestamp();
    private double _connectionEstablishmentMs;
    private int _sentFramesWindow;
    private int _decodedFramesWindow;
    private long _packetsSentTotal;
    private long _packetsReceivedTotal;
    private long _framesDroppedTotal;
    private long _lastRecvArrivalTicks;
    private uint _lastRecvRtpTimestamp;
    private double _jitterMs;
    private double _lastRttMs;
    private double _lastPacketLossPercent;
    private string _selectedCandidateType = "unknown";
    private string _selectedCandidatePairDetail = "unknown";
    private bool _isTurnRelayActive;

    public SIPSorceryWebRtcPeerTransport(ILogger<SIPSorceryWebRtcPeerTransport> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string EngineName => "SIPSorcery WebRTC (DTLS-SRTP / ICE / RTP)";
    public bool IsConnected => ConnectionState == WebRtcConnectionState.Connected;
    public WebRtcConnectionState ConnectionState { get; private set; } = WebRtcConnectionState.New;
    public WebRtcIceGatheringState IceGatheringState { get; private set; } = WebRtcIceGatheringState.New;
    public WebRtcIceConnectionState IceConnectionState { get; private set; } = WebRtcIceConnectionState.New;
    public bool IsControlChannelOpen => _controlChannel is { IsOpened: true };
    public bool IsFileChannelOpen => _fileChannel is { IsOpened: true };
    public bool IsAudioNegotiated { get; private set; }

    public event EventHandler<IceCandidateInfo>? LocalIceCandidateGenerated;
    public event EventHandler<WebRtcConnectionState>? ConnectionStateChanged;
    public event EventHandler<EncodedVideoPacket>? VideoPacketReceived;
    public event EventHandler<EncodedAudioPacket>? AudioPacketReceived;
    public event EventHandler? KeyFrameRequested;
    public event EventHandler<ReadOnlyMemory<byte>>? DataChannelMessageReceived;
    public event EventHandler<bool>? ControlChannelStateChanged;
    public event EventHandler<bool>? FileChannelStateChanged;

    public async Task InitializeAsync(
        IReadOnlyList<IceServerConfiguration> iceServers,
        WebRtcPeerRole role = WebRtcPeerRole.HostSender,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(iceServers);
        cancellationToken.ThrowIfCancellationRequested();

        _role = role;

        bool forceRelay = iceServers.Any(s => s.ForceRelayOnly);
        var rtcConfig = new RTCConfiguration
        {
            iceServers = iceServers
                .SelectMany(s => s.Urls.Select(url => new RTCIceServer
                {
                    urls = url,
                    username = s.Username,
                    credential = s.Credential
                }))
                .ToList(),
            iceTransportPolicy = forceRelay ? RTCIceTransportPolicy.relay : RTCIceTransportPolicy.all,
            X_UseRtpFeedbackProfile = true,
            X_ICEIncludeAllInterfaceAddresses = true
        };

        var pc = new RTCPeerConnection(rtcConfig);

        var h264Format = new VideoFormat(
            VideoCodecsEnum.H264,
            96,
            90000,
            "packetization-mode=1;profile-level-id=42e01f");

        MediaStreamStatusEnum trackStatus = role == WebRtcPeerRole.HostSender
            ? MediaStreamStatusEnum.SendOnly
            : MediaStreamStatusEnum.RecvOnly;

        pc.addTrack(new MediaStreamTrack(h264Format, trackStatus));
        pc.MaxReconstructedVideoFrameSize = 8 * 1024 * 1024; // Set after addTrack so VideoStream is initialized

        var opusFormat = new AudioFormat(
            AudioCodecsEnum.OPUS,
            111,
            48000,
            2,
            "minptime=10;useinbandfec=1");
        pc.addTrack(new MediaStreamTrack(opusFormat, trackStatus));

        pc.onicecandidate += OnIceCandidate;
        pc.onicegatheringstatechange += OnIceGatheringStateChanged;
        pc.oniceconnectionstatechange += OnIceConnectionStateChanged;
        pc.onconnectionstatechange += OnPeerConnectionStateChanged;
        pc.OnVideoFrameReceived += OnPeerVideoFrameReceived;
        pc.OnAudioFrameReceived += OnPeerAudioFrameReceived;
        pc.OnAudioFormatsNegotiated += formats =>
            IsAudioNegotiated = formats.Any(f => f.Codec == AudioCodecsEnum.OPUS);
        pc.OnReceiveReport += OnPeerReceiveReport;
        pc.ondatachannel += AttachDataChannelHandlers;

        if (role == WebRtcPeerRole.HostSender)
        {
            RTCDataChannel controlDc = await pc.createDataChannel(
                "remotex-control",
                new RTCDataChannelInit { ordered = true }).ConfigureAwait(false);
            AttachDataChannelHandlers(controlDc);

            RTCDataChannel mouseDc = await pc.createDataChannel(
                "remotex-mouse",
                new RTCDataChannelInit { ordered = false, maxRetransmits = 0 }).ConfigureAwait(false);
            AttachDataChannelHandlers(mouseDc);

            RTCDataChannel fileDc = await pc.createDataChannel(
                "remotex-file",
                new RTCDataChannelInit { ordered = true }).ConfigureAwait(false);
            AttachDataChannelHandlers(fileDc);
        }

        lock (_sync)
        {
            _peerConnection = pc;
            _remoteDescriptionSet = false;
            _pendingRemoteCandidates.Clear();
            _lastSentRtpTimestamp = -1;
            _lastStatsTimestampTicks = Stopwatch.GetTimestamp();
            _connectStartedTicks = Stopwatch.GetTimestamp();
            _connectionEstablishmentMs = 0;
            _selectedCandidateType = "unknown";
            _selectedCandidatePairDetail = "unknown";
            _isTurnRelayActive = false;
            IceGatheringState = WebRtcIceGatheringState.New;
            IceConnectionState = WebRtcIceConnectionState.New;
        }

        UpdateConnectionState(WebRtcConnectionState.New);
        _logger.LogInformation("Initialized {Engine} (Role={Role}, IceServers={Count}, ForceRelay={ForceRelay})",
            EngineName, role, rtcConfig.iceServers.Count, forceRelay);
    }

    public async Task<string> CreateOfferSdpAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RTCPeerConnection pc = GetPeerOrThrow();

        RTCSessionDescriptionInit offer = pc.createOffer(new RTCOfferOptions());
        await pc.setLocalDescription(offer).ConfigureAwait(false);
        UpdateConnectionState(WebRtcConnectionState.Connecting);
        return offer.sdp;
    }

    public async Task<string> AcceptOfferAndCreateAnswerSdpAsync(string remoteOfferSdp, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteOfferSdp);
        cancellationToken.ThrowIfCancellationRequested();
        RTCPeerConnection pc = GetPeerOrThrow();

        var offerInit = new RTCSessionDescriptionInit
        {
            type = RTCSdpType.offer,
            sdp = remoteOfferSdp
        };

        SetDescriptionResultEnum result = pc.setRemoteDescription(offerInit);
        if (result != SetDescriptionResultEnum.OK)
        {
            throw new InvalidOperationException($"Failed to apply remote SDP offer: {result}");
        }

        FlushPendingRemoteCandidates(pc);

        RTCSessionDescriptionInit answer = pc.createAnswer(new RTCAnswerOptions());
        await pc.setLocalDescription(answer).ConfigureAwait(false);
        UpdateConnectionState(WebRtcConnectionState.Connecting);
        return answer.sdp;
    }

    public Task SetRemoteAnswerSdpAsync(string remoteAnswerSdp, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteAnswerSdp);
        cancellationToken.ThrowIfCancellationRequested();
        RTCPeerConnection pc = GetPeerOrThrow();

        var answerInit = new RTCSessionDescriptionInit
        {
            type = RTCSdpType.answer,
            sdp = remoteAnswerSdp
        };

        SetDescriptionResultEnum result = pc.setRemoteDescription(answerInit);
        if (result != SetDescriptionResultEnum.OK)
        {
            throw new InvalidOperationException($"Failed to apply remote SDP answer: {result}");
        }

        FlushPendingRemoteCandidates(pc);
        return Task.CompletedTask;
    }

    public Task AddIceCandidateAsync(string candidate, string sdpMid, int sdpMLineIndex, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(candidate) || _disposed)
        {
            return Task.CompletedTask;
        }

        cancellationToken.ThrowIfCancellationRequested();
        RTCPeerConnection? pc = _peerConnection;
        if (pc is null || pc.IsClosed)
        {
            return Task.CompletedTask;
        }

        var init = new RTCIceCandidateInit
        {
            candidate = candidate,
            sdpMid = string.IsNullOrEmpty(sdpMid) ? "0" : sdpMid,
            sdpMLineIndex = (ushort)Math.Max(0, sdpMLineIndex)
        };

        lock (_sync)
        {
            if (!_remoteDescriptionSet)
            {
                _pendingRemoteCandidates.Enqueue(init);
                return Task.CompletedTask;
            }
        }

        pc.addIceCandidate(init);
        return Task.CompletedTask;
    }

    public ValueTask SendVideoPacketAsync(EncodedVideoPacket packet, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packet);
        cancellationToken.ThrowIfCancellationRequested();

        if (_disposed || _peerConnection is not { } pc || pc.IsClosed || packet.Payload.IsEmpty)
        {
            return ValueTask.CompletedTask;
        }

        if (pc.connectionState != RTCPeerConnectionState.connected)
        {
            return ValueTask.CompletedTask;
        }

        uint rtpDelta;
        lock (_sync)
        {
            if (_lastSentRtpTimestamp < 0)
            {
                rtpDelta = 1500;
            }
            else
            {
                long delta = packet.TimestampRtp - _lastSentRtpTimestamp;
                rtpDelta = (uint)Math.Clamp(delta, 1, 90000);
            }

            _lastSentRtpTimestamp = packet.TimestampRtp;
            _bytesSentWindow += packet.Payload.Length;
            _sentFramesWindow++;
            _packetsSentTotal += Math.Max(1, (packet.Payload.Length + 1199) / 1200);
        }

        byte[] payload = packet.Payload.ToArray();
        pc.SendVideo(rtpDelta, payload);
        return ValueTask.CompletedTask;
    }

    public ValueTask SendAudioPacketAsync(EncodedAudioPacket packet, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packet);
        cancellationToken.ThrowIfCancellationRequested();

        if (_disposed ||
            _role != WebRtcPeerRole.HostSender ||
            _peerConnection is not { IsClosed: false } pc ||
            pc.connectionState != RTCPeerConnectionState.connected ||
            !(IsAudioNegotiated || pc.HasAudio) ||
            packet.Payload.IsEmpty)
        {
            return ValueTask.CompletedTask;
        }

        uint rtpUnits = Math.Clamp(packet.DurationRtpUnits, 120u, 2880u);
        byte[] payload = packet.Payload.ToArray();
        pc.SendAudio(rtpUnits, payload);
        return ValueTask.CompletedTask;
    }

    public ValueTask SendDataChannelMessageAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        => SendDataChannelMessageAsync(payload, WebRtcDataChannelKind.ReliableOrdered, cancellationToken);

    public ValueTask SendDataChannelMessageAsync(
        ReadOnlyMemory<byte> payload,
        WebRtcDataChannelKind channelKind,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        RTCDataChannel? target = channelKind switch
        {
            WebRtcDataChannelKind.LowLatencyUnordered => _mouseChannel is { IsOpened: true } ? _mouseChannel : _controlChannel,
            WebRtcDataChannelKind.BulkFileTransfer => _fileChannel is { IsOpened: true } ? _fileChannel : _controlChannel,
            _ => _controlChannel
        };

        if (target is not { IsOpened: true })
        {
            return ValueTask.CompletedTask;
        }

        byte[] bytes = payload.ToArray();
        lock (_dcSendLock)
        {
            if (target is { IsOpened: true })
            {
                target.send(bytes, 0, bytes.Length);
            }
        }
        return ValueTask.CompletedTask;
    }

    public long GetFileChannelBufferedAmount()
    {
        RTCDataChannel? ch = _fileChannel ?? _controlChannel;
        return ch is { IsOpened: true } ? (long)ch.bufferedAmount : 0;
    }

    public async Task WaitForFileChannelBelowWatermarkAsync(long maxBufferedBytes, CancellationToken cancellationToken = default)
    {
        long ceiling = Math.Max(64 * 1024, maxBufferedBytes);
        while (!_disposed && !cancellationToken.IsCancellationRequested)
        {
            RTCDataChannel? ch = _fileChannel ?? _controlChannel;
            if (ch is not { IsOpened: true })
            {
                return;
            }

            if ((long)ch.bufferedAmount < ceiling)
            {
                return;
            }

            await Task.Delay(2, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<WebRtcPeerStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_role == WebRtcPeerRole.HostSender && _controlChannel is { IsOpened: true })
        {
            SendLatencyProbePing();
        }

        long nowTicks = Stopwatch.GetTimestamp();
        double elapsedSeconds;
        long bytesWindow;
        int sentFrames;
        int decodedFrames;
        long packetsSent;
        long packetsReceived;
        long framesDropped;
        double jitterMs;
        double rttMs;
        double lossPct;
        string candType;
        string candPairDetail;
        double setupMs;
        bool isTurnRelay;

        lock (_sync)
        {
            elapsedSeconds = Math.Max(0.1, Stopwatch.GetElapsedTime(_lastStatsTimestampTicks, nowTicks).TotalSeconds);
            bytesWindow = _role == WebRtcPeerRole.HostSender ? _bytesSentWindow : _bytesReceivedWindow;
            sentFrames = _sentFramesWindow;
            decodedFrames = _decodedFramesWindow;
            packetsSent = _packetsSentTotal;
            packetsReceived = _packetsReceivedTotal;
            framesDropped = _framesDroppedTotal;
            jitterMs = _jitterMs;
            _bytesSentWindow = 0;
            _bytesReceivedWindow = 0;
            _sentFramesWindow = 0;
            _decodedFramesWindow = 0;
            _lastStatsTimestampTicks = nowTicks;

            rttMs = _lastRttMs;
            lossPct = _lastPacketLossPercent;
            candType = _selectedCandidateType;
            candPairDetail = _selectedCandidatePairDetail;
            setupMs = _connectionEstablishmentMs;
            isTurnRelay = _isTurnRelayActive;
        }

        if (_peerConnection?.GetRtpChannel()?.NominatedEntry is { LocalCandidate: { } localNom } entry)
        {
            candType = localNom.type.ToString();
            string remoteType = entry.RemoteCandidate?.type.ToString() ?? "?";
            string localProto = localNom.protocol.ToString().ToUpperInvariant();
            candPairDetail = $"{candType} ({localProto}) -> {remoteType}";
            isTurnRelay = candType.Equals("relay", StringComparison.OrdinalIgnoreCase) ||
                          remoteType.Equals("relay", StringComparison.OrdinalIgnoreCase);
        }

        int bitrateKbps = (int)Math.Round((bytesWindow * 8.0) / (elapsedSeconds * 1000.0));
        double recvFps = decodedFrames / elapsedSeconds;
        double sendFps = sentFrames / elapsedSeconds;

        return Task.FromResult(new WebRtcPeerStatistics(
            RoundTripTimeMs: rttMs,
            PacketLossPercent: lossPct,
            VideoBitrateKbps: bitrateKbps,
            DecodedFps: _role == WebRtcPeerRole.HostSender ? sendFps : recvFps,
            SelectedCandidatePairType: candType,
            RtpSendFps: sendFps,
            RtpReceiveFps: recvFps,
            PacketsSent: packetsSent,
            PacketsReceived: packetsReceived,
            FramesDropped: framesDropped,
            JitterMs: jitterMs,
            IceGatheringState: IceGatheringState,
            IceConnectionState: IceConnectionState,
            SelectedCandidatePairDetail: candPairDetail,
            ConnectionEstablishmentMs: setupMs,
            IsTurnRelayActive: isTurnRelay));
    }

    private void FlushPendingRemoteCandidates(RTCPeerConnection pc)
    {
        lock (_sync)
        {
            _remoteDescriptionSet = true;
            while (_pendingRemoteCandidates.TryDequeue(out RTCIceCandidateInit? candidate))
            {
                pc.addIceCandidate(candidate);
            }
        }
    }

    private void OnIceCandidate(RTCIceCandidate candidate)
    {
        if (_disposed || candidate is null || string.IsNullOrWhiteSpace(candidate.candidate))
        {
            return;
        }

        _logger.LogDebug("Gathered ICE candidate ({Role}, Type={Type}, Address={Address}:{Port})",
            _role, candidate.type, candidate.address, candidate.port);

        LocalIceCandidateGenerated?.Invoke(
            this,
            new IceCandidateInfo(candidate.candidate, candidate.sdpMid ?? "0", candidate.sdpMLineIndex));
    }

    private void OnIceGatheringStateChanged(RTCIceGatheringState state)
    {
        IceGatheringState = state switch
        {
            RTCIceGatheringState.gathering => WebRtcIceGatheringState.Gathering,
            RTCIceGatheringState.complete => WebRtcIceGatheringState.Complete,
            _ => WebRtcIceGatheringState.New
        };
    }

    private void OnIceConnectionStateChanged(RTCIceConnectionState state)
    {
        IceConnectionState = state switch
        {
            RTCIceConnectionState.checking => WebRtcIceConnectionState.Checking,
            RTCIceConnectionState.connected => WebRtcIceConnectionState.Connected,
            RTCIceConnectionState.disconnected => WebRtcIceConnectionState.Disconnected,
            RTCIceConnectionState.failed => WebRtcIceConnectionState.Failed,
            RTCIceConnectionState.closed => WebRtcIceConnectionState.Closed,
            _ => WebRtcIceConnectionState.New
        };
    }

    private void OnPeerConnectionStateChanged(RTCPeerConnectionState state)
    {
        WebRtcConnectionState mapped = state switch
        {
            RTCPeerConnectionState.@new => WebRtcConnectionState.New,
            RTCPeerConnectionState.connecting => WebRtcConnectionState.Connecting,
            RTCPeerConnectionState.connected => WebRtcConnectionState.Connected,
            RTCPeerConnectionState.disconnected => WebRtcConnectionState.Disconnected,
            RTCPeerConnectionState.failed => WebRtcConnectionState.Failed,
            RTCPeerConnectionState.closed => WebRtcConnectionState.Closed,
            _ => WebRtcConnectionState.Connecting
        };

        UpdateConnectionState(mapped);

        if (mapped == WebRtcConnectionState.Connected)
        {
            double elapsedMs = Stopwatch.GetElapsedTime(_connectStartedTicks, Stopwatch.GetTimestamp()).TotalMilliseconds;
            if (_peerConnection?.GetRtpChannel()?.NominatedEntry is { LocalCandidate: { } nominated } pair)
            {
                string localType = nominated.type.ToString();
                string remoteType = pair.RemoteCandidate?.type.ToString() ?? "?";
                string localProto = nominated.protocol.ToString().ToUpperInvariant();
                lock (_sync)
                {
                    _selectedCandidateType = localType;
                    _selectedCandidatePairDetail = $"{localType} ({localProto}) -> {remoteType}";
                    _isTurnRelayActive = localType.Equals("relay", StringComparison.OrdinalIgnoreCase) ||
                                         remoteType.Equals("relay", StringComparison.OrdinalIgnoreCase);
                    if (_connectionEstablishmentMs <= 0)
                    {
                        _connectionEstablishmentMs = elapsedMs;
                    }
                }
            }

            KeyFrameRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void UpdateConnectionState(WebRtcConnectionState newState)
    {
        if (ConnectionState == newState)
        {
            return;
        }

        ConnectionState = newState;
        _logger.LogInformation("WebRTC connection state changed to {State} (Role={Role})", newState, _role);
        ConnectionStateChanged?.Invoke(this, newState);
    }

    private void OnPeerVideoFrameReceived(IPEndPoint remoteEndPoint, uint timestamp, byte[] frame, VideoFormat format)
    {
        if (_disposed || frame is null || frame.Length == 0)
        {
            return;
        }

        long nowTicks = Stopwatch.GetTimestamp();
        lock (_sync)
        {
            _bytesReceivedWindow += frame.Length;
            _decodedFramesWindow++;
            _packetsReceivedTotal += Math.Max(1, (frame.Length + 1199) / 1200);

            if (_lastRecvArrivalTicks != 0)
            {
                double arrivalDeltaMs = Stopwatch.GetElapsedTime(_lastRecvArrivalTicks, nowTicks).TotalMilliseconds;
                uint rtpDiff = unchecked(timestamp - _lastRecvRtpTimestamp);
                if (rtpDiff > 0 && rtpDiff < 90_000)
                {
                    double rtpDeltaMs = rtpDiff / 90.0;
                    double d = Math.Abs(arrivalDeltaMs - rtpDeltaMs);
                    _jitterMs += (d - _jitterMs) / 16.0;
                }
            }

            _lastRecvArrivalTicks = nowTicks;
            _lastRecvRtpTimestamp = timestamp;
        }

        bool isKeyFrame = ContainsH264IdrOrSps(frame);
        var packet = new EncodedVideoPacket(
            frame,
            timestamp,
            isKeyFrame,
            VideoCodecKind.H264,
            nowTicks);

        VideoPacketReceived?.Invoke(this, packet);
    }

    private void OnPeerAudioFrameReceived(EncodedAudioFrame frame)
    {
        if (_disposed || _role != WebRtcPeerRole.ViewerReceiver || frame?.EncodedAudio is not { Length: > 0 } payload)
        {
            return;
        }

        uint durationRtp = frame.DurationMilliSeconds > 0
            ? frame.DurationMilliSeconds * 48u
            : 960u;
        int channels = frame.AudioFormat.ChannelCount > 0 ? frame.AudioFormat.ChannelCount : 2;
        int sampleRate = frame.AudioFormat.ClockRate > 0 ? frame.AudioFormat.ClockRate : 48000;

        AudioPacketReceived?.Invoke(this, new EncodedAudioPacket(
            payload,
            durationRtp,
            sampleRate,
            channels,
            Stopwatch.GetTimestamp()));
    }

    private void OnPeerReceiveReport(IPEndPoint remoteEndPoint, SDPMediaTypesEnum mediaType, RTCPCompoundPacket report)
    {
        if (mediaType != SDPMediaTypesEnum.video || report is null)
        {
            return;
        }

        if (report.ReceiverReport?.ReceptionReports is { Count: > 0 } reports)
        {
            var rr = reports[0];
            double lossPct = (rr.FractionLost / 256.0) * 100.0;
            double rrJitterMs = rr.Jitter / 90.0;
            lock (_sync)
            {
                _lastPacketLossPercent = Math.Clamp(lossPct, 0.0, 100.0);
                if (rr.PacketsLost > 0)
                {
                    _framesDroppedTotal = Math.Max(_framesDroppedTotal, rr.PacketsLost);
                }
                if (rrJitterMs > 0 && rrJitterMs < 5000)
                {
                    _jitterMs = rrJitterMs;
                }
            }
        }

        if (report.Feedback is not null)
        {
            KeyFrameRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void AttachDataChannelHandlers(RTCDataChannel dc)
    {
        bool isMouseChannel = string.Equals(dc.label, "remotex-mouse", StringComparison.OrdinalIgnoreCase);
        bool isFileChannel = string.Equals(dc.label, "remotex-file", StringComparison.OrdinalIgnoreCase);

        lock (_sync)
        {
            if (isMouseChannel)
            {
                _mouseChannel = dc;
            }
            else if (isFileChannel)
            {
                _fileChannel = dc;
            }
            else
            {
                _controlChannel = dc;
            }
        }

        if (isFileChannel)
        {
            dc.onopen += () => FileChannelStateChanged?.Invoke(this, true);
            dc.onclose += () => FileChannelStateChanged?.Invoke(this, false);
            if (dc.IsOpened)
            {
                FileChannelStateChanged?.Invoke(this, true);
            }
        }
        else if (!isMouseChannel)
        {
            dc.onopen += () => ControlChannelStateChanged?.Invoke(this, true);
            dc.onclose += () => ControlChannelStateChanged?.Invoke(this, false);
            if (dc.IsOpened)
            {
                ControlChannelStateChanged?.Invoke(this, true);
            }
        }

        dc.onmessage += (_, _, data) =>
        {
            if (_disposed || data is null || data.Length == 0)
            {
                return;
            }

            if (!isMouseChannel && !isFileChannel && TryHandleLatencyProbe(dc, data))
            {
                return;
            }

            DataChannelMessageReceived?.Invoke(this, data);
        };
    }

    private void SendLatencyProbePing()
    {
        try
        {
            if (_controlChannel is not { IsOpened: true } dc)
            {
                return;
            }

            byte[] msg = new byte[13];
            ProbeMagic.CopyTo(msg, 0);
            msg[4] = 1; // Ping
            BinaryPrimitives.WriteInt64LittleEndian(msg.AsSpan(5), Stopwatch.GetTimestamp());
            dc.send(msg, 0, msg.Length);
        }
        catch
        {
            // Ignore transient datachannel closure
        }
    }

    private bool TryHandleLatencyProbe(RTCDataChannel dc, byte[] data)
    {
        if (data.Length != 13 || !data.AsSpan(0, 4).SequenceEqual(ProbeMagic))
        {
            return false;
        }

        byte kind = data[4];
        long ticks = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(5));

        if (kind == 1)
        {
            // Viewer echoes back as Pong
            byte[] pong = new byte[13];
            ProbeMagic.CopyTo(pong, 0);
            pong[4] = 2;
            BinaryPrimitives.WriteInt64LittleEndian(pong.AsSpan(5), ticks);
            if (dc.IsOpened)
            {
                dc.send(pong, 0, pong.Length);
            }
            return true;
        }

        if (kind == 2)
        {
            double rttMs = Stopwatch.GetElapsedTime(ticks, Stopwatch.GetTimestamp()).TotalMilliseconds;
            if (rttMs >= 0 && rttMs < 10_000)
            {
                lock (_sync)
                {
                    _lastRttMs = _lastRttMs <= 0 ? rttMs : (_lastRttMs * 0.7) + (rttMs * 0.3);
                }
            }
            return true;
        }

        return false;
    }

    private static bool ContainsH264IdrOrSps(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i <= data.Length - 4; i++)
        {
            int startLen = 0;
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                startLen = 3;
            }
            else if (i <= data.Length - 5 && data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1)
            {
                startLen = 4;
            }

            if (startLen > 0)
            {
                int nalType = data[i + startLen] & 0x1F;
                if (nalType is 5 or 7)
                {
                    return true;
                }

                i += startLen;
            }
        }

        return false;
    }

    private RTCPeerConnection GetPeerOrThrow()
        => _peerConnection ?? throw new InvalidOperationException("InitializeAsync must be called before using WebRTC transport.");

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        RTCPeerConnection? pc;
        RTCDataChannel? controlDc;
        RTCDataChannel? mouseDc;
        RTCDataChannel? fileDc;

        lock (_sync)
        {
            pc = _peerConnection;
            controlDc = _controlChannel;
            mouseDc = _mouseChannel;
            fileDc = _fileChannel;
            _peerConnection = null;
            _controlChannel = null;
            _mouseChannel = null;
            _fileChannel = null;
            _pendingRemoteCandidates.Clear();
        }

        try { fileDc?.close(); } catch { /* ignore */ }
        try { mouseDc?.close(); } catch { /* ignore */ }
        try { controlDc?.close(); } catch { /* ignore */ }
        try { pc?.Close("Session disposed."); } catch { /* ignore */ }
        try { pc?.Dispose(); } catch { /* ignore */ }

        UpdateConnectionState(WebRtcConnectionState.Closed);
        return ValueTask.CompletedTask;
    }
}
