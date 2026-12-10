using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Engines;
using RemoteX.Contracts.Services;
using RemoteX.Core.Results;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using RemoteX.Domain.ValueObjects;
using RemoteX.WebRTC.Signaling;

namespace RemoteX.Desktop.ViewModels;

public sealed partial class ConnectViewModel : ViewModelBase
{
    private readonly IDeviceIdentityService _identityService;
    private readonly IConnectionRequestService _requestService;
    private readonly IConnectionStateService _stateService;
    private readonly ISettingsService _settingsService;
    private readonly IBackendAuthenticationService _backendAuth;
    private readonly IBackendDeviceService _backendDevices;
    private readonly IBackendSessionService _backendSessions;
    private readonly IBackendSignalingClient _backendSignaling;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Action<NavigationSection, string?> _navigateAction;
    private readonly Action<string, bool> _toastAction;
    private readonly Action<ConnectionSession, ISignalingChannel> _onViewerStreamingConnected;

    private Guid? _activeOutgoingRequestId;
    private Guid? _activeBackendPendingSessionId;
    private CancellationTokenSource? _lanConnectCts;

    [ObservableProperty]
    private SignalingConnectionMode _selectedConnectionMode = SignalingConnectionMode.LanDirect;

    [ObservableProperty]
    private BackendDeviceDto? _selectedBackendDevice;

    [ObservableProperty]
    private string _remoteDeviceId = string.Empty;

    [ObservableProperty]
    private string _accessCode = string.Empty;

    [ObservableProperty]
    private string _lanHostEndpoint = string.Empty;

    [ObservableProperty]
    private string _expectedTlsFingerprint = string.Empty;

    [ObservableProperty]
    private bool _isConnecting;

    [ObservableProperty]
    private string _progressMessage = string.Empty;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private ConnectionState _currentState = ConnectionState.Online;

    public ObservableCollection<BackendDeviceDto> BackendDevices { get; } = [];
    public IReadOnlyList<SignalingConnectionMode> ConnectionModeOptions { get; } = Enum.GetValues<SignalingConnectionMode>();

    public bool IsLanMode => SelectedConnectionMode == SignalingConnectionMode.LanDirect;
    public bool IsCentralizedBackendMode => SelectedConnectionMode == SignalingConnectionMode.CentralizedBackend;

    public ConnectViewModel(
        IDeviceIdentityService identityService,
        IConnectionRequestService requestService,
        IConnectionStateService stateService,
        ISettingsService settingsService,
        IBackendAuthenticationService backendAuth,
        IBackendDeviceService backendDevices,
        IBackendSessionService backendSessions,
        IBackendSignalingClient backendSignaling,
        ILoggerFactory loggerFactory,
        Action<NavigationSection, string?> navigateAction,
        Action<string, bool> toastAction,
        Action<ConnectionSession, ISignalingChannel> onViewerStreamingConnected)
    {
        _identityService = identityService;
        _requestService = requestService;
        _stateService = stateService;
        _settingsService = settingsService;
        _backendAuth = backendAuth;
        _backendDevices = backendDevices;
        _backendSessions = backendSessions;
        _backendSignaling = backendSignaling;
        _loggerFactory = loggerFactory;
        _navigateAction = navigateAction;
        _toastAction = toastAction;
        _onViewerStreamingConnected = onViewerStreamingConnected;

        SelectedConnectionMode = _settingsService.CurrentSettings.SignalingMode;

        _stateService.StateChanged += (_, args) =>
        {
            CurrentState = args.NewState;
            if (args.NewState == ConnectionState.Connecting)
            {
                ProgressMessage = "Validating device identity and opening signaling channel...";
            }
            else if (args.NewState == ConnectionState.AwaitingApproval)
            {
                ProgressMessage = "Waiting for the remote device...";
            }
        };
    }

    partial void OnSelectedConnectionModeChanged(SignalingConnectionMode value)
    {
        OnPropertyChanged(nameof(IsLanMode));
        OnPropertyChanged(nameof(IsCentralizedBackendMode));
        if (value == SignalingConnectionMode.CentralizedBackend && _backendAuth.IsAuthenticated)
        {
            _ = RefreshBackendDevicesAsync();
        }
    }

    partial void OnSelectedBackendDeviceChanged(BackendDeviceDto? value)
    {
        if (value is not null && !string.IsNullOrWhiteSpace(value.DeviceCode))
        {
            RemoteDeviceId = value.DeviceCode;
        }
    }

    public void SyncModeFromSettings()
    {
        SelectedConnectionMode = _settingsService.CurrentSettings.SignalingMode;
    }

    public void Prefill(string? parameter)
    {
        SyncModeFromSettings();
        ErrorMessage = null;
        AccessCode = string.Empty;
        if (string.IsNullOrWhiteSpace(parameter))
        {
            return;
        }

        string[] parts = parameter.Split('|', 2);
        RemoteDeviceId = parts[0].Trim();
        if (parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1]))
        {
            AccessCode = parts[1].Trim();
        }
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        ErrorMessage = null;

        if (!_identityService.ValidateDeviceIdFormat(RemoteDeviceId, out var normalizedId))
        {
            ErrorMessage = "Enter a valid 9-digit Device ID (e.g. 482-910-374).";
            return;
        }

        RemoteDeviceId = normalizedId.Value;

        if (!PairingCode.TryParse(AccessCode, out var pairingCode))
        {
            ErrorMessage = "Enter the 8-character temporary access code from the remote device.";
            return;
        }

        IsConnecting = true;

        try
        {
            if (IsCentralizedBackendMode)
            {
                await ConnectViaCentralizedBackendAsync(normalizedId, pairingCode);
                return;
            }

            if (!string.IsNullOrWhiteSpace(LanHostEndpoint))
            {
                await ConnectViaLanTlsAsync(normalizedId);
                return;
            }

            ProgressMessage = $"Initiating connection request to {RemoteDeviceId}...";

            void OnRequestUpdated(object? sender, ConnectionRequestEventArgs args)
            {
                if (args.Request.Direction == ConnectionDirection.Outgoing)
                {
                    _activeOutgoingRequestId = args.Request.RequestId;
                }
            }

            _requestService.RequestUpdated += OnRequestUpdated;
            try
            {
                var result = await _requestService.RequestOutgoingConnectionAsync(RemoteDeviceId, AccessCode);
                if (result.IsFailure)
                {
                    ErrorMessage = result.Error!.DisplayMessage;
                    ProgressMessage = string.Empty;
                    return;
                }

                AccessCode = string.Empty;
                ProgressMessage = "Connection approved. Opening session viewer...";
                _toastAction($"Connected to {RemoteDeviceId}.", false);
            }
            finally
            {
                _requestService.RequestUpdated -= OnRequestUpdated;
            }
        }
        finally
        {
            IsConnecting = false;
            _activeOutgoingRequestId = null;
        }
    }

    private async Task ConnectViaLanTlsAsync(DeviceId targetId)
    {
        if (!TryParseEndpoint(LanHostEndpoint, _settingsService.CurrentSettings.Sanitize().LanSignalingPort, out string host, out int port))
        {
            ErrorMessage = "Enter a valid LAN Host address (e.g. 192.168.1.42 or 192.168.1.42:47920).";
            return;
        }

        var idRes = await _identityService.GetOrCreateIdentityAsync();
        if (idRes.IsFailure || idRes.Value is null)
        {
            ErrorMessage = "Local device identity is unavailable.";
            return;
        }

        if (targetId == idRes.Value.DeviceId)
        {
            ErrorMessage = "You cannot connect to your own Device ID.";
            return;
        }

        _lanConnectCts?.Dispose();
        _lanConnectCts = new CancellationTokenSource();
        ProgressMessage = $"Connecting via TLS to {host}:{port} and waiting for host approval...";
        _stateService.TransitionTo(ConnectionState.Connecting, $"Connecting via LAN TLS to {host}:{port}");
        _stateService.TransitionTo(ConnectionState.AwaitingApproval, "Awaiting explicit approval from LAN host");

        var authResult = await AuthenticatedLanSignalingClient.ConnectAndAuthenticateAsync(
            host,
            port,
            idRes.Value.DeviceId.Value,
            idRes.Value.DeviceAlias,
            targetId.Value,
            AccessCode,
            _loggerFactory,
            _lanConnectCts.Token,
            string.IsNullOrWhiteSpace(ExpectedTlsFingerprint) ? null : ExpectedTlsFingerprint);

        if (authResult.IsFailure)
        {
            _stateService.TransitionTo(ConnectionState.Online, authResult.Error!.Message);
            ErrorMessage = authResult.Error!.DisplayMessage;
            ProgressMessage = string.Empty;
            return;
        }

        var (signalingSession, response) = authResult.Value;
        AccessCode = string.Empty;

        var approval = new ConnectionApproval(response.SessionId, targetId, DateTimeOffset.UtcNow);
        var peerInfo = new RemoteDeviceInfo(
            targetId,
            response.HostDisplayName ?? $"Host {targetId}",
            response.HostOs ?? "Windows",
            "0.3.0");

        var session = new ConnectionSession(
            response.SessionId,
            response.SessionId,
            idRes.Value.DeviceId,
            targetId,
            ConnectionDirection.Outgoing,
            approval,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddHours(4),
            peerInfo,
            isMockSession: false);

        _stateService.TransitionTo(ConnectionState.Connected, $"Authenticated LAN session with {targetId}");
        _toastAction($"Approved by {peerInfo.DisplayName}. Starting WebRTC viewer...", false);
        _onViewerStreamingConnected(session, signalingSession);
    }

    [RelayCommand]
    private async Task RefreshBackendDevicesAsync()
    {
        if (!_backendAuth.IsAuthenticated)
        {
            _toastAction("Sign in to the backend server in Settings first.", true);
            return;
        }

        var res = await _backendDevices.ListDevicesAsync();
        if (res.IsFailure || res.Value is null)
        {
            _toastAction(res.Error?.DisplayMessage ?? "Could not load registered devices.", true);
            return;
        }

        Guid? localBackendDeviceId = _backendDevices.CurrentDevice?.Id;
        BackendDevices.Clear();
        foreach (BackendDeviceDto d in res.Value.Where(d => d.Id != localBackendDeviceId && !d.IsRevoked))
        {
            BackendDevices.Add(d);
        }
    }

    private async Task ConnectViaCentralizedBackendAsync(DeviceId targetId, PairingCode pairingCode)
    {
        if (!_backendAuth.IsAuthenticated)
        {
            ErrorMessage = "Sign in to the De-Tele Backend in Settings before using Centralized Backend mode.";
            return;
        }

        if (_backendDevices.CurrentDevice is null)
        {
            ErrorMessage = "Register this workstation with the backend in Settings (Register Device & Connect WS) first.";
            return;
        }

        _lanConnectCts?.Dispose();
        _lanConnectCts = new CancellationTokenSource();
        CancellationToken ct = _lanConnectCts.Token;

        if (_backendSignaling.ConnectionState != BackendConnectionState.Connected)
        {
            ProgressMessage = "Connecting to centralized WebSocket signaling...";
            OperationResult wsRes = await _backendSignaling.ConnectAsync(ct);
            if (wsRes.IsFailure)
            {
                ErrorMessage = wsRes.Error!.DisplayMessage;
                ProgressMessage = string.Empty;
                return;
            }
        }

        ProgressMessage = $"Checking the access code with {targetId.Value}...";
        _stateService.TransitionTo(ConnectionState.Connecting, $"Connecting to {targetId.Value}");
        _stateService.TransitionTo(ConnectionState.AwaitingApproval, "Waiting for access code verification");

        OperationResult<BackendSessionDto> sessionRes = await _backendSessions.CreateSessionAsync(
            _backendDevices.CurrentDevice.Id,
            hostDeviceCode: targetId.Value,
            cancellationToken: ct,
            accessCode: pairingCode.ExposeCompact());

        if (sessionRes.IsFailure || sessionRes.Value is null)
        {
            _stateService.TransitionTo(ConnectionState.Online, sessionRes.Error?.Message ?? "Invite failed");
            ErrorMessage = sessionRes.Error?.DisplayMessage ?? "Could not create remote session.";
            ProgressMessage = string.Empty;
            return;
        }

        BackendSessionDto created = sessionRes.Value;
        _activeBackendPendingSessionId = created.Id;

        var decisionTcs = new TaskCompletionSource<(bool Approved, string Info)>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnAccepted(object? _, (Guid SessionId, string HostName) e)
        {
            if (e.SessionId == created.Id) decisionTcs.TrySetResult((true, e.HostName));
        }
        void OnRejected(object? _, (Guid SessionId, string Reason) e)
        {
            if (e.SessionId == created.Id) decisionTcs.TrySetResult((false, e.Reason));
        }
        void OnEnded(object? _, (Guid SessionId, string Reason) e)
        {
            if (e.SessionId == created.Id) decisionTcs.TrySetResult((false, e.Reason));
        }

        _backendSignaling.SessionAcceptedReceived += OnAccepted;
        _backendSignaling.SessionRejectedReceived += OnRejected;
        _backendSignaling.SessionEndedReceived += OnEnded;
        try
        {
            using var reg = ct.Register(() => decisionTcs.TrySetCanceled(ct));
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
            using var reg2 = timeoutCts.Token.Register(() =>
                decisionTcs.TrySetResult((false, "The remote device did not respond.")));

            // The host can verify and answer before the HTTP create response reaches this client.
            var status = await _backendSessions.GetSessionAsync(created.Id, timeoutCts.Token);
            if (status.Value is { } current)
            {
                if (current.SessionStatus is "ACCEPTED" or "NEGOTIATING" or "CONNECTED")
                    decisionTcs.TrySetResult((true, "Remote Host"));
                else if (current.SessionStatus is "REJECTED" or "CANCELLED" or "EXPIRED" or "ENDED" or "FAILED")
                    decisionTcs.TrySetResult((false, current.EndedReason ?? "The remote device declined the connection."));
            }

            var (approved, info) = await decisionTcs.Task;
            if (!approved)
            {
                _stateService.TransitionTo(ConnectionState.Online, info);
                ErrorMessage = info;
                ProgressMessage = string.Empty;
                return;
            }

            AccessCode = string.Empty;
            DeviceId localId = DeviceId.Parse(_backendDevices.CurrentDevice.DeviceCode);
            ISignalingChannel channel = _backendSignaling.CreateSessionChannel(created.Id);
            var approval = new ConnectionApproval(created.Id, targetId, DateTimeOffset.UtcNow);
            var peerInfo = new RemoteDeviceInfo(targetId, info, "Remote Host", "0.6.0");
            var session = new ConnectionSession(
                created.Id,
                created.Id,
                localId,
                targetId,
                ConnectionDirection.Outgoing,
                approval,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddHours(4),
                peerInfo,
                isMockSession: false);

            _stateService.TransitionTo(ConnectionState.Connected, $"Authenticated centralized session with {targetId}");
            _toastAction($"Connected to {info}.", false);
            _onViewerStreamingConnected(session, channel);
        }
        catch (OperationCanceledException)
        {
            _ = _backendSessions.EndSessionAsync(created.Id, _backendDevices.CurrentDevice.Id, "Cancelled by viewer.");
            _stateService.TransitionTo(ConnectionState.Online, "Centralized connection cancelled.");
            ErrorMessage = "Connection cancelled.";
            ProgressMessage = string.Empty;
        }
        finally
        {
            _activeBackendPendingSessionId = null;
            _backendSignaling.SessionAcceptedReceived -= OnAccepted;
            _backendSignaling.SessionRejectedReceived -= OnRejected;
            _backendSignaling.SessionEndedReceived -= OnEnded;
        }
    }

    private static bool TryParseEndpoint(string raw, int defaultPort, out string host, out int port)
    {
        host = string.Empty;
        port = defaultPort;
        string trimmed = raw.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return false;
        }

        int colonIdx = trimmed.LastIndexOf(':');
        if (colonIdx > 0 && colonIdx < trimmed.Length - 1 && int.TryParse(trimmed[(colonIdx + 1)..], out int parsedPort))
        {
            if (parsedPort is < 1 or > 65535)
            {
                return false;
            }
            host = trimmed[..colonIdx].Trim();
            port = parsedPort;
            return !string.IsNullOrWhiteSpace(host);
        }

        host = trimmed;
        return true;
    }

    [RelayCommand]
    private async Task CancelConnectionAsync()
    {
        if (_lanConnectCts is not null)
        {
            _lanConnectCts.Cancel();
            if (_stateService.CanTransitionTo(ConnectionState.Online))
            {
                _stateService.TransitionTo(ConnectionState.Online, "LAN connection cancelled.");
            }
        }

        if (_activeBackendPendingSessionId is Guid pendingBackendSessionId &&
            _backendDevices.CurrentDevice is not null)
        {
            _ = _backendSessions.EndSessionAsync(pendingBackendSessionId, _backendDevices.CurrentDevice.Id, "Cancelled by user.");
            _activeBackendPendingSessionId = null;
        }

        Guid? requestId = _activeOutgoingRequestId ?? _requestService.ActiveRequest?.RequestId;
        if (requestId is null)
        {
            IsConnecting = false;
            ProgressMessage = string.Empty;
            return;
        }

        var result = await _requestService.CancelOutgoingRequestAsync(requestId.Value, "Cancelled by user.");
        IsConnecting = false;
        ProgressMessage = string.Empty;
        ErrorMessage = result.IsSuccess ? "Connection cancelled." : result.Error?.DisplayMessage;
    }

    [RelayCommand]
    private void BackToHome() => _navigateAction(NavigationSection.Home, null);
}
