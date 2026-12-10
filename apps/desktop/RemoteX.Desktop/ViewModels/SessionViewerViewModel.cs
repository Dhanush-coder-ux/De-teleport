using System.Buffers;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RemoteX.Capture.Windows;
using RemoteX.Codec;
using RemoteX.Contracts.Engines;
using RemoteX.Contracts.Services;
using RemoteX.Desktop.Services;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using RemoteX.Infrastructure.Storage;
using RemoteX.WebRTC;
using RemoteX.WebRTC.Signaling;

namespace RemoteX.Desktop.ViewModels;

public sealed record MonitorOptionItem(MonitorDescriptor Monitor)
{
    public string DisplayLabel => Monitor.IsPrimary
        ? $"{Monitor.FriendlyName} ({Monitor.Width}×{Monitor.Height}) [Primary]"
        : $"{Monitor.FriendlyName} ({Monitor.Width}×{Monitor.Height})";

    public override string ToString() => DisplayLabel;
}

public sealed partial class SessionViewerViewModel : ViewModelBase
{
    private readonly IConnectionRequestService _requestService;
    private readonly IConnectionStateService _stateService;
    private readonly ISettingsService _settingsService;
    private readonly IWindowStateService _windowStateService;
    private readonly IMonitorProvider _monitorProvider;
    private readonly IScreenCaptureService _captureService;
    private readonly IServiceProvider _serviceProvider;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SessionViewerViewModel> _logger;
    private readonly Action<string, bool> _toastAction;

    private ConnectionSession? _session;
    private IScreenCaptureSession? _captureSession;
    private ISignalingChannel? _lanSignaling;
    private StreamingSessionCoordinator? _streamingCoordinator;
    private LocalMp4ScreenRecorder? _localRecorder;
    private readonly Lock _recorderSync = new();
    private readonly HashSet<Guid> _recordedHistorySessionIds = [];

    private sealed record PendingRenderFrame(byte[] Buffer, int Width, int Height, int Stride, long ReceivedTimestampTicks);

    // Lock-free single-slot pooled handoff + double-buffered WriteableBitmap so Skia never reads while we blit
    private PendingRenderFrame? _pendingRenderFrame;
    private WriteableBitmap? _bitmapSlotA;
    private WriteableBitmap? _bitmapSlotB;
    private Vector _videoBitmapDpi = new(96, 96);
    private bool _useSlotBNext;
    private int _renderScheduled;
    private double _rollingRenderMs;
    private long _renderDroppedFrames;

    [ObservableProperty]
    private string _remoteDeviceId = "Local Host Preview";

    [ObservableProperty]
    private string _remoteDisplayName = "Local Capture Preview";

    [ObservableProperty]
    private string _directionLabel = "Milestone 2 Local Capture";

    [ObservableProperty]
    private string _statusLabel = "Local Preview Ready";

    [ObservableProperty]
    private string _resolutionIndicator = "No frame";

    [ObservableProperty]
    private string _fpsIndicator = "0.0 FPS";

    [ObservableProperty]
    private string _bitrateIndicator = "0 kbps";

    [ObservableProperty]
    private string _packetLossIndicator = "0.0%";

    [ObservableProperty]
    private string _rttIndicator = "0 ms";

    [ObservableProperty]
    private string _jitterIndicator = "0.0 ms";

    [ObservableProperty]
    private string _connectionTypeIndicator = "Pending";

    [ObservableProperty]
    private string _qualityIndicator = "Idle";

    [ObservableProperty]
    private string _captureStatusText = "Idle — select a monitor and click Start Capture";

    [ObservableProperty]
    private string _capturePerformanceDetail = "Frames: 0 · Dropped: 0 · Latency: 0.0 ms";

    [ObservableProperty]
    private string _stageDiagnosticsDetail = "Stages: Idle";

    [ObservableProperty]
    private string _durationText = "00:00";

    [ObservableProperty]
    private bool _isFullScreen;

    [ObservableProperty]
    private bool _isDisplaySettingsOpen;

    [ObservableProperty]
    private bool _isMockSession;

    [ObservableProperty]
    private bool _isCapturing;

    [ObservableProperty]
    private bool _isStreaming;

    [ObservableProperty]
    private bool _hasStreamingChannel;

    [ObservableProperty]
    private bool _canUseLocalCapture = true;

    [ObservableProperty]
    private bool _hasCapturedFrame;

    [ObservableProperty]
    private bool _hasActiveRemoteSession;

    [ObservableProperty]
    private WriteableBitmap? _previewBitmap;

    [ObservableProperty]
    private long _frameSequence;

    [ObservableProperty]
    private MonitorOptionItem? _selectedMonitor;

    [ObservableProperty]
    private PreferredResolution _selectedResolution;

    [ObservableProperty]
    private PreferredFrameRate _selectedFrameRate;

    [ObservableProperty]
    private VideoQualityPreset _selectedQualityPreset;

    [ObservableProperty]
    private RemoteControlPermissionState _controlPermissionState = RemoteControlPermissionState.Disabled;

    [ObservableProperty]
    private string _controlStatusLabel = "View Only (Control Disabled)";

    [ObservableProperty]
    private bool _isHostSession;

    [ObservableProperty]
    private bool _isViewerSession;

    [ObservableProperty]
    private bool _isControlEnabled;

    [ObservableProperty]
    private bool _isControlRequested;

    [ObservableProperty]
    private ClipboardSyncState _clipboardPermissionState = ClipboardSyncState.Disabled;

    [ObservableProperty]
    private string _clipboardStatusLabel = "Clipboard Off";

    [ObservableProperty]
    private bool _isClipboardEnabled;

    [ObservableProperty]
    private bool _isClipboardRequested;

    [ObservableProperty]
    private RemoteAudioShareState _audioPermissionState = RemoteAudioShareState.Disabled;

    [ObservableProperty]
    private string _audioStatusLabel = "Audio Off";

    [ObservableProperty]
    private bool _isAudioEnabled;

    [ObservableProperty]
    private bool _isAudioRequested;

    [ObservableProperty]
    private bool _isAudioMuted;

    [ObservableProperty]
    private double _audioVolume = 1.0;

    [ObservableProperty]
    private bool _isFileTransferPanelOpen;

    [ObservableProperty]
    private bool _isControlsPopoverOpen;

    [ObservableProperty]
    private bool _isMorePopoverOpen;

    [ObservableProperty]
    private bool _isTelemetryExpanded;

    [ObservableProperty]
    private bool _isRecording;

    [ObservableProperty]
    private string _recordingButtonLabel = "Record";

    [ObservableProperty]
    private bool _isToolbarVisible = true;

    [ObservableProperty]
    private bool _autoHideToolbar = true;

    [ObservableProperty]
    private bool _isActualSizeView;

    [ObservableProperty]
    private bool _isViewerMouseInputEnabled = true;

    [ObservableProperty]
    private bool _isViewerKeyboardInputEnabled = true;

    [ObservableProperty]
    private bool _showRemoteCursor = true;

    [ObservableProperty]
    private string? _inputErrorMessage;

    [ObservableProperty]
    private string _inputLatencyDetail = "Input: Disabled";

    [ObservableProperty]
    private int _previewPixelWidth;

    [ObservableProperty]
    private int _previewPixelHeight;

    private bool _suppressMonitorSelectionSync;
    private string _syncedActiveMonitorId = string.Empty;
    private int _webrtcRecoveryAttempts;
    private bool _isRecoveringWebRtc;
    private int _isDisconnecting;
    private CancellationTokenSource? _sessionLifecycleCts;

    public event EventHandler<RemoteControlRequestViewModel?>? HostControlPromptChanged;
    public event EventHandler<RemoteControlRequestViewModel?>? FileApprovalPromptChanged;
    private readonly Queue<(StreamingSessionCoordinator Coordinator, IncomingFileOfferEventArgs Offer)> _fileApprovals = new();
    private bool _fileApprovalInProgress;
    public event EventHandler<bool>? HostControlActiveChanged;
    public event EventHandler? LanViewerSessionDisconnected;
    public event EventHandler? ReturnToDashboardRequested;

    public bool HasAnyPopoverOpen => IsControlsPopoverOpen || IsMorePopoverOpen;
    public global::Avalonia.Media.Stretch VideoStretch => IsActualSizeView ? global::Avalonia.Media.Stretch.None : global::Avalonia.Media.Stretch.Uniform;
    public global::Avalonia.Controls.Primitives.ScrollBarVisibility VideoScrollVisibility =>
        IsActualSizeView
            ? global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
            : global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
    public string FullScreenButtonLabel => IsFullScreen ? "Exit Full Screen" : "Full Screen";
    public string ConnectionPillLabel => IsStreaming ? "Connected" : (IsCapturing ? "Local Preview" : "Connecting");
    public bool IsLocalPreviewOnly => CanUseLocalCapture && !HasActiveRemoteSession;
    public bool IsClipboardStatusOnly => !CanRequestClipboard && !CanHostEnableClipboard && !IsClipboardEnabled;
    public bool IsAudioStatusOnly => !CanRequestAudio && !CanHostEnableAudio && !IsAudioEnabled;
    public string ActiveInputModeText
    {
        get
        {
            if (!IsControlEnabled) return "View Only";
            if (IsViewerMouseInputEnabled && IsViewerKeyboardInputEnabled) return "Mouse & Keyboard";
            if (IsViewerMouseInputEnabled) return "Mouse Only";
            if (IsViewerKeyboardInputEnabled) return "Keyboard Only";
            return "Paused Locally";
        }
    }

    public bool CanRequestControl => IsStreaming && IsViewerSession && !IsControlEnabled && !IsControlRequested;
    public bool CanReleaseControl => IsStreaming && IsViewerSession && IsControlEnabled;
    public bool CanHostEnableControl => IsStreaming && IsHostSession && !IsControlEnabled;
    public bool CanHostStopControl => IsStreaming && IsHostSession && IsControlEnabled;
    public bool CanRequestClipboard => IsStreaming && IsViewerSession && !IsClipboardEnabled && !IsClipboardRequested;
    public bool CanViewerStopClipboard => IsStreaming && IsViewerSession && IsClipboardEnabled;
    public bool CanHostEnableClipboard => IsStreaming && IsHostSession && !IsClipboardEnabled;
    public bool CanHostStopClipboard => IsStreaming && IsHostSession && IsClipboardEnabled;
    public bool CanRequestAudio => IsStreaming && IsViewerSession && !IsAudioEnabled && !IsAudioRequested;
    public bool CanHostEnableAudio => IsStreaming && IsHostSession && !IsAudioEnabled;
    public bool CanHostStopAudio => IsStreaming && IsHostSession && IsAudioEnabled;
    public bool CanViewerMuteAudio => IsStreaming && IsViewerSession && IsAudioEnabled;
    public string AudioMuteButtonLabel => IsAudioMuted ? "Unmute" : "Mute Audio";
    public bool HasMultipleMonitors => MonitorOptions.Count > 1;
    public string ActiveMonitorPositionLabel
    {
        get
        {
            if (MonitorOptions.Count <= 1 || SelectedMonitor is null)
            {
                return string.Empty;
            }

            int idx = MonitorOptions.IndexOf(SelectedMonitor);
            return idx >= 0 ? $"Display {idx + 1}/{MonitorOptions.Count}" : $"Displays: {MonitorOptions.Count}";
        }
    }
    public bool CanSelectMonitor => !IsCapturing && MonitorOptions.Count > 0;

    public ObservableCollection<MonitorOptionItem> MonitorOptions { get; } = [];
    public ObservableCollection<FileTransferItemViewModel> FileTransfers { get; } = [];

    public IReadOnlyList<PreferredResolution> ResolutionOptions { get; } =
        [PreferredResolution.Hd720p, PreferredResolution.Fhd1080p, PreferredResolution.Qhd1440p, PreferredResolution.Uhd4K];
    public IReadOnlyList<PreferredFrameRate> FrameRateOptions { get; } = [PreferredFrameRate.Fps30, PreferredFrameRate.Fps60];
    public IReadOnlyList<VideoQualityPreset> QualityPresetOptions { get; } = Enum.GetValues<VideoQualityPreset>();

    public SessionViewerViewModel(
        IConnectionRequestService requestService,
        IConnectionStateService stateService,
        ISettingsService settingsService,
        IWindowStateService windowStateService,
        IMonitorProvider monitorProvider,
        IScreenCaptureService captureService,
        IServiceProvider serviceProvider,
        TimeProvider timeProvider,
        ILogger<SessionViewerViewModel> logger,
        Action<string, bool> toastAction)
    {
        _requestService = requestService;
        _stateService = stateService;
        _settingsService = settingsService;
        _windowStateService = windowStateService;
        _monitorProvider = monitorProvider;
        _captureService = captureService;
        _serviceProvider = serviceProvider;
        _timeProvider = timeProvider;
        _logger = logger;
        _toastAction = toastAction;
    }

    [RelayCommand]
    public async Task RefreshMonitorsAsync()
    {
        try
        {
            if (IsViewerSession && HasStreamingChannel)
            {
                if (IsStreaming && _streamingCoordinator is not null)
                {
                    await _streamingCoordinator.SendRequestMonitorSyncAsync();
                }
                return;
            }

            IReadOnlyList<MonitorDescriptor> monitors = await _monitorProvider.GetMonitorsAsync();
            string? preferredId = SelectedMonitor?.Monitor.MonitorId;
            ApplySynchronizedMonitorList(monitors, preferredId);

            if (IsHostSession && IsStreaming && _streamingCoordinator is not null)
            {
                await _streamingCoordinator.RefreshHostMonitorsAsync();
            }
            else if (SelectedMonitor is not null && !IsCapturing && !IsStreaming)
            {
                ResolutionIndicator = $"{SelectedMonitor.Monitor.Width}×{SelectedMonitor.Monitor.Height}";
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enumerate displays.");
            CaptureStatusText = $"Monitor enumeration failed: {ex.Message}";
        }
    }

    public void AttachSession(ConnectionSession session)
    {
        _session = session;
        HasActiveRemoteSession = true;
        RemoteDeviceId = session.RemoteDeviceId.Value;
        RemoteDisplayName = session.RemoteDeviceInfo?.DisplayName ?? $"Device {session.RemoteDeviceId}";
        IsHostSession = session.Direction == ConnectionDirection.Incoming;
        IsViewerSession = session.Direction == ConnectionDirection.Outgoing;
        DirectionLabel = IsHostSession ? "Incoming Host Session" : "Outgoing Viewer Session";
        StatusLabel = session.IsMockSession ? "Connected (Dev Mock Transport)" : "Connected (WebRTC)";
        IsMockSession = session.IsMockSession;
        HasStreamingChannel = _lanSignaling is not null;
        CanUseLocalCapture = !HasStreamingChannel;
        ApplyControlPermissionState(RemoteControlPermissionState.Disabled, "Remote control disabled by default.");
        ApplyClipboardPermissionState(ClipboardSyncState.Disabled, "Clipboard synchronization disabled by default.");
        ApplyAudioPermissionState(RemoteAudioShareState.Disabled, "Remote system audio disabled by default.");
        IsAudioMuted = false;
        AudioVolume = 1.0;
        IsTelemetryExpanded = false;
        FileTransfers.Clear();
        IsFileTransferPanelOpen = false;

        AppSettings settings = _settingsService.CurrentSettings;
        SelectedResolution = settings.PreferredResolution == PreferredResolution.Auto
            ? PreferredResolution.Uhd4K
            : settings.PreferredResolution;
        SelectedFrameRate = settings.PreferredFrameRate == PreferredFrameRate.Fps60
            ? PreferredFrameRate.Fps60
            : PreferredFrameRate.Fps30;
        SelectedQualityPreset = settings.VideoQualityPreset;

        UpdateTelemetryLabels();
        UpdateDurationTick();
        _ = RefreshMonitorsAsync();
    }

    public Task AttachLanStreamingSessionAsync(ConnectionSession session, LanSignalingSession signaling)
        => AttachStreamingSessionAsync(session, signaling);

    public async Task AttachStreamingSessionAsync(ConnectionSession session, ISignalingChannel signaling)
    {
        await StopStreamingAsync();
        await StopCaptureAsync();

        _sessionLifecycleCts?.Cancel();
        _sessionLifecycleCts?.Dispose();
        _sessionLifecycleCts = new CancellationTokenSource();
        _webrtcRecoveryAttempts = 0;
        _isRecoveringWebRtc = false;
        Interlocked.Exchange(ref _isDisconnecting, 0);

        _lanSignaling = signaling;
        _lanSignaling.RemoteDisconnected += OnRemoteSignalingDisconnected;

        AttachSession(session);
        HasStreamingChannel = true;
        CanUseLocalCapture = false;
        HasCapturedFrame = false;

        await StartStreamingAsync();
    }

    public async Task PrepareLocalPreviewAsync()
    {
        if (_session is null)
        {
            HasActiveRemoteSession = false;
            HasStreamingChannel = false;
            CanUseLocalCapture = true;
            IsHostSession = false;
            IsViewerSession = false;
            ApplyControlPermissionState(RemoteControlPermissionState.Disabled, "Local Preview");
            RemoteDeviceId = "Local Capture Mode";
            RemoteDisplayName = "Local Display Capture Preview";
            DirectionLabel = "Milestone 2 Native Engine";
            StatusLabel = "Local Preview";
            AppSettings settings = _settingsService.CurrentSettings;
            SelectedResolution = settings.PreferredResolution;
            SelectedFrameRate = settings.PreferredFrameRate;
            SelectedQualityPreset = settings.VideoQualityPreset;
            UpdateTelemetryLabels();
        }

        await RefreshMonitorsAsync();
    }

    public void DetachSession()
    {
        if (_session is { } activeSession)
        {
            _ = RecordCompletedSessionIfNeededAsync(activeSession, "Session closed.");
        }

        _sessionLifecycleCts?.Cancel();
        _sessionLifecycleCts?.Dispose();
        _sessionLifecycleCts = null;
        _isRecoveringWebRtc = false;

        _session = null;
        HasActiveRemoteSession = false;
        HasStreamingChannel = false;
        CanUseLocalCapture = true;
        IsHostSession = false;
        IsViewerSession = false;
        PreviewPixelWidth = 0;
        PreviewPixelHeight = 0;
        ApplyControlPermissionState(RemoteControlPermissionState.Disabled, "Session detached.");
        HostControlPromptChanged?.Invoke(this, null);
        HostControlActiveChanged?.Invoke(this, false);
        _ = StopStreamingAsync();
        _ = StopCaptureAsync();

        if (_lanSignaling is not null)
        {
            _lanSignaling.RemoteDisconnected -= OnRemoteSignalingDisconnected;
            _ = _lanSignaling.DisposeAsync();
            _lanSignaling = null;
        }

        if (IsFullScreen)
        {
            IsFullScreen = false;
            _windowStateService.SetFullScreen(false);
        }

        IsDisplaySettingsOpen = false;
        IsControlsPopoverOpen = false;
        IsMorePopoverOpen = false;
        IsToolbarVisible = true;
        IsActualSizeView = false;
        IsViewerMouseInputEnabled = true;
        IsViewerKeyboardInputEnabled = true;
        NotifyToolbarProperties();
    }

    public void UpdateDurationTick()
    {
        if (_session is not null)
        {
            TimeSpan elapsed = _session.GetDuration(_timeProvider.GetUtcNow());
            DurationText = elapsed.TotalHours >= 1
                ? $"{(int)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}"
                : $"{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";
        }
        else
        {
            DurationText = "Local";
        }

        if (IsCapturing && _captureSession is not null)
        {
            CaptureMetrics metrics = _captureSession.Metrics;
            MonitorDescriptor mon = _captureSession.Monitor;
            ResolutionIndicator = $"{mon.Width}×{mon.Height}";
            FpsIndicator = $"{metrics.CurrentFps:F1} FPS";
            CapturePerformanceDetail =
                $"Frames: {metrics.FramesCaptured} · Dropped: {metrics.FramesDropped} · Latency: {metrics.AverageCaptureLatency.TotalMilliseconds:F2} ms";
        }
    }

    private void UpdateTelemetryLabels()
    {
        if (IsCapturing && _captureSession is not null)
        {
            CaptureMetrics metrics = _captureSession.Metrics;
            ResolutionIndicator = $"{_captureSession.Monitor.Width}×{_captureSession.Monitor.Height}";
            FpsIndicator = $"{metrics.CurrentFps:F1} FPS";
            QualityIndicator = _captureSession is WindowsScreenCaptureSession winSession
                ? winSession.ActiveBackendName
                : _captureService.AdapterName;
            return;
        }

        if (!IsStreaming)
        {
            ResolutionIndicator = SelectedMonitor is not null
                ? $"{SelectedMonitor.Monitor.Width}×{SelectedMonitor.Monitor.Height} (Ready)"
                : "No monitor selected";
            FpsIndicator = "0.0 FPS";
            BitrateIndicator = "0 kbps";
            PacketLossIndicator = "0.0%";
            RttIndicator = "—";
            JitterIndicator = "0.0 ms";
            ConnectionTypeIndicator = "Pending";
            QualityIndicator = IsMockSession
                ? $"Mock Signaling · {SelectedQualityPreset}"
                : _captureService.AdapterName;
        }
    }

    [RelayCommand]
    private async Task StartStreamingAsync()
    {
        if (IsStreaming || _session is null || _lanSignaling is null)
        {
            return;
        }

        try
        {
            if (!IsViewerSession)
            {
                await RefreshMonitorsAsync();
            }

            var coordinator = _serviceProvider.GetRequiredService<StreamingSessionCoordinator>();
            coordinator.RemoteFrameDecoded += OnRemoteFrameDecoded;
            coordinator.TelemetryUpdated += OnStreamingTelemetryUpdated;
            coordinator.ConnectionStateChanged += OnWebRtcConnectionStateChanged;
            coordinator.ControlPermissionStateChanged += OnCoordinatorControlPermissionChanged;
            coordinator.ControlPermissionRequested += OnCoordinatorControlPermissionRequested;
            coordinator.ClipboardPermissionStateChanged += OnCoordinatorClipboardPermissionChanged;
            coordinator.ClipboardPermissionRequested += OnCoordinatorClipboardPermissionRequested;
            coordinator.AudioPermissionStateChanged += OnCoordinatorAudioPermissionChanged;
            coordinator.AudioPermissionRequested += OnCoordinatorAudioPermissionRequested;
            coordinator.IncomingFileOfferReceived += OnCoordinatorIncomingFileOfferReceived;
            coordinator.FileTransferProgressChanged += OnCoordinatorFileTransferProgressChanged;
            coordinator.RemoteMonitorsUpdated += OnCoordinatorRemoteMonitorsUpdated;
            coordinator.HostMonitorsUpdated += OnCoordinatorHostMonitorsUpdated;
            coordinator.InputErrorOccurred += OnCoordinatorInputError;
            _streamingCoordinator = coordinator;

            AppSettings settings = _settingsService.CurrentSettings.Sanitize();
            IIceConfigurationService? iceService = _serviceProvider.GetService<IIceConfigurationService>();
            IReadOnlyList<IceServerConfiguration> iceServers =
                (iceService is not null && (_lanSignaling is not LanSignalingSession || settings.SignalingMode == SignalingConnectionMode.CentralizedBackend))
                    ? await iceService.ResolveSessionIceServersAsync(_session.SessionId)
                    : BuildIceServerConfiguration();
            string? stagingRoot = _serviceProvider.GetService<IOptions<StorageOptions>>()?.Value.DataDirectory;

            if (_session.Direction == ConnectionDirection.Incoming)
            {
                if (SelectedMonitor is null)
                {
                    throw new InvalidOperationException("No monitor available to stream.");
                }

                CaptureStatusText = "Starting WebRTC Host stream (WGC + H.264)...";
                await coordinator.StartHostStreamingAsync(
                    _session,
                    _lanSignaling,
                    SelectedMonitor.Monitor,
                    settings.PreferredResolution,
                    settings.PreferredFrameRate,
                    settings.VideoQualityPreset,
                    iceServers,
                    suppressCpuCaptureReadback: true,
                    maxClipboardTextBytes: settings.MaxClipboardTextKb * 1024,
                    maxFileTransferBytes: settings.MaxFileTransferSizeMb * 1024L * 1024L,
                    fileTransferStagingRoot: stagingRoot);
            }
            else
            {
                CaptureStatusText = "Connecting WebRTC Viewer (DTLS-SRTP + H.264)...";
                await coordinator.StartViewerStreamingAsync(
                    _session,
                    _lanSignaling,
                    iceServers,
                    maxClipboardTextBytes: settings.MaxClipboardTextKb * 1024,
                    maxFileTransferBytes: settings.MaxFileTransferSizeMb * 1024L * 1024L,
                    fileTransferStagingRoot: stagingRoot,
                    requestedQuality: (SelectedResolution, SelectedFrameRate, SelectedQualityPreset));
            }

            IsStreaming = true;
            StatusLabel = "WebRTC Streaming";
            NotifyControlCommandProperties();
            NotifyToolbarProperties();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start WebRTC streaming.");
            await StopStreamingAsync();
            CaptureStatusText = $"Streaming failed: {ex.Message}";
            _toastAction($"WebRTC streaming failed: {ex.Message}", true);
        }
    }

    [RelayCommand]
    public async Task StopStreamingAsync()
    {
        await StopLocalRecordingAsync();
        StreamingSessionCoordinator? coord = _streamingCoordinator;
        _streamingCoordinator = null;
        IsStreaming = false;
        IsToolbarVisible = true;
        NotifyToolbarProperties();
        HostControlPromptChanged?.Invoke(this, null);
        _fileApprovals.Clear();
        _fileApprovalInProgress = false;
        FileApprovalPromptChanged?.Invoke(this, null);
        HostControlActiveChanged?.Invoke(this, false);
        ApplyControlPermissionState(RemoteControlPermissionState.Disabled, "Stream stopped.");
        ApplyClipboardPermissionState(ClipboardSyncState.Disabled, "Stream stopped.");
        ApplyAudioPermissionState(RemoteAudioShareState.Disabled, "Stream stopped.");

        if (coord is not null)
        {
            coord.RemoteFrameDecoded -= OnRemoteFrameDecoded;
            coord.TelemetryUpdated -= OnStreamingTelemetryUpdated;
            coord.ConnectionStateChanged -= OnWebRtcConnectionStateChanged;
            coord.ControlPermissionStateChanged -= OnCoordinatorControlPermissionChanged;
            coord.ControlPermissionRequested -= OnCoordinatorControlPermissionRequested;
            coord.ClipboardPermissionStateChanged -= OnCoordinatorClipboardPermissionChanged;
            coord.ClipboardPermissionRequested -= OnCoordinatorClipboardPermissionRequested;
            coord.AudioPermissionStateChanged -= OnCoordinatorAudioPermissionChanged;
            coord.AudioPermissionRequested -= OnCoordinatorAudioPermissionRequested;
            coord.IncomingFileOfferReceived -= OnCoordinatorIncomingFileOfferReceived;
            coord.FileTransferProgressChanged -= OnCoordinatorFileTransferProgressChanged;
            coord.RemoteMonitorsUpdated -= OnCoordinatorRemoteMonitorsUpdated;
            coord.HostMonitorsUpdated -= OnCoordinatorHostMonitorsUpdated;
            coord.InputErrorOccurred -= OnCoordinatorInputError;
            try
            {
                await coord.DisposeAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error stopping WebRTC streaming coordinator.");
            }
        }

        ClearPendingRenderFrame();
        ResetRenderBitmaps();

        if (_session is not null)
        {
            StatusLabel = "Connected (Stream Stopped)";
            CaptureStatusText = "WebRTC stream stopped — click Start Streaming to resume";
        }
    }

    private IReadOnlyList<IceServerConfiguration> BuildIceServerConfiguration()
    {
        AppSettings s = _settingsService.CurrentSettings.Sanitize();
        var list = new List<IceServerConfiguration>();
        if (!string.IsNullOrWhiteSpace(s.StunServerUrl))
        {
            list.Add(new IceServerConfiguration([s.StunServerUrl]));
        }

        if (!string.IsNullOrWhiteSpace(s.TurnServerUrl))
        {
            list.Add(new IceServerConfiguration(
                [s.TurnServerUrl],
                string.IsNullOrWhiteSpace(s.TurnUsername) ? null : s.TurnUsername,
                string.IsNullOrWhiteSpace(s.TurnCredential) ? null : s.TurnCredential));
        }

        return list;
    }

    private void OnWebRtcConnectionStateChanged(object? sender, WebRtcConnectionState state)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(sender, _streamingCoordinator))
            {
                return;
            }

            StatusLabel = state switch
            {
                WebRtcConnectionState.Disconnected => "WebRTC: Reconnecting...",
                WebRtcConnectionState.Failed => "WebRTC: Connection Lost",
                _ => $"WebRTC: {state}"
            };

            if (state == WebRtcConnectionState.Disconnected)
            {
                CaptureStatusText = "Slow or unstable connection — attempting ICE recovery...";
            }
            else if (state == WebRtcConnectionState.Failed)
            {
                if (IsStreaming && !IsMockSession && _lanSignaling is not null && _session is not null &&
                    _webrtcRecoveryAttempts < 2 && !_isRecoveringWebRtc)
                {
                    _ = TryRecoverWebRtcSessionAsync(sender as StreamingSessionCoordinator);
                }
                else
                {
                    CaptureStatusText = "WebRTC ICE/DTLS connection failed (check STUN/TURN or firewall).";
                    _toastAction("WebRTC connection failed.", true);
                }
            }
            else if (state == WebRtcConnectionState.Connected)
            {
                _webrtcRecoveryAttempts = 0;
                _isRecoveringWebRtc = false;
                CaptureStatusText = _session?.Direction == ConnectionDirection.Incoming
                    ? "Streaming live desktop via WebRTC DTLS-SRTP"
                    : "Receiving live remote H.264 stream";
            }
        });
    }

    private async Task TryRecoverWebRtcSessionAsync(StreamingSessionCoordinator? failedCoordinator)
    {
        if (failedCoordinator is null || _isRecoveringWebRtc || _session is null || _lanSignaling is null)
        {
            return;
        }

        _isRecoveringWebRtc = true;
        int attempt = ++_webrtcRecoveryAttempts;
        CancellationToken ct = _sessionLifecycleCts?.Token ?? CancellationToken.None;
        try
        {
            CaptureStatusText = $"Connection lost on slow network — reconnecting (attempt {attempt}/2)...";
            _toastAction($"WebRTC connection interrupted — reconnecting ({attempt}/2)...", false);

            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(true);

            if (ct.IsCancellationRequested ||
                !ReferenceEquals(_streamingCoordinator, failedCoordinator) ||
                failedCoordinator.IsPeerConnected ||
                _session is null ||
                _lanSignaling is null)
            {
                return;
            }

            _logger.LogInformation("Attempting automatic WebRTC session recovery (attempt {Attempt}/2).", attempt);
            await StopStreamingAsync();
            await StartStreamingAsync();
        }
        catch (OperationCanceledException)
        {
            // Expected when session is closed or detached
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Automatic WebRTC session recovery failed on attempt {Attempt}.", attempt);
            CaptureStatusText = "WebRTC ICE/DTLS connection failed (check STUN/TURN or firewall).";
            _toastAction("WebRTC reconnection failed.", true);
        }
        finally
        {
            _isRecoveringWebRtc = false;
        }
    }

    private void OnStreamingTelemetryUpdated(object? sender, StreamingTelemetrySnapshot snap)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ResolutionIndicator = snap.Width > 0 ? $"{snap.Width}×{snap.Height}" : "Negotiating...";
            FpsIndicator = IsHostSession
                ? $"{snap.EncoderFps:F1} FPS encoded"
                : $"{snap.RenderFps:F1} FPS rendered";
            BitrateIndicator = IsHostSession
                ? $"{snap.BitrateKbps} kbps sent"
                : $"{snap.ReceivedRtpKbps} kbps RTP in";
            PacketLossIndicator = snap.HasVideoReceptionReport && (IsHostSession || snap.ReceivedRtpKbps > 0)
                ? $"{snap.PacketLossPercent:F1}%"
                : "—";
            RttIndicator = snap.RtcpRoundTripTimeMs is double rtt ? $"{rtt:F1} ms (RTCP)" : snap.RoundTripTimeMs > 0 ? $"{snap.RoundTripTimeMs:F1} ms (control)" : "—";
            JitterIndicator = snap.RtcpJitterMs is double jitter ? $"{jitter:F1} ms (RTCP)" : "—";
            ConnectionTypeIndicator = snap.ConnectionState == WebRtcConnectionState.Connected
                ? (snap.IsTurnRelayActive ? "TURN Relay" : "Direct")
                : snap.ConnectionState.ToString();

            string mode = snap.IsGpuDirectPathActive ? "GPU-Direct" : (snap.IsHardwareAccelerated ? "Hardware" : "Software");
            string routeLabel = snap.IsTurnRelayActive ? $"TURN Relay ({snap.SelectedCandidatePairDetail})" : snap.SelectedCandidatePairDetail;
            string setupSuffix = snap.ConnectionEstablishmentMs > 0 ? $" · Setup {snap.ConnectionEstablishmentMs:F0}ms" : string.Empty;
            QualityIndicator = $"{mode} · {routeLabel}";
            CapturePerformanceDetail =
                $"Codec: {snap.CodecAdapterName} · ICE: {snap.IceConnectionState}/{snap.IceGatheringState}{setupSuffix}";
            string receiveToRender = snap.ReceiveToRenderMs > 0 ? $"{snap.ReceiveToRenderMs:F1} ms" : "—";
            StageDiagnosticsDetail = IsHostSession
                ? $"Source {snap.SourceWidth}×{snap.SourceHeight} · Cap {snap.CaptureFps:F1} · Enc {snap.EncoderInputFps:F1} in / {snap.EncoderFps:F1} out ({snap.EncodeMs:F1} ms) · RTP↑ {snap.RtpSendFps:F1} · Q {snap.QueueDepth}/{snap.SendQueueDepth} · Encoder {snap.EncoderConfiguredKbps}/{snap.EncoderTargetKbps} kbps · Limit {snap.ActiveTargetFps} FPS"
                : $"RTP↓ {snap.RtpReceiveFps:F1} · Dec {snap.DecoderFps:F1} · Render {snap.RenderFps:F1} ({PreviewPixelWidth}×{PreviewPixelHeight}) · Receive to bitmap {receiveToRender} · Decode Q {snap.QueueDepth} · RTP gaps {snap.PacketGaps} · Drops D:{snap.DecoderDropped}/R:{snap.RenderDropped}";

            if (_streamingCoordinator is { } coord)
            {
                InputInjectionMetrics im = coord.GetInputMetrics();
                if (IsControlEnabled)
                {
                    InputLatencyDetail = IsHostSession
                        ? $"Control Active · Lat: {coord.RollingInputLatencyMs:F1} ms · Keys Held: {im.HeldKeysCount} · Rejected: {im.RejectedUnauthorized}"
                        : "Control Active · Sending Keyboard & Mouse";
                }
                else
                {
                    InputLatencyDetail = ControlPermissionState == RemoteControlPermissionState.Requested
                        ? "Control Requested — Awaiting Host"
                        : "Input: Disabled (View Only)";
                }
            }
        });
    }

    private void OnCoordinatorControlPermissionChanged(object? sender, RemoteControlPermissionStateChangedEventArgs args)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ApplyControlPermissionState(args.State, args.Reason);
            if (args.State != RemoteControlPermissionState.Requested)
            {
                HostControlPromptChanged?.Invoke(this, null);
            }

            if (IsHostSession)
            {
                HostControlActiveChanged?.Invoke(this, args.State == RemoteControlPermissionState.Enabled);
            }

            if (args.State == RemoteControlPermissionState.Revoked && IsViewerSession)
            {
                _toastAction(args.Reason, true);
            }
            else if (args.State == RemoteControlPermissionState.Enabled)
            {
                _toastAction(args.Reason, false);
            }
        });
    }

    private void OnCoordinatorControlPermissionRequested(object? sender, string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsHostSession || _streamingCoordinator is null)
            {
                return;
            }

            var prompt = new RemoteControlRequestViewModel(
                RemoteDisplayName,
                RemoteDeviceId,
                message,
                async () =>
                {
                    if (_streamingCoordinator is not null)
                    {
                        await _streamingCoordinator.GrantRemoteControlAsync("Explicitly allowed by host via permission prompt.");
                    }
                    HostControlPromptChanged?.Invoke(this, null);
                },
                async () =>
                {
                    if (_streamingCoordinator is not null)
                    {
                        await _streamingCoordinator.DenyRemoteControlAsync("Host denied remote control request.");
                    }
                    HostControlPromptChanged?.Invoke(this, null);
                });

            HostControlPromptChanged?.Invoke(this, prompt);
        });
    }

    private void OnCoordinatorClipboardPermissionChanged(object? sender, ClipboardSyncStateChangedEventArgs args)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ApplyClipboardPermissionState(args.State, args.Reason);
            if (args.State != ClipboardSyncState.Requested)
            {
                HostControlPromptChanged?.Invoke(this, null);
            }

            if (args.State == ClipboardSyncState.Revoked && IsViewerSession)
            {
                _toastAction(args.Reason, true);
            }
            else if (args.State == ClipboardSyncState.Enabled)
            {
                _toastAction(args.Reason, false);
            }
        });
    }

    private void OnCoordinatorClipboardPermissionRequested(object? sender, string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsHostSession || _streamingCoordinator is null)
            {
                return;
            }

            bool settingAllows = _settingsService.CurrentSettings.AllowClipboardSync;
            string warning = settingAllows
                ? "Allowing enables bidirectional UTF-8 text clipboard sync for this active session only. You can click Stop Clipboard at any time to revoke immediately."
                : "Note: Clipboard sync is blocked by default in Settings. Approving enables bidirectional UTF-8 text sync for this session only.";

            var prompt = new RemoteControlRequestViewModel(
                RemoteDisplayName,
                RemoteDeviceId,
                message,
                async () =>
                {
                    if (_streamingCoordinator is not null)
                    {
                        await _streamingCoordinator.GrantClipboardSyncAsync("Explicitly allowed by host via permission prompt.");
                    }
                    HostControlPromptChanged?.Invoke(this, null);
                },
                async () =>
                {
                    if (_streamingCoordinator is not null)
                    {
                        await _streamingCoordinator.DenyClipboardSyncAsync("Host denied clipboard sync request.");
                    }
                    HostControlPromptChanged?.Invoke(this, null);
                },
                title: "Clipboard Synchronization Request",
                subtitle: "Clipboard sync is disabled by default until you explicitly allow it.",
                warningText: warning,
                allowLabel: "Allow Clipboard Sync",
                denyLabel: "Deny Clipboard");

            HostControlPromptChanged?.Invoke(this, prompt);
        });
    }

    private void OnCoordinatorAudioPermissionChanged(object? sender, RemoteAudioStateChangedEventArgs args)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ApplyAudioPermissionState(args.State, args.Reason);
            if (args.State != RemoteAudioShareState.Requested)
            {
                HostControlPromptChanged?.Invoke(this, null);
            }

            if (args.State == RemoteAudioShareState.Revoked && IsViewerSession)
            {
                _toastAction(args.Reason, true);
            }
            else if (args.State == RemoteAudioShareState.Enabled)
            {
                if (_streamingCoordinator is { } coord)
                {
                    coord.SetAudioMuted(IsAudioMuted);
                    coord.SetAudioVolume(AudioVolume);
                }
                _toastAction(args.Reason, false);
            }
        });
    }

    private void OnCoordinatorAudioPermissionRequested(object? sender, string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsHostSession || _streamingCoordinator is null)
            {
                return;
            }

            bool settingAllows = _settingsService.CurrentSettings.AllowRemoteAudioSharing;
            string warning = settingAllows
                ? "Allowing streams live host system audio (48 kHz Opus over DTLS-SRTP) for this session only. Click Stop Audio at any time to stop immediately."
                : "Note: Remote system audio is blocked by default in Settings. Approving enables system audio streaming for this session only.";

            var prompt = new RemoteControlRequestViewModel(
                RemoteDisplayName,
                RemoteDeviceId,
                message,
                async () =>
                {
                    if (_streamingCoordinator is not null)
                    {
                        await _streamingCoordinator.GrantAudioAsync("Explicitly allowed by host via audio prompt.");
                    }
                    HostControlPromptChanged?.Invoke(this, null);
                },
                async () =>
                {
                    if (_streamingCoordinator is not null)
                    {
                        await _streamingCoordinator.DenyAudioAsync("Host denied remote system audio request.");
                    }
                    HostControlPromptChanged?.Invoke(this, null);
                },
                title: "Remote System Audio Request",
                subtitle: "System audio sharing is disabled by default until you explicitly allow it.",
                warningText: warning,
                allowLabel: "Allow System Audio",
                denyLabel: "Deny Audio");

            HostControlPromptChanged?.Invoke(this, prompt);
        });
    }

    private void OnCoordinatorIncomingFileOfferReceived(object? sender, IncomingFileOfferEventArgs offer)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (sender is not StreamingSessionCoordinator coordinator || coordinator != _streamingCoordinator)
            {
                return;
            }
            _fileApprovals.Enqueue((coordinator, offer));
            _ = ShowNextFileApprovalAsync();
        });
    }

    private async Task ShowNextFileApprovalAsync()
    {
        if (_fileApprovalInProgress || !_fileApprovals.TryDequeue(out var pending))
        {
            return;
        }

        var (coordinator, offer) = pending;
        _fileApprovalInProgress = true;
        await coordinator.SetFileApprovalActiveAsync(true);
        if (coordinator != _streamingCoordinator)
        {
            return;
        }
        string size = FileTransferItemViewModel.FormatSize(offer.TotalBytes);
        var prompt = new RemoteControlRequestViewModel(
            RemoteDisplayName, RemoteDeviceId, offer.SanitizedFileName,
            () => ResolveFileApprovalAsync(coordinator, offer, accept: true),
            () => ResolveFileApprovalAsync(coordinator, offer, accept: false),
            title: "Incoming file",
            subtitle: $"{offer.SanitizedFileName} ({size})",
            warningText: "Select a destination to accept this file. Remote input is paused during approval.",
            allowLabel: "Accept and save",
            denyLabel: "Reject");
        FileApprovalPromptChanged?.Invoke(this, prompt);
    }

    private async Task ResolveFileApprovalAsync(
        StreamingSessionCoordinator coordinator, IncomingFileOfferEventArgs offer, bool accept)
    {
        FileApprovalPromptChanged?.Invoke(this, null);
        try
        {
            IFileDialogService? dialog = _serviceProvider.GetService<IFileDialogService>();
            string? destination = accept && dialog is not null
                ? await dialog.PickSaveFileAsync("Save incoming file", offer.SanitizedFileName)
                : null;
            if (coordinator != _streamingCoordinator)
            {
                return;
            }
            if (string.IsNullOrWhiteSpace(destination))
            {
                await coordinator.RejectFileTransferAsync(offer.TransferId, "Declined by recipient.");
                return;
            }

            IsDisplaySettingsOpen = false;
            IsFileTransferPanelOpen = true;
            await coordinator.AcceptFileTransferAsync(offer.TransferId, destination, overwrite: true);
        }
        finally
        {
            if (coordinator == _streamingCoordinator)
            {
                _fileApprovalInProgress = false;
                if (_fileApprovals.Count == 0)
                    await coordinator.SetFileApprovalActiveAsync(false);
                else
                    await ShowNextFileApprovalAsync();
            }
        }
    }

    private void OnCoordinatorFileTransferProgressChanged(object? sender, FileTransferProgress progress)
    {
        Dispatcher.UIThread.Post(() =>
        {
            FileTransferItemViewModel? existing = FileTransfers.FirstOrDefault(x => x.TransferId == progress.TransferId);
            if (existing is null)
            {
                existing = new FileTransferItemViewModel(
                    progress,
                    id => _streamingCoordinator?.PauseFileTransferAsync(id) ?? Task.CompletedTask,
                    id => _streamingCoordinator?.ResumeFileTransferAsync(id) ?? Task.CompletedTask,
                    id => _streamingCoordinator?.CancelFileTransferAsync(id) ?? Task.CompletedTask);
                FileTransfers.Insert(0, existing);
            }
            else
            {
                existing.Update(progress);
            }

            if (progress.State == FileTransferState.Completed)
            {
                _toastAction($"File transfer complete (SHA-256 verified): {progress.SanitizedFileName}", false);
            }
            else if (progress.State == FileTransferState.Failed)
            {
                _toastAction($"File transfer failed ({progress.SanitizedFileName}): {progress.ErrorMessage}", true);
            }
        });
    }

    private void OnCoordinatorRemoteMonitorsUpdated(object? sender, (IReadOnlyList<MonitorDescriptor> Monitors, string ActiveMonitorId) update)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsViewerSession)
            {
                return;
            }

            ApplySynchronizedMonitorList(update.Monitors, update.ActiveMonitorId);
        });
    }

    private void OnCoordinatorHostMonitorsUpdated(object? sender, (IReadOnlyList<MonitorDescriptor> Monitors, string ActiveMonitorId) update)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsHostSession)
            {
                return;
            }

            ApplySynchronizedMonitorList(update.Monitors, update.ActiveMonitorId);
        });
    }

    private void ApplySynchronizedMonitorList(IReadOnlyList<MonitorDescriptor> monitors, string? activeMonitorId)
    {
        _suppressMonitorSelectionSync = true;
        try
        {
            if (!AreMonitorListsEquivalent(MonitorOptions, monitors))
            {
                MonitorOptions.Clear();
                foreach (MonitorDescriptor m in monitors)
                {
                    MonitorOptions.Add(new MonitorOptionItem(m));
                }
            }

            MonitorOptionItem? match = !string.IsNullOrWhiteSpace(activeMonitorId)
                ? MonitorOptions.FirstOrDefault(m =>
                    string.Equals(m.Monitor.MonitorId, activeMonitorId, StringComparison.OrdinalIgnoreCase))
                : null;
            match ??= MonitorOptions.FirstOrDefault(m => m.Monitor.IsPrimary) ?? MonitorOptions.FirstOrDefault();

            _syncedActiveMonitorId = match?.Monitor.MonitorId ?? string.Empty;
            if (!Equals(SelectedMonitor, match))
            {
                SelectedMonitor = match;
            }

            OnPropertyChanged(nameof(CanSelectMonitor));
            OnPropertyChanged(nameof(HasMultipleMonitors));
            OnPropertyChanged(nameof(ActiveMonitorPositionLabel));
        }
        finally
        {
            // Release after pending UI layout/ComboBox binding updates settle so SelectionChanged cannot echo back
            Dispatcher.UIThread.Post(() => _suppressMonitorSelectionSync = false, DispatcherPriority.Background);
        }
    }

    private static bool AreMonitorListsEquivalent(IReadOnlyList<MonitorOptionItem> current, IReadOnlyList<MonitorDescriptor> incoming)
    {
        if (current.Count != incoming.Count)
        {
            return false;
        }

        for (int i = 0; i < current.Count; i++)
        {
            MonitorDescriptor a = current[i].Monitor;
            MonitorDescriptor b = incoming[i];
            if (!string.Equals(a.MonitorId, b.MonitorId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(a.FriendlyName, b.FriendlyName, StringComparison.Ordinal) ||
                a.Width != b.Width ||
                a.Height != b.Height ||
                a.Left != b.Left ||
                a.Top != b.Top ||
                a.IsPrimary != b.IsPrimary)
            {
                return false;
            }
        }

        return true;
    }

    private void OnCoordinatorInputError(object? sender, string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            InputErrorMessage = message;
            _toastAction(message, true);
        });
    }

    private void ApplyControlPermissionState(RemoteControlPermissionState state, string? reason)
    {
        ControlPermissionState = state;
        IsControlEnabled = state == RemoteControlPermissionState.Enabled;
        IsControlRequested = state == RemoteControlPermissionState.Requested;
        if (state == RemoteControlPermissionState.Enabled)
        {
            InputErrorMessage = null;
        }
        else if (state == RemoteControlPermissionState.Revoked && !string.IsNullOrWhiteSpace(reason))
        {
            InputErrorMessage = reason;
        }

        ControlStatusLabel = state switch
        {
            RemoteControlPermissionState.Enabled when IsHostSession => "Remote Control Active (Viewer Controlling)",
            RemoteControlPermissionState.Enabled => "Remote Control Active",
            RemoteControlPermissionState.Requested when IsHostSession => "Control Requested (Prompt Open)",
            RemoteControlPermissionState.Requested => "Awaiting Host Approval...",
            RemoteControlPermissionState.Revoked => "Control Revoked (View Only)",
            _ => "View Only (Control Disabled)"
        };

        InputLatencyDetail = state switch
        {
            RemoteControlPermissionState.Enabled => IsHostSession
                ? "Control Active · Host Input Guard Armed"
                : "Control Active · Click Screen to Control",
            RemoteControlPermissionState.Requested => "Control Requested — Awaiting Host",
            _ => "Input: Disabled (View Only)"
        };

        NotifyControlCommandProperties();
    }

    private void NotifyControlCommandProperties()
    {
        OnPropertyChanged(nameof(CanRequestControl));
        OnPropertyChanged(nameof(CanReleaseControl));
        OnPropertyChanged(nameof(CanHostEnableControl));
        OnPropertyChanged(nameof(CanHostStopControl));
        OnPropertyChanged(nameof(CanRequestClipboard));
        OnPropertyChanged(nameof(CanViewerStopClipboard));
        OnPropertyChanged(nameof(CanHostEnableClipboard));
        OnPropertyChanged(nameof(CanHostStopClipboard));
        OnPropertyChanged(nameof(CanRequestAudio));
        OnPropertyChanged(nameof(CanHostEnableAudio));
        OnPropertyChanged(nameof(CanHostStopAudio));
        OnPropertyChanged(nameof(CanViewerMuteAudio));
        OnPropertyChanged(nameof(AudioMuteButtonLabel));
        OnPropertyChanged(nameof(HasMultipleMonitors));
        OnPropertyChanged(nameof(ActiveMonitorPositionLabel));
        OnPropertyChanged(nameof(CanSelectMonitor));
    }

    private void ApplyAudioPermissionState(RemoteAudioShareState state, string? reason)
    {
        AudioPermissionState = state;
        IsAudioEnabled = state == RemoteAudioShareState.Enabled;
        IsAudioRequested = state == RemoteAudioShareState.Requested;

        AudioStatusLabel = state switch
        {
            RemoteAudioShareState.Enabled => IsAudioMuted ? "Audio Muted" : "Audio Live",
            RemoteAudioShareState.Requested => "Audio Pending...",
            RemoteAudioShareState.Revoked => "Audio Revoked",
            _ => "Audio Off"
        };

        NotifyControlCommandProperties();
    }

    partial void OnAudioVolumeChanged(double value)
    {
        _streamingCoordinator?.SetAudioVolume(Math.Clamp(value, 0.0, 1.0));
    }

    partial void OnIsAudioMutedChanged(bool value)
    {
        _streamingCoordinator?.SetAudioMuted(value);
        if (IsAudioEnabled)
        {
            AudioStatusLabel = value ? "Audio Muted" : "Audio Live";
        }
        NotifyControlCommandProperties();
    }

    [RelayCommand]
    private async Task RequestRemoteAudioAsync()
    {
        if (_streamingCoordinator is null || !IsViewerSession)
        {
            return;
        }

        try
        {
            await _streamingCoordinator.RequestAudioAsync();
        }
        catch (Exception ex)
        {
            _toastAction(ex.Message, true);
        }
    }

    [RelayCommand]
    private async Task GrantRemoteAudioAsync()
    {
        if (_streamingCoordinator is null || !IsHostSession)
        {
            return;
        }

        await _streamingCoordinator.GrantAudioAsync("Explicitly enabled by host.");
        HostControlPromptChanged?.Invoke(this, null);
    }

    [RelayCommand]
    private async Task StopRemoteAudioAsync()
    {
        if (_streamingCoordinator is null)
        {
            return;
        }

        await _streamingCoordinator.RevokeAudioAsync("Remote system audio stopped immediately.");
        HostControlPromptChanged?.Invoke(this, null);
        _toastAction("Remote system audio stopped.", false);
    }

    [RelayCommand]
    private void ToggleAudioMute()
    {
        IsAudioMuted = !IsAudioMuted;
    }

    private void ApplyClipboardPermissionState(ClipboardSyncState state, string? reason)
    {
        ClipboardPermissionState = state;
        IsClipboardEnabled = state == ClipboardSyncState.Enabled;
        IsClipboardRequested = state == ClipboardSyncState.Requested;

        ClipboardStatusLabel = state switch
        {
            ClipboardSyncState.Enabled => "Clipboard Syncing",
            ClipboardSyncState.Requested => "Clipboard Pending...",
            ClipboardSyncState.Revoked => "Clipboard Revoked",
            _ => "Clipboard Off"
        };

        NotifyControlCommandProperties();
    }

    [RelayCommand]
    private async Task RequestClipboardSyncAsync()
    {
        if (_streamingCoordinator is null || !IsViewerSession)
        {
            return;
        }

        try
        {
            await _streamingCoordinator.RequestClipboardSyncAsync();
        }
        catch (Exception ex)
        {
            _toastAction(ex.Message, true);
        }
    }

    [RelayCommand]
    private async Task GrantClipboardSyncAsync()
    {
        if (_streamingCoordinator is null || !IsHostSession)
        {
            return;
        }

        await _streamingCoordinator.GrantClipboardSyncAsync("Explicitly enabled by host.");
        HostControlPromptChanged?.Invoke(this, null);
    }

    [RelayCommand]
    private async Task StopClipboardSyncAsync()
    {
        if (_streamingCoordinator is null)
        {
            return;
        }

        await _streamingCoordinator.RevokeClipboardSyncAsync("Clipboard synchronization stopped immediately.");
        HostControlPromptChanged?.Invoke(this, null);
        _toastAction("Clipboard synchronization stopped.", false);
    }

    [RelayCommand]
    private async Task RequestRemoteControlAsync()
    {
        if (_streamingCoordinator is null || !IsViewerSession)
        {
            return;
        }

        InputErrorMessage = null;
        try
        {
            await _streamingCoordinator.RequestRemoteControlAsync();
        }
        catch (Exception ex)
        {
            InputErrorMessage = ex.Message;
            _toastAction(ex.Message, true);
        }
    }

    [RelayCommand]
    private async Task ReleaseRemoteControlAsync()
    {
        if (_streamingCoordinator is null)
        {
            return;
        }

        await _streamingCoordinator.ReleaseRemoteControlAsync();
    }

    [RelayCommand]
    public async Task GrantRemoteControlAsync()
    {
        if (_streamingCoordinator is null || !IsHostSession)
        {
            return;
        }

        await _streamingCoordinator.GrantRemoteControlAsync("Explicitly enabled by host.");
        HostControlPromptChanged?.Invoke(this, null);
    }

    [RelayCommand]
    public async Task StopRemoteControlAsync()
    {
        if (_streamingCoordinator is null || !IsHostSession)
        {
            return;
        }

        await _streamingCoordinator.RevokeRemoteControlAsync("Stopped immediately by host.");
        HostControlPromptChanged?.Invoke(this, null);
        _toastAction("Remote control stopped and all held inputs released.", false);
    }

    partial void OnIsControlsPopoverOpenChanged(bool value) => NotifyToolbarProperties();
    partial void OnIsMorePopoverOpenChanged(bool value) => NotifyToolbarProperties();
    partial void OnIsFullScreenChanged(bool value) => NotifyToolbarProperties();
    partial void OnIsActualSizeViewChanged(bool value)
    {
        OnPropertyChanged(nameof(VideoStretch));
        OnPropertyChanged(nameof(VideoScrollVisibility));
    }
    partial void OnIsViewerMouseInputEnabledChanged(bool value) => OnPropertyChanged(nameof(ActiveInputModeText));
    partial void OnIsViewerKeyboardInputEnabledChanged(bool value) => OnPropertyChanged(nameof(ActiveInputModeText));
    partial void OnIsControlEnabledChanged(bool value) => OnPropertyChanged(nameof(ActiveInputModeText));
    partial void OnIsStreamingChanged(bool value)
    {
        OnPropertyChanged(nameof(ConnectionPillLabel));
        OnPropertyChanged(nameof(CanRequestControl));
        OnPropertyChanged(nameof(CanReleaseControl));
        OnPropertyChanged(nameof(CanHostEnableControl));
        OnPropertyChanged(nameof(CanHostStopControl));
        OnPropertyChanged(nameof(CanRequestClipboard));
        OnPropertyChanged(nameof(CanViewerStopClipboard));
        OnPropertyChanged(nameof(CanHostEnableClipboard));
        OnPropertyChanged(nameof(CanHostStopClipboard));
        OnPropertyChanged(nameof(CanRequestAudio));
        OnPropertyChanged(nameof(CanHostEnableAudio));
        OnPropertyChanged(nameof(CanHostStopAudio));
        OnPropertyChanged(nameof(CanViewerMuteAudio));
        OnPropertyChanged(nameof(IsClipboardStatusOnly));
        OnPropertyChanged(nameof(IsAudioStatusOnly));
    }

    partial void OnIsCapturingChanged(bool value) => OnPropertyChanged(nameof(ConnectionPillLabel));
    partial void OnCanUseLocalCaptureChanged(bool value) => OnPropertyChanged(nameof(IsLocalPreviewOnly));
    partial void OnHasActiveRemoteSessionChanged(bool value) => OnPropertyChanged(nameof(IsLocalPreviewOnly));

    private void NotifyToolbarProperties()
    {
        OnPropertyChanged(nameof(HasAnyPopoverOpen));
        OnPropertyChanged(nameof(FullScreenButtonLabel));
        OnPropertyChanged(nameof(ConnectionPillLabel));
        OnPropertyChanged(nameof(ActiveInputModeText));
    }

    public void SendViewerPointerMove(double normalizedX, double normalizedY)
    {
        if (_streamingCoordinator is null || !IsViewerSession || !IsControlEnabled || !IsViewerMouseInputEnabled)
        {
            return;
        }

        string monId = SelectedMonitor?.Monitor.MonitorId ?? _streamingCoordinator.ActiveRemoteMonitorId;
        _ = _streamingCoordinator.SendMouseMoveAsync(new RemoteMouseMoveEvent(normalizedX, normalizedY, monId));
    }

    public void SendViewerPointerButton(RemoteMouseButton button, bool isPressed, double normalizedX, double normalizedY)
    {
        if (_streamingCoordinator is null || !IsViewerSession || !IsControlEnabled || !IsViewerMouseInputEnabled)
        {
            return;
        }

        string monId = SelectedMonitor?.Monitor.MonitorId ?? _streamingCoordinator.ActiveRemoteMonitorId;
        _ = _streamingCoordinator.SendMouseButtonAsync(
            new RemoteMouseButtonEvent(button, isPressed, normalizedX, normalizedY, monId));
    }

    public void SendViewerScroll(double deltaX, double deltaY, double normalizedX, double normalizedY)
    {
        if (_streamingCoordinator is null || !IsViewerSession || !IsControlEnabled || !IsViewerMouseInputEnabled)
        {
            return;
        }

        string monId = SelectedMonitor?.Monitor.MonitorId ?? _streamingCoordinator.ActiveRemoteMonitorId;
        _ = _streamingCoordinator.SendScrollAsync(
            new RemoteScrollEvent(deltaX, deltaY, normalizedX, normalizedY, monId));
    }

    public void SendViewerKey(RemoteKeyEvent keyEvent)
    {
        if (_streamingCoordinator is null || !IsViewerSession || !IsControlEnabled || !IsViewerKeyboardInputEnabled)
        {
            return;
        }

        _ = _streamingCoordinator.SendKeyAsync(keyEvent);
    }

    [RelayCommand]
    private void ToggleControlsPopover()
    {
        bool next = !IsControlsPopoverOpen;
        IsMorePopoverOpen = false;
        IsControlsPopoverOpen = next;
        IsToolbarVisible = true;
    }

    [RelayCommand]
    private void ToggleMorePopover()
    {
        bool next = !IsMorePopoverOpen;
        IsControlsPopoverOpen = false;
        IsMorePopoverOpen = next;
        IsToolbarVisible = true;
    }

    [RelayCommand]
    private void ClosePopovers()
    {
        IsControlsPopoverOpen = false;
        IsMorePopoverOpen = false;
    }

    [RelayCommand]
    private void ToggleTelemetryExpanded() => IsTelemetryExpanded = !IsTelemetryExpanded;

    [RelayCommand]
    private async Task ToggleRecordingAsync()
    {
        if (IsRecording)
        {
            string? savedPath = await StopLocalRecordingAsync();
            if (!string.IsNullOrWhiteSpace(savedPath))
            {
                _toastAction($"Screen recording saved locally: {savedPath}", false);
            }
            return;
        }

        if (!IsStreaming)
        {
            _toastAction("Start or connect to a stream before recording.", true);
            return;
        }

        IFileDialogService? dialogService = _serviceProvider.GetService<IFileDialogService>();
        string? folder = dialogService is not null
            ? await dialogService.PickFolderAsync("Choose Folder to Save Local Recording")
            : null;
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(folder);
            string filePath = Path.Combine(folder, $"DeTele-Recording-{DateTime.Now:yyyyMMdd-HHmmss}.mp4");
            int width = PreviewPixelWidth > 0 ? PreviewPixelWidth : 1920;
            int height = PreviewPixelHeight > 0 ? PreviewPixelHeight : 1080;
            var recorder = LocalMp4ScreenRecorder.Start(filePath, width, height, (int)SelectedFrameRate);
            lock (_recorderSync)
            {
                _localRecorder = recorder;
            }
            IsRecording = true;
            RecordingButtonLabel = "Stop Rec";
            _toastAction($"Recording locally to {Path.GetFileName(filePath)}", false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to start local screen recording.");
            _toastAction($"Could not start recording: {ex.Message}", true);
        }
    }

    private async Task<string?> StopLocalRecordingAsync()
    {
        LocalMp4ScreenRecorder? recorder;
        lock (_recorderSync)
        {
            recorder = _localRecorder;
            _localRecorder = null;
        }

        if (recorder is null)
        {
            IsRecording = false;
            RecordingButtonLabel = "Record";
            return null;
        }

        string path = recorder.OutputFilePath;
        try
        {
            await recorder.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error finalizing screen recording.");
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                IsRecording = false;
                RecordingButtonLabel = "Record";
            });
        }

        return path;
    }

    [RelayCommand]
    private void SetFitToWindow() => IsActualSizeView = false;

    [RelayCommand]
    private void SetActualSizeView() => IsActualSizeView = true;

    [RelayCommand]
    private void SendTaskManagerShortcut()
    {
        if (_streamingCoordinator is null || !IsViewerSession || !IsControlEnabled)
        {
            _toastAction("Enable remote control first to send keyboard shortcuts.", true);
            return;
        }

        const int vkCtrl = 0x11;
        const int vkShift = 0x10;
        const int vkEsc = 0x1B;
        SendViewerKey(new RemoteKeyEvent(vkCtrl, IsPressed: true, Shift: false, Control: true, Alt: false, Meta: false));
        SendViewerKey(new RemoteKeyEvent(vkShift, IsPressed: true, Shift: true, Control: true, Alt: false, Meta: false));
        SendViewerKey(new RemoteKeyEvent(vkEsc, IsPressed: true, Shift: true, Control: true, Alt: false, Meta: false));
        SendViewerKey(new RemoteKeyEvent(vkEsc, IsPressed: false, Shift: true, Control: true, Alt: false, Meta: false));
        SendViewerKey(new RemoteKeyEvent(vkShift, IsPressed: false, Shift: false, Control: true, Alt: false, Meta: false));
        SendViewerKey(new RemoteKeyEvent(vkCtrl, IsPressed: false, Shift: false, Control: false, Alt: false, Meta: false));
    }

    [RelayCommand]
    private void SendAltTabShortcut()
    {
        if (_streamingCoordinator is null || !IsViewerSession || !IsControlEnabled)
        {
            _toastAction("Enable remote control first to send keyboard shortcuts.", true);
            return;
        }

        const int vkAlt = 0x12;
        const int vkTab = 0x09;
        SendViewerKey(new RemoteKeyEvent(vkAlt, IsPressed: true, Shift: false, Control: false, Alt: true, Meta: false));
        SendViewerKey(new RemoteKeyEvent(vkTab, IsPressed: true, Shift: false, Control: false, Alt: true, Meta: false));
        SendViewerKey(new RemoteKeyEvent(vkTab, IsPressed: false, Shift: false, Control: false, Alt: true, Meta: false));
        SendViewerKey(new RemoteKeyEvent(vkAlt, IsPressed: false, Shift: false, Control: false, Alt: false, Meta: false));
    }

    [RelayCommand]
    private void ReturnToDashboard()
    {
        ClosePopovers();
        ReturnToDashboardRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ReleaseKeys() => ReleaseViewerHeldInputs();

    public void ReleaseViewerHeldInputs()
    {
        if (_streamingCoordinator is null || !IsViewerSession || !IsControlEnabled)
        {
            return;
        }

        _ = _streamingCoordinator.SendReleaseAllInputsAsync();
    }

    private void OnRemoteFrameDecoded(object? sender, ICapturedFrame frame)
    {
        LocalMp4ScreenRecorder? recorder;
        lock (_recorderSync)
        {
            recorder = _localRecorder;
        }
        recorder?.EnqueueFrame(frame.PlaneData.Span, frame.Width, frame.Height, frame.Stride);
        EnqueueFrameForUiRender(frame, isStreamingFrame: true);
    }

    private void OnRemoteSignalingDisconnected(object? sender, string reason)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (_session is null || Volatile.Read(ref _isDisconnecting) != 0)
            {
                return;
            }

            if (!IsExplicitUserDisconnectReason(reason) && _streamingCoordinator is { IsPeerConnected: true })
            {
                CancellationToken ct = _sessionLifecycleCts?.Token ?? CancellationToken.None;
                try
                {
                    for (int i = 0; i < 8; i++)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(true);
                        if (_session is null || Volatile.Read(ref _isDisconnecting) != 0)
                        {
                            return;
                        }
                        if (_streamingCoordinator is not { IsPeerConnected: true })
                        {
                            break;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (_streamingCoordinator is { IsPeerConnected: true })
                {
                    _logger.LogInformation("Ignored transient remote signaling disconnect ({Reason}) while WebRTC media remains connected.", reason);
                    _toastAction("Signaling interrupted — keeping active WebRTC session.", false);
                    return;
                }
            }

            string message = string.IsNullOrWhiteSpace(reason) ? "Remote WebRTC session disconnected." : reason;
            await DisconnectCoreAsync(message);
        });
    }

    private static bool IsExplicitUserDisconnectReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return false;
        }

        return reason.Contains("user", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("viewer", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("host", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("cancel", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("reject", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("shutting down", StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    private async Task StartCaptureAsync()
    {
        if (IsCapturing)
        {
            return;
        }

        if (SelectedMonitor is null)
        {
            await RefreshMonitorsAsync();
            if (SelectedMonitor is null)
            {
                CaptureStatusText = "No active display found to capture.";
                _toastAction("No monitor available for capture.", true);
                return;
            }
        }

        try
        {
            CaptureStatusText = "Initializing native capture...";
            var options = new CaptureSessionOptions(
                SelectedMonitor.Monitor.MonitorId,
                TargetFps: (int)SelectedFrameRate,
                CaptureCursor: true);

            IScreenCaptureSession session = await _captureService.CreateSessionAsync(options);
            session.FrameArrived += OnCapturedFrameArrived;
            if (session is WindowsScreenCaptureSession winSession)
            {
                winSession.CaptureFaulted += OnCaptureFaulted;
            }

            _captureSession = session;
            await session.StartAsync();

            IsCapturing = true;
            string backend = session is WindowsScreenCaptureSession ws ? ws.ActiveBackendName : _captureService.AdapterName;
            CaptureStatusText = $"Capturing ({backend})";
            UpdateTelemetryLabels();
            _toastAction($"Started capture on {SelectedMonitor.Monitor.FriendlyName} ({backend}).", false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start screen capture.");
            await CleanupCaptureSessionAsync();
            CaptureStatusText = $"Capture failed: {ex.Message}";
            _toastAction(ex.Message, true);
        }
    }

    [RelayCommand]
    public async Task StopCaptureAsync()
    {
        if (!IsCapturing && _captureSession is null)
        {
            return;
        }

        await CleanupCaptureSessionAsync();
        CaptureStatusText = "Stopped";
        FpsIndicator = "0.0 FPS";
        CapturePerformanceDetail = "Frames: 0 · Dropped: 0 · Latency: 0.0 ms";
        UpdateTelemetryLabels();
    }

    private async Task CleanupCaptureSessionAsync()
    {
        IScreenCaptureSession? session = _captureSession;
        _captureSession = null;
        IsCapturing = false;

        if (session is not null)
        {
            session.FrameArrived -= OnCapturedFrameArrived;
            if (session is WindowsScreenCaptureSession winSession)
            {
                winSession.CaptureFaulted -= OnCaptureFaulted;
            }

            try
            {
                await session.StopAsync();
                await session.DisposeAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error while disposing capture session.");
            }
        }

        ClearPendingRenderFrame();
    }

    private void OnCapturedFrameArrived(object? sender, ICapturedFrame frame)
        => EnqueueFrameForUiRender(frame, isStreamingFrame: false);

    private void EnqueueFrameForUiRender(ICapturedFrame frame, bool isStreamingFrame)
    {
        if (isStreamingFrame ? !IsStreaming : !IsCapturing)
        {
            return;
        }

        ReadOnlySpan<byte> src = frame.PlaneData.Span;
        int requiredBytes = frame.Stride * frame.Height;
        if (frame.Width <= 0 || frame.Height <= 0 || requiredBytes <= 0 || src.Length < requiredBytes)
        {
            return;
        }

        byte[] pooled = ArrayPool<byte>.Shared.Rent(requiredBytes);
        src[..requiredBytes].CopyTo(pooled);

        var nextFrame = new PendingRenderFrame(pooled, frame.Width, frame.Height, frame.Stride, frame.ReceivedTimestampTicks);
        PendingRenderFrame? replaced = Interlocked.Exchange(ref _pendingRenderFrame, nextFrame);
        if (replaced is not null)
        {
            Interlocked.Increment(ref _renderDroppedFrames);
            ArrayPool<byte>.Shared.Return(replaced.Buffer);
        }

        if (Interlocked.CompareExchange(ref _renderScheduled, 1, 0) == 0)
        {
            Dispatcher.UIThread.Post(RenderLatestFrameOnUiThread, DispatcherPriority.Render);
        }
    }

    private void RenderLatestFrameOnUiThread()
    {
        PendingRenderFrame? frame = null;
        try
        {
            Interlocked.Exchange(ref _renderScheduled, 0);
            frame = Interlocked.Exchange(ref _pendingRenderFrame, null);
            if (frame is null || (!IsCapturing && !IsStreaming))
            {
                return;
            }

            long renderStart = Stopwatch.GetTimestamp();
            int width = frame.Width;
            int height = frame.Height;
            int stride = frame.Stride;

            WriteableBitmap? targetBitmap = _useSlotBNext ? _bitmapSlotB : _bitmapSlotA;
            if (targetBitmap is null ||
                targetBitmap.PixelSize.Width != width ||
                targetBitmap.PixelSize.Height != height ||
                targetBitmap.Dpi != _videoBitmapDpi)
            {
                targetBitmap?.Dispose();
                targetBitmap = new WriteableBitmap(
                    new PixelSize(width, height),
                    _videoBitmapDpi,
                    PixelFormat.Bgra8888,
                    AlphaFormat.Opaque);

                if (_useSlotBNext)
                {
                    _bitmapSlotB = targetBitmap;
                }
                else
                {
                    _bitmapSlotA = targetBitmap;
                }
            }

            using (ILockedFramebuffer fb = targetBitmap.Lock())
            {
                int copyRowBytes = Math.Min(stride, fb.RowBytes);
                if (stride == fb.RowBytes)
                {
                    Marshal.Copy(frame.Buffer, 0, fb.Address, copyRowBytes * height);
                }
                else
                {
                    for (int y = 0; y < height; y++)
                    {
                        Marshal.Copy(frame.Buffer, y * stride, IntPtr.Add(fb.Address, y * fb.RowBytes), copyRowBytes);
                    }
                }
            }

            PreviewPixelWidth = width;
            PreviewPixelHeight = height;
            PreviewBitmap = targetBitmap;
            _useSlotBNext = !_useSlotBNext;
            HasCapturedFrame = true;
            FrameSequence++;

            long nowTicks = Stopwatch.GetTimestamp();
            double renderMs = Stopwatch.GetElapsedTime(renderStart, nowTicks).TotalMilliseconds;
            _rollingRenderMs = _rollingRenderMs <= 0 ? renderMs : (_rollingRenderMs * 0.8) + (renderMs * 0.2);
            _streamingCoordinator?.RecordRenderedFrame(
                _rollingRenderMs,
                Interlocked.Read(ref _renderDroppedFrames), frame.ReceivedTimestampTicks);

            // If a newer frame arrived while we blitted this one, schedule one immediate follow-up render
            if (Volatile.Read(ref _pendingRenderFrame) is not null &&
                Interlocked.CompareExchange(ref _renderScheduled, 1, 0) == 0)
            {
                Dispatcher.UIThread.Post(RenderLatestFrameOnUiThread, DispatcherPriority.Render);
            }
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _renderScheduled, 0);
            _logger.LogWarning(ex, "UI frame blit error.");
        }
        finally
        {
            if (frame is not null)
            {
                ArrayPool<byte>.Shared.Return(frame.Buffer);
            }
        }
    }

    internal void SetVideoRenderScaling(double scaling)
    {
        // Keep WriteableBitmap at 96 DPI: Avalonia's Image.Render treats Source.Size as source pixels,
        // which crops frames to 1/scaling when bitmap DPI != 96.
        _ = scaling;
        _videoBitmapDpi = new Vector(96, 96);
    }

    private void ClearPendingRenderFrame()
    {
        PendingRenderFrame? stray = Interlocked.Exchange(ref _pendingRenderFrame, null);
        if (stray is not null)
        {
            ArrayPool<byte>.Shared.Return(stray.Buffer);
        }
    }

    private void ResetRenderBitmaps()
    {
        PreviewBitmap = null;
        _bitmapSlotA?.Dispose();
        _bitmapSlotA = null;
        _bitmapSlotB?.Dispose();
        _bitmapSlotB = null;
        _useSlotBNext = false;
    }

    private void OnCaptureFaulted(object? sender, CaptureException ex)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            await CleanupCaptureSessionAsync();
            CaptureStatusText = $"Capture interrupted: {ex.Message}";
            _toastAction(ex.Message, true);
        });
    }

    partial void OnSelectedMonitorChanged(MonitorOptionItem? value)
    {
        OnPropertyChanged(nameof(CanSelectMonitor));
        OnPropertyChanged(nameof(HasMultipleMonitors));
        OnPropertyChanged(nameof(ActiveMonitorPositionLabel));
        if (value is null)
        {
            return;
        }

        if (!IsCapturing && !IsStreaming)
        {
            ResolutionIndicator = $"{value.Monitor.Width}×{value.Monitor.Height} (Ready)";
            return;
        }

        if (_suppressMonitorSelectionSync || !IsStreaming || _streamingCoordinator is null)
        {
            return;
        }

        if (string.Equals(_syncedActiveMonitorId, value.Monitor.MonitorId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _syncedActiveMonitorId = value.Monitor.MonitorId;
        if (IsHostSession)
        {
            _ = _streamingCoordinator.SwitchHostMonitorAsync(value.Monitor);
        }
        else if (IsViewerSession)
        {
            _ = _streamingCoordinator.SendSelectMonitorAsync(value.Monitor.MonitorId);
        }
    }

    [RelayCommand]
    private void CycleMonitor()
    {
        if (MonitorOptions.Count <= 1 || SelectedMonitor is null)
        {
            return;
        }

        int currentIdx = MonitorOptions.IndexOf(SelectedMonitor);
        int nextIdx = currentIdx >= 0 ? (currentIdx + 1) % MonitorOptions.Count : 0;
        SelectedMonitor = MonitorOptions[nextIdx];
    }

    [RelayCommand]
    private void ToggleFullScreen()
    {
        IsFullScreen = !IsFullScreen;
        _windowStateService.SetFullScreen(IsFullScreen);
    }

    [RelayCommand]
    private void ToggleDisplaySettings()
    {
        IsDisplaySettingsOpen = !IsDisplaySettingsOpen;
        if (IsDisplaySettingsOpen)
        {
            IsFileTransferPanelOpen = false;
        }
    }

    [RelayCommand]
    private void ToggleFileTransfersPanel()
    {
        IsFileTransferPanelOpen = !IsFileTransferPanelOpen;
        if (IsFileTransferPanelOpen)
        {
            IsDisplaySettingsOpen = false;
        }
    }

    [RelayCommand]
    private async Task SendFileAsync()
    {
        if (_streamingCoordinator is null || !IsStreaming)
        {
            return;
        }

        try
        {
            IFileDialogService? dialogService = _serviceProvider.GetService<IFileDialogService>();
            string? path = dialogService is not null
                ? await dialogService.PickOpenFileAsync("Select File to Send Securely")
                : null;
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            await _streamingCoordinator.OfferFileAsync(path);
            IsDisplaySettingsOpen = false;
            IsFileTransferPanelOpen = true;
            _toastAction($"File transfer offer sent: {Path.GetFileName(path)}", false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to initiate file transfer.");
            _toastAction(ex.Message, true);
        }
    }

    [RelayCommand]
    private async Task ApplyDisplayPreferencesAsync()
    {
        var result = await _settingsService.UpdateAsync(s => s with
        {
            PreferredResolution = SelectedResolution,
            PreferredFrameRate = SelectedFrameRate,
            VideoQualityPreset = SelectedQualityPreset
        });

        if (_streamingCoordinator is { IsStreaming: true })
        {
            await _streamingCoordinator.RequestStreamQualityAsync(
                SelectedResolution,
                SelectedFrameRate,
                SelectedQualityPreset);
        }

        UpdateTelemetryLabels();
        IsDisplaySettingsOpen = false;
        _toastAction(result.IsSuccess ? "Display preferences updated." : result.Error!.DisplayMessage, result.IsFailure);
    }

    [RelayCommand]
    private Task DisconnectAsync()
        => DisconnectCoreAsync(null);

    private async Task DisconnectCoreAsync(string? disconnectNotice)
    {
        if (Interlocked.Exchange(ref _isDisconnecting, 1) != 0)
        {
            return;
        }

        try
        {
            _sessionLifecycleCts?.Cancel();
            await StopStreamingAsync();
            await StopCaptureAsync();

            if (_lanSignaling is not null)
            {
                _lanSignaling.RemoteDisconnected -= OnRemoteSignalingDisconnected;
                if (disconnectNotice is null)
                {
                    await _lanSignaling.SendSessionEndAsync("Session disconnected by user.");
                }
                await _lanSignaling.DisposeAsync();
                _lanSignaling = null;
            }

            if (_session is null)
            {
                return;
            }

            if (_requestService.ActiveSession is not null)
            {
                var result = await _requestService.DisconnectActiveSessionAsync(disconnectNotice ?? "Disconnected from session viewer.");
                if (result.IsFailure)
                {
                    _toastAction(result.Error!.DisplayMessage, true);
                }
                else
                {
                    _toastAction(disconnectNotice ?? "Remote session disconnected.", false);
                }
            }
            else
            {
                ConnectionSession completedSession = _session;
                string completedOutcome = disconnectNotice ?? "Session ended.";

                // Viewer / centralized WAN session managed outside local incoming RequestService
                if (_stateService.CanTransitionTo(ConnectionState.Disconnecting))
                {
                    _stateService.TransitionTo(ConnectionState.Disconnecting, "Disconnecting session");
                    _stateService.TransitionTo(ConnectionState.Online, "Session ended");
                }

                DetachSession();
                LanViewerSessionDisconnected?.Invoke(this, EventArgs.Empty);
                _toastAction(disconnectNotice ?? "Remote WebRTC session disconnected.", false);
                await RecordCompletedSessionIfNeededAsync(completedSession, completedOutcome);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _isDisconnecting, 0);
        }
    }

    private async Task RecordCompletedSessionIfNeededAsync(ConnectionSession session, string outcome)
    {
        lock (_recordedHistorySessionIds)
        {
            if (!_recordedHistorySessionIds.Add(session.SessionId))
            {
                return;
            }
        }

        IRecentSessionService? recentService = _serviceProvider.GetService<IRecentSessionService>();
        if (recentService is null)
        {
            return;
        }

        try
        {
            var record = new RecentSessionRecord(
                session.SessionId,
                session.RemoteDeviceId,
                session.RemoteDeviceInfo?.DisplayName ?? $"Device {session.RemoteDeviceId}",
                session.Direction,
                session.StartedAtUtc,
                session.EndedAtUtc ?? _timeProvider.GetUtcNow(),
                string.IsNullOrWhiteSpace(outcome) ? "Session ended." : outcome,
                session.IsMockSession);
            await recentService.RecordAsync(record);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to save session history record for {SessionId}.", session.SessionId);
        }
    }
}
