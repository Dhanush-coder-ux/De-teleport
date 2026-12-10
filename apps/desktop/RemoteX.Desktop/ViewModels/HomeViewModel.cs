using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteX.Contracts.Services;
using RemoteX.Core.Results;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using RemoteX.Domain.ValueObjects;
using RemoteX.WebRTC.Signaling;

namespace RemoteX.Desktop.ViewModels;

public sealed partial class HomeViewModel : ViewModelBase
{
    private readonly IDeviceIdentityService _identityService;
    private readonly IPairingCodeService _pairingCodeService;
    private readonly IClipboardService _clipboardService;
    private readonly IConnectionStateService _stateService;
    private readonly IConnectionRequestService _requestService;
    private readonly IRecentSessionService _recentSessionService;
    private readonly ISettingsService _settingsService;
    private readonly AuthenticatedLanSignalingServer _lanServer;
    private readonly TimeProvider _timeProvider;

    private readonly Action<NavigationSection, string?> _navigateAction;
    private readonly Action<string, bool> _toastAction;
    private string? _localDeviceId;
    private bool _usesOnlineDevice;
    private BackendConnectionState _onlineConnectionState;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyDeviceIdCommand))]
    private string _deviceIdText = "Pending registration";

    [ObservableProperty]
    private string? _onlineDeviceStatus;

    [ObservableProperty]
    private bool _canRetryOnlineConnection;

    public Func<Task>? ReconnectOnlineDeviceAsync { get; set; }

    [ObservableProperty]
    private string _deviceAlias = "De-Tele Workstation";

    [ObservableProperty]
    private string _pairingCodeText = "---- ----";

    [ObservableProperty]
    private string _pairingExpiryText = "Generating...";

    [ObservableProperty]
    private bool _isCodeConsumed;

    [ObservableProperty]
    private ConnectionState _connectionState = ConnectionState.Offline;

    [ObservableProperty]
    private string _connectionStateLabel = "Offline";

    [ObservableProperty]
    private string _targetDeviceIdInput = string.Empty;

    [ObservableProperty]
    private string _quickAccessCodeInput = string.Empty;

    [ObservableProperty]
    private string? _validationError;

    [ObservableProperty]
    private bool _hasRecentSessions;

    [ObservableProperty]
    private bool _isLanListening;

    [ObservableProperty]
    private string _lanEndpointText = "LAN Listener Off";

    [ObservableProperty]
    private string? _lanCertificateFingerprint;

    public ObservableCollection<RecentSessionRecord> RecentPreview { get; } = [];

    public HomeViewModel(
        IDeviceIdentityService identityService,
        IPairingCodeService pairingCodeService,
        IClipboardService clipboardService,
        IConnectionStateService stateService,
        IConnectionRequestService requestService,
        IRecentSessionService recentSessionService,
        ISettingsService settingsService,
        AuthenticatedLanSignalingServer lanServer,
        TimeProvider timeProvider,
        Action<NavigationSection, string?> navigateAction,
        Action<string, bool> toastAction)
    {
        _identityService = identityService;
        _pairingCodeService = pairingCodeService;
        _clipboardService = clipboardService;
        _stateService = stateService;
        _requestService = requestService;
        _recentSessionService = recentSessionService;
        _settingsService = settingsService;
        _lanServer = lanServer;
        _timeProvider = timeProvider;
        _navigateAction = navigateAction;
        _toastAction = toastAction;

        _pairingCodeService.CredentialChanged += (_, _) => RefreshCredentialDisplay();
        _stateService.StateChanged += (_, args) => UpdateState(args.NewState);
        _recentSessionService.HistoryChanged += async (_, _) => await LoadRecentPreviewAsync();
    }

    public bool IsOnline => ConnectionState != ConnectionState.Offline;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var idResult = await _identityService.GetOrCreateIdentityAsync(ct);
        if (idResult.IsSuccess && idResult.Value is not null)
        {
            _localDeviceId = idResult.Value.DeviceId.Value;
            DeviceIdText = _localDeviceId;
            DeviceAlias = idResult.Value.DeviceAlias;
        }

        _pairingCodeService.GetOrIssueActiveCredential();
        RefreshCredentialDisplay();
        UpdateState(_stateService.CurrentState);
    }

    public void RefreshCountdownTick()
    {
        PairingCredential? credential = _pairingCodeService.CurrentCredential;
        DateTimeOffset now = _timeProvider.GetUtcNow();

        if (credential is null || credential.IsConsumed || credential.IsExpired(now))
        {
            // Auto-issue fresh credential when old one expires and no session/request is holding it
            if (ConnectionState == ConnectionState.Online)
            {
                _pairingCodeService.GetOrIssueActiveCredential();
            }
        }

        RefreshCredentialDisplay();
    }

    private void RefreshCredentialDisplay()
    {
        PairingCredential? credential = _pairingCodeService.CurrentCredential;
        if (credential is null)
        {
            PairingCodeText = "---- ----";
            PairingExpiryText = "No active code";
            IsCodeConsumed = false;
            return;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        PairingCodeText = credential.Code.ExposeFormatted();
        IsCodeConsumed = credential.IsConsumed;

        if (credential.IsConsumed)
        {
            PairingExpiryText = "Used (single-use) — click refresh for a new code";
        }
        else if (credential.IsExpired(now))
        {
            PairingExpiryText = "Expired — regenerating...";
        }
        else
        {
            TimeSpan remaining = credential.GetRemainingLifetime(now);
            PairingExpiryText = $"Expires in {(int)remaining.TotalMinutes:D2}:{remaining.Seconds:D2}";
        }
    }

    private void UpdateState(ConnectionState state)
    {
        ConnectionState = state;
        OnPropertyChanged(nameof(DisplayConnectionState));
        ConnectionStateLabel = DisplayConnectionState switch
        {
            ConnectionState.Offline when _usesOnlineDevice && state == ConnectionState.Online => "Online signaling unavailable",
            ConnectionState.Offline => "Offline",
            ConnectionState.Online => "Online — Ready for connections",
            ConnectionState.Connecting => "Connecting...",
            ConnectionState.AwaitingApproval => "Awaiting Approval",
            ConnectionState.Connected => "Connected (Active Session)",
            ConnectionState.Reconnecting => "Reconnecting...",
            ConnectionState.Disconnecting => "Disconnecting...",
            ConnectionState.Failed => "Connection Failed",
            _ => state.ToString()
        };
        OnPropertyChanged(nameof(IsOnline));
    }

    public ConnectionState DisplayConnectionState =>
        _usesOnlineDevice && ConnectionState == ConnectionState.Online &&
        _onlineConnectionState != BackendConnectionState.Connected
            ? _onlineConnectionState is BackendConnectionState.Connecting or BackendConnectionState.Reconnecting
                ? ConnectionState.Connecting : ConnectionState.Offline
            : ConnectionState;

    public void UpdateOnlineDevice(
        bool usesOnlineDevice, string? registeredCode, BackendConnectionState state, string? error, bool busy)
    {
        _usesOnlineDevice = usesOnlineDevice;
        _onlineConnectionState = state;
        DeviceIdText = (usesOnlineDevice ? registeredCode : _localDeviceId) ?? "Pending registration";
        OnlineDeviceStatus = !usesOnlineDevice || state == BackendConnectionState.Connected
            ? null : error ?? (busy && registeredCode is null
            ? "Registering this device…"
            : "Online connections need a signaling connection.");
        CanRetryOnlineConnection = usesOnlineDevice && !busy && state != BackendConnectionState.Connected;
        UpdateState(_stateService.CurrentState);
    }

    [RelayCommand]
    private Task RetryOnlineConnectionAsync() => ReconnectOnlineDeviceAsync?.Invoke() ?? Task.CompletedTask;

    public async Task LoadRecentPreviewAsync()
    {
        var items = await _recentSessionService.GetRecentAsync();
        RecentPreview.Clear();
        foreach (RecentSessionRecord item in items.Take(4))
        {
            RecentPreview.Add(item);
        }

        HasRecentSessions = RecentPreview.Count > 0;
    }

    private bool CanCopyDeviceId() => DeviceId.TryParse(DeviceIdText, out _);

    [RelayCommand(CanExecute = nameof(CanCopyDeviceId))]
    private async Task CopyDeviceIdAsync()
    {
        OperationResult result = await _clipboardService.CopyTextAsync(DeviceIdText, "Device ID");
        _toastAction(result.IsSuccess ? "Device ID copied to clipboard." : result.Error!.DisplayMessage, result.IsFailure);
    }

    [RelayCommand]
    private async Task CopyPairingCodeAsync()
    {
        PairingCredential? current = _pairingCodeService.CurrentCredential;
        if (current is null || !current.IsActive(_timeProvider.GetUtcNow()))
        {
            _pairingCodeService.RotateCredential();
            current = _pairingCodeService.CurrentCredential;
        }

        string code = current?.Code.ExposeFormatted() ?? string.Empty;
        OperationResult result = await _clipboardService.CopyTextAsync(code, "Temporary Access Code");
        _toastAction(result.IsSuccess ? "Temporary access code copied to clipboard." : result.Error!.DisplayMessage, result.IsFailure);
    }

    [RelayCommand]
    private void RegeneratePairingCode()
    {
        _pairingCodeService.RotateCredential();
        RefreshCredentialDisplay();
        _toastAction("Generated a new single-use access code.", false);
    }

    [RelayCommand]
    private void ToggleOnlineStatus()
    {
        if (ConnectionState == ConnectionState.Offline)
        {
            var res = _stateService.TransitionTo(ConnectionState.Online, "User switched status to Online.");
            _toastAction(res.IsSuccess ? "Device is now Online." : res.Error!.DisplayMessage, res.IsFailure);
        }
        else if (ConnectionState == ConnectionState.Online)
        {
            var res = _stateService.TransitionTo(ConnectionState.Offline, "User switched status to Offline.");
            _toastAction(res.IsSuccess ? "Device is now Offline." : res.Error!.DisplayMessage, res.IsFailure);
        }
        else
        {
            _toastAction("Cannot toggle availability while a connection is active or pending.", true);
        }
    }

    [RelayCommand]
    private void StartConnect()
    {
        ValidationError = null;
        if (string.IsNullOrWhiteSpace(TargetDeviceIdInput))
        {
            _navigateAction(NavigationSection.Connect, null);
            return;
        }

        if (!_identityService.ValidateDeviceIdFormat(TargetDeviceIdInput, out DeviceId normalized))
        {
            ValidationError = "Enter a valid 9-digit Device ID (e.g. 482-910-374).";
            return;
        }

        TargetDeviceIdInput = normalized.Value;
        _navigateAction(NavigationSection.Connect, $"{normalized.Value}|{QuickAccessCodeInput}");
    }

    [RelayCommand]
    private void OpenRecentSessions() => _navigateAction(NavigationSection.RecentSessions, null);

    [RelayCommand]
    private void OpenSettings() => _navigateAction(NavigationSection.Settings, null);

    [RelayCommand]
    private void OpenLocalCapturePreview() => _navigateAction(NavigationSection.SessionViewer, null);

    [RelayCommand]
    private async Task ToggleLanListenerAsync()
    {
        if (_lanServer.IsListening)
        {
            await _lanServer.StopAsync();
            IsLanListening = false;
            LanEndpointText = "LAN Listener Off";
            LanCertificateFingerprint = null;
            _toastAction("LAN signaling listener stopped.", false);
            return;
        }

        try
        {
            int port = _settingsService.CurrentSettings.Sanitize().LanSignalingPort;
            _lanServer.Start(port);
            IsLanListening = true;
            string localIp = LanNetworkDiscovery.GetPrimaryLanIpv4OrLoopback();
            LanEndpointText = $"LAN Endpoint: {localIp}:{_lanServer.ListeningPort} (TLS)";
            LanCertificateFingerprint = _lanServer.CertificateFingerprintSha256;
            _toastAction($"Listening for authenticated LAN peers on {localIp}:{_lanServer.ListeningPort}.", false);
        }
        catch (Exception ex)
        {
            IsLanListening = false;
            LanEndpointText = "LAN Listener Failed";
            LanCertificateFingerprint = null;
            _toastAction($"Failed to start LAN listener: {ex.Message}", true);
        }
    }

    [RelayCommand]
    private async Task CopyLanFingerprintAsync()
    {
        if (string.IsNullOrWhiteSpace(LanCertificateFingerprint))
        {
            return;
        }

        OperationResult result = await _clipboardService.CopyTextAsync(LanCertificateFingerprint, "TLS Certificate Fingerprint");
        _toastAction(result.IsSuccess ? "TLS certificate fingerprint copied." : result.Error!.DisplayMessage, result.IsFailure);
    }

    [RelayCommand]
    private void ReconnectFromHistory(RecentSessionRecord? record)
    {
        if (record is null)
        {
            return;
        }

        _navigateAction(NavigationSection.Connect, record.RemoteDeviceId.Value);
    }

    /// <summary>
    /// Milestone 1 development helper to trigger a real incoming connection request workflow
    /// using the active single-use pairing code so host approval, rejection, and expiry can be tested.
    /// </summary>
    [RelayCommand]
    private async Task SimulateIncomingRequestAsync()
    {
        var credResult = _pairingCodeService.GetOrIssueActiveCredential();
        if (credResult.IsFailure || credResult.Value is null)
        {
            _toastAction("Unable to obtain an active pairing code for simulation.", true);
            return;
        }

        DeviceId simulatedPeerId = DeviceId.GenerateRandom();
        while (simulatedPeerId.Value == DeviceIdText)
        {
            simulatedPeerId = DeviceId.GenerateRandom();
        }

        var peerInfo = new RemoteDeviceInfo(
            simulatedPeerId,
            "Support Workstation (Mock Peer)",
            "Windows 11 Pro",
            "0.1.0",
            IsMockPeer: true);

        var result = await _requestService.ReceiveIncomingRequestAsync(
            simulatedPeerId.Value,
            credResult.Value.Code.ExposeFormatted(),
            peerInfo,
            isMockSimulation: true);

        if (result.IsFailure)
        {
            _toastAction(result.Error!.DisplayMessage, true);
        }
    }
}
