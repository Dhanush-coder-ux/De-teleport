using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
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
    private readonly Lock _videoQueueLock = new();
    private readonly Queue<RTCIceCandidateInit> _pendingRemoteCandidates = new();
    private readonly Queue<(EncodedVideoPacket Packet, long EnqueuedAt)> _pendingVideoQueue = new();
    private readonly Channel<bool> _videoQueueSignal = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private bool _senderAwaitingKeyFrame;
    private double _sendQueueWaitMs;
    private CancellationTokenSource? _sendLoopCts;
    private Task? _videoSendTask;

    private RTCPeerConnection? _peerConnection;
    private RTCDataChannel? _controlChannel;
    private RTCDataChannel? _mouseChannel;
    private static ReadOnlySpan<byte> CongestionNoticePrefix => [0xfe, 0x52, 0x58, 0x02];
    private long _accessUnitStartTicks;
    private int _accessUnitProgressPackets;
    private long _accessUnitProgressBytes;
    private long _shortSampleStartTicks;
    private long _shortSampleBytes;
    private int _shortSamplePackets;
    private int _shortSampleGaps;
    private long _lastCongestionNoticeSentTicks;
    private long _lastCongestionNoticeReceivedTicks;
    private uint _outgoingNoticeSequence;
    private uint _incomingNoticeSequence;
    private RTCDataChannel? _fileChannel;
    private WebRtcPeerRole _role;
    private bool _remoteDescriptionSet;
    private bool _disposed;

    private long _lastSentRtpTimestamp = -1;
    private long _lastSentCaptureTicks;
    private uint _previousSentOctets;
    private long _receivedRtpPayloadWindow;
    private long _observedVideoPacketsWindow;
    private long _videoGapsWindow;
    private long _lastStatsTimestampTicks = Stopwatch.GetTimestamp();
    private long _connectStartedTicks = Stopwatch.GetTimestamp();
    private double _connectionEstablishmentMs;
    private int _sentFramesWindow;
    private int _reconstructedFramesWindow;
    private long _packetsReceivedTotal;
    private long _framesDroppedTotal;
    private double _jitterMs;
    private long _lastPacketArrivalTicks;
    private uint _lastPacketRtpTimestamp;
    private uint _lastVideoSsrc;
    private bool _hasRtpJitter;
    private double _lastRttMs;
    private double _lastPacketLossPercent;
    private long _lastKeyFrameSignalTicks;
    private long _lastRtcpPliSentTicks;
    private long _lastRtcpNackSentTicks;
    private int _nackBurstCounter;
    private ushort _lastRecvVideoSeq;
    private bool _hasRecvVideoSeq;
    private ulong _recvVideoSeqMask;
    private uint? _currentVideoUnitTimestamp;
    private ushort _currentVideoUnitStartSeq;
    private EncodedVideoPacket? _reconstructedVideo;
    private uint? _damagedVideoTimestamp;
    private bool _receiverAwaitingIdr;
    private long _lastGapRecoveryTicks;
    private long _packetGaps;
    private long _rtcpNacksSent;
    private long _rtcpNacksReceived;
    private long _rtcpKeyFrameRequestsReceived;
    private long _lastReceptionReportTicks;
    private double _reportJitterMs;
    private double? _reportRttMs;
    private long _lastValidPongTicks;
    private long _outstandingPingTicks;
    private const int PacingThresholdKbps = 1000;
    private const int LargePacedFrameBytes = 80_000;
    private int _videoTargetKbps;
    private bool _largePacedFrameInFlight;
    private long _videoChainEpoch;
    private int _traceRecoveryIdr;
    private long _recoveryDrainDeadlineTicks;
    private uint? _explicitVideoRtpTimestamp;
    private long _nextVideoPacketTicks;
    private string _selectedCandidateType = "unknown";
    private string _selectedCandidatePairDetail = "unknown";
    private bool _isTurnRelayActive;
    private long _lastIceRestartTicks;

    public SIPSorceryWebRtcPeerTransport(ILogger<SIPSorceryWebRtcPeerTransport> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string EngineName => "SIPSorcery WebRTC (DTLS-SRTP / ICE / RTP)";
    public bool IsConnected => ConnectionState == WebRtcConnectionState.Connected;
    public WebRtcConnectionState ConnectionState { get; private set; } = WebRtcConnectionState.New;
    public WebRtcIceGatheringState IceGatheringState { get; private set; } = WebRtcIceGatheringState.New;
    public WebRtcIceConnectionState IceConnectionState { get; private set; } = WebRtcIceConnectionState.New;
    public void SetVideoTargetBitrate(int targetBitrateKbps) => Volatile.Write(ref _videoTargetKbps, targetBitrateKbps);

    public void ResetVideoPredictionChain(TimeSpan drainBeforeRecovery = default)
    {
        lock (_videoQueueLock)
        {
            Interlocked.Increment(ref _videoChainEpoch);
            Interlocked.Add(ref _framesDroppedTotal, _pendingVideoQueue.Count);
            _pendingVideoQueue.Clear();
            _senderAwaitingKeyFrame = true;
            Interlocked.Exchange(ref _recoveryDrainDeadlineTicks, drainBeforeRecovery > TimeSpan.Zero
                ? Stopwatch.GetTimestamp() + (long)(drainBeforeRecovery.TotalSeconds * Stopwatch.Frequency) : 0);
            Interlocked.Exchange(ref _traceRecoveryIdr, 1);
        }
    }

    public bool CanAcceptVideoFrame
    {
        get
        {
            int targetKbps = Volatile.Read(ref _videoTargetKbps);
            if (targetKbps is <= 0 or > PacingThresholdKbps)
            {
                return true;
            }

            lock (_videoQueueLock)
            {
                return !_largePacedFrameInFlight &&
                    (!_pendingVideoQueue.TryPeek(out var pending) || pending.Packet.Payload.Length < LargePacedFrameBytes);
            }
        }
    }

    public bool IsControlChannelOpen => _controlChannel is { IsOpened: true };
    public bool IsFileChannelOpen => _fileChannel is { IsOpened: true };
    public bool IsAudioNegotiated { get; private set; }

    public event EventHandler<IceCandidateInfo>? LocalIceCandidateGenerated;
    public event EventHandler<WebRtcConnectionState>? ConnectionStateChanged;
    public event EventHandler<EncodedVideoPacket>? VideoPacketReceived;
    public event EventHandler<EncodedAudioPacket>? AudioPacketReceived;
    public event EventHandler? KeyFrameRequested;
    public event EventHandler<VideoCongestionNotice>? UrgentVideoCongestion;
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
            X_ICEIncludeAllInterfaceAddresses = true,
            X_GatherTimeoutMs = 15_000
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
        pc.OnRtpPacketReceived += OnPeerRtpPacketReceived;
        pc.OnReceiveReport += OnPeerReceiveReport;
        pc.OnSendReport += OnPeerSendReport;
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
            _lastRttMs = 0;
            _lastPacketLossPercent = 0;
            _previousSentOctets = 0;
            _receivedRtpPayloadWindow = 0;
            _lastReceptionReportTicks = 0;
            _reportRttMs = null;
            _hasRecvVideoSeq = false;
            _recvVideoSeqMask = 0;
            _currentVideoUnitTimestamp = null;
            _nackBurstCounter = 0;
            _lastKeyFrameSignalTicks = 0;
            _lastRtcpPliSentTicks = 0;
            _lastRtcpNackSentTicks = 0;
            _explicitVideoRtpTimestamp = null;
            _nextVideoPacketTicks = 0;
            _selectedCandidateType = "unknown";
            _selectedCandidatePairDetail = "unknown";
            _isTurnRelayActive = false;
            IceGatheringState = WebRtcIceGatheringState.New;
            IceConnectionState = WebRtcIceConnectionState.New;
        }

        if (role == WebRtcPeerRole.HostSender)
        {
            _sendLoopCts = new CancellationTokenSource();
            _videoSendTask = Task.Run(() => RunVideoSendLoopAsync(_sendLoopCts.Token));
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

        // Copy payload cleanly before queuing so caller's pooled/native buffer isn't mutated while async paced send executes.
        var queued = new EncodedVideoPacket(
            packet.Payload.ToArray(),
            packet.TimestampRtp,
            packet.IsKeyFrame && ContainsH264Idr(packet.Payload.Span),
            packet.Codec,
            packet.CaptureTimestampTicks);

        bool requestRecovery = false;
        lock (_videoQueueLock)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            if (_pendingVideoQueue.Count >= 2)
            {
                // Discard the dependent chain together. Sending later P-frames would hide the loss from RTP.
                Interlocked.Add(ref _framesDroppedTotal, _pendingVideoQueue.Count);
                _pendingVideoQueue.Clear();
                _senderAwaitingKeyFrame = true;
                requestRecovery = !queued.IsKeyFrame;
            }

            if (_senderAwaitingKeyFrame && !queued.IsKeyFrame)
            {
                Interlocked.Increment(ref _framesDroppedTotal);
            }
            else
            {
                _senderAwaitingKeyFrame = false;
                _pendingVideoQueue.Enqueue((queued, Stopwatch.GetTimestamp()));
                _videoQueueSignal.Writer.TryWrite(true);
            }
        }

        if (requestRecovery)
        {
            KeyFrameRequested?.Invoke(this, EventArgs.Empty);
        }

        return ValueTask.CompletedTask;
    }

    private async Task RunVideoSendLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && !_disposed)
            {
                await _videoQueueSignal.Reader.ReadAsync(ct).ConfigureAwait(false);

                EncodedVideoPacket packet;
                long enqueuedAt;
                long frameEpoch;
                lock (_videoQueueLock)
                {
                    if (!_pendingVideoQueue.TryDequeue(out var item))
                    {
                        continue;
                    }

                    (packet, enqueuedAt) = item;
                    frameEpoch = Interlocked.Read(ref _videoChainEpoch);
                    if (_pendingVideoQueue.Count > 0)
                    {
                        _videoQueueSignal.Writer.TryWrite(true);
                    }
                }

                RTCPeerConnection? pc = _peerConnection;
                if (_disposed || pc is null || pc.IsClosed || pc.connectionState != RTCPeerConnectionState.connected)
                {
                    continue;
                }

                // The pinned sender applies this duration after the current access unit.
                // Preserve capture cadence across encoder replacement using the host's monotonic clock.
                long duration = _lastSentRtpTimestamp < 0 ? 3000 : packet.TimestampRtp - _lastSentRtpTimestamp;
                if (packet.CaptureTimestampTicks > _lastSentCaptureTicks && _lastSentCaptureTicks > 0)
                {
                    duration = (long)(Stopwatch.GetElapsedTime(_lastSentCaptureTicks, packet.CaptureTimestampTicks).TotalSeconds * 90_000);
                }
                _lastSentRtpTimestamp = packet.TimestampRtp;
                _lastSentCaptureTicks = packet.CaptureTimestampTicks;
                byte[] payload = System.Runtime.InteropServices.MemoryMarshal.TryGetArray(packet.Payload, out ArraySegment<byte> seg) &&
                                 seg.Array is not null &&
                                 seg.Offset == 0 &&
                                 seg.Count == seg.Array.Length
                    ? seg.Array
                    : packet.Payload.ToArray();
                double queueWaitMs = Stopwatch.GetElapsedTime(enqueuedAt).TotalMilliseconds;
                var rtcpSession = pc.VideoRtcpSession;
                uint previousPackets = rtcpSession?.PacketsSentCount ?? 0;
                if (packet.IsKeyFrame && Volatile.Read(ref _traceRecoveryIdr) == 1)
                {
                    _logger.LogInformation("Video recovery IDR ready to send: {Bytes} bytes, capture age {AgeMs:F0} ms",
                        payload.Length, packet.CaptureTimestampTicks > 0
                            ? Stopwatch.GetElapsedTime(packet.CaptureTimestampTicks).TotalMilliseconds : 0);
                }

                uint durationRtp = (uint)Math.Clamp(duration, 1, int.MaxValue);
                int targetKbps = Volatile.Read(ref _videoTargetKbps);
                bool pace = targetKbps > 0 && (targetKbps <= PacingThresholdKbps || payload.Length >= LargePacedFrameBytes);
                if (!pace && _explicitVideoRtpTimestamp is null)
                {
                    pc.SendVideo(durationRtp, payload);
                }
                else
                {
                    if (pc.VideoStream is not { } stream || pc.VideoLocalTrack is not { } track)
                    {
                        continue;
                    }

                    // A peer keeps one RTP clock across the transition into packet pacing.
                    uint timestamp = _explicitVideoRtpTimestamp is uint previous
                        ? unchecked(previous + durationRtp)
                        : track.Timestamp;
                    _explicitVideoRtpTimestamp = timestamp;
                    lock (_videoQueueLock)
                    {
                        _largePacedFrameInFlight = pace && payload.Length >= LargePacedFrameBytes;
                    }
                    try
                    {
                        if (pace && packet.IsKeyFrame)
                        {
                            long now = Stopwatch.GetTimestamp();
                            long deadline = Interlocked.Exchange(ref _recoveryDrainDeadlineTicks, 0);
                            if (deadline > now)
                            {
                                // The preceding high-rate frames can still be queued at the bottleneck.
                                await Task.Delay(Stopwatch.GetElapsedTime(now, deadline), ct).ConfigureAwait(false);
                            }
                        }
                        await SendH264AccessUnitAsync(stream, payload, timestamp, pace ? targetKbps : 0, frameEpoch, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (_videoQueueLock)
                        {
                            _largePacedFrameInFlight = false;
                        }
                    }
                }
                if (rtcpSession is null || rtcpSession.PacketsSentCount == previousPackets)
                {
                    Interlocked.Increment(ref _framesDroppedTotal);
                    continue;
                }

                if (packet.IsKeyFrame && Interlocked.Exchange(ref _traceRecoveryIdr, 0) == 1)
                {
                    _logger.LogInformation("Video recovery IDR sent: RTP {Timestamp}, {Bytes} bytes",
                        _explicitVideoRtpTimestamp, payload.Length);
                }

                lock (_sync)
                {
                    _sentFramesWindow++;
                    _sendQueueWaitMs = queueWaitMs;
                }

            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _logger.LogDebug(ex, "WebRTC paced video send loop terminated.");
            }
        }
    }

    private async Task SendH264AccessUnitAsync(
        VideoStream stream, byte[] accessUnit, uint timestamp, int targetKbps, long frameEpoch, CancellationToken ct)
    {
        const int maxPayload = 1200;
        int payloadType = stream.GetSendingFormat().ID;
        int wireRateKbps = targetKbps <= 0
            ? 0
            : targetKbps <= PacingThresholdKbps
                ? Math.Max(660, Math.Min(680, targetKbps * 13 / 10))
                : Math.Max(2200, targetKbps * 14 / 10);
        if (wireRateKbps == 0)
        {
            _nextVideoPacketTicks = 0;
        }

        foreach (H264Packetiser.H264Nal nal in H264Packetiser.ParseNals(accessUnit))
        {
            if (nal.NAL.Length <= maxPayload)
            {
                await SendAsync(nal.NAL, nal.IsLast).ConfigureAwait(false);
                continue;
            }

            const int fragmentBytes = maxPayload - H264Packetiser.H264_RTP_HEADER_LENGTH;
            for (int offset = 1; offset < nal.NAL.Length; offset += fragmentBytes)
            {
                int length = Math.Min(fragmentBytes, nal.NAL.Length - offset);
                bool last = offset + length == nal.NAL.Length;
                byte[] header = H264Packetiser.GetH264RtpHeader(nal.NAL[0], offset == 1, last);
                byte[] fragment = new byte[header.Length + length];
                header.CopyTo(fragment, 0);
                Buffer.BlockCopy(nal.NAL, offset, fragment, header.Length, length);
                await SendAsync(fragment, nal.IsLast && last).ConfigureAwait(false);
            }
        }

        async ValueTask SendAsync(byte[] rtpPayload, bool marker)
        {
            ct.ThrowIfCancellationRequested();
            if (wireRateKbps > 0)
            {
                long now = Stopwatch.GetTimestamp();
                // Allow a small burst while accounting for IP, UDP, RTP and SRTP overhead.
                long burstTicks = 4200L * 8 * Stopwatch.Frequency / (wireRateKbps * 1000L);
                long due = _nextVideoPacketTicks - burstTicks;
                if (due > now)
                {
                    TimeSpan wait = Stopwatch.GetElapsedTime(now, due);
                    if (wait.TotalMilliseconds <= 3.0)
                    {
                        // Smooth high-bitrate (>=2.5 Mbps) microbursts without 15.6ms Task.Delay quantization or CPU spin
                        while (Stopwatch.GetTimestamp() < due)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (Interlocked.Read(ref _videoChainEpoch) != frameEpoch)
                            {
                                return;
                            }
                            Thread.Yield();
                        }
                    }
                    else
                    {
                        TimeSpan delay = wait.TotalMilliseconds > 15.0 ? wait - TimeSpan.FromMilliseconds(2) : wait;
                        await Task.Delay(delay, ct).ConfigureAwait(false);
                    }
                }
                if (Interlocked.Read(ref _videoChainEpoch) != frameEpoch)
                {
                    return;
                }
                long bytesOnWire = rtpPayload.Length + 60;
                _nextVideoPacketTicks = Math.Max(now, _nextVideoPacketTicks)
                    + bytesOnWire * 8 * Stopwatch.Frequency / (wireRateKbps * 1000L);
            }

            stream.SetRtpHeaderExtensionValue(TransportWideCCExtension.RTP_HEADER_EXTENSION_URI, null!);
            stream.SendRtpRaw(rtpPayload, timestamp, marker ? 1 : 0, payloadType);
        }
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

        if (_controlChannel is { IsOpened: true })
        {
            SendLatencyProbePing();
        }

        long nowTicks = Stopwatch.GetTimestamp();
        double elapsedSeconds;
        long bytesWindow;
        long receivedRtpPayloadWindow;
        double? recentVideoGapPercent;
        int sentFrames;
        int reconstructedFrames;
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
        bool hasVideoReceptionReport;
        double? reportJitterMs;
        double? reportRttMs;
        bool hasRtpJitter;
        double sendQueueWaitMs;
        int sendQueueDepth;
        lock (_videoQueueLock)
        {
            sendQueueDepth = _pendingVideoQueue.Count;
        }

        lock (_sync)
        {
            elapsedSeconds = Math.Max(0.1, Stopwatch.GetElapsedTime(_lastStatsTimestampTicks, nowTicks).TotalSeconds);
            uint sentOctets = _peerConnection?.VideoRtcpSession?.OctetsSentCount ?? 0;
            bytesWindow = _role == WebRtcPeerRole.HostSender
                ? unchecked(sentOctets - _previousSentOctets)
                : _receivedRtpPayloadWindow;
            _previousSentOctets = sentOctets;
            receivedRtpPayloadWindow = _receivedRtpPayloadWindow;
            recentVideoGapPercent = _observedVideoPacketsWindow >= 12
                ? 100.0 * _videoGapsWindow / (_observedVideoPacketsWindow + _videoGapsWindow)
                : null;
            _receivedRtpPayloadWindow = 0;
            _videoGapsWindow = 0;
            _observedVideoPacketsWindow = 0;
            sentFrames = _sentFramesWindow;
            reconstructedFrames = _reconstructedFramesWindow;
            packetsSent = _peerConnection?.VideoRtcpSession?.PacketsSentCount ?? 0;
            packetsReceived = _packetsReceivedTotal;
            framesDropped = Interlocked.Read(ref _framesDroppedTotal);
            hasVideoReceptionReport = _lastReceptionReportTicks != 0 &&
                Stopwatch.GetElapsedTime(_lastReceptionReportTicks, nowTicks).TotalSeconds <= 15;
            reportJitterMs = hasVideoReceptionReport ? _reportJitterMs : null;
            reportRttMs = hasVideoReceptionReport ? _reportRttMs : null;
            hasRtpJitter = _hasRtpJitter && Stopwatch.GetElapsedTime(_lastPacketArrivalTicks, nowTicks).TotalSeconds <= 5;
            jitterMs = hasRtpJitter ? _jitterMs : 0;
            sendQueueWaitMs = sentFrames > 0 ? _sendQueueWaitMs : 0;
            _sentFramesWindow = 0;
            _reconstructedFramesWindow = 0;
            _lastStatsTimestampTicks = nowTicks;

            rttMs = _lastValidPongTicks != 0 && Stopwatch.GetElapsedTime(_lastValidPongTicks, nowTicks).TotalSeconds <= 5
                ? _lastRttMs : 0;
            lossPct = hasVideoReceptionReport ? _lastPacketLossPercent : 0;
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
        double recvFps = reconstructedFrames / elapsedSeconds;
        double sendFps = sentFrames / elapsedSeconds;

        return Task.FromResult(new WebRtcPeerStatistics(
            RoundTripTimeMs: rttMs,
            PacketLossPercent: lossPct,
            VideoBitrateKbps: bitrateKbps,
            DecodedFps: double.NaN, // Decoding is measured downstream in the session coordinator.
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
            IsTurnRelayActive: isTurnRelay,
            HasVideoReceptionReport: hasVideoReceptionReport,
            HasRtpJitter: hasRtpJitter,
            SendQueueDepth: sendQueueDepth,
            SendQueueWaitMs: sendQueueWaitMs,
            PacketGaps: Interlocked.Read(ref _packetGaps),
            RtcpNacksSent: Interlocked.Read(ref _rtcpNacksSent),
            RtcpNacksReceived: Interlocked.Read(ref _rtcpNacksReceived),
            RtcpKeyFrameRequestsReceived: Interlocked.Read(ref _rtcpKeyFrameRequestsReceived),
            ReceivedRtpKbps: (int)Math.Round(receivedRtpPayloadWindow * 8.0 / (elapsedSeconds * 1000.0)),
            RecentVideoGapPercent: recentVideoGapPercent,
            RtcpJitterMs: reportJitterMs,
            RtcpRoundTripTimeMs: reportRttMs));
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

        if (mapped == WebRtcConnectionState.Disconnected && !_disposed && _peerConnection is { IsClosed: false } pc)
        {
            ScheduleIceRestartIfDisconnected(pc);
        }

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

    private void ScheduleIceRestartIfDisconnected(RTCPeerConnection pc)
    {
        long now = Stopwatch.GetTimestamp();
        long prev = Interlocked.Read(ref _lastIceRestartTicks);
        if (prev != 0 && Stopwatch.GetElapsedTime(prev, now).TotalSeconds < 6.0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastIceRestartTicks, now, prev) != prev)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false);
                if (_disposed || pc.IsClosed || ConnectionState != WebRtcConnectionState.Disconnected)
                {
                    return;
                }

                _logger.LogInformation("Attempting ICE restart after transient WebRTC disconnect (Role={Role})", _role);
                pc.restartIce();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "ICE restart attempt ignored (Role={Role}).", _role);
            }
        });
    }

    private void OnPeerVideoFrameReceived(IPEndPoint remoteEndPoint, uint timestamp, byte[] frame, VideoFormat format)
    {
        if (_disposed || frame is null || frame.Length == 0)
        {
            return;
        }

        // The pinned SIPSorcery video callback precedes the RTP callback for the
        // completing packet. Check its sequence before delivery to the decoder.
        lock (_sync)
        {
            _reconstructedFramesWindow++;
            _reconstructedVideo = new EncodedVideoPacket(
                frame, timestamp, ContainsH264Idr(frame), VideoCodecKind.H264,
                ReceivedTimestampTicks: Stopwatch.GetTimestamp());
        }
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

    private void OnPeerRtpPacketReceived(IPEndPoint remoteEndPoint, SDPMediaTypesEnum mediaType, RTPPacket rtpPacket)
    {
        if (_disposed || mediaType != SDPMediaTypesEnum.video || _role != WebRtcPeerRole.ViewerReceiver || rtpPacket?.Header is null)
        {
            return;
        }

        ushort seq = rtpPacket.Header.SequenceNumber;
        ushort missingSeq = 0;
        ushort missingBlp = 0;
        bool shouldSendNack = false;
        bool shouldRequestRecovery = false;
        EncodedVideoPacket? ready = null;
        VideoCongestionNotice? congestion = null;

        lock (_sync)
        {
            _packetsReceivedTotal++;
            long arrival = Stopwatch.GetTimestamp();
            long priorArrivalTicks = _lastPacketArrivalTicks;
            uint? priorTimestamp = priorArrivalTicks == 0 ? null : _lastPacketRtpTimestamp;
            uint ssrc = rtpPacket.Header.SyncSource;
            if (_lastPacketArrivalTicks != 0 && ssrc == _lastVideoSsrc)
            {
                double arrivalMs = Stopwatch.GetElapsedTime(_lastPacketArrivalTicks, arrival).TotalMilliseconds;
                int timestampDelta = unchecked((int)(rtpPacket.Header.Timestamp - _lastPacketRtpTimestamp));
                double senderIntervalMs = timestampDelta / 90.0;
                // Screen capture can go quiet for seconds. The first packet after a pause,
                // and the packet that carries the corresponding RTP clock advance, are
                // boundaries between bursts rather than useful jitter samples.
                if (senderIntervalMs > 0 && (arrivalMs >= 250 || senderIntervalMs >= 250))
                {
                    _jitterMs = 0;
                    _hasRtpJitter = false;
                }
                else if (senderIntervalMs >= 0)
                {
                    _jitterMs += (Math.Abs(arrivalMs - senderIntervalMs) - _jitterMs) / 16.0;
                    _hasRtpJitter = true;
                }
            }
            else
            {
                _jitterMs = 0;
                _hasRtpJitter = false;
                _hasRecvVideoSeq = false;
                _recvVideoSeqMask = 0;
                _currentVideoUnitTimestamp = null;
                _damagedVideoTimestamp = null;
                _receiverAwaitingIdr = true;
            }
            _lastPacketArrivalTicks = arrival;
            _lastPacketRtpTimestamp = rtpPacket.Header.Timestamp;
            _lastVideoSsrc = ssrc;

            EncodedVideoPacket? frame = _reconstructedVideo;
            _reconstructedVideo = null;
            ushort delta = _hasRecvVideoSeq ? unchecked((ushort)(seq - _lastRecvVideoSeq)) : (ushort)1;
            ushort behind = _hasRecvVideoSeq ? unchecked((ushort)(_lastRecvVideoSeq - seq)) : (ushort)0;
            bool reorderedRecent = _hasRecvVideoSeq && delta > 30000 && behind is >= 1 and < 64;
            if (delta == 0 || (delta > 30000 && !reorderedRecent))
            {
                // Duplicate or very stale packet.
                return;
            }

            if (_currentVideoUnitTimestamp != rtpPacket.Header.Timestamp)
            {
                _currentVideoUnitTimestamp = rtpPacket.Header.Timestamp;
                _currentVideoUnitStartSeq = seq;
            }
            else if (reorderedRecent && unchecked((short)(seq - _currentVideoUnitStartSeq)) < 0)
            {
                _currentVideoUnitStartSeq = seq;
            }

            uint payloadBytes = rtpPacket.GetPayloadLength();
            _observedVideoPacketsWindow++;
            _receivedRtpPayloadWindow += payloadBytes;

            if (reorderedRecent)
            {
                // Late/reordered packet inside the 64-packet sliding window: mark received and avoid IDR lockout
                _recvVideoSeqMask |= 1UL << behind;
                if (frame is not null && frame.TimestampRtp == rtpPacket.Header.Timestamp &&
                    !HasMissingSequenceRange(_currentVideoUnitStartSeq, _lastRecvVideoSeq, _recvVideoSeqMask))
                {
                    if (frame.IsKeyFrame || !_receiverAwaitingIdr)
                    {
                        ready = frame;
                        _receiverAwaitingIdr = false;
                        _damagedVideoTimestamp = null;
                    }
                }
            }
            else
            {
                _hasRecvVideoSeq = true;
                congestion = ObserveSlowAccessUnit(arrival, payloadBytes,
                    priorTimestamp == rtpPacket.Header.Timestamp && delta == 1, priorArrivalTicks)
                    ?? ObserveShortVideoSample(arrival, payloadBytes, delta - 1);

                if (delta > 1)
                {
                    int gap = delta - 1;
                    _recvVideoSeqMask = delta >= 64 ? 1UL : ((_recvVideoSeqMask << delta) | 1UL);
                    bool majorLoss = gap >= 16 || (frame is not null && HasMissingSequenceRange(_currentVideoUnitStartSeq, seq, _recvVideoSeqMask));
                    if (majorLoss || frame is null)
                    {
                        Interlocked.Add(ref _packetGaps, gap);
                        _videoGapsWindow += gap;
                        if (priorTimestamp == rtpPacket.Header.Timestamp || !StartsH264AccessUnit(rtpPacket))
                        {
                            _damagedVideoTimestamp = rtpPacket.Header.Timestamp;
                        }
                        if (gap >= 3 || _damagedVideoTimestamp == rtpPacket.Header.Timestamp)
                        {
                            _receiverAwaitingIdr = true;
                        }
                    }

                    if (delta < 512 && (_lastRtcpNackSentTicks == 0 ||
                        Stopwatch.GetElapsedTime(_lastRtcpNackSentTicks, arrival).TotalMilliseconds >= 60))
                    {
                        missingSeq = unchecked((ushort)(_lastRecvVideoSeq + 1));
                        missingBlp = (ushort)((1 << Math.Min(16, gap - 1)) - 1);
                        _lastRtcpNackSentTicks = arrival;
                        shouldSendNack = true;
                    }
                }
                else
                {
                    _recvVideoSeqMask = (_recvVideoSeqMask << 1) | 1UL;
                }

                _lastRecvVideoSeq = seq;
                if (frame is not null && frame.TimestampRtp == rtpPacket.Header.Timestamp)
                {
                    bool windowClean = !HasMissingSequenceRange(_currentVideoUnitStartSeq, seq, _recvVideoSeqMask);
                    bool damaged = _damagedVideoTimestamp == rtpPacket.Header.Timestamp && !windowClean;
                    if (!damaged && (frame.IsKeyFrame || !_receiverAwaitingIdr))
                    {
                        if (_receiverAwaitingIdr)
                        {
                            _logger.LogInformation("Video recovery IDR admitted: RTP {Timestamp}, {Bytes} bytes",
                                frame.TimestampRtp, frame.Payload.Length);
                        }
                        ready = frame;
                        _receiverAwaitingIdr = false;
                        _damagedVideoTimestamp = null;
                    }
                    else
                    {
                        if (frame.IsKeyFrame)
                        {
                            _logger.LogInformation("Video recovery IDR discarded after a packet gap: RTP {Timestamp}", frame.TimestampRtp);
                        }
                        Interlocked.Increment(ref _framesDroppedTotal);
                    }
                }
            }

            if (_receiverAwaitingIdr && (_lastGapRecoveryTicks == 0 ||
                Stopwatch.GetElapsedTime(_lastGapRecoveryTicks, arrival).TotalMilliseconds >= 180))
            {
                _lastGapRecoveryTicks = arrival;
                shouldRequestRecovery = true;
            }
        }

        if (congestion is not null)
        {
            SendCongestionNotice(congestion);
        }
        if (ready is not null)
        {
            VideoPacketReceived?.Invoke(this, ready);
        }
        if (shouldRequestRecovery)
        {
            RequestKeyFrameOverRtcp();
        }

        if (shouldSendNack && _peerConnection is { IsClosed: false } pc)
        {
            try
            {
                uint localSsrc = pc.VideoLocalTrack?.Ssrc ?? 0;
                uint remoteSsrc = rtpPacket.Header.SyncSource;
                if (remoteSsrc != 0)
                {
                    pc.SendRtcpFeedback(
                        SDPMediaTypesEnum.video,
                        new RTCPFeedback(localSsrc, remoteSsrc, RTCPFeedbackTypesEnum.NACK, missingSeq, missingBlp));
                    Interlocked.Increment(ref _rtcpNacksSent);
                }
            }
            catch
            {
                // Best-effort RTCP NACK
            }
        }
    }

    private static bool StartsH264AccessUnit(RTPPacket packet)
    {
        byte[] payload = packet.GetPayloadBytes();
        if (payload.Length == 0)
        {
            return false;
        }

        int nalType = payload[0] & 0x1f;
        if (nalType is 7 or 9) // SPS or access-unit delimiter.
        {
            return true;
        }

        // The first aggregated NAL starts after the STAP-A header and its 16-bit size.
        return nalType == 24 && payload.Length >= 4 &&
            BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(1, 2)) is var length &&
            length > 0 && length <= payload.Length - 3 &&
            (payload[3] & 0x1f) is 7 or 9;
    }

    // Packets from one access unit normally arrive as a burst at the unrestricted
    // sender rate. Sustained slow progress can expose a bottleneck before the first gap.
    private VideoCongestionNotice? ObserveSlowAccessUnit(long now, uint bytes, bool sameUnit, long priorArrival)
    {
        if (!sameUnit)
        {
            _accessUnitStartTicks = now;
            _accessUnitProgressPackets = 0;
            _accessUnitProgressBytes = 0;
            return null;
        }

        _accessUnitProgressBytes += bytes;
        double interval = Stopwatch.GetElapsedTime(priorArrival, now).TotalMilliseconds;
        if (interval is >= 4 and <= 32)
        {
            _accessUnitProgressPackets++;
        }

        double elapsed = Stopwatch.GetElapsedTime(_accessUnitStartTicks, now).TotalMilliseconds;
        if (elapsed < 24 || _accessUnitProgressPackets < 2 || _accessUnitProgressBytes < 2200 ||
            !CanSendCongestionNotice(now))
        {
            return null;
        }

        int received = (int)(_accessUnitProgressBytes * 8 / elapsed);
        if (received is < 200 or > 880)
        {
            return null;
        }

        _lastCongestionNoticeSentTicks = now;
        return new VideoCongestionNotice(received, 0);
    }

    private static bool HasMissingSequenceRange(ushort startSeq, ushort highestSeq, ulong recvMask)
    {
        int span = unchecked((ushort)(highestSeq - startSeq));
        if (span <= 0)
        {
            return false;
        }
        int check = Math.Min(span, 63);
        for (int i = 0; i <= check; i++)
        {
            if ((recvMask & (1UL << i)) == 0)
            {
                return true;
            }
        }
        return false;
    }

    private bool CanSendCongestionNotice(long now) =>
        _lastCongestionNoticeSentTicks == 0 ||
        Stopwatch.GetElapsedTime(_lastCongestionNoticeSentTicks, now).TotalMilliseconds >= 350;

    // Called with _sync held. Fixed windows keep a pre-congestion burst from
    // dominating the delivery estimate for the following second.
    private VideoCongestionNotice? ObserveShortVideoSample(long now, uint bytes, int gaps)
    {
        if (_shortSampleStartTicks == 0 || (_shortSampleGaps == 0 && gaps > 0))
        {
            _shortSampleStartTicks = now;
            _shortSampleBytes = 0;
            _shortSamplePackets = 0;
        }

        _shortSampleBytes += bytes;
        _shortSamplePackets++;
        _shortSampleGaps += gaps;
        double elapsedMs = Stopwatch.GetElapsedTime(_shortSampleStartTicks, now).TotalMilliseconds;
        int gapPercent = (int)(100L * _shortSampleGaps / (_shortSamplePackets + (long)_shortSampleGaps));
        bool severeBurst = elapsedMs >= 32 && _shortSamplePackets >= 4 && _shortSampleGaps >= 12 && gapPercent >= 50;
        if (elapsedMs < 200 && !severeBurst)
        {
            return null;
        }

        int deliveredKbps = (int)(_shortSampleBytes * 8 / elapsedMs);
        bool shouldNotify = (severeBurst || (_shortSamplePackets >= 12 && _shortSampleGaps >= 8 && gapPercent >= 25)) &&
            deliveredKbps >= 120 && elapsedMs <= 450 &&
            CanSendCongestionNotice(now);
        _shortSampleStartTicks = now;
        _shortSampleBytes = 0;
        _shortSamplePackets = 0;
        _shortSampleGaps = 0;

        if (!shouldNotify)
        {
            return null;
        }

        _lastCongestionNoticeSentTicks = now;
        return new VideoCongestionNotice(deliveredKbps, gapPercent);
    }

    private void SendCongestionNotice(VideoCongestionNotice notice)
    {
        if (_mouseChannel is not { IsOpened: true } channel)
        {
            return;
        }

        byte[] message = new byte[13];
        CongestionNoticePrefix.CopyTo(message);
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(8), notice.ReceivedRtpKbps);
        message[12] = (byte)notice.GapPercent;
        try
        {
            lock (_dcSendLock)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(4), ++_outgoingNoticeSequence);
                channel.send(message, 0, message.Length);
            }
            _logger.LogInformation("Urgent receiver notice sent: gaps {Gaps}%, delivered {Bitrate} kbps",
                notice.GapPercent, notice.ReceivedRtpKbps);
        }
        catch
        {
            // The next short sample or ordinary receiver telemetry can still drive fallback.
        }
    }

    private bool TryHandleCongestionNotice(byte[] message)
    {
        if (message.Length != 13 || !message.AsSpan(0, 4).SequenceEqual(CongestionNoticePrefix))
        {
            return false;
        }

        if (_role == WebRtcPeerRole.HostSender && IsConnected)
        {
            uint sequence = BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(4));
            int receivedKbps = BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(8));
            int gapPercent = message[12];
            long now = Stopwatch.GetTimestamp();
            bool accepted = false;
            lock (_sync)
            {
                if (unchecked((int)(sequence - _incomingNoticeSequence)) > 0 &&
                    receivedKbps is >= 120 and <= 50_000 &&
                    (gapPercent is >= 25 and <= 100 ||
                        (gapPercent == 0 && receivedKbps is >= 200 and <= 880 &&
                         Volatile.Read(ref _videoTargetKbps) > PacingThresholdKbps)) &&
                    (_lastCongestionNoticeReceivedTicks == 0 ||
                     Stopwatch.GetElapsedTime(_lastCongestionNoticeReceivedTicks, now).TotalMilliseconds >= 250))
                {
                    _incomingNoticeSequence = sequence;
                    _lastCongestionNoticeReceivedTicks = now;
                    accepted = true;
                }
            }

            if (accepted)
            {
                _logger.LogInformation("Urgent receiver notice arrived: gaps {Gaps}%, delivered {Bitrate} kbps",
                    gapPercent, receivedKbps);
                UrgentVideoCongestion?.Invoke(this, new VideoCongestionNotice(receivedKbps, gapPercent));
            }
        }

        return true;
    }

    public void RequestKeyFrameOverRtcp()
    {
        if (_disposed || _peerConnection is not { IsClosed: false } pc || pc.connectionState != RTCPeerConnectionState.connected)
        {
            return;
        }

        long nowTicks = Stopwatch.GetTimestamp();
        long prev = Interlocked.Read(ref _lastRtcpPliSentTicks);
        if (prev != 0 && Stopwatch.GetElapsedTime(prev, nowTicks).TotalMilliseconds < 250)
        {
            return;
        }
        if (Interlocked.CompareExchange(ref _lastRtcpPliSentTicks, nowTicks, prev) != prev)
        {
            return;
        }

        try
        {
            uint localSsrc = pc.VideoLocalTrack?.Ssrc ?? 0;
            uint remoteSsrc = pc.VideoRemoteTrack?.Ssrc ?? 0;
            pc.SendRtcpFeedback(
                SDPMediaTypesEnum.video,
                new RTCPFeedback(localSsrc, remoteSsrc, PSFBFeedbackTypesEnum.PLI));
        }
        catch
        {
            // Best-effort RTCP PLI
        }
    }

    private void OnPeerReceiveReport(IPEndPoint remoteEndPoint, SDPMediaTypesEnum mediaType, RTCPCompoundPacket report)
    {
        if (mediaType != SDPMediaTypesEnum.video || report is null)
        {
            return;
        }

        if (_role == WebRtcPeerRole.HostSender && _peerConnection?.VideoLocalTrack is { } track)
        {
            RecordVideoReceptionReport(report, track.Ssrc);
        }

        if (report.Feedback is { Header: not null } fb)
        {
            long nowTicks = Stopwatch.GetTimestamp();
            bool shouldTriggerKeyFrame = false;

            if (fb.Header.PacketType == RTCPReportTypesEnum.PSFB &&
                (fb.Header.PayloadFeedbackMessageType == PSFBFeedbackTypesEnum.PLI ||
                 fb.Header.PayloadFeedbackMessageType == PSFBFeedbackTypesEnum.FIR))
            {
                Interlocked.Increment(ref _rtcpKeyFrameRequestsReceived);
                // Payload-specific feedback (PLI/FIR): honor with 400ms cooldown
                long prev = Interlocked.Read(ref _lastKeyFrameSignalTicks);
                if (prev == 0 || Stopwatch.GetElapsedTime(prev, nowTicks).TotalMilliseconds >= 400)
                {
                    Interlocked.Exchange(ref _lastKeyFrameSignalTicks, nowTicks);
                    _nackBurstCounter = 0;
                    shouldTriggerKeyFrame = true;
                }
            }
            else if (fb.Header.PacketType == RTCPReportTypesEnum.RTPFB &&
                     fb.Header.FeedbackMessageType == RTCPFeedbackTypesEnum.NACK)
            {
                Interlocked.Increment(ref _rtcpNacksReceived);
                // Transport NACK: never trigger an IDR storm on a single dropped packet;
                // only request recovery IDR if sustained NACK bursts accumulate over >= 900ms.
                int burst = Interlocked.Increment(ref _nackBurstCounter);
                long prev = Interlocked.Read(ref _lastKeyFrameSignalTicks);
                if (burst >= 4 && (prev == 0 || Stopwatch.GetElapsedTime(prev, nowTicks).TotalMilliseconds >= 900))
                {
                    Interlocked.Exchange(ref _lastKeyFrameSignalTicks, nowTicks);
                    Interlocked.Exchange(ref _nackBurstCounter, 0);
                    shouldTriggerKeyFrame = true;
                }
            }

            if (shouldTriggerKeyFrame)
            {
                KeyFrameRequested?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void OnPeerSendReport(SDPMediaTypesEnum mediaType, RTCPCompoundPacket report)
    {
        if (mediaType == SDPMediaTypesEnum.video && _role == WebRtcPeerRole.ViewerReceiver &&
            _peerConnection?.VideoRemoteTrack is { } track)
        {
            RecordVideoReceptionReport(report, track.Ssrc);
        }
    }

    private void RecordVideoReceptionReport(RTCPCompoundPacket report, uint videoSsrc)
    {
        var samples = report.ReceiverReport?.ReceptionReports ?? report.SenderReport?.ReceptionReports;
        var sample = samples?.FirstOrDefault(item => item.SSRC == videoSsrc);
        if (sample is null)
        {
            return;
        }

        lock (_sync)
        {
            // The H.264 RTP clock runs at 90 kHz. LSR and DLSR use units of 1/65536 second.
            _reportJitterMs = sample.Jitter / 90.0;
            _reportRttMs = null;
            if (_role == WebRtcPeerRole.HostSender && sample.LastSenderReportTimestamp != 0)
            {
                uint arrival = unchecked((uint)(RTCPSession.DateTimeToNtpTimestamp(DateTime.UtcNow) >> 16));
                int elapsed = unchecked((int)(arrival - sample.LastSenderReportTimestamp - sample.DelaySinceLastSenderReport));
                if (elapsed >= 0)
                {
                    _reportRttMs = elapsed * (1000.0 / 65536);
                }
            }
            _lastPacketLossPercent = sample.FractionLost * (100.0 / 256);
            _lastReceptionReportTicks = Stopwatch.GetTimestamp();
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

            if ((isMouseChannel && TryHandleCongestionNotice(data)) ||
                (!isMouseChannel && !isFileChannel && TryHandleLatencyProbe(dc, data)))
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
            long now = Stopwatch.GetTimestamp();
            long outstanding = Interlocked.Read(ref _outstandingPingTicks);
            if (outstanding != 0 && Stopwatch.GetElapsedTime(outstanding, now).TotalSeconds < 4)
            {
                return;
            }

            Interlocked.Exchange(ref _outstandingPingTicks, now);
            BinaryPrimitives.WriteInt64LittleEndian(msg.AsSpan(5), now);
            lock (_dcSendLock)
            {
                dc.send(msg, 0, msg.Length);
            }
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
                lock (_dcSendLock)
                {
                    dc.send(pong, 0, pong.Length);
                }
            }
            return true;
        }

        if (kind == 2)
        {
            if (ticks <= 0 || Interlocked.CompareExchange(ref _outstandingPingTicks, 0, ticks) != ticks)
            {
                return true;
            }

            long now = Stopwatch.GetTimestamp();
            double rttMs = Stopwatch.GetElapsedTime(ticks, now).TotalMilliseconds;
            if (rttMs >= 0 && rttMs < 10_000)
            {
                lock (_sync)
                {
                    bool fresh = _lastValidPongTicks != 0 && Stopwatch.GetElapsedTime(_lastValidPongTicks, now).TotalSeconds <= 5;
                    _lastRttMs = fresh ? (_lastRttMs * 0.7) + (rttMs * 0.3) : rttMs;
                    _lastValidPongTicks = now;
                }
            }
            return true;
        }

        return false;
    }

    private static bool ContainsH264Idr(ReadOnlySpan<byte> data)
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
                if (nalType == 5)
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
        try { _sendLoopCts?.Cancel(); } catch { /* ignore */ }
        lock (_videoQueueLock)
        {
            _pendingVideoQueue.Clear();
        }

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
        try { _sendLoopCts?.Dispose(); } catch { /* ignore */ }

        UpdateConnectionState(WebRtcConnectionState.Closed);
        return ValueTask.CompletedTask;
    }
}
