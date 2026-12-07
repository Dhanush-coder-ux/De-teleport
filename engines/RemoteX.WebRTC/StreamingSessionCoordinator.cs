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
    private readonly SemaphoreSlim _encoderLock = new(1, 1);
    private readonly TaskCompletionSource _peerConnectedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private IScreenCaptureSession? _captureSession;
    private IVideoEncoder? _encoder;
    private IVideoDecoder? _decoder;
    private AdaptiveBitrateController? _abr;
    private ISignalingChannel? _signaling;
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
    private long _lastAcceptedCaptureTicks;
    private double _remoteDecoderFps;
    private double _remotePacketLossPercent;
    private double _remoteJitterMs;
    private long _remoteDecoderDropped;
    private long _prevAbrDroppedTotal;

    private ulong _outgoingMouseSeq;
    private ulong _outgoingControlSeq;
    private long _lastMouseSentTicks;
    private readonly Lock _sendSeqLock = new();

    private int _currentWidth;
    private int _currentHeight;
    private double _rollingEndToEndLatencyMs;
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
    private long _decoderDropped;
    private int _awaitingKeyFrame;
    private long _lastKeyFrameRequestTicks;
    private bool _hasDecodedFirstFrame;
    private int _consecutiveDecodeMisses;
    private uint _lastViewerVideoRtpTimestamp;
    private bool _hasViewerVideoRtpTimestamp;

    private double _latestRenderFps;
    private double _latestRenderMs;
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
    public WebRtcPeerRole Role { get; private set; }
    public Guid SessionId => _sessionId;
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

    public void RecordRenderMetrics(double renderFps, double renderMs, long renderDropped)
    {
        Volatile.Write(ref _latestRenderFps, renderFps);
        Volatile.Write(ref _latestRenderMs, renderMs);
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
        => _clipboardCoordinator.RevokeSyncAsync(reason, cancellationToken);

    public Task SetLocalClipboardPausedAsync(bool paused, CancellationToken cancellationToken = default)
        => _clipboardCoordinator.SetLocalPauseAsync(paused, cancellationToken);

    public Task RequestAudioAsync(CancellationToken cancellationToken = default)
        => _audioCoordinator.RequestAudioAsync(cancellationToken);

    public Task GrantAudioAsync(string reason = "Explicitly allowed by host.", CancellationToken cancellationToken = default)
        => _audioCoordinator.GrantAudioAsync(reason, cancellationToken);

    public Task DenyAudioAsync(string reason = "Remote system audio denied by host.", CancellationToken cancellationToken = default)
        => _audioCoordinator.DenyAudioAsync(reason, cancellationToken);

    public Task RevokeAudioAsync(string reason = "Remote system audio stopped.", CancellationToken cancellationToken = default)
        => _audioCoordinator.RevokeAudioAsync(reason, cancellationToken);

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
        WireTransportEvents();
        WireSignalingEvents(signaling, isHostOfferer: true);

        _encoder = _codecFactory.CreateEncoder(new VideoEncoderConfig(
            VideoCodecKind.H264,
            encodeWidth,
            encodeHeight,
            (int)preferredFps,
            _abr.CurrentBitrateKbps,
            PreferHardwareAcceleration: true));

        _peerTransport.KeyFrameRequested += (_, _) => _encoder?.RequestKeyFrame();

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
        string? fileTransferStagingRoot = null)
    {
        ArgumentNullException.ThrowIfNull(approvedSession);
        ArgumentNullException.ThrowIfNull(signaling);

        if (!approvedSession.IsActive)
        {
            throw new InvalidOperationException("Cannot start viewer streaming without an active approved session.");
        }

        Role = WebRtcPeerRole.ViewerReceiver;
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
            new BoundedChannelOptions(12) { FullMode = BoundedChannelFullMode.DropOldest },
            dropped =>
            {
                Interlocked.Increment(ref _decoderDropped);
                Volatile.Write(ref _awaitingKeyFrame, 1);
                RequestRemoteKeyFrameAsync();
            });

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
            (int encodeWidth, int encodeHeight) = ResolveTargetDimensions(newMonitor.Width, newMonitor.Height, _preferredResolution);

            await _encoderLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_encoder is not null &&
                    (_encoder.Configuration.Width != encodeWidth || _encoder.Configuration.Height != encodeHeight))
                {
                    await _encoder.DisposeAsync().ConfigureAwait(false);
                    int bitrate = _abr?.CurrentBitrateKbps ?? 5000;
                    _encoder = _codecFactory.CreateEncoder(new VideoEncoderConfig(
                        VideoCodecKind.H264,
                        encodeWidth,
                        encodeHeight,
                        _preferredFps,
                        bitrate,
                        PreferHardwareAcceleration: true));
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

    public async Task UpdateStreamQualityAsync(
        PreferredResolution preferredResolution,
        PreferredFrameRate preferredFps,
        VideoQualityPreset qualityPreset,
        CancellationToken cancellationToken = default)
    {
        if (Role != WebRtcPeerRole.HostSender || _disposed != 0 || _currentTargetMonitor is null)
        {
            return;
        }

        await _captureGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _preferredResolution = preferredResolution;
            _activeAbrResolution = preferredResolution;
            _preferredFps = (int)preferredFps;
            _activeTargetFps = _preferredFps;
            _qualityPreset = qualityPreset;
            _abr = new AdaptiveBitrateController(preferredResolution, preferredFps, qualityPreset);

            (int targetW, int targetH) = ResolveTargetDimensions(
                _currentTargetMonitor.Width,
                _currentTargetMonitor.Height,
                preferredResolution);

            bool needRecreate = _encoder is null ||
                                _encoder.Configuration.Width != targetW ||
                                _encoder.Configuration.Height != targetH ||
                                _encoder.Configuration.TargetFps != _preferredFps;

            if (needRecreate)
            {
                await StopCaptureSessionOnlyAsync().ConfigureAwait(false);

                await _encoderLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (_encoder is not null)
                    {
                        await _encoder.DisposeAsync().ConfigureAwait(false);
                    }

                    _encoder = _codecFactory.CreateEncoder(new VideoEncoderConfig(
                        VideoCodecKind.H264,
                        targetW,
                        targetH,
                        _preferredFps,
                        _abr.CurrentBitrateKbps,
                        PreferHardwareAcceleration: true));
                    _currentWidth = targetW;
                    _currentHeight = targetH;
                }
                finally
                {
                    _encoderLock.Release();
                }

                await StartCaptureSessionLockedAsync(_currentTargetMonitor, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _encoder?.UpdateBitrate(_abr.CurrentBitrateKbps);
                _encoder?.RequestKeyFrame();
            }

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

        _inputInjector.AuthorizeSession(_sessionId, reason);
        SetPermissionState(RemoteControlPermissionState.Enabled, reason);
        await SendControlSignalAsync(RemoteInputMessageType.PermissionGrant, reason, cancellationToken).ConfigureAwait(false);
    }

    public async Task DenyRemoteControlAsync(string reason = "Denied by host.", CancellationToken cancellationToken = default)
    {
        if (Role != WebRtcPeerRole.HostSender || _sessionId == Guid.Empty)
        {
            return;
        }

        _inputInjector.RevokeSession(_sessionId, reason);
        SetPermissionState(RemoteControlPermissionState.Disabled, reason);
        await SendControlSignalAsync(RemoteInputMessageType.PermissionDeny, reason, cancellationToken).ConfigureAwait(false);
    }

    public async Task RevokeRemoteControlAsync(string reason = "Remote control stopped by host.", CancellationToken cancellationToken = default)
    {
        if (_sessionId == Guid.Empty)
        {
            return;
        }

        _inputInjector.RevokeSession(_sessionId, reason);
        await _inputInjector.ReleaseAllHeldInputsAsync(_sessionId, cancellationToken).ConfigureAwait(false);
        SetPermissionState(RemoteControlPermissionState.Revoked, reason);

        if (_peerTransport.IsControlChannelOpen)
        {
            await SendControlSignalAsync(RemoteInputMessageType.PermissionRevoke, reason, cancellationToken).ConfigureAwait(false);
        }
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

        long now = Stopwatch.GetTimestamp();
        ulong seq;
        lock (_sendSeqLock)
        {
            if (!bypassRateLimit && Stopwatch.GetElapsedTime(_lastMouseSentTicks, now).TotalMilliseconds < 7.0)
            {
                return ValueTask.CompletedTask;
            }

            _lastMouseSentTicks = now;
            seq = ++_outgoingMouseSeq;
        }

        byte[] payload = RemoteInputProtocol.EncodeMouseMove(_sessionId, seq, moveEvent, now);
        return _peerTransport.SendDataChannelMessageAsync(payload, WebRtcDataChannelKind.LowLatencyUnordered, cancellationToken);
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

        // Milestone scope: clamp selectable UI resolutions cleanly to 720p or 1080p
        PreferredResolution clampedRes = resolution == PreferredResolution.Fhd1080p
            ? PreferredResolution.Fhd1080p
            : PreferredResolution.Hd720p;
        PreferredFrameRate clampedFps = frameRate == PreferredFrameRate.Fps60
            ? PreferredFrameRate.Fps60
            : PreferredFrameRate.Fps30;

        if (Role == WebRtcPeerRole.HostSender)
        {
            await UpdateStreamQualityAsync(clampedRes, clampedFps, qualityPreset, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_peerTransport.IsControlChannelOpen)
        {
            string spec = $"{clampedRes}|{clampedFps}|{qualityPreset}";
            await SendControlSignalAsync(RemoteInputMessageType.SelectStreamQuality, spec, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ApplyAbrResolutionSwitchAsync(PreferredResolution targetRes, CancellationToken ct)
    {
        if (Role != WebRtcPeerRole.HostSender || _disposed != 0 || _currentTargetMonitor is null)
        {
            return;
        }

        await _captureGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_currentTargetMonitor is null || _disposed != 0 || _activeAbrResolution == targetRes)
            {
                return;
            }

            (int targetW, int targetH) = ResolveTargetDimensions(
                _currentTargetMonitor.Width,
                _currentTargetMonitor.Height,
                targetRes);

            _activeAbrResolution = targetRes;
            if (_encoder is not null &&
                (_encoder.Configuration.Width != targetW || _encoder.Configuration.Height != targetH))
            {
                await _encoderLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (_encoder is not null)
                    {
                        await _encoder.DisposeAsync().ConfigureAwait(false);
                    }

                    int bitrate = _abr?.CurrentBitrateKbps ?? 2400;
                    _encoder = _codecFactory.CreateEncoder(new VideoEncoderConfig(
                        VideoCodecKind.H264,
                        targetW,
                        targetH,
                        _preferredFps,
                        bitrate,
                        PreferHardwareAcceleration: true));
                    _currentWidth = targetW;
                    _currentHeight = targetH;
                    _encoder.RequestKeyFrame();
                }
                finally
                {
                    _encoderLock.Release();
                }

                _logger.LogInformation(
                    "ABR switched stream resolution to {Resolution} ({Width}x{Height}) without restarting capture.",
                    targetRes, targetW, targetH);
            }
        }
        finally
        {
            _captureGate.Release();
        }
    }

    private ValueTask SendControlSignalAsync(RemoteInputMessageType type, string? text, CancellationToken ct)
    {
        ulong seq = NextControlSequence();
        byte[] payload = RemoteInputProtocol.EncodeControlSignal(type, _sessionId, seq, text, Stopwatch.GetTimestamp());
        return _peerTransport.SendDataChannelMessageAsync(payload, WebRtcDataChannelKind.ReliableOrdered, ct);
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
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Monitor sync failed on channel open.");
                }
            }
            else if (isOpen && Role == WebRtcPeerRole.ViewerReceiver)
            {
                RequestRemoteKeyFrameAsync();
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
                _inputInjector.RevokeSession(_sessionId, env.TextPayload ?? "Released by viewer.");
                SetPermissionState(RemoteControlPermissionState.Disabled, "Viewer released remote control.");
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
                        PreferredResolution safeRes = reqRes == PreferredResolution.Fhd1080p
                            ? PreferredResolution.Fhd1080p
                            : PreferredResolution.Hd720p;
                        PreferredFrameRate safeFps = reqFps == PreferredFrameRate.Fps60
                            ? PreferredFrameRate.Fps60
                            : PreferredFrameRate.Fps30;
                        _ = Task.Run(() => UpdateStreamQualityAsync(safeRes, safeFps, reqPreset, _cts.Token), _cts.Token);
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
                int targetFps = Volatile.Read(ref _activeTargetFps);
                if (targetFps > 0 && targetFps < _preferredFps)
                {
                    long prev = Interlocked.Read(ref _lastAcceptedCaptureTicks);
                    long now = Stopwatch.GetTimestamp();
                    long minTicks = (Stopwatch.Frequency / targetFps) * 88 / 100;
                    if (prev != 0 && (now - prev) < minTicks)
                    {
                        gpuSource.ReleaseGpuTexture(tex);
                        return;
                    }
                    Interlocked.Exchange(ref _lastAcceptedCaptureTicks, now);
                }

                long seq = Interlocked.Increment(ref _frameSequenceId);
                var workItem = new GpuFrameWorkItem(gpuSource, dev, tex, w, h, ticks, seq);
                if (_gpuEncodeQueue is null || !_gpuEncodeQueue.Writer.TryWrite(workItem))
                {
                    Interlocked.Increment(ref _encoderDropped);
                    gpuSource.ReleaseGpuTexture(tex);
                }
            }, suppressCpuReadback: _suppressCpuCaptureReadback);

            _pipelineTask ??= Task.Run(() => RunGpuEncodeLoopAsync(_cts.Token), _cts.Token);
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

        signaling.IceCandidateReceived += async (_, candidate) =>
        {
            try { await _peerTransport.AddIceCandidateAsync(candidate.Candidate, candidate.SdpMid, candidate.SdpMLineIndex, _cts.Token).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Failed to add remote ICE candidate."); }
        };

        if (isHostOfferer)
        {
            signaling.AnswerSdpReceived += async (_, answerSdp) =>
            {
                try { await _peerTransport.SetRemoteAnswerSdpAsync(answerSdp, _cts.Token).ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to apply remote SDP answer."); }
            };
        }
        else
        {
            signaling.OfferSdpReceived += async (_, offerSdp) =>
            {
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
        }

        signaling.ReplayPendingSignals();
    }

    private void OnCpuCaptureFrameArrived(object? sender, ICapturedFrame frame)
    {
        if (!IsStreaming || _encodeQueue is null)
        {
            return;
        }

        int targetFps = Volatile.Read(ref _activeTargetFps);
        if (targetFps > 0 && targetFps < _preferredFps)
        {
            long prev = Interlocked.Read(ref _lastAcceptedCaptureTicks);
            long now = Stopwatch.GetTimestamp();
            long minTicks = (Stopwatch.Frequency / targetFps) * 88 / 100;
            if (prev != 0 && (now - prev) < minTicks)
            {
                return;
            }
            Interlocked.Exchange(ref _lastAcceptedCaptureTicks, now);
        }

        Interlocked.Increment(ref _frameSequenceId);
        int byteCount = frame.Stride * frame.Height;
        if (byteCount <= 0 || frame.PlaneData.Length < byteCount)
        {
            return;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(byteCount);
        frame.PlaneData.Slice(0, byteCount).CopyTo(rented);
        var owned = new ClonedFrame(rented, byteCount, frame.Width, frame.Height, frame.Stride, frame.PixelFormat, frame.CapturedAtUtc);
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

        uint curRtp = unchecked((uint)packet.TimestampRtp);
        if (_hasViewerVideoRtpTimestamp && !packet.IsKeyFrame)
        {
            uint rtpGap = unchecked(curRtp - _lastViewerVideoRtpTimestamp);
            if (rtpGap > 18_000 && rtpGap < 900_000)
            {
                // Significant frame loss across WAN/TURN: request clean IDR recovery proactively
                RequestRemoteKeyFrameAsync();
            }
        }
        _lastViewerVideoRtpTimestamp = curRtp;
        _hasViewerVideoRtpTimestamp = true;

        if (Volatile.Read(ref _awaitingKeyFrame) == 1)
        {
            if (packet.IsKeyFrame)
            {
                Volatile.Write(ref _awaitingKeyFrame, 0);
            }
            else
            {
                Interlocked.Increment(ref _decoderDropped);
                RequestRemoteKeyFrameAsync();
                return;
            }
        }

        if (!_decodeQueue.Writer.TryWrite(packet))
        {
            Interlocked.Increment(ref _decoderDropped);
            Volatile.Write(ref _awaitingKeyFrame, 1);
            RequestRemoteKeyFrameAsync();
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
                    long encodeStart = Stopwatch.GetTimestamp();
                    double capToEncodeMs = (DateTimeOffset.UtcNow - frame.CapturedAtUtc).TotalMilliseconds;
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
                            encodeInput = ScaleBgraIfNeeded(frame, targetW, targetH);
                            _currentWidth = encodeInput.Width;
                            _currentHeight = encodeInput.Height;
                            packet = await _encoder.EncodeAsync(encodeInput, ct).ConfigureAwait(false);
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
            double queueWaitMs = packet.CaptureTimestampTicks > 0
                ? Stopwatch.GetElapsedTime(packet.CaptureTimestampTicks, decodeStart).TotalMilliseconds
                : 0;
            if (queueWaitMs is >= 0 and < 5000)
            {
                Volatile.Write(ref _rollingDecodeQueueWaitMs,
                    UpdateEma(Volatile.Read(ref _rollingDecodeQueueWaitMs), queueWaitMs));
            }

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
                    _rollingEndToEndLatencyMs = decodeMs + Math.Max(0, queueWaitMs);
                    RemoteFrameDecoded?.Invoke(this, decoded);
                }
                finally
                {
                    decoded.Dispose();
                }
            }
            else if (_hasDecodedFirstFrame && ++_consecutiveDecodeMisses >= 2)
            {
                _consecutiveDecodeMisses = 0;
                Volatile.Write(ref _awaitingKeyFrame, 1);
                RequestRemoteKeyFrameAsync();
            }
        }
    }

    private async Task RunTelemetryLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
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
                int queueDepth = Role == WebRtcPeerRole.HostSender
                    ? (_gpuEncodeQueue?.Reader.Count ?? _encodeQueue?.Reader.Count ?? 0)
                    : (_decodeQueue?.Reader.Count ?? 0);

                if (Role == WebRtcPeerRole.ViewerReceiver && _peerTransport.IsControlChannelOpen)
                {
                    long vDrops = Interlocked.Read(ref _decoderDropped) + Interlocked.Read(ref _latestRenderDropped);
                    string payload = string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"{decoderFps:F1}|{vDrops}|{stats.PacketLossPercent:F2}|{stats.JitterMs:F2}");
                    _ = SendControlSignalAsync(RemoteInputMessageType.ViewerTelemetry, payload, ct);
                }

                if (Role == WebRtcPeerRole.HostSender && _abr is not null && _encoder is not null)
                {
                    long totalDrops = Interlocked.Read(ref _encoderDropped) + stats.FramesDropped + Interlocked.Read(ref _remoteDecoderDropped);
                    long dropDelta = Math.Max(0, totalDrops - _prevAbrDroppedTotal);
                    _prevAbrDroppedTotal = totalDrops;

                    double effectiveLoss = Math.Max(stats.PacketLossPercent, Volatile.Read(ref _remotePacketLossPercent));
                    double effectiveJitter = Math.Max(stats.JitterMs, Volatile.Read(ref _remoteJitterMs));
                    WebRtcPeerStatistics abrStats = stats with
                    {
                        PacketLossPercent = effectiveLoss,
                        JitterMs = effectiveJitter
                    };

                    AdaptiveBitrateDecision decision = _abr.Evaluate(new AbrTelemetryInput(
                        abrStats,
                        EncoderQueueDepth: queueDepth,
                        DroppedFramesDelta: dropDelta,
                        DecoderFps: Volatile.Read(ref _remoteDecoderFps),
                        EncoderFps: encoderFps));

                    _encoder.UpdateBitrate(decision.TargetBitrateKbps);
                    Volatile.Write(ref _activeTargetFps, decision.TargetFps);

                    if (_preferredResolution == PreferredResolution.Fhd1080p &&
                        decision.RecommendedResolution != _activeAbrResolution &&
                        _currentTargetMonitor is not null)
                    {
                        PreferredResolution nextRes = decision.RecommendedResolution;
                        _ = Task.Run(() => ApplyAbrResolutionSwitchAsync(nextRes, _cts.Token), _cts.Token);
                    }
                }

                double captureFps = _captureSession?.Metrics.CurrentFps ?? 0;
                long captureDropped = _captureSession?.Metrics.FramesDropped ?? 0;
                double capToEncodeMs = Volatile.Read(ref _rollingCaptureToEncodeMs);
                double encodeMs = Volatile.Read(ref _rollingEncodeMs);
                double decodeMs = Volatile.Read(ref _rollingDecodeMs);
                double renderFps = Volatile.Read(ref _latestRenderFps);
                double renderMs = Volatile.Read(ref _latestRenderMs);
                long renderDropped = Interlocked.Read(ref _latestRenderDropped);
                double networkTransitMs = stats.RoundTripTimeMs * 0.5;

                double actualFps = Role == WebRtcPeerRole.HostSender
                    ? (encoderFps > 0 ? encoderFps : captureFps)
                    : (renderFps > 0 ? renderFps : decoderFps);

                double endToEndMs = Role == WebRtcPeerRole.HostSender
                    ? capToEncodeMs + encodeMs + networkTransitMs
                    : networkTransitMs + Volatile.Read(ref _rollingDecodeQueueWaitMs) + decodeMs + renderMs;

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
                    endToEndMs,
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
                    NetworkTransitMs: networkTransitMs,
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
                    IsTurnRelayActive: stats.IsTurnRelayActive);

                    LatestTelemetry = snapshot;
                    TelemetryUpdated?.Invoke(this, snapshot);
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

        await StopCaptureSessionOnlyAsync().ConfigureAwait(false);

        _encodeQueue?.Writer.TryComplete();
        _gpuEncodeQueue?.Writer.TryComplete();
        _decodeQueue?.Writer.TryComplete();
        _hostMouseQueue?.Writer.TryComplete();
        _hostDiscreteInputQueue?.Writer.TryComplete();
        _clipboardInboundQueue?.Writer.TryComplete();
        _fileTransferInboundQueue?.Writer.TryComplete();
        _audioInboundQueue?.Writer.TryComplete();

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

        if (_decoder is not null)
        {
            await _decoder.DisposeAsync().ConfigureAwait(false);
            _decoder = null;
        }

        await _peerTransport.DisposeAsync().ConfigureAwait(false);
        _captureGate.Dispose();
        _encoderLock.Dispose();
        _cts.Dispose();
    }

    public static (int Width, int Height) ResolveTargetDimensions(
        int sourceWidth,
        int sourceHeight,
        PreferredResolution preferredResolution)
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

        if (sourceWidth <= maxW && sourceHeight <= maxH)
        {
            return (Math.Max(2, sourceWidth & ~1), Math.Max(2, sourceHeight & ~1));
        }

        double scale = Math.Min((double)maxW / sourceWidth, (double)maxH / sourceHeight);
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

        return new ClonedFrame(dst, dstSize, targetW, targetH, dstStride, src.PixelFormat, src.CapturedAtUtc);
    }

    private sealed class ClonedFrame(
        byte[] rentedBytes,
        int validLength,
        int width,
        int height,
        int stride,
        FramePixelFormat format,
        DateTimeOffset capturedAtUtc) : ICapturedFrame
    {
        private byte[]? _buffer = rentedBytes;

        public int Width => width;
        public int Height => height;
        public int Stride => stride;
        public FramePixelFormat PixelFormat => format;
        public DateTimeOffset CapturedAtUtc => capturedAtUtc;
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
