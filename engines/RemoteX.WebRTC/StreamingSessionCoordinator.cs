using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Engines;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using RemoteX.Input.Protocol;
using RemoteX.Input.Windows;
using RemoteX.Transfer.Audio;
using RemoteX.Transfer.Clipboard;
using RemoteX.Transfer.Files;
using RemoteX.WebRTC.Signaling;

namespace RemoteX.WebRTC;

/// <summary>
/// Orchestrates real-time WebRTC H.264 video streaming and authorized remote keyboard/mouse control:
/// - Host: Capture (GPU D3D11 or CPU BGRA fallback) -> H.264 Encoder -> WebRTC DTLS-SRTP -> ABR,
///   plus permission-gated WebRTC DataChannel input receiver -> SendInput adapter.
/// - Viewer: WebRTC DTLS-SRTP -> H.264 Decoder -> Bounded Frame Delivery -> UI Renderer,
///   plus DataChannel remote-input sender once host explicitly grants control.
/// </summary>
public sealed class StreamingSessionCoordinator : IAsyncDisposable
{
    private readonly IScreenCaptureService _captureService;
    private readonly IMonitorProvider _monitorProvider;
    private readonly IVideoCodecFactory _codecFactory;
    private readonly IWebRtcPeerTransport _peerTransport;
    private readonly IInputInjector _inputInjector;
    private readonly ClipboardSyncCoordinator _clipboardCoordinator;
    private readonly FileTransferManager _fileTransferManager;
    private readonly RemoteAudioCoordinator _audioCoordinator;
    private readonly ILogger<StreamingSessionCoordinator> _logger;

    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private readonly Channel<VideoCongestionNotice> _urgentVideoNotices = Channel.CreateBounded<VideoCongestionNotice>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private Task? _urgentVideoLoopTask;
    private readonly SemaphoreSlim _encoderLock = new(1, 1);
    private Task<IVideoEncoder?>? _recoveryEncoder;
    private readonly TaskCompletionSource _peerConnectedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private IScreenCaptureSession? _captureSession;
    private IVideoEncoder? _encoder;
    private IVideoDecoder? _decoder;
    private AdaptiveBitrateController? _abr;
    private ISignalingChannel? _signaling;
    private EventHandler<IceCandidateInfo>? _signalingCandidateHandler;
    private EventHandler<string>? _signalingAnswerHandler;
    private EventHandler<string>? _signalingOfferHandler;
    private RemoteInputSessionValidator? _inputValidator;

    private Channel<ICapturedFrame>? _encodeQueue;
    private Channel<GpuFrameWorkItem>? _gpuEncodeQueue;
    private Channel<EncodedVideoPacket>? _decodeQueue;
    private Channel<RemoteMouseMoveEvent>? _hostMouseQueue;
    private Channel<RemoteInputEnvelope>? _hostDiscreteInputQueue;
    private Channel<ReadOnlyMemory<byte>>? _clipboardInboundQueue;
    private Channel<ReadOnlyMemory<byte>>? _fileTransferInboundQueue;
    private Channel<ReadOnlyMemory<byte>>? _audioInboundQueue;

    private Task? _pipelineTask;
    private Task? _gpuPipelineTask;
    private Task? _telemetryTask;
    private Task? _hostMouseLoopTask;
    private Task? _hostDiscreteLoopTask;
    private Task? _clipboardLoopTask;
    private Task? _fileTransferLoopTask;
    private Task? _audioLoopTask;

    private Guid _sessionId;
    private MonitorDescriptor? _currentTargetMonitor;
    private IReadOnlyList<MonitorDescriptor> _hostMonitors = Array.Empty<MonitorDescriptor>();
    private IReadOnlyList<MonitorDescriptor> _remoteMonitors = Array.Empty<MonitorDescriptor>();
    private string _activeRemoteMonitorId = string.Empty;
    private PreferredResolution _preferredResolution = PreferredResolution.Hd720p;
    private PreferredResolution _activeAbrResolution = PreferredResolution.Hd720p;
    private int _preferredFps = 30;
    private int _activeTargetFps = 30;
    private VideoQualityPreset _qualityPreset = VideoQualityPreset.Balanced;
    private bool _suppressCpuCaptureReadback = true;
    private long _nextCaptureTicks;
    private double _remoteDecoderFps;
    private double _remotePacketLossPercent;
    private double _remoteJitterMs;
    private long _viewerTelemetryTicks;
    private int _viewerReceivedRtpKbps;
    private double _viewerVideoGapPercent = -1;
    private bool _viewerHasNetworkFeedback;
    private string? _viewerRequestedQuality;
    private ulong _lastAppliedViewerQualitySequence;
    private double _activeAbrScale = 1;
    private int _encoderTargetKbps;
    private long _lastBitrateRecreateTicks;
    private long _remoteDecoderDropped;
    private long _prevAbrDroppedTotal;

    private ulong _outgoingMouseSeq;
    private ulong _outgoingControlSeq;
    private long _lastMouseSentTicks;
    private RemoteMouseMoveEvent? _coalescedMouseMove;
    private int _mouseFlushScheduled;
    private readonly Lock _sendSeqLock = new();

    private int _currentWidth;
    private int _currentHeight;
    private double _receiveToDecodeMs;
    private double _preprocessMs;
    private long _encoderInputsWindow;
    private long _decoderInputsWindow;
    private double _rollingCaptureToEncodeMs;
    private double _rollingEncodeMs;
    private double _rollingDecodeMs;
    private double _rollingDecodeQueueWaitMs;
    private double _rollingInputLatencyMs;
    private long _inputLatencySamples;

    private long _frameSequenceId;
    private long _encodedFramesWindow;
    private long _decodedFramesWindow;
    private long _lastStageStatsTicks = Stopwatch.GetTimestamp();
    private long _encoderDropped;
    private long _pacingSkipped;
    private long _decoderDropped;
    private int _awaitingKeyFrame;
    private long _lastKeyFrameRequestTicks;
    private bool _hasDecodedFirstFrame;
    private int _consecutiveDecodeMisses;

    private long _renderedFramesWindow;
    private double _latestRenderMs;
    private double _receiveToRenderMs;
    private long _latestRenderDropped;

    private int _disposed;

    private readonly record struct GpuFrameWorkItem(
        IGpuFrameSource GpuSource,
        IntPtr Device,
        IntPtr Texture,
        int Width,
        int Height,
        long Ticks,
        long SequenceId);

    public StreamingSessionCoordinator(
        IScreenCaptureService captureService,
        IMonitorProvider monitorProvider,
        IVideoCodecFactory codecFactory,
        IWebRtcPeerTransport peerTransport,
        IInputInjector inputInjector,
        ClipboardSyncCoordinator clipboardCoordinator,
        FileTransferManager fileTransferManager,
        RemoteAudioCoordinator audioCoordinator,
        ILogger<StreamingSessionCoordinator> logger)
    {
        _captureService = captureService ?? throw new ArgumentNullException(nameof(captureService));
        _monitorProvider = monitorProvider ?? throw new ArgumentNullException(nameof(monitorProvider));
        _codecFactory = codecFactory ?? throw new ArgumentNullException(nameof(codecFactory));
        _peerTransport = peerTransport ?? throw new ArgumentNullException(nameof(peerTransport));
        _inputInjector = inputInjector ?? throw new ArgumentNullException(nameof(inputInjector));
        _clipboardCoordinator = clipboardCoordinator ?? throw new ArgumentNullException(nameof(clipboardCoordinator));
        _fileTransferManager = fileTransferManager ?? throw new ArgumentNullException(nameof(fileTransferManager));
        _audioCoordinator = audioCoordinator ?? throw new ArgumentNullException(nameof(audioCoordinator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _clipboardCoordinator.PermissionStateChanged += (s, e) => ClipboardPermissionStateChanged?.Invoke(this, e);
        _clipboardCoordinator.PermissionRequested += (s, reason) => ClipboardPermissionRequested?.Invoke(this, reason);
        _clipboardCoordinator.RemoteClipboardApplied += (s, hashPrefix) => RemoteClipboardApplied?.Invoke(this, hashPrefix);
        _fileTransferManager.IncomingFileOfferReceived += (s, e) => IncomingFileOfferReceived?.Invoke(this, e);
        _fileTransferManager.TransferProgressChanged += (s, e) => FileTransferProgressChanged?.Invoke(this, e);
        _audioCoordinator.PermissionStateChanged += (s, e) => AudioPermissionStateChanged?.Invoke(this, e);
        _audioCoordinator.PermissionRequested += (s, reason) => AudioPermissionRequested?.Invoke(this, reason);
    }

    public bool IsStreaming { get; private set; }
    public bool IsPeerConnected => _peerTransport.IsConnected;
    public WebRtcPeerRole Role { get; private set; }
    public Guid SessionId => _sessionId;
    private ConnectionSession? _accessCodeSession;
    private readonly Lock _inputPermissionSync = new();
    private bool _fileApprovalActive;
    public RemoteControlPermissionState ControlPermissionState { get; private set; } = RemoteControlPermissionState.Disabled;
    public ClipboardSyncState ClipboardPermissionState => _clipboardCoordinator.PermissionState;
    public RemoteAudioShareState AudioPermissionState => _audioCoordinator.PermissionState;
    public bool IsAudioMuted => _audioCoordinator.IsMuted;
    public double AudioVolume => _audioCoordinator.Volume;
    public MonitorDescriptor? ActiveTargetMonitor => _currentTargetMonitor;
    public IReadOnlyList<MonitorDescriptor> RemoteMonitors => _remoteMonitors;
    public string ActiveRemoteMonitorId => _activeRemoteMonitorId;
    public double RollingInputLatencyMs => _rollingInputLatencyMs;
    public StreamingTelemetrySnapshot? LatestTelemetry { get; private set; }

    public void RecordRenderedFrame(double renderMs, long renderDropped, long receivedTimestampTicks)
    {
        Interlocked.Increment(ref _renderedFramesWindow);
        Volatile.Write(ref _latestRenderMs, renderMs);
        if (receivedTimestampTicks > 0)
        {
            Volatile.Write(ref _receiveToRenderMs, UpdateEma(Volatile.Read(ref _receiveToRenderMs),
                Stopwatch.GetElapsedTime(receivedTimestampTicks).TotalMilliseconds));
        }
        Interlocked.Exchange(ref _latestRenderDropped, renderDropped);
    }

    public event EventHandler<ICapturedFrame>? RemoteFrameDecoded;
    public event EventHandler<StreamingTelemetrySnapshot>? TelemetryUpdated;
    public event EventHandler<WebRtcConnectionState>? ConnectionStateChanged;
    public event EventHandler<RemoteControlPermissionStateChangedEventArgs>? ControlPermissionStateChanged;
    public event EventHandler<string>? ControlPermissionRequested;
    public event EventHandler<ClipboardSyncStateChangedEventArgs>? ClipboardPermissionStateChanged;
    public event EventHandler<string>? ClipboardPermissionRequested;
    public event EventHandler<string>? RemoteClipboardApplied;
    public event EventHandler<RemoteAudioStateChangedEventArgs>? AudioPermissionStateChanged;
    public event EventHandler<string>? AudioPermissionRequested;
    public event EventHandler<IncomingFileOfferEventArgs>? IncomingFileOfferReceived;
    public event EventHandler<FileTransferProgress>? FileTransferProgressChanged;
    public event EventHandler<(IReadOnlyList<MonitorDescriptor> Monitors, string ActiveMonitorId)>? RemoteMonitorsUpdated;
    public event EventHandler<(IReadOnlyList<MonitorDescriptor> Monitors, string ActiveMonitorId)>? HostMonitorsUpdated;
    public event EventHandler<string>? InputErrorOccurred;

    public InputInjectionMetrics GetInputMetrics() => _inputInjector.GetMetrics();
    public ClipboardSyncMetrics GetClipboardMetrics() => _clipboardCoordinator.GetMetrics();
    public AudioSyncMetrics GetAudioMetrics() => _audioCoordinator.GetMetrics();
    public FileTransferMetrics GetFileTransferMetrics() => _fileTransferManager.GetMetrics();
    public IReadOnlyList<FileTransferProgress> GetFileTransfersSnapshot() => _fileTransferManager.GetTransfersSnapshot();

    public Task<Guid> OfferFileAsync(string localFilePath, CancellationToken cancellationToken = default)
        => _fileTransferManager.OfferFileAsync(localFilePath, cancellationToken);

    public Task AcceptFileTransferAsync(Guid transferId, string destinationPath, bool overwrite = false, CancellationToken cancellationToken = default)
        => _fileTransferManager.AcceptFileAsync(transferId, destinationPath, overwrite, cancellationToken);

    public Task RejectFileTransferAsync(Guid transferId, string reason = "Rejected by recipient.", CancellationToken cancellationToken = default)
        => _fileTransferManager.RejectFileAsync(transferId, reason, cancellationToken);

    public Task PauseFileTransferAsync(Guid transferId, CancellationToken cancellationToken = default)
        => _fileTransferManager.PauseTransferAsync(transferId, cancellationToken);

    public Task ResumeFileTransferAsync(Guid transferId, CancellationToken cancellationToken = default)
        => _fileTransferManager.ResumeTransferAsync(transferId, cancellationToken);

    public Task CancelFileTransferAsync(Guid transferId, string reason = "Cancelled by user.", CancellationToken cancellationToken = default)
        => _fileTransferManager.CancelTransferAsync(transferId, reason, cancellationToken);

    public Task RequestClipboardSyncAsync(CancellationToken cancellationToken = default)
        => _clipboardCoordinator.RequestRemoteSyncAsync(cancellationToken);

    public Task GrantClipboardSyncAsync(string reason = "Explicitly approved by host.", CancellationToken cancellationToken = default)
        => _clipboardCoordinator.GrantSyncAsync(reason, cancellationToken);

    public Task DenyClipboardSyncAsync(string reason = "Clipboard sync denied by host.", CancellationToken cancellationToken = default)
        => _clipboardCoordinator.DenySyncAsync(reason, cancellationToken);

    public Task RevokeClipboardSyncAsync(string reason = "Clipboard synchronization stopped.", CancellationToken cancellationToken = default)
    {
        if (_accessCodeSession is not null)
            _accessCodeSession.ClipboardStopped = true;
        return _clipboardCoordinator.RevokeSyncAsync(reason, cancellationToken);
    }

    public Task SetLocalClipboardPausedAsync(bool paused, CancellationToken cancellationToken = default)
        => _clipboardCoordinator.SetLocalPauseAsync(paused, cancellationToken);

    public Task RequestAudioAsync(CancellationToken cancellationToken = default)
        => _audioCoordinator.RequestAudioAsync(cancellationToken);

    public Task GrantAudioAsync(string reason = "Explicitly allowed by host.", CancellationToken cancellationToken = default)
        => _audioCoordinator.GrantAudioAsync(reason, cancellationToken);

    public Task DenyAudioAsync(string reason = "Remote system audio denied by host.", CancellationToken cancellationToken = default)
        => _audioCoordinator.DenyAudioAsync(reason, cancellationToken);

    public Task RevokeAudioAsync(string reason = "Remote system audio stopped.", CancellationToken cancellationToken = default)
    {
        if (_accessCodeSession is not null)
            _accessCodeSession.AudioStopped = true;
        return _audioCoordinator.RevokeAudioAsync(reason, cancellationToken);
    }

    public void SetAudioMuted(bool muted) => _audioCoordinator.SetMuted(muted);
    public void SetAudioVolume(double volume) => _audioCoordinator.SetVolume(volume);

    public async Task StartHostStreamingAsync(
        ConnectionSession approvedSession,
        ISignalingChannel signaling,
        MonitorDescriptor targetMonitor,
        PreferredResolution preferredResolution,
        PreferredFrameRate preferredFps,
        VideoQualityPreset qualityPreset,
        IReadOnlyList<IceServerConfiguration> iceServers,
        bool suppressCpuCaptureReadback = true,
        CancellationToken cancellationToken = default,
        int maxClipboardTextBytes = 256 * 1024,
        long maxFileTransferBytes = 500L * 1024 * 1024,
        string? fileTransferStagingRoot = null)
    {
        ArgumentNullException.ThrowIfNull(approvedSession);
        ArgumentNullException.ThrowIfNull(signaling);
        ArgumentNullException.ThrowIfNull(targetMonitor);

        if (!approvedSession.IsActive)
        {
            throw new InvalidOperationException("Cannot start streaming without an active, host-approved session.");
        }

        Role = WebRtcPeerRole.HostSender;
        _accessCodeSession = approvedSession.AuthorizedByAccessCode ? approvedSession : null;
        _sessionId = approvedSession.SessionId;
        _signaling = signaling;
        _currentTargetMonitor = targetMonitor;
        _preferredResolution = preferredResolution;
        _activeAbrResolution = preferredResolution;
        _preferredFps = (int)preferredFps;
        _activeTargetFps = _preferredFps;
        _qualityPreset = qualityPreset;
        _suppressCpuCaptureReadback = suppressCpuCaptureReadback;
        _inputValidator = new RemoteInputSessionValidator(_sessionId);
        SetPermissionState(RemoteControlPermissionState.Disabled, "Remote control disabled by default at session start.");
        InitializeClipboardSession(isHostRole: true, maxClipboardTextBytes);
        InitializeFileTransferSession(maxFileTransferBytes, fileTransferStagingRoot);
        InitializeAudioSession(isHostRole: true);

        _abr = new AdaptiveBitrateController(preferredResolution, preferredFps, qualityPreset);
        _encoderTargetKbps = _abr.CurrentBitrateKbps;
        (int encodeWidth, int encodeHeight) = ResolveTargetDimensions(targetMonitor.Width, targetMonitor.Height, preferredResolution);
        _currentWidth = encodeWidth;
        _currentHeight = encodeHeight;

        try
        {
            IReadOnlyList<MonitorDescriptor> enumerated = await _monitorProvider.GetMonitorsAsync(cancellationToken).ConfigureAwait(false);
            _hostMonitors = enumerated.Count > 0 ? enumerated : [targetMonitor];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Monitor enumeration fallback to selected target monitor.");
            _hostMonitors = [targetMonitor];
        }

        _inputInjector.SetMonitorLayout(_hostMonitors, targetMonitor);

        await _peerTransport.InitializeAsync(iceServers, WebRtcPeerRole.HostSender, cancellationToken).ConfigureAwait(false);
        _peerTransport.SetVideoTargetBitrate(_encoderTargetKbps);
        WireTransportEvents();
        WireSignalingEvents(signaling, isHostOfferer: true);

        _encoder = _codecFactory.CreateEncoder(new VideoEncoderConfig(
            VideoCodecKind.H264,
            encodeWidth,
            encodeHeight,
            (int)preferredFps,
            _abr.CurrentBitrateKbps,
            PreferHardwareAcceleration: true));

        PrepareRecoveryEncoder();
        _peerTransport.KeyFrameRequested += (_, _) => _encoder?.RequestKeyFrame();
        _peerTransport.UrgentVideoCongestion += (_, notice) => _urgentVideoNotices.Writer.TryWrite(notice);
        _urgentVideoLoopTask = Task.Run(() => RunUrgentVideoLoopAsync(_cts.Token), _cts.Token);

        _hostMouseQueue = Channel.CreateBounded<RemoteMouseMoveEvent>(
            new BoundedChannelOptions(2) { FullMode = BoundedChannelFullMode.DropOldest });
        _hostDiscreteInputQueue = Channel.CreateBounded<RemoteInputEnvelope>(
            new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.Wait });

        _hostMouseLoopTask = Task.Run(() => RunHostMouseLoopAsync(_cts.Token), _cts.Token);
        _hostDiscreteLoopTask = Task.Run(() => RunHostDiscreteInputLoopAsync(_cts.Token), _cts.Token);

        await StartCapturePipelineForMonitorAsync(targetMonitor, cancellationToken).ConfigureAwait(false);

        string offerSdp = await _peerTransport.CreateOfferSdpAsync(cancellationToken).ConfigureAwait(false);
        await signaling.SendOfferAsync(offerSdp, cancellationToken).ConfigureAwait(false);

        IsStreaming = true;
        _telemetryTask = Task.Run(() => RunTelemetryLoopAsync(_cts.Token), _cts.Token);

        _logger.LogInformation(
            "Started Host streaming for session {SessionId} (Monitor={Monitor}, Encoder={Encoder}, HW={HW}, GpuDirect={GpuDirect})",
            approvedSession.SessionId,
            targetMonitor.MonitorId,
            _encoder.AdapterName,
            _encoder.IsHardwareAccelerated,
            _encoder.IsGpuDirectPathActive);
    }

    public async Task StartViewerStreamingAsync(
        ConnectionSession approvedSession,
        ISignalingChannel signaling,
        IReadOnlyList<IceServerConfiguration> iceServers,
        CancellationToken cancellationToken = default,
        int maxClipboardTextBytes = 256 * 1024,
        long maxFileTransferBytes = 500L * 1024 * 1024,
        string? fileTransferStagingRoot = null,
        (PreferredResolution Resolution, PreferredFrameRate FrameRate, VideoQualityPreset Preset)? requestedQuality = null)
    {
        ArgumentNullException.ThrowIfNull(approvedSession);
        ArgumentNullException.ThrowIfNull(signaling);

        if (!approvedSession.IsActive)
        {
            throw new InvalidOperationException("Cannot start viewer streaming without an active approved session.");
        }

        Role = WebRtcPeerRole.ViewerReceiver;
        if (requestedQuality is { } quality)
        {
            _viewerRequestedQuality = $"{quality.Resolution}|{quality.FrameRate}|{quality.Preset}";
        }
        _sessionId = approvedSession.SessionId;
        _signaling = signaling;
        _inputValidator = new RemoteInputSessionValidator(_sessionId);
        SetPermissionState(RemoteControlPermissionState.Disabled, "View-only mode until host grants remote control.");
        InitializeClipboardSession(isHostRole: false, maxClipboardTextBytes);
        InitializeFileTransferSession(maxFileTransferBytes, fileTransferStagingRoot);
        InitializeAudioSession(isHostRole: false);

        await _peerTransport.InitializeAsync(iceServers, WebRtcPeerRole.ViewerReceiver, cancellationToken).ConfigureAwait(false);
        WireTransportEvents();
        WireSignalingEvents(signaling, isHostOfferer: false);

        _decoder = _codecFactory.CreateDecoder(VideoCodecKind.H264, preferHardwareAcceleration: true);
        _decodeQueue = Channel.CreateBounded<EncodedVideoPacket>(
            new BoundedChannelOptions(4) { FullMode = BoundedChannelFullMode.Wait });

        _peerTransport.VideoPacketReceived += OnViewerVideoPacketReceived;

        _pipelineTask = Task.Run(() => RunDecodeLoopAsync(_cts.Token), _cts.Token);
        IsStreaming = true;
        _telemetryTask = Task.Run(() => RunTelemetryLoopAsync(_cts.Token), _cts.Token);

        _logger.LogInformation(
            "Started Viewer streaming for session {SessionId} (Decoder={Decoder}, HW={HW})",
            approvedSession.SessionId,
            _decoder.AdapterName,
            _decoder.IsHardwareAccelerated);
    }

    public async Task SwitchHostMonitorAsync(MonitorDescriptor newMonitor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(newMonitor);
        if (Role != WebRtcPeerRole.HostSender || _disposed != 0)
        {
            return;
        }

        await _captureGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_captureSession is not null &&
                _currentTargetMonitor is not null &&
                string.Equals(_currentTargetMonitor.MonitorId, newMonitor.MonitorId, StringComparison.OrdinalIgnoreCase) &&
                _currentTargetMonitor.Width == newMonitor.Width &&
                _currentTargetMonitor.Height == newMonitor.Height)
            {
                return;
            }

            await StopCaptureSessionOnlyAsync().ConfigureAwait(false);
            _currentTargetMonitor = newMonitor;
            (int encodeWidth, int encodeHeight) = ResolveTargetDimensions(newMonitor.Width, newMonitor.Height, _activeAbrResolution, _activeAbrScale);

            await _encoderLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_encoder is not null &&
                    (_encoder.Configuration.Width != encodeWidth || _encoder.Configuration.Height != encodeHeight))
                {
                    IVideoEncoder previous = _encoder;
                    int bitrate = _abr?.CurrentBitrateKbps ?? 5000;
                    _encoder = _codecFactory.CreateEncoder(new VideoEncoderConfig(
                        VideoCodecKind.H264,
                        encodeWidth,
                        encodeHeight,
                        previous.Configuration.TargetFps,
                        bitrate,
                        PreferHardwareAcceleration: true));
                    await previous.DisposeAsync().ConfigureAwait(false);
                }

                _currentWidth = encodeWidth;
                _currentHeight = encodeHeight;
            }
            finally
            {
                _encoderLock.Release();
            }

            _inputInjector.SetMonitorLayout(_hostMonitors, newMonitor);

            await StartCaptureSessionLockedAsync(newMonitor, cancellationToken).ConfigureAwait(false);
            _encoder?.RequestKeyFrame();
            await ResetRecoveryEncoderAsync().ConfigureAwait(false);
        }
        finally
        {
            _captureGate.Release();
        }

        HostMonitorsUpdated?.Invoke(this, (_hostMonitors, newMonitor.MonitorId));
        await SendMonitorSyncToViewerAsync(cancellationToken, skipReenumerate: true).ConfigureAwait(false);
        _logger.LogInformation("Switched host capture & input monitor to {MonitorId} ({Width}x{Height})",
            newMonitor.MonitorId, newMonitor.Width, newMonitor.Height);
    }

    public async Task RefreshHostMonitorsAsync(CancellationToken cancellationToken = default)
    {
        if (Role != WebRtcPeerRole.HostSender || _disposed != 0)
        {
            return;
        }

        MonitorDescriptor? fallbackMonitor = null;
        await _captureGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<MonitorDescriptor> latest = await _monitorProvider.GetMonitorsAsync(cancellationToken).ConfigureAwait(false);
            if (latest.Count == 0)
            {
                return;
            }

            _hostMonitors = latest;
            MonitorDescriptor? matchingCurrent = _currentTargetMonitor is not null
                ? latest.FirstOrDefault(m => string.Equals(m.MonitorId, _currentTargetMonitor.MonitorId, StringComparison.OrdinalIgnoreCase))
                : null;

            if (matchingCurrent is null)
            {
                fallbackMonitor = latest.FirstOrDefault(m => m.IsPrimary) ?? latest[0];
            }
            else
            {
                _currentTargetMonitor = matchingCurrent;
                _inputInjector.SetMonitorLayout(_hostMonitors, matchingCurrent);
            }
        }
        finally
        {
            _captureGate.Release();
        }

        if (fallbackMonitor is not null)
        {
            await SwitchHostMonitorAsync(fallbackMonitor, cancellationToken).ConfigureAwait(false);
            return;
        }

        string activeId = _currentTargetMonitor?.MonitorId ?? _hostMonitors[0].MonitorId;
        HostMonitorsUpdated?.Invoke(this, (_hostMonitors, activeId));
        await SendMonitorSyncToViewerAsync(cancellationToken, skipReenumerate: true).ConfigureAwait(false);
    }

    public Task UpdateStreamQualityAsync(
        PreferredResolution preferredResolution,
        PreferredFrameRate preferredFps,
        VideoQualityPreset qualityPreset,
        CancellationToken cancellationToken = default)
        => UpdateStreamQualityAsync(preferredResolution, preferredFps, qualityPreset, 0, cancellationToken);

    private async Task UpdateStreamQualityAsync(
        PreferredResolution preferredResolution,
        PreferredFrameRate preferredFps,
        VideoQualityPreset qualityPreset,
        ulong viewerSequence,
        CancellationToken cancellationToken)
    {
        if (Role != WebRtcPeerRole.HostSender || _disposed != 0 || _currentTargetMonitor is null)
        {
            return;
        }

        await _captureGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (viewerSequence != 0 && viewerSequence <= _lastAppliedViewerQualitySequence)
            {
                return;
            }

            _lastAppliedViewerQualitySequence = Math.Max(_lastAppliedViewerQualitySequence, viewerSequence);
            if (_preferredResolution == preferredResolution && _preferredFps == (int)preferredFps &&
                _qualityPreset == qualityPreset && _activeAbrResolution == preferredResolution &&
                _activeAbrScale >= 0.999)
            {
                return;
            }

            int requestedFps = (int)preferredFps;
            var nextAbr = new AdaptiveBitrateController(preferredResolution, preferredFps, qualityPreset);
            (int targetW, int targetH) = ResolveTargetDimensions(
                _currentTargetMonitor.Width, _currentTargetMonitor.Height, preferredResolution);
            bool restartCapture = _preferredFps != requestedFps || _captureSession is null;

            await _encoderLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                IVideoEncoder? previous = _encoder;
                if (previous is null || previous.Configuration.Width != targetW ||
                    previous.Configuration.Height != targetH || previous.Configuration.TargetFps != requestedFps)
                {
                    _encoder = _codecFactory.CreateEncoder(new VideoEncoderConfig(
                        VideoCodecKind.H264, targetW, targetH, requestedFps, nextAbr.CurrentBitrateKbps,
                        PreferHardwareAcceleration: true));
                    if (previous is not null)
                    {
                        await previous.DisposeAsync().ConfigureAwait(false);
                    }
                }
                else
                {
                    previous.UpdateBitrate(nextAbr.CurrentBitrateKbps);
                }

                _preferredResolution = preferredResolution;
                _preferredFps = requestedFps;
                _qualityPreset = qualityPreset;
                _abr = nextAbr;
                _activeAbrScale = 1;
                _activeAbrResolution = preferredResolution;
                Volatile.Write(ref _activeTargetFps, requestedFps);
                Interlocked.Exchange(ref _nextCaptureTicks, 0);
                _encoderTargetKbps = nextAbr.CurrentBitrateKbps;
                _peerTransport.SetVideoTargetBitrate(_encoderTargetKbps);
                _currentWidth = targetW;
                _currentHeight = targetH;
                _encoder?.RequestKeyFrame();
            }
            finally
            {
                _encoderLock.Release();
            }

            if (restartCapture)
            {
                await StopCaptureSessionOnlyAsync().ConfigureAwait(false);
                await StartCaptureSessionLockedAsync(_currentTargetMonitor, cancellationToken).ConfigureAwait(false);
            }
            await ResetRecoveryEncoderAsync().ConfigureAwait(false);

            _logger.LogInformation(
                "Updated host stream quality: {Width}x{Height}@{Fps}fps Preset={Preset} Bitrate={Bitrate}kbps",
                targetW,
                targetH,
                _preferredFps,
                qualityPreset,
                _abr.CurrentBitrateKbps);
        }
        finally
        {
            _captureGate.Release();
        }
    }

    public async Task GrantRemoteControlAsync(string reason = "Explicitly approved by host.", CancellationToken cancellationToken = default)
    {
        if (Role != WebRtcPeerRole.HostSender || _sessionId == Guid.Empty)
        {
            return;
        }

        lock (_inputPermissionSync)
        {
            if (!_fileApprovalActive)
                _inputInjector.AuthorizeSession(_sessionId, reason);
            SetPermissionState(RemoteControlPermissionState.Enabled, reason);
        }
        await SendControlSignalAsync(RemoteInputMessageType.PermissionGrant, reason, cancellationToken).ConfigureAwait(false);
    }

    public async Task DenyRemoteControlAsync(string reason = "Denied by host.", CancellationToken cancellationToken = default)
    {
        if (Role != WebRtcPeerRole.HostSender || _sessionId == Guid.Empty)
        {
            return;
        }

        lock (_inputPermissionSync)
        {
            _inputInjector.RevokeSession(_sessionId, reason);
            SetPermissionState(RemoteControlPermissionState.Disabled, reason);
        }
        await SendControlSignalAsync(RemoteInputMessageType.PermissionDeny, reason, cancellationToken).ConfigureAwait(false);
    }

    public async Task RevokeRemoteControlAsync(string reason = "Remote control stopped by host.", CancellationToken cancellationToken = default)
    {
        if (_sessionId == Guid.Empty)
        {
            return;
        }

        lock (_inputPermissionSync)
        {
            if (_accessCodeSession is not null)
                _accessCodeSession.ControlStopped = true;
            _inputInjector.RevokeSession(_sessionId, reason);
            SetPermissionState(RemoteControlPermissionState.Revoked, reason);
        }
        await _inputInjector.ReleaseAllHeldInputsAsync(_sessionId, cancellationToken).ConfigureAwait(false);

        if (_peerTransport.IsControlChannelOpen)
        {
            await SendControlSignalAsync(RemoteInputMessageType.PermissionRevoke, reason, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task SetFileApprovalActiveAsync(bool active)
    {
        if (Role != WebRtcPeerRole.HostSender || _sessionId == Guid.Empty)
            return;
        lock (_inputPermissionSync)
        {
            _fileApprovalActive = active;
            if (active)
                _inputInjector.RevokeSession(_sessionId, "A local file approval is open.");
            else if (ControlPermissionState == RemoteControlPermissionState.Enabled && _peerTransport.IsControlChannelOpen)
                _inputInjector.AuthorizeSession(_sessionId, "Local file approval closed.");
        }
        if (active)
            await _inputInjector.ReleaseAllHeldInputsAsync(_sessionId).ConfigureAwait(false);
    }

    public async Task RequestRemoteControlAsync(CancellationToken cancellationToken = default)
    {
        if (Role != WebRtcPeerRole.ViewerReceiver || _sessionId == Guid.Empty)
        {
            return;
        }

        if (!_peerTransport.IsControlChannelOpen)
        {
            throw new InvalidOperationException("WebRTC control channel is not open yet.");
        }

        SetPermissionState(RemoteControlPermissionState.Requested, "Waiting for host approval to enable remote control...");
        await SendControlSignalAsync(RemoteInputMessageType.PermissionRequest, "Viewer requests keyboard & mouse control.", cancellationToken).ConfigureAwait(false);
    }

    public async Task ReleaseRemoteControlAsync(CancellationToken cancellationToken = default)
    {
        if (Role != WebRtcPeerRole.ViewerReceiver || _sessionId == Guid.Empty)
        {
            return;
        }

        SetPermissionState(RemoteControlPermissionState.Disabled, "Remote control released by viewer.");
        if (_peerTransport.IsControlChannelOpen)
        {
            await SendControlSignalAsync(RemoteInputMessageType.ReleaseAllInputs, "Viewer released control.", cancellationToken).ConfigureAwait(false);
            await SendControlSignalAsync(RemoteInputMessageType.PermissionRevoke, "Viewer released control.", cancellationToken).ConfigureAwait(false);
        }
    }

    public ValueTask SendReleaseAllInputsAsync(CancellationToken cancellationToken = default)
    {
        if (Role != WebRtcPeerRole.ViewerReceiver || _sessionId == Guid.Empty ||
            ControlPermissionState != RemoteControlPermissionState.Enabled || !_peerTransport.IsControlChannelOpen)
        {
            return ValueTask.CompletedTask;
        }

        ulong seq = NextControlSequence();
        byte[] payload = RemoteInputProtocol.EncodeControlSignal(
            RemoteInputMessageType.ReleaseAllInputs, _sessionId, seq, "Release held inputs");
        return _peerTransport.SendDataChannelMessageAsync(payload, WebRtcDataChannelKind.ReliableOrdered, cancellationToken);
    }

    public ValueTask SendSelectMonitorAsync(string monitorId, CancellationToken cancellationToken = default)
    {
        if (Role != WebRtcPeerRole.ViewerReceiver || _sessionId == Guid.Empty ||
            string.IsNullOrWhiteSpace(monitorId) || !_peerTransport.IsControlChannelOpen ||
            string.Equals(_activeRemoteMonitorId, monitorId, StringComparison.OrdinalIgnoreCase))
        {
            return ValueTask.CompletedTask;
        }

        _activeRemoteMonitorId = monitorId;
        ulong seq = NextControlSequence();
        byte[] payload = RemoteInputProtocol.EncodeControlSignal(
            RemoteInputMessageType.SelectMonitor, _sessionId, seq, monitorId);
        return _peerTransport.SendDataChannelMessageAsync(payload, WebRtcDataChannelKind.ReliableOrdered, cancellationToken);
    }

    public ValueTask SendRequestMonitorSyncAsync(CancellationToken cancellationToken = default)
    {
        if (Role != WebRtcPeerRole.ViewerReceiver || _sessionId == Guid.Empty || !_peerTransport.IsControlChannelOpen)
        {
            return ValueTask.CompletedTask;
        }

        ulong seq = NextControlSequence();
        byte[] payload = RemoteInputProtocol.EncodeControlSignal(
            RemoteInputMessageType.RequestMonitorSync, _sessionId, seq, "Refresh displays");
        return _peerTransport.SendDataChannelMessageAsync(payload, WebRtcDataChannelKind.ReliableOrdered, cancellationToken);
    }

    public ValueTask SendMouseMoveAsync(RemoteMouseMoveEvent moveEvent, bool bypassRateLimit = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(moveEvent);
        if (Role != WebRtcPeerRole.ViewerReceiver || _sessionId == Guid.Empty ||
            ControlPermissionState != RemoteControlPermissionState.Enabled)
        {
            return ValueTask.CompletedTask;
        }

        const double MouseMinIntervalMs = 3.5;
        long now = Stopwatch.GetTimestamp();
        ulong seq;
        double remainingMs = 0;
        lock (_sendSeqLock)
        {
            double elapsedMs = _lastMouseSentTicks == 0
                ? MouseMinIntervalMs
                : Stopwatch.GetElapsedTime(_lastMouseSentTicks, now).TotalMilliseconds;
            if (!bypassRateLimit && elapsedMs < MouseMinIntervalMs)
            {
                // Preserve latest pointer coordinates instead of dropping so fast stops land accurately
                _coalescedMouseMove = moveEvent;
                remainingMs = Math.Max(1.0, MouseMinIntervalMs - elapsedMs);
                if (Interlocked.CompareExchange(ref _mouseFlushScheduled, 1, 0) == 0)
                {
                    _ = FlushCoalescedMouseMoveAsync(remainingMs, _cts.Token);
                }
                return ValueTask.CompletedTask;
            }

            _coalescedMouseMove = null;
            _lastMouseSentTicks = now;
            seq = ++_outgoingMouseSeq;
        }

        byte[] payload = RemoteInputProtocol.EncodeMouseMove(_sessionId, seq, moveEvent, now);
        return _peerTransport.SendDataChannelMessageAsync(payload, WebRtcDataChannelKind.LowLatencyUnordered, cancellationToken);
    }

    private async Task FlushCoalescedMouseMoveAsync(double delayMs, CancellationToken ct)
    {
        try
        {
            if (delayMs >= 1.0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct).ConfigureAwait(false);
            }

            RemoteMouseMoveEvent? latest;
            ulong seq;
            long now = Stopwatch.GetTimestamp();
            lock (_sendSeqLock)
            {
                Interlocked.Exchange(ref _mouseFlushScheduled, 0);
                latest = Interlocked.Exchange(ref _coalescedMouseMove, null);
                if (latest is null || _disposed != 0 ||
                    Role != WebRtcPeerRole.ViewerReceiver || _sessionId == Guid.Empty ||
                    ControlPermissionState != RemoteControlPermissionState.Enabled)
                {
                    return;
                }
                _lastMouseSentTicks = now;
                seq = ++_outgoingMouseSeq;
            }

            byte[] payload = RemoteInputProtocol.EncodeMouseMove(_sessionId, seq, latest, now);
            await _peerTransport.SendDataChannelMessageAsync(payload, WebRtcDataChannelKind.LowLatencyUnordered, ct).ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Exchange(ref _mouseFlushScheduled, 0);
        }
    }

    public ValueTask SendMouseButtonAsync(RemoteMouseButtonEvent buttonEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(buttonEvent);
        if (Role != WebRtcPeerRole.ViewerReceiver || _sessionId == Guid.Empty ||
            ControlPermissionState != RemoteControlPermissionState.Enabled)
        {
            return ValueTask.CompletedTask;
        }

        ulong seq = NextControlSequence();
        byte[] payload = RemoteInputProtocol.EncodeMouseButton(_sessionId, seq, buttonEvent, Stopwatch.GetTimestamp());
        return _peerTransport.SendDataChannelMessageAsync(payload, WebRtcDataChannelKind.ReliableOrdered, cancellationToken);
    }

    public ValueTask SendScrollAsync(RemoteScrollEvent scrollEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scrollEvent);
        if (Role != WebRtcPeerRole.ViewerReceiver || _sessionId == Guid.Empty ||
            ControlPermissionState != RemoteControlPermissionState.Enabled)
        {
            return ValueTask.CompletedTask;
        }

        ulong seq = NextControlSequence();
        byte[] payload = RemoteInputProtocol.EncodeScroll(_sessionId, seq, scrollEvent, Stopwatch.GetTimestamp());
        return _peerTransport.SendDataChannelMessageAsync(payload, WebRtcDataChannelKind.ReliableOrdered, cancellationToken);
    }

    public ValueTask SendKeyAsync(RemoteKeyEvent keyEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keyEvent);
        if (Role != WebRtcPeerRole.ViewerReceiver || _sessionId == Guid.Empty ||
            ControlPermissionState != RemoteControlPermissionState.Enabled)
        {
            return ValueTask.CompletedTask;
        }

        ulong seq = NextControlSequence();
        byte[] payload = RemoteInputProtocol.EncodeKey(_sessionId, seq, keyEvent, Stopwatch.GetTimestamp());
        return _peerTransport.SendDataChannelMessageAsync(payload, WebRtcDataChannelKind.ReliableOrdered, cancellationToken);
    }

    private ulong NextControlSequence()
    {
        lock (_sendSeqLock)
        {
            return ++_outgoingControlSeq;
        }
    }

    public async Task RequestStreamQualityAsync(
        PreferredResolution resolution,
        PreferredFrameRate frameRate,
        VideoQualityPreset qualityPreset,
        CancellationToken cancellationToken = default)
    {
        if (_disposed != 0)
        {
            return;
        }

        PreferredResolution clampedRes = resolution == PreferredResolution.Auto
            ? PreferredResolution.Qhd1440p
            : resolution;
        PreferredFrameRate clampedFps = frameRate == PreferredFrameRate.Fps60
            ? PreferredFrameRate.Fps60
            : PreferredFrameRate.Fps30;

        if (Role == WebRtcPeerRole.HostSender)
        {
            await UpdateStreamQualityAsync(clampedRes, clampedFps, qualityPreset, cancellationToken).ConfigureAwait(false);
            return;
        }

        Volatile.Write(ref _viewerRequestedQuality, $"{clampedRes}|{clampedFps}|{qualityPreset}");
        await SendRequestedQualityAsync(cancellationToken).ConfigureAwait(false);
    }

    private ValueTask SendRequestedQualityAsync(CancellationToken ct)
    {
        lock (_sendSeqLock)
        {
            string? quality = Volatile.Read(ref _viewerRequestedQuality);
            return quality is not null && _peerTransport.IsControlChannelOpen
                ? SendControlSignalAsync(RemoteInputMessageType.SelectStreamQuality, quality, ct)
                : ValueTask.CompletedTask;
        }
    }

    private void PrepareRecoveryEncoder()
    {
        if (_recoveryEncoder is not null || _currentTargetMonitor is null || _encoder is null ||
            _preferredResolution is PreferredResolution.Auto)
        {
            return;
        }

        bool preserveResolution = _qualityPreset == VideoQualityPreset.HighQuality;
        var recoveryResolution = preserveResolution ? _preferredResolution : PreferredResolution.Hd720p;
        double recoveryScale = preserveResolution ? 1 : AdaptiveBitrateController.RecoveryScale;
        int recoveryFps = preserveResolution ? AdaptiveBitrateController.LowBandwidthEncoderFps : 15;

        (int width, int height) = ResolveTargetDimensions(_currentTargetMonitor.Width,
            _currentTargetMonitor.Height, recoveryResolution, recoveryScale);
        if (_encoder.Configuration.Width == width && _encoder.Configuration.Height == height &&
            (!preserveResolution || _encoder.Configuration.TargetFps == recoveryFps))
        {
            return;
        }

        VideoEncoderConfig config = _encoder.Configuration with
        {
            Width = width,
            Height = height,
            TargetFps = recoveryFps,
            TargetBitrateKbps = preserveResolution ? 650 : 450
        };
        _recoveryEncoder = Task.Run<IVideoEncoder?>(() =>
        {
            try
            {
                return CreatePrimedEncoder(config);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not prepare the standby recovery encoder.");
                return null;
            }
        });
    }

    private async Task ResetRecoveryEncoderAsync()
    {
        var previous = _recoveryEncoder;
        _recoveryEncoder = null;
        PrepareRecoveryEncoder();
        if (previous is not null && await previous.ConfigureAwait(false) is { } encoder)
            await encoder.DisposeAsync().ConfigureAwait(false);
    }

    private IVideoEncoder CreatePrimedEncoder(VideoEncoderConfig config)
    {
        IVideoEncoder encoder = _codecFactory.CreateEncoder(config);
        if (encoder is IStandbyVideoEncoder primeable)
        {
            try
            {
                primeable.PrimeForRecovery();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Replacement encoder was created but could not be primed.");
            }
        }
        return encoder;
    }

    // Called under the capture gate so telemetry and user quality changes update the same encoder in order.
    private async Task ApplyAbrDecisionAsync(AdaptiveBitrateDecision decision, CancellationToken ct, bool drainBeforeRecovery = false)
    {
        if (_currentTargetMonitor is null || _encoder is null)
        {
            return;
        }

        (int targetW, int targetH) = ResolveTargetDimensions(
            _currentTargetMonitor.Width, _currentTargetMonitor.Height,
            decision.RecommendedResolution, decision.ResolutionScaleFactor);
        VideoEncoderConfig configuration = _encoder.Configuration;
        bool changeSize = configuration.Width != targetW || configuration.Height != targetH;
        int encoderFps = changeSize ? decision.TargetFps : configuration.TargetFps;
        if (_qualityPreset == VideoQualityPreset.HighQuality)
        {
            if (decision.TargetFps <= 10)
                encoderFps = AdaptiveBitrateController.LowBandwidthEncoderFps;
            else if (decision.TargetFps >= 24 && configuration.TargetFps == AdaptiveBitrateController.LowBandwidthEncoderFps)
                encoderFps = _preferredFps;
        }
        bool changeFormat = changeSize || encoderFps != configuration.TargetFps;
        bool changeTarget = _encoderTargetKbps != decision.TargetBitrateKbps ||
                            _activeTargetFps != decision.TargetFps;
        bool replaceForBitrate = false;
        IVideoEncoder? standby = changeFormat && _recoveryEncoder is { IsCompletedSuccessfully: true } recovery &&
            recovery.Result is { } ready && ready.Configuration.Width == targetW &&
            ready.Configuration.Height == targetH && ready.Configuration.TargetFps == encoderFps
            ? ready
            : null;
        IVideoEncoder? previous = null;
        Stopwatch transition = Stopwatch.StartNew();

        // Keep the current encoder running while a new format is prepared.
        IVideoEncoder? prepared = changeFormat && standby is null
            ? await Task.Run(() => CreatePrimedEncoder(configuration with
            {
                Width = targetW,
                Height = targetH,
                TargetFps = encoderFps,
                TargetBitrateKbps = decision.TargetBitrateKbps
            }), ct).ConfigureAwait(false)
            : null;
        double preparationMs = prepared is null ? 0 : transition.Elapsed.TotalMilliseconds;
        try
        {
            await _encoderLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            if (prepared is not null)
            {
                await prepared.DisposeAsync().ConfigureAwait(false);
            }
            throw;
        }
        try
        {
            if (!changeFormat && configuration.TargetBitrateKbps != decision.TargetBitrateKbps)
            {
                _encoder.UpdateBitrate(decision.TargetBitrateKbps);
                // Some MFTs accept bitrate only when their media type is established.
                replaceForBitrate = _encoder.Configuration.TargetBitrateKbps == configuration.TargetBitrateKbps &&
                    decision.TargetBitrateKbps <= configuration.TargetBitrateKbps * 0.75 &&
                    (_lastBitrateRecreateTicks == 0 || Stopwatch.GetElapsedTime(_lastBitrateRecreateTicks).TotalSeconds >= 8);
                if (replaceForBitrate)
                {
                    _lastBitrateRecreateTicks = Stopwatch.GetTimestamp();
                }
            }

            if (changeFormat || replaceForBitrate)
            {
                IVideoEncoder? next = prepared ?? standby;
                if (standby is not null)
                {
                    if (standby.Configuration.TargetBitrateKbps != decision.TargetBitrateKbps)
                    {
                        standby.UpdateBitrate(decision.TargetBitrateKbps);
                    }
                    _recoveryEncoder = null;
                }

                next ??= _codecFactory.CreateEncoder(configuration with
                {
                    Width = targetW,
                    Height = targetH,
                    TargetFps = encoderFps,
                    TargetBitrateKbps = decision.TargetBitrateKbps
                });
                previous = _encoder;
                _encoder = next;
                _peerTransport.ResetVideoPredictionChain(drainBeforeRecovery ? TimeSpan.FromMilliseconds(48) : default);
                next.RequestKeyFrame();
                _currentWidth = targetW;
                _currentHeight = targetH;
            }
            _activeAbrResolution = decision.RecommendedResolution;
            _activeAbrScale = decision.ResolutionScaleFactor;
            if (_activeTargetFps != decision.TargetFps)
            {
                Volatile.Write(ref _activeTargetFps, decision.TargetFps);
                Interlocked.Exchange(ref _nextCaptureTicks, 0);
            }
            _encoderTargetKbps = decision.TargetBitrateKbps;
            _peerTransport.SetVideoTargetBitrate(_encoderTargetKbps);

            if (changeFormat || changeTarget || replaceForBitrate)
            {
                _logger.LogInformation(
                    "Video adaptation: {Reason}, encoder {Width}x{Height}, capture limit {Fps} FPS, requested {TargetKbps} kbps, configured {ConfiguredKbps} kbps, standby {Standby}, transition {TransitionMs:F0} ms, preparation {PreparationMs:F0} ms off the encode lock",
                    decision.Reason, targetW, targetH, decision.TargetFps,
                    _encoderTargetKbps, _encoder.Configuration.TargetBitrateKbps, standby is not null,
                    transition.Elapsed.TotalMilliseconds, preparationMs);
            }
        }
        finally
        {
            _encoderLock.Release();
        }

        if (previous is not null)
        {
            await previous.DisposeAsync().ConfigureAwait(false);
            PrepareRecoveryEncoder();
        }
    }

    private async Task RunUrgentVideoLoopAsync(CancellationToken ct)
    {
        await foreach (VideoCongestionNotice notice in _urgentVideoNotices.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            await _captureGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_abr?.ApplyUrgentCongestion(notice) is { } decision)
                {
                    await ApplyAbrDecisionAsync(decision, ct, drainBeforeRecovery: true).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Failed to apply urgent receiver congestion feedback.");
            }
            finally
            {
                _captureGate.Release();
            }
        }
    }

    private ValueTask SendControlSignalAsync(RemoteInputMessageType type, string? text, CancellationToken ct)
    {
        lock (_sendSeqLock)
        {
            byte[] payload = RemoteInputProtocol.EncodeControlSignal(type, _sessionId, ++_outgoingControlSeq, text, Stopwatch.GetTimestamp());
            return _peerTransport.SendDataChannelMessageAsync(payload, WebRtcDataChannelKind.ReliableOrdered, ct);
        }
    }

    private async Task SendMonitorSyncToViewerAsync(CancellationToken ct, bool skipReenumerate = false)
    {
        if (Role != WebRtcPeerRole.HostSender || !_peerTransport.IsControlChannelOpen || _hostMonitors.Count == 0)
        {
            return;
        }

        if (!skipReenumerate)
        {
            try
            {
                IReadOnlyList<MonitorDescriptor> latest = await _monitorProvider.GetMonitorsAsync(ct).ConfigureAwait(false);
                if (latest.Count > 0)
                {
                    _hostMonitors = latest;
                    _inputInjector.SetMonitorLayout(_hostMonitors, _currentTargetMonitor);
                }
            }
            catch
            {
                // Keep existing enumerated monitors on transient failure
            }
        }

        string activeId = _currentTargetMonitor?.MonitorId ?? _hostMonitors[0].MonitorId;
        ulong seq = NextControlSequence();
        byte[] payload = RemoteInputProtocol.EncodeMonitorSync(_sessionId, seq, _hostMonitors, activeId, Stopwatch.GetTimestamp());
        await _peerTransport.SendDataChannelMessageAsync(payload, WebRtcDataChannelKind.ReliableOrdered, ct).ConfigureAwait(false);
    }

    private void WireTransportEvents()
    {
        _peerTransport.ConnectionStateChanged += (_, state) =>
        {
            if (state == WebRtcConnectionState.Connected)
            {
                _peerConnectedTcs.TrySetResult();
                if (Role == WebRtcPeerRole.HostSender)
                {
                    _encoder?.RequestKeyFrame();
                }
            }
            else if (state is WebRtcConnectionState.Disconnected or WebRtcConnectionState.Failed or WebRtcConnectionState.Closed)
            {
                _inputInjector.RevokeSession(_sessionId, $"WebRTC state changed to {state}");
                SetPermissionState(RemoteControlPermissionState.Disabled, $"Remote control disabled ({state}).");
                _clipboardCoordinator.RevokeImmediately($"WebRTC state changed to {state}");
                _fileTransferManager.RevokeAllAndCleanup($"WebRTC state changed to {state}");
                _audioCoordinator.RevokeImmediately($"WebRTC state changed to {state}");
            }

            ConnectionStateChanged?.Invoke(this, state);
        };

        _peerTransport.FileChannelStateChanged += (_, isOpen) =>
        {
            if (!isOpen)
            {
                _fileTransferManager.RevokeAllAndCleanup("File transfer DataChannel closed.");
            }
        };

        _peerTransport.ControlChannelStateChanged += async (_, isOpen) =>
        {
            if (isOpen && Role == WebRtcPeerRole.HostSender)
            {
                _encoder?.RequestKeyFrame();
                try
                {
                    await SendMonitorSyncToViewerAsync(_cts.Token).ConfigureAwait(false);
                    if (_accessCodeSession is { } codeSession)
                    {
                        const string reason = "Authorized by session permissions.";
                        if (!codeSession.ControlStopped)
                            await GrantRemoteControlAsync(reason, _cts.Token).ConfigureAwait(false);
                        if (!codeSession.ClipboardStopped)
                            await GrantClipboardSyncAsync(reason, _cts.Token).ConfigureAwait(false);
                        if (!codeSession.AudioStopped)
                            await GrantAudioAsync(reason, _cts.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Monitor sync failed on channel open.");
                }
            }
            else if (isOpen && Role == WebRtcPeerRole.ViewerReceiver)
            {
                RequestRemoteKeyFrameAsync();
                try
                {
                    await SendRequestedQualityAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Viewer quality request failed on channel open.");
                }
            }
            else if (!isOpen)
            {
                _inputInjector.RevokeSession(_sessionId, "Control DataChannel closed.");
                _clipboardCoordinator.RevokeImmediately("Control DataChannel closed.");
                _audioCoordinator.RevokeImmediately("Control DataChannel closed.");
            }
        };

        _peerTransport.AudioPacketReceived += OnViewerAudioPacketReceived;
        _peerTransport.DataChannelMessageReceived += OnDataChannelMessageReceived;
    }

    private void OnDataChannelMessageReceived(object? sender, ReadOnlyMemory<byte> rawPayload)
    {
        if (_disposed != 0)
        {
            return;
        }

        if (ClipboardProtocol.IsClipboardPacket(rawPayload.Span))
        {
            _clipboardInboundQueue?.Writer.TryWrite(rawPayload.ToArray());
            return;
        }

        if (FileTransferProtocol.IsFileTransferPacket(rawPayload.Span))
        {
            _fileTransferInboundQueue?.Writer.TryWrite(rawPayload.ToArray());
            return;
        }

        if (AudioProtocol.IsAudioControlPacket(rawPayload.Span))
        {
            _audioInboundQueue?.Writer.TryWrite(rawPayload.ToArray());
            return;
        }

        if (!RemoteInputProtocol.IsInputPacket(rawPayload.Span))
        {
            return;
        }

        if (!RemoteInputProtocol.TryDecode(rawPayload.Span, out RemoteInputEnvelope? envelope, out InputRejectionReason decodeErr) ||
            envelope is null)
        {
            RecordRejection(decodeErr);
            return;
        }

        if (_inputValidator is null)
        {
            RecordRejection(InputRejectionReason.Unauthorized);
            return;
        }

        InputRejectionReason validationErr = _inputValidator.Validate(envelope);
        if (validationErr != InputRejectionReason.None)
        {
            RecordRejection(validationErr);
            return;
        }

        if (Role == WebRtcPeerRole.HostSender)
        {
            HandleHostIncomingInputMessage(envelope);
        }
        else
        {
            HandleViewerIncomingControlMessage(envelope);
        }
    }

    private void HandleHostIncomingInputMessage(RemoteInputEnvelope env)
    {
        switch (env.Type)
        {
            case RemoteInputMessageType.PermissionRequest:
                if (ControlPermissionState != RemoteControlPermissionState.Enabled)
                {
                    SetPermissionState(RemoteControlPermissionState.Requested, env.TextPayload ?? "Viewer requested control.");
                    ControlPermissionRequested?.Invoke(this, env.TextPayload ?? "Remote viewer requested keyboard and mouse control.");
                }
                break;

            case RemoteInputMessageType.PermissionRevoke:
                lock (_inputPermissionSync)
                {
                    _inputInjector.RevokeSession(_sessionId, env.TextPayload ?? "Released by viewer.");
                    SetPermissionState(RemoteControlPermissionState.Disabled, "Viewer released remote control.");
                }
                break;

            case RemoteInputMessageType.ReleaseAllInputs:
                _ = _inputInjector.ReleaseAllHeldInputsAsync(_sessionId, _cts.Token);
                break;

            case RemoteInputMessageType.RequestKeyFrame:
                _encoder?.RequestKeyFrame();
                break;

            case RemoteInputMessageType.SelectMonitor:
                if (!string.IsNullOrWhiteSpace(env.TextPayload))
                {
                    MonitorDescriptor? target = _hostMonitors.FirstOrDefault(m =>
                        string.Equals(m.MonitorId, env.TextPayload, StringComparison.OrdinalIgnoreCase));
                    if (target is not null &&
                        !string.Equals(_currentTargetMonitor?.MonitorId, target.MonitorId, StringComparison.OrdinalIgnoreCase))
                    {
                        _ = Task.Run(() => SwitchHostMonitorAsync(target, _cts.Token), _cts.Token);
                    }
                }
                break;

            case RemoteInputMessageType.RequestMonitorSync:
                _ = Task.Run(() => RefreshHostMonitorsAsync(_cts.Token), _cts.Token);
                break;

            case RemoteInputMessageType.SelectStreamQuality:
                if (!string.IsNullOrWhiteSpace(env.TextPayload))
                {
                    string[] parts = env.TextPayload.Split('|', StringSplitOptions.TrimEntries);
                    if (parts.Length == 3 &&
                        Enum.TryParse<PreferredResolution>(parts[0], true, out var reqRes) &&
                        Enum.TryParse<PreferredFrameRate>(parts[1], true, out var reqFps) &&
                        Enum.TryParse<VideoQualityPreset>(parts[2], true, out var reqPreset))
                    {
                        PreferredResolution safeRes = NormalizeRequestedResolution(reqRes);
                        PreferredFrameRate safeFps = reqFps == PreferredFrameRate.Fps60
                            ? PreferredFrameRate.Fps60
                            : PreferredFrameRate.Fps30;
                        _ = Task.Run(() => UpdateStreamQualityAsync(safeRes, safeFps, reqPreset, env.SequenceNumber, _cts.Token), _cts.Token);
                    }
                }
                break;

            case RemoteInputMessageType.ViewerTelemetry:
                if (!string.IsNullOrWhiteSpace(env.TextPayload))
                {
                    string[] parts = env.TextPayload.Split('|');
                    if (parts.Length >= 2 &&
                        double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vDecFps) &&
                        long.TryParse(parts[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long vDecDrops))
                    {
                        Volatile.Write(ref _remoteDecoderFps, vDecFps);
                        Interlocked.Exchange(ref _remoteDecoderDropped, vDecDrops);
                        if (parts.Length >= 4 &&
                            double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vLoss) &&
                            double.TryParse(parts[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double vJit))
                        {
                            Volatile.Write(ref _remotePacketLossPercent, Math.Clamp(vLoss, 0.0, 100.0));
                            Volatile.Write(ref _remoteJitterMs, Math.Clamp(vJit, 0.0, 5000.0));
                            _viewerHasNetworkFeedback = parts.Length >= 5 && parts[4] == "1";
                            double gapPercent = -1;
                            int receivedKbps = 0;
                            if (parts.Length >= 7)
                            {
                                if (!double.TryParse(parts[5], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out gapPercent) ||
                                    !double.IsFinite(gapPercent) || gapPercent < 0 || gapPercent > 100)
                                {
                                    gapPercent = -1;
                                }
                                int.TryParse(parts[6], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out receivedKbps);
                            }
                            Volatile.Write(ref _viewerVideoGapPercent, gapPercent);
                            Volatile.Write(ref _viewerReceivedRtpKbps, Math.Clamp(receivedKbps, 0, 50_000));
                            Interlocked.Exchange(ref _viewerTelemetryTicks, Stopwatch.GetTimestamp());
                        }
                    }
                }
                break;

            case RemoteInputMessageType.MouseMove:
                if (ControlPermissionState != RemoteControlPermissionState.Enabled || !_inputInjector.IsSessionAuthorized(_sessionId))
                {
                    RecordUnauthorizedInjectionAttempt(env.SessionId);
                    return;
                }
                if (env.MouseMove is not null)
                {
                    _hostMouseQueue?.Writer.TryWrite(env.MouseMove);
                }
                break;

            case RemoteInputMessageType.MouseButton:
            case RemoteInputMessageType.MouseScroll:
            case RemoteInputMessageType.Key:
                if (ControlPermissionState != RemoteControlPermissionState.Enabled || !_inputInjector.IsSessionAuthorized(_sessionId))
                {
                    RecordUnauthorizedInjectionAttempt(env.SessionId);
                    return;
                }
                _hostDiscreteInputQueue?.Writer.TryWrite(env);
                break;
        }
    }

    private void HandleViewerIncomingControlMessage(RemoteInputEnvelope env)
    {
        switch (env.Type)
        {
            case RemoteInputMessageType.PermissionGrant:
                SetPermissionState(RemoteControlPermissionState.Enabled, env.TextPayload ?? "Host enabled remote control.");
                break;

            case RemoteInputMessageType.PermissionDeny:
                SetPermissionState(RemoteControlPermissionState.Disabled, env.TextPayload ?? "Host denied remote control.");
                break;

            case RemoteInputMessageType.PermissionRevoke:
                SetPermissionState(RemoteControlPermissionState.Revoked, env.TextPayload ?? "Host stopped remote control.");
                break;

            case RemoteInputMessageType.MonitorSync when env.Monitors is not null:
                _remoteMonitors = env.Monitors;
                _activeRemoteMonitorId = env.ActiveMonitorId ?? string.Empty;
                RemoteMonitorsUpdated?.Invoke(this, (_remoteMonitors, _activeRemoteMonitorId));
                break;
        }
    }

    private void InitializeClipboardSession(bool isHostRole, int maxClipboardTextBytes)
    {
        _clipboardCoordinator.BindSession(
            _sessionId,
            isHostRole,
            maxClipboardTextBytes,
            (bytes, ct) => _peerTransport.SendDataChannelMessageAsync(bytes, WebRtcDataChannelKind.ReliableOrdered, ct));

        _clipboardInboundQueue = Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new BoundedChannelOptions(128) { FullMode = BoundedChannelFullMode.DropWrite });
        _clipboardLoopTask = Task.Run(() => RunClipboardInboundLoopAsync(_cts.Token), _cts.Token);
    }

    private void InitializeFileTransferSession(long maxFileTransferBytes, string? stagingRoot)
    {
        string root = string.IsNullOrWhiteSpace(stagingRoot)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteX")
            : stagingRoot;

        _fileTransferManager.BindSession(
            _sessionId,
            root,
            maxFileTransferBytes,
            (bytes, ct) => _peerTransport.SendDataChannelMessageAsync(bytes, WebRtcDataChannelKind.BulkFileTransfer, ct),
            (watermark, ct) => _peerTransport.WaitForFileChannelBelowWatermarkAsync(watermark, ct));

        _fileTransferInboundQueue = Channel.CreateUnbounded<ReadOnlyMemory<byte>>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        _fileTransferLoopTask = Task.Run(() => RunFileTransferInboundLoopAsync(_cts.Token), _cts.Token);
    }

    private async Task RunFileTransferInboundLoopAsync(CancellationToken ct)
    {
        if (_fileTransferInboundQueue is null)
        {
            return;
        }

        try
        {
            await foreach (ReadOnlyMemory<byte> raw in _fileTransferInboundQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await _fileTransferManager.HandleIncomingPacketAsync(raw, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Error processing inbound file transfer packet.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }
    }

    private void InitializeAudioSession(bool isHostRole)
    {
        _audioCoordinator.BindSession(
            _sessionId,
            isHostRole,
            (bytes, ct) => _peerTransport.SendDataChannelMessageAsync(bytes, WebRtcDataChannelKind.ReliableOrdered, ct),
            (pkt, ct) => _peerTransport.SendAudioPacketAsync(pkt, ct));

        _audioInboundQueue = Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new BoundedChannelOptions(128) { FullMode = BoundedChannelFullMode.DropWrite });
        _audioLoopTask = Task.Run(() => RunAudioInboundLoopAsync(_cts.Token), _cts.Token);
    }

    private async Task RunAudioInboundLoopAsync(CancellationToken ct)
    {
        if (_audioInboundQueue is null)
        {
            return;
        }

        try
        {
            await foreach (ReadOnlyMemory<byte> raw in _audioInboundQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await _audioCoordinator.HandleIncomingControlPacketAsync(raw, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Error processing inbound audio control packet.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }
    }

    private void OnViewerAudioPacketReceived(object? sender, EncodedAudioPacket packet)
    {
        if (_disposed != 0)
        {
            return;
        }

        _audioCoordinator.HandleIncomingAudioPacket(packet);
    }

    private async Task RunClipboardInboundLoopAsync(CancellationToken ct)
    {
        if (_clipboardInboundQueue is null)
        {
            return;
        }

        try
        {
            await foreach (ReadOnlyMemory<byte> raw in _clipboardInboundQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await _clipboardCoordinator.HandleIncomingPacketAsync(raw, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Error processing inbound clipboard sync packet.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }
    }

    private void RecordRejection(InputRejectionReason reason)
    {
        if (_inputInjector is WindowsInputInjector win)
        {
            win.RecordProtocolRejection(reason == InputRejectionReason.RateLimited);
        }
        _logger.LogDebug("Rejected DataChannel packet: {Reason}", reason);
    }

    private void RecordUnauthorizedInjectionAttempt(Guid sessionId)
    {
        // Trigger fail-closed audit count safely without throwing onto WebRTC thread
        try
        {
            _ = _inputInjector.InjectScrollAsync(sessionId, new RemoteScrollEvent(0, 0), _cts.Token);
        }
        catch (UnauthorizedAccessException)
        {
            // Expected count & audit rejection
        }
    }

    private async Task RunHostMouseLoopAsync(CancellationToken ct)
    {
        if (_hostMouseQueue is null)
        {
            return;
        }

        await foreach (RemoteMouseMoveEvent move in _hostMouseQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (ControlPermissionState != RemoteControlPermissionState.Enabled || !_inputInjector.IsSessionAuthorized(_sessionId))
            {
                continue;
            }

            long t0 = Stopwatch.GetTimestamp();
            try
            {
                await _inputInjector.InjectMouseMoveAsync(_sessionId, move, ct).ConfigureAwait(false);
                RecordInputDispatchLatency(Stopwatch.GetElapsedTime(t0, Stopwatch.GetTimestamp()).TotalMilliseconds);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "Mouse injection blocked or failed.");
                InputErrorOccurred?.Invoke(this, ex.Message);
            }
        }
    }

    private async Task RunHostDiscreteInputLoopAsync(CancellationToken ct)
    {
        if (_hostDiscreteInputQueue is null)
        {
            return;
        }

        await foreach (RemoteInputEnvelope env in _hostDiscreteInputQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (ControlPermissionState != RemoteControlPermissionState.Enabled || !_inputInjector.IsSessionAuthorized(_sessionId))
            {
                continue;
            }

            long t0 = Stopwatch.GetTimestamp();
            try
            {
                switch (env.Type)
                {
                    case RemoteInputMessageType.MouseButton when env.MouseButton is not null:
                        await _inputInjector.InjectMouseButtonAsync(_sessionId, env.MouseButton, ct).ConfigureAwait(false);
                        break;
                    case RemoteInputMessageType.MouseScroll when env.MouseScroll is not null:
                        await _inputInjector.InjectScrollAsync(_sessionId, env.MouseScroll, ct).ConfigureAwait(false);
                        break;
                    case RemoteInputMessageType.Key when env.Key is not null:
                        await _inputInjector.InjectKeyAsync(_sessionId, env.Key, ct).ConfigureAwait(false);
                        break;
                }
                RecordInputDispatchLatency(Stopwatch.GetElapsedTime(t0, Stopwatch.GetTimestamp()).TotalMilliseconds);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "Input injection blocked or failed.");
                InputErrorOccurred?.Invoke(this, ex.Message);
            }
        }
    }

    private void RecordInputDispatchLatency(double ms)
    {
        _inputLatencySamples++;
        _rollingInputLatencyMs = _inputLatencySamples == 1
            ? ms
            : (_rollingInputLatencyMs * 0.8) + (ms * 0.2);
    }

    private void SetPermissionState(RemoteControlPermissionState state, string reason)
    {
        ControlPermissionState = state;
        ControlPermissionStateChanged?.Invoke(this, new RemoteControlPermissionStateChangedEventArgs(_sessionId, state, reason));
    }

    private async Task StartCapturePipelineForMonitorAsync(MonitorDescriptor targetMonitor, CancellationToken ct)
    {
        await _captureGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StartCaptureSessionLockedAsync(targetMonitor, ct).ConfigureAwait(false);
        }
        finally
        {
            _captureGate.Release();
        }
    }

    private async Task StartCaptureSessionLockedAsync(MonitorDescriptor targetMonitor, CancellationToken ct)
    {
        IScreenCaptureSession session = await _captureService.CreateSessionAsync(
            new CaptureSessionOptions(targetMonitor.MonitorId, _preferredFps, CaptureCursor: true),
            ct).ConfigureAwait(false);
        _captureSession = session;

        bool useGpuHook = _encoder is IGpuTextureEncoder &&
                          _encoder.IsGpuDirectPathActive &&
                          session is IGpuFrameSource;

        if (useGpuHook && session is IGpuFrameSource gpuSource)
        {
            _gpuEncodeQueue ??= Channel.CreateBounded<GpuFrameWorkItem>(
                new BoundedChannelOptions(2) { FullMode = BoundedChannelFullMode.DropOldest },
                dropped =>
                {
                    Interlocked.Increment(ref _encoderDropped);
                    dropped.GpuSource.ReleaseGpuTexture(dropped.Texture);
                });

            gpuSource.AttachGpuTextureConsumer((dev, tex, w, h, ticks) =>
            {
                if (!ShouldAdmitCapture())
                {
                    gpuSource.ReleaseGpuTexture(tex);
                    return;
                }

                long seq = Interlocked.Increment(ref _frameSequenceId);
                var workItem = new GpuFrameWorkItem(gpuSource, dev, tex, w, h, ticks, seq);
                if (_gpuEncodeQueue is null || !_gpuEncodeQueue.Writer.TryWrite(workItem))
                {
                    Interlocked.Increment(ref _encoderDropped);
                    gpuSource.ReleaseGpuTexture(tex);
                }
            }, suppressCpuReadback: _suppressCpuCaptureReadback);

            _gpuPipelineTask ??= Task.Run(() => RunGpuEncodeLoopAsync(_cts.Token), _cts.Token);
        }
        else
        {
            _encodeQueue ??= Channel.CreateBounded<ICapturedFrame>(
                new BoundedChannelOptions(2) { FullMode = BoundedChannelFullMode.DropOldest },
                dropped =>
                {
                    Interlocked.Increment(ref _encoderDropped);
                    dropped.Dispose();
                });

            session.FrameArrived += OnCpuCaptureFrameArrived;
            _pipelineTask ??= Task.Run(() => RunCpuEncodeLoopAsync(_cts.Token), _cts.Token);
        }

        await session.StartAsync(ct).ConfigureAwait(false);
    }

    private async Task StopCaptureSessionOnlyAsync()
    {
        if (_captureSession is not null)
        {
            _captureSession.FrameArrived -= OnCpuCaptureFrameArrived;
            if (_captureSession is IGpuFrameSource gpuSource)
            {
                gpuSource.AttachGpuTextureConsumer(null);
            }
            try { await _captureSession.StopAsync().ConfigureAwait(false); } catch { /* ignore */ }
            while (_gpuEncodeQueue?.Reader.TryRead(out GpuFrameWorkItem gpuFrame) == true)
            {
                gpuFrame.GpuSource.ReleaseGpuTexture(gpuFrame.Texture);
            }
            while (_encodeQueue?.Reader.TryRead(out ICapturedFrame? cpuFrame) == true)
            {
                cpuFrame.Dispose();
            }
            try { await _captureSession.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
            _captureSession = null;
        }
    }

    private void WireSignalingEvents(ISignalingChannel signaling, bool isHostOfferer)
    {
        _peerTransport.LocalIceCandidateGenerated += async (_, candidate) =>
        {
            try { await signaling.SendIceCandidateAsync(candidate, _cts.Token).ConfigureAwait(false); }
            catch { /* ignore on shutdown */ }
        };

        _signalingCandidateHandler = async (_, candidate) =>
        {
            if (_disposed != 0) return;
            try { await _peerTransport.AddIceCandidateAsync(candidate.Candidate, candidate.SdpMid, candidate.SdpMLineIndex, _cts.Token).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to add remote ICE candidate."); }
        };
        signaling.IceCandidateReceived += _signalingCandidateHandler;

        if (isHostOfferer)
        {
            _signalingAnswerHandler = async (_, answerSdp) =>
            {
                if (_disposed != 0) return;
                try { await _peerTransport.SetRemoteAnswerSdpAsync(answerSdp, _cts.Token).ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to apply remote SDP answer."); }
            };
            signaling.AnswerSdpReceived += _signalingAnswerHandler;
        }
        else
        {
            _signalingOfferHandler = async (_, offerSdp) =>
            {
                if (_disposed != 0) return;
                try
                {
                    string answer = await _peerTransport.AcceptOfferAndCreateAnswerSdpAsync(offerSdp, _cts.Token).ConfigureAwait(false);
                    await signaling.SendAnswerAsync(answer, _cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to negotiate SDP offer/answer on viewer.");
                }
            };
            signaling.OfferSdpReceived += _signalingOfferHandler;
        }

        signaling.ReplayPendingSignals();
    }

    private bool ShouldAdmitCapture()
    {
        int targetFps = Volatile.Read(ref _activeTargetFps);
        if (targetFps <= 0 || targetFps >= _preferredFps)
        {
            return true;
        }

        long now = Stopwatch.GetTimestamp();
        long interval = Stopwatch.Frequency / targetFps;
        long deadline = Interlocked.Read(ref _nextCaptureTicks);
        if (deadline != 0 && now < deadline - interval / 10)
        {
            return false;
        }

        // Keep the capture cadence when sampling, for example, 30 FPS at 20 FPS.
        long next = deadline == 0 || now - deadline >= interval ? now + interval : deadline + interval;
        return Interlocked.CompareExchange(ref _nextCaptureTicks, next, deadline) == deadline;
    }

    private void OnCpuCaptureFrameArrived(object? sender, ICapturedFrame frame)
    {
        if (!IsStreaming || _encodeQueue is null)
        {
            return;
        }

        if (!ShouldAdmitCapture())
        {
            return;
        }

        Interlocked.Increment(ref _frameSequenceId);
        int byteCount = frame.Stride * frame.Height;
        if (byteCount <= 0 || frame.PlaneData.Length < byteCount)
        {
            return;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(byteCount);
        frame.PlaneData.Slice(0, byteCount).CopyTo(rented);
        var owned = new ClonedFrame(rented, byteCount, frame.Width, frame.Height, frame.Stride, frame.PixelFormat, frame.CapturedAtUtc, frame.CaptureTimestampTicks);
        if (!_encodeQueue.Writer.TryWrite(owned))
        {
            Interlocked.Increment(ref _encoderDropped);
            owned.Dispose();
        }
    }

    private void OnViewerVideoPacketReceived(object? sender, EncodedVideoPacket packet)
    {
        if (_disposed != 0 || _decodeQueue is null)
        {
            return;
        }

        Interlocked.Increment(ref _frameSequenceId);

        if (Volatile.Read(ref _awaitingKeyFrame) == 1 && !packet.IsKeyFrame)
        {
            Interlocked.Increment(ref _decoderDropped);
            RequestRemoteKeyFrameAsync();
            return;
        }

        if (packet.IsKeyFrame)
        {
            Volatile.Write(ref _awaitingKeyFrame, 0);
        }

        if (_decodeQueue.Writer.TryWrite(packet))
        {
            return;
        }

        // Recovery needs a clean IDR. Clear the stale GOP and retain an arriving IDR if available.
        Volatile.Write(ref _awaitingKeyFrame, 1);
        while (_decodeQueue.Reader.TryRead(out _))
        {
            Interlocked.Increment(ref _decoderDropped);
        }

        if (!packet.IsKeyFrame || !_decodeQueue.Writer.TryWrite(packet))
        {
            Interlocked.Increment(ref _decoderDropped);
            RequestRemoteKeyFrameAsync();
        }
        else
        {
            Volatile.Write(ref _awaitingKeyFrame, 0);
        }
    }

    private void RequestRemoteKeyFrameAsync()
    {
        if (Role != WebRtcPeerRole.ViewerReceiver || _disposed != 0)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        long prev = Interlocked.Read(ref _lastKeyFrameRequestTicks);
        if (prev != 0 && Stopwatch.GetElapsedTime(prev, now).TotalMilliseconds < 250)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastKeyFrameRequestTicks, now, prev) != prev)
        {
            return;
        }

        // Send RTCP PLI immediately over RTP/UDP even if reliable DataChannel is congested
        _peerTransport.RequestKeyFrameOverRtcp();

        if (!_peerTransport.IsControlChannelOpen)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await SendControlSignalAsync(RemoteInputMessageType.RequestKeyFrame, "IDR", _cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort keyframe recovery request
            }
        });
    }

    private async Task RunGpuEncodeLoopAsync(CancellationToken ct)
    {
        if (_gpuEncodeQueue is null)
        {
            return;
        }

        try
        {
            await _peerConnectedTcs.Task.WaitAsync(ct).ConfigureAwait(false);
            Interlocked.Exchange(ref _encoderDropped, 0);
            _encoder?.RequestKeyFrame();
            bool hasEncodedSteadyFrame = false;

            await foreach (GpuFrameWorkItem item in _gpuEncodeQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    if (!_peerTransport.CanAcceptVideoFrame)
                    {
                        Interlocked.Increment(ref _pacingSkipped);
                        continue;
                    }

                    long encodeStart = Stopwatch.GetTimestamp();
                    double capToEncodeMs = hasEncodedSteadyFrame && item.Ticks > 0
                        ? Stopwatch.GetElapsedTime(item.Ticks, encodeStart).TotalMilliseconds
                        : 0;
                    if (hasEncodedSteadyFrame && capToEncodeMs is >= 0 and < 5000)
                    {
                        Volatile.Write(ref _rollingCaptureToEncodeMs,
                            UpdateEma(Volatile.Read(ref _rollingCaptureToEncodeMs), capToEncodeMs));
                    }

                    EncodedVideoPacket? packet = null;
                    await _encoderLock.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (_encoder is IGpuTextureEncoder gpuEncoder)
                        {
                            _currentWidth = _encoder.Configuration.Width > 0 ? _encoder.Configuration.Width : item.Width;
                            _currentHeight = _encoder.Configuration.Height > 0 ? _encoder.Configuration.Height : item.Height;
                            Interlocked.Increment(ref _encoderInputsWindow);
                            packet = await gpuEncoder.EncodeD3D11TextureAsync(
                                item.Device, item.Texture, item.Width, item.Height, item.Ticks, ct).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        _encoderLock.Release();
                    }

                    double encodeMs = Stopwatch.GetElapsedTime(encodeStart, Stopwatch.GetTimestamp()).TotalMilliseconds;
                    if (hasEncodedSteadyFrame)
                    {
                        Volatile.Write(ref _rollingEncodeMs, UpdateEma(Volatile.Read(ref _rollingEncodeMs), encodeMs));
                    }

                    if (packet is not null && !packet.Payload.IsEmpty)
                    {
                        hasEncodedSteadyFrame = true;
                        Interlocked.Increment(ref _encodedFramesWindow);
                        await _peerTransport.SendVideoPacketAsync(packet, ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    item.GpuSource.ReleaseGpuTexture(item.Texture);
                }
            }
        }
        finally
        {
            while (_gpuEncodeQueue.Reader.TryRead(out GpuFrameWorkItem leftover))
            {
                leftover.GpuSource.ReleaseGpuTexture(leftover.Texture);
            }
        }
    }

    private async Task RunCpuEncodeLoopAsync(CancellationToken ct)
    {
        if (_encodeQueue is null)
        {
            return;
        }

        try
        {
            await _peerConnectedTcs.Task.WaitAsync(ct).ConfigureAwait(false);
            _encoder?.RequestKeyFrame();

            await foreach (ICapturedFrame frame in _encodeQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                ICapturedFrame encodeInput = frame;
                try
                {
                    if (!_peerTransport.CanAcceptVideoFrame)
                    {
                        Interlocked.Increment(ref _pacingSkipped);
                        continue;
                    }

                    long encodeStart = Stopwatch.GetTimestamp();
                    double capToEncodeMs = frame.CaptureTimestampTicks > 0
                        ? Stopwatch.GetElapsedTime(frame.CaptureTimestampTicks, encodeStart).TotalMilliseconds : -1;
                    if (capToEncodeMs is >= 0 and < 5000)
                    {
                        Volatile.Write(ref _rollingCaptureToEncodeMs,
                            UpdateEma(Volatile.Read(ref _rollingCaptureToEncodeMs), capToEncodeMs));
                    }

                    EncodedVideoPacket? packet = null;
                    await _encoderLock.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (_encoder is not null)
                        {
                            int targetW = _encoder.Configuration.Width > 0 ? _encoder.Configuration.Width : frame.Width;
                            int targetH = _encoder.Configuration.Height > 0 ? _encoder.Configuration.Height : frame.Height;
                            _currentWidth = targetW;
                            _currentHeight = targetH;
                            Interlocked.Increment(ref _encoderInputsWindow);
                            if (_encoder is IConfiguredSizeVideoEncoder { CanScaleBgra: true } scaledEncoder)
                            {
                                // The native encoder scales while converting BGRA to NV12.
                                Volatile.Write(ref _preprocessMs, 0);
                                packet = await scaledEncoder.EncodeAtConfiguredSizeAsync(frame, ct).ConfigureAwait(false);
                            }
                            else
                            {
                                long preprocessStart = Stopwatch.GetTimestamp();
                                encodeInput = ScaleBgraIfNeeded(frame, targetW, targetH);
                                Volatile.Write(ref _preprocessMs,
                                    UpdateEma(Volatile.Read(ref _preprocessMs), Stopwatch.GetElapsedTime(preprocessStart).TotalMilliseconds));
                                packet = await _encoder.EncodeAsync(encodeInput, ct).ConfigureAwait(false);
                            }
                        }
                    }
                    finally
                    {
                        _encoderLock.Release();
                    }

                    double encodeMs = Stopwatch.GetElapsedTime(encodeStart, Stopwatch.GetTimestamp()).TotalMilliseconds;
                    Volatile.Write(ref _rollingEncodeMs, UpdateEma(Volatile.Read(ref _rollingEncodeMs), encodeMs));

                    if (packet is not null && !packet.Payload.IsEmpty)
                    {
                        Interlocked.Increment(ref _encodedFramesWindow);
                        await _peerTransport.SendVideoPacketAsync(packet, ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (!ReferenceEquals(encodeInput, frame))
                    {
                        encodeInput.Dispose();
                    }
                    frame.Dispose();
                }
            }
        }
        finally
        {
            while (_encodeQueue.Reader.TryRead(out ICapturedFrame? leftover))
            {
                leftover.Dispose();
            }
        }
    }

    private async Task RunDecodeLoopAsync(CancellationToken ct)
    {
        if (_decodeQueue is null || _decoder is null)
        {
            return;
        }

        await foreach (EncodedVideoPacket packet in _decodeQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (Volatile.Read(ref _awaitingKeyFrame) == 1 && !packet.IsKeyFrame)
            {
                Interlocked.Increment(ref _decoderDropped);
                continue;
            }

            long decodeStart = Stopwatch.GetTimestamp();
            double queueWaitMs = packet.ReceivedTimestampTicks > 0
                ? Stopwatch.GetElapsedTime(packet.ReceivedTimestampTicks, decodeStart).TotalMilliseconds
                : 0;
            if (queueWaitMs is >= 0 and < 5000)
            {
                Volatile.Write(ref _rollingDecodeQueueWaitMs,
                    UpdateEma(Volatile.Read(ref _rollingDecodeQueueWaitMs), queueWaitMs));
            }

            Interlocked.Increment(ref _decoderInputsWindow);
            ICapturedFrame? decoded = await _decoder.DecodeAsync(packet, ct).ConfigureAwait(false);
            double decodeMs = Stopwatch.GetElapsedTime(decodeStart, Stopwatch.GetTimestamp()).TotalMilliseconds;
            Volatile.Write(ref _rollingDecodeMs, UpdateEma(Volatile.Read(ref _rollingDecodeMs), decodeMs));

            if (decoded is not null)
            {
                _hasDecodedFirstFrame = true;
                _consecutiveDecodeMisses = 0;
                try
                {
                    Interlocked.Increment(ref _decodedFramesWindow);
                    _currentWidth = decoded.Width;
                    _currentHeight = decoded.Height;
                    if (decoded.ReceivedTimestampTicks > 0)
                    {
                        Volatile.Write(ref _receiveToDecodeMs, UpdateEma(Volatile.Read(ref _receiveToDecodeMs),
                            Stopwatch.GetElapsedTime(decoded.ReceivedTimestampTicks).TotalMilliseconds));
                    }
                    RemoteFrameDecoded?.Invoke(this, decoded);
                }
                finally
                {
                    decoded.Dispose();
                }
            }
            else if (_hasDecodedFirstFrame && ++_consecutiveDecodeMisses >= 5)
            {
                _consecutiveDecodeMisses = 0;
                Volatile.Write(ref _awaitingKeyFrame, 1);
                RequestRemoteKeyFrameAsync();
            }
        }
    }

    private async Task RunTelemetryLoopAsync(CancellationToken ct)
    {
        _lastStageStatsTicks = Stopwatch.GetTimestamp();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        long lastLogTicks = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    WebRtcPeerStatistics stats = await _peerTransport.GetStatisticsAsync(ct).ConfigureAwait(false);

                    long nowTicks = Stopwatch.GetTimestamp();
                    long prevTicks = Interlocked.Exchange(ref _lastStageStatsTicks, nowTicks);
                    double elapsedSec = Math.Max(0.1, Stopwatch.GetElapsedTime(prevTicks, nowTicks).TotalSeconds);

                    double encoderFps = Interlocked.Exchange(ref _encodedFramesWindow, 0) / elapsedSec;
                    double decoderFps = Interlocked.Exchange(ref _decodedFramesWindow, 0) / elapsedSec;
                    double renderFps = Interlocked.Exchange(ref _renderedFramesWindow, 0) / elapsedSec;
                    double encoderInputFps = Interlocked.Exchange(ref _encoderInputsWindow, 0) / elapsedSec;
                    double decoderInputFps = Interlocked.Exchange(ref _decoderInputsWindow, 0) / elapsedSec;
                    int queueDepth = Role == WebRtcPeerRole.HostSender
                        ? (_gpuEncodeQueue?.Reader.Count ?? 0) + (_encodeQueue?.Reader.Count ?? 0)
                        : (_decodeQueue?.Reader.Count ?? 0);

                    if (Role == WebRtcPeerRole.ViewerReceiver && _peerTransport.IsControlChannelOpen)
                    {
                        long vDrops = Interlocked.Read(ref _decoderDropped) + Interlocked.Read(ref _latestRenderDropped);
                        string payload = string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"{decoderFps:F1}|{vDrops}|{stats.PacketLossPercent:F2}|{stats.JitterMs:F2}|{(stats.HasVideoReceptionReport || stats.HasRtpJitter ? 1 : 0)}|{stats.RecentVideoGapPercent ?? -1:F2}|{stats.ReceivedRtpKbps}");
                        _ = SendControlSignalAsync(RemoteInputMessageType.ViewerTelemetry, payload, ct);
                    }

                    if (Role == WebRtcPeerRole.HostSender && stats.IceConnectionState == WebRtcIceConnectionState.Connected)
                    {
                        await _captureGate.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            if (_abr is not null)
                            {
                                long viewerTicks = Interlocked.Read(ref _viewerTelemetryTicks);
                                bool hasFreshViewerFeedback = viewerTicks != 0 && Stopwatch.GetElapsedTime(viewerTicks).TotalSeconds <= 4;
                                long totalDrops = Interlocked.Read(ref _encoderDropped) + stats.FramesDropped +
                                                  Interlocked.Read(ref _remoteDecoderDropped);
                                long dropDelta = Math.Max(0, totalDrops - _prevAbrDroppedTotal);
                                _prevAbrDroppedTotal = totalDrops;
                                double observedGaps = hasFreshViewerFeedback ? Volatile.Read(ref _viewerVideoGapPercent) : -1;
                                int receiveRateKbps = hasFreshViewerFeedback ? Volatile.Read(ref _viewerReceivedRtpKbps) : 0;
                                WebRtcPeerStatistics abrStats = stats with
                                {
                                    PacketLossPercent = observedGaps >= 0
                                        ? observedGaps
                                        : hasFreshViewerFeedback
                                            ? Math.Max(stats.PacketLossPercent, Volatile.Read(ref _remotePacketLossPercent))
                                            : stats.PacketLossPercent,
                                    // A newly received report can still describe an idle media window.
                                    JitterMs = observedGaps >= 0 && _viewerHasNetworkFeedback ? Volatile.Read(ref _remoteJitterMs) : 0
                                };
                                AdaptiveBitrateDecision decision = _abr.Evaluate(new AbrTelemetryInput(
                                    abrStats,
                                    EncoderQueueDepth: queueDepth,
                                    DroppedFramesDelta: dropDelta,
                                    DecoderFps: hasFreshViewerFeedback ? Volatile.Read(ref _remoteDecoderFps) : 0,
                                    EncoderFps: encoderFps,
                                    HasNetworkFeedback: (hasFreshViewerFeedback && _viewerHasNetworkFeedback) ||
                                        stats.HasVideoReceptionReport,
                                    ReceiverRtpKbps: observedGaps >= 0 ? receiveRateKbps : 0));
                                await ApplyAbrDecisionAsync(decision, ct).ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            _captureGate.Release();
                        }
                    }

                    double captureFps = _captureSession?.Metrics.CurrentFps ?? 0;
                    long captureDropped = _captureSession?.Metrics.FramesDropped ?? 0;
                    double capToEncodeMs = Volatile.Read(ref _rollingCaptureToEncodeMs);
                    double encodeMs = Volatile.Read(ref _rollingEncodeMs);
                    double decodeMs = Volatile.Read(ref _rollingDecodeMs);
                    double renderMs = Volatile.Read(ref _latestRenderMs);
                    long renderDropped = Interlocked.Read(ref _latestRenderDropped);
                    double actualFps = Role == WebRtcPeerRole.HostSender ? encoderFps : renderFps;

                    string adapter = Role == WebRtcPeerRole.HostSender
                        ? (_encoder?.AdapterName ?? "H.264 Encoder")
                        : (_decoder?.AdapterName ?? "H.264 Decoder");

                    bool isHw = Role == WebRtcPeerRole.HostSender
                        ? (_encoder?.IsHardwareAccelerated ?? false)
                        : (_decoder?.IsHardwareAccelerated ?? false);

                    bool isGpuDirect = Role == WebRtcPeerRole.HostSender && (_encoder?.IsGpuDirectPathActive ?? false);

                    var snapshot = new StreamingTelemetrySnapshot(
                        _peerTransport.ConnectionState,
                        _currentWidth,
                        _currentHeight,
                        actualFps,
                        stats.VideoBitrateKbps,
                        stats.PacketLossPercent,
                        stats.RoundTripTimeMs,
                        double.NaN,
                        adapter,
                        isHw,
                        isGpuDirect,
                        stats.SelectedCandidatePairType,
                        CaptureFps: captureFps,
                        EncoderFps: encoderFps,
                        RtpSendFps: stats.RtpSendFps,
                        RtpReceiveFps: stats.RtpReceiveFps,
                        DecoderFps: decoderFps,
                        RenderFps: renderFps,
                        CaptureToEncodeMs: capToEncodeMs,
                        EncodeMs: encodeMs,
                        NetworkTransitMs: double.NaN,
                        DecodeMs: decodeMs,
                        RenderMs: renderMs,
                        QueueDepth: queueDepth,
                        CaptureDropped: captureDropped,
                        EncoderDropped: Interlocked.Read(ref _encoderDropped),
                        TransportDropped: stats.FramesDropped,
                        DecoderDropped: Interlocked.Read(ref _decoderDropped),
                        RenderDropped: renderDropped,
                        JitterMs: stats.JitterMs,
                        PacketsSent: stats.PacketsSent,
                        PacketsReceived: stats.PacketsReceived,
                        LastFrameSequenceId: Interlocked.Read(ref _frameSequenceId),
                        IceGatheringState: stats.IceGatheringState,
                        IceConnectionState: stats.IceConnectionState,
                        SelectedCandidatePairDetail: stats.SelectedCandidatePairDetail,
                        ConnectionEstablishmentMs: stats.ConnectionEstablishmentMs,
                        IsTurnRelayActive: stats.IsTurnRelayActive,
                        HasVideoReceptionReport: stats.HasVideoReceptionReport,
                        HasRtpJitter: stats.HasRtpJitter,
                        ReceiveToDecodeMs: decoderFps > 0 ? Volatile.Read(ref _receiveToDecodeMs) : 0,
                        ReceiveToRenderMs: renderFps > 0 ? Volatile.Read(ref _receiveToRenderMs) : 0,
                        DecodeQueueWaitMs: decoderInputFps > 0 ? Volatile.Read(ref _rollingDecodeQueueWaitMs) : 0,
                        SourceWidth: _currentTargetMonitor?.Width ?? 0,
                        SourceHeight: _currentTargetMonitor?.Height ?? 0,
                        EncoderTargetKbps: _encoderTargetKbps,
                        EncoderConfiguredKbps: _encoder?.Configuration.TargetBitrateKbps ?? 0,
                        ActiveTargetFps: Role == WebRtcPeerRole.HostSender ? Volatile.Read(ref _activeTargetFps) : 0,
                        SendQueueDepth: stats.SendQueueDepth,
                        SendQueueWaitMs: stats.SendQueueWaitMs,
                        PacketGaps: stats.PacketGaps,
                        RtcpNacksSent: stats.RtcpNacksSent,
                        RtcpNacksReceived: stats.RtcpNacksReceived,
                        RtcpKeyFrameRequestsReceived: stats.RtcpKeyFrameRequestsReceived,
                        EncoderInputFps: encoderInputFps,
                        DecoderInputFps: decoderInputFps,
                        PreprocessMs: Volatile.Read(ref _preprocessMs),
                        ReceivedRtpKbps: stats.ReceivedRtpKbps,
                        RecentVideoGapPercent: stats.RecentVideoGapPercent,
                        PacingSkipped: Interlocked.Read(ref _pacingSkipped),
                        RtcpJitterMs: stats.RtcpJitterMs,
                        RtcpRoundTripTimeMs: stats.RtcpRoundTripTimeMs);

                    LatestTelemetry = snapshot;
                    TelemetryUpdated?.Invoke(this, snapshot);
                    if (snapshot.ConnectionState == WebRtcConnectionState.Connected &&
                        (lastLogTicks == 0 || Stopwatch.GetElapsedTime(lastLogTicks, nowTicks).TotalSeconds >= 5))
                    {
                        lastLogTicks = nowTicks;
                        _logger.LogInformation("Video telemetry for {SessionId} ({Role}): {Snapshot}", _sessionId, Role, snapshot);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Transient telemetry tick error.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on stop
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        IsStreaming = false;
        ControlPermissionState = RemoteControlPermissionState.Disabled;

        // Immediately revoke session, clipboard sync, file transfers, audio, and release held remote inputs before teardown
        _inputInjector.RevokeSession(_sessionId, "Streaming coordinator disposing.");
        _clipboardCoordinator.RevokeImmediately("Streaming coordinator disposing.");
        _fileTransferManager.RevokeAllAndCleanup("Streaming coordinator disposing.");
        _audioCoordinator.RevokeImmediately("Streaming coordinator disposing.");
        await _inputInjector.DisposeAsync().ConfigureAwait(false);

        _cts.Cancel();
        _urgentVideoNotices.Writer.TryComplete();
        if (_urgentVideoLoopTask is not null)
        {
            try { await _urgentVideoLoopTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }

        await StopCaptureSessionOnlyAsync().ConfigureAwait(false);

        _encodeQueue?.Writer.TryComplete();
        _gpuEncodeQueue?.Writer.TryComplete();
        _decodeQueue?.Writer.TryComplete();
        _hostMouseQueue?.Writer.TryComplete();
        _hostDiscreteInputQueue?.Writer.TryComplete();
        _clipboardInboundQueue?.Writer.TryComplete();
        _fileTransferInboundQueue?.Writer.TryComplete();
        _audioInboundQueue?.Writer.TryComplete();

        if (_gpuPipelineTask is not null) { try { await _gpuPipelineTask.ConfigureAwait(false); } catch { /* ignore */ } }
        if (_pipelineTask is not null) { try { await _pipelineTask.ConfigureAwait(false); } catch { /* ignore */ } }
        if (_telemetryTask is not null) { try { await _telemetryTask.ConfigureAwait(false); } catch { /* ignore */ } }
        if (_hostMouseLoopTask is not null) { try { await _hostMouseLoopTask.ConfigureAwait(false); } catch { /* ignore */ } }
        if (_hostDiscreteLoopTask is not null) { try { await _hostDiscreteLoopTask.ConfigureAwait(false); } catch { /* ignore */ } }
        if (_clipboardLoopTask is not null) { try { await _clipboardLoopTask.ConfigureAwait(false); } catch { /* ignore */ } }
        if (_fileTransferLoopTask is not null) { try { await _fileTransferLoopTask.ConfigureAwait(false); } catch { /* ignore */ } }
        if (_audioLoopTask is not null) { try { await _audioLoopTask.ConfigureAwait(false); } catch { /* ignore */ } }

        await _clipboardCoordinator.DisposeAsync().ConfigureAwait(false);
        await _fileTransferManager.DisposeAsync().ConfigureAwait(false);
        await _audioCoordinator.DisposeAsync().ConfigureAwait(false);

        if (_encoder is not null)
        {
            await _encoder.DisposeAsync().ConfigureAwait(false);
            _encoder = null;
        }

        if (_recoveryEncoder is not null && await _recoveryEncoder.ConfigureAwait(false) is { } recoveryEncoder)
        {
            await recoveryEncoder.DisposeAsync().ConfigureAwait(false);
        }

        if (_decoder is not null)
        {
            await _decoder.DisposeAsync().ConfigureAwait(false);
            _decoder = null;
        }

        if (_signaling is not null)
        {
            if (_signalingCandidateHandler is not null) _signaling.IceCandidateReceived -= _signalingCandidateHandler;
            if (_signalingAnswerHandler is not null) _signaling.AnswerSdpReceived -= _signalingAnswerHandler;
            if (_signalingOfferHandler is not null) _signaling.OfferSdpReceived -= _signalingOfferHandler;
        }

        await _peerTransport.DisposeAsync().ConfigureAwait(false);
        _captureGate.Dispose();
        _encoderLock.Dispose();
        _cts.Dispose();
    }

    internal static PreferredResolution NormalizeRequestedResolution(PreferredResolution requested)
        => requested == PreferredResolution.Auto
            ? PreferredResolution.Qhd1440p
            : Enum.IsDefined(requested) ? requested : PreferredResolution.Qhd1440p;

    public static (int Width, int Height) ResolveTargetDimensions(
        int sourceWidth,
        int sourceHeight,
        PreferredResolution preferredResolution)
        => ResolveTargetDimensions(sourceWidth, sourceHeight, preferredResolution, 1);

    private static (int Width, int Height) ResolveTargetDimensions(
        int sourceWidth, int sourceHeight, PreferredResolution preferredResolution, double scaleFactor)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            return preferredResolution switch
            {
                PreferredResolution.Hd720p => (1280, 720),
                PreferredResolution.Qhd1440p => (2560, 1440),
                PreferredResolution.Uhd4K => (3840, 2160),
                _ => (1920, 1080)
            };
        }

        (int maxW, int maxH) = preferredResolution switch
        {
            PreferredResolution.Hd720p => (1280, 720),
            PreferredResolution.Fhd1080p => (1920, 1080),
            PreferredResolution.Qhd1440p => (2560, 1440),
            PreferredResolution.Uhd4K => (3840, 2160),
            _ => (sourceWidth, sourceHeight)
        };

        double scale = Math.Min(1.0, Math.Min((double)maxW / sourceWidth, (double)maxH / sourceHeight)) * scaleFactor;
        int targetW = Math.Max(2, ((int)Math.Round(sourceWidth * scale)) & ~1);
        int targetH = Math.Max(2, ((int)Math.Round(sourceHeight * scale)) & ~1);
        return (targetW, targetH);
    }

    private static double UpdateEma(double current, double sample)
        => current <= 0 ? sample : (current * 0.8) + (sample * 0.2);

    private static ICapturedFrame ScaleBgraIfNeeded(ICapturedFrame src, int targetW, int targetH)
    {
        if (src.Width == targetW && src.Height == targetH)
        {
            return src;
        }

        int dstStride = targetW * 4;
        int dstSize = dstStride * targetH;
        byte[] dst = ArrayPool<byte>.Shared.Rent(dstSize);
        ReadOnlySpan<byte> srcBytes = src.PlaneData.Span;
        Span<byte> dstBytes = dst.AsSpan(0, dstSize);
        int srcStride = src.Stride;
        int srcW = src.Width;
        int srcH = src.Height;
        int maxSrcX = Math.Max(0, srcW - 1);
        int maxSrcY = Math.Max(0, srcH - 1);
        int denomX = Math.Max(1, targetW - 1);
        int denomY = Math.Max(1, targetH - 1);

        // Precompute X lookup indices & weights once per scale operation to keep 1080p->720p bilinear fast
        int[] sx0Arr = new int[targetW];
        int[] sx1Arr = new int[targetW];
        int[] wx1Arr = new int[targetW];
        for (int x = 0; x < targetW; x++)
        {
            long fxFp = ((long)x * ((long)maxSrcX << 16)) / denomX;
            int sx0 = (int)(fxFp >> 16);
            sx0Arr[x] = sx0;
            sx1Arr[x] = Math.Min(sx0 + 1, maxSrcX);
            wx1Arr[x] = (int)((fxFp & 0xFFFF) >> 8);
        }

        for (int y = 0; y < targetH; y++)
        {
            long fyFp = ((long)y * ((long)maxSrcY << 16)) / denomY;
            int sy0 = (int)(fyFp >> 16);
            int sy1 = Math.Min(sy0 + 1, maxSrcY);
            int wy1 = (int)((fyFp & 0xFFFF) >> 8);
            int wy0 = 256 - wy1;

            int row0Off = sy0 * srcStride;
            int row1Off = sy1 * srcStride;
            int dstRowOff = y * dstStride;

            for (int x = 0; x < targetW; x++)
            {
                int sx0Off = sx0Arr[x] * 4;
                int sx1Off = sx1Arr[x] * 4;
                int wx1 = wx1Arr[x];
                int wx0 = 256 - wx1;

                int w00 = (wx0 * wy0) >> 8;
                int w01 = (wx1 * wy0) >> 8;
                int w10 = (wx0 * wy1) >> 8;
                int w11 = (wx1 * wy1) >> 8;

                int i00 = row0Off + sx0Off;
                int i01 = row0Off + sx1Off;
                int i10 = row1Off + sx0Off;
                int i11 = row1Off + sx1Off;
                int di = dstRowOff + (x * 4);

                dstBytes[di] = (byte)((srcBytes[i00] * w00 + srcBytes[i01] * w01 + srcBytes[i10] * w10 + srcBytes[i11] * w11 + 128) >> 8);
                dstBytes[di + 1] = (byte)((srcBytes[i00 + 1] * w00 + srcBytes[i01 + 1] * w01 + srcBytes[i10 + 1] * w10 + srcBytes[i11 + 1] * w11 + 128) >> 8);
                dstBytes[di + 2] = (byte)((srcBytes[i00 + 2] * w00 + srcBytes[i01 + 2] * w01 + srcBytes[i10 + 2] * w10 + srcBytes[i11 + 2] * w11 + 128) >> 8);
                dstBytes[di + 3] = 255;
            }
        }

        return new ClonedFrame(dst, dstSize, targetW, targetH, dstStride, src.PixelFormat, src.CapturedAtUtc, src.CaptureTimestampTicks);
    }

    private sealed class ClonedFrame(
        byte[] rentedBytes,
        int validLength,
        int width,
        int height,
        int stride,
        FramePixelFormat format,
        DateTimeOffset capturedAtUtc,
        long captureTimestampTicks) : ICapturedFrame
    {
        private byte[]? _buffer = rentedBytes;

        public int Width => width;
        public int Height => height;
        public int Stride => stride;
        public FramePixelFormat PixelFormat => format;
        public DateTimeOffset CapturedAtUtc => capturedAtUtc;
        public long CaptureTimestampTicks => captureTimestampTicks;
        public ReadOnlyMemory<byte> PlaneData => _buffer is null ? ReadOnlyMemory<byte>.Empty : _buffer.AsMemory(0, validLength);

        public void Dispose()
        {
            byte[]? buf = Interlocked.Exchange(ref _buffer, null);
            if (buf is not null)
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }
}
