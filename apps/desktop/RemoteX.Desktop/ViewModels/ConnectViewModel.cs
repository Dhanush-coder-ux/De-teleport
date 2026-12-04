using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Services;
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
    private readonly ILoggerFactory _loggerFactory;
    private readonly Action<NavigationSection, string?> _navigateAction;
    private readonly Action<string, bool> _toastAction;
    private readonly Action<ConnectionSession, LanSignalingSession> _onLanViewerConnected;

    private Guid? _activeOutgoingRequestId;
    private CancellationTokenSource? _lanConnectCts;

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

    public ConnectViewModel(
        IDeviceIdentityService identityService,
        IConnectionRequestService requestService,
        IConnectionStateService stateService,
        ISettingsService settingsService,
        ILoggerFactory loggerFactory,
        Action<NavigationSection, string?> navigateAction,
        Action<string, bool> toastAction,
        Action<ConnectionSession, LanSignalingSession> onLanViewerConnected)
    {
        _identityService = identityService;
        _requestService = requestService;
        _stateService = stateService;
        _settingsService = settingsService;
        _loggerFactory = loggerFactory;
        _navigateAction = navigateAction;
        _toastAction = toastAction;
        _onLanViewerConnected = onLanViewerConnected;

        _stateService.StateChanged += (_, args) =>
        {
            CurrentState = args.NewState;
            if (args.NewState == ConnectionState.Connecting)
            {
                ProgressMessage = "Validating device identity and opening signaling channel...";
            }
            else if (args.NewState == ConnectionState.AwaitingApproval)
            {
                ProgressMessage = "Waiting for explicit approval on the remote device...";
            }
        };
    }

    public void Prefill(string? parameter)
    {
        ErrorMessage = null;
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

        if (string.IsNullOrWhiteSpace(AccessCode))
        {
            ErrorMessage = "Enter the 8-character temporary access code from the remote device.";
            return;
        }

        IsConnecting = true;

        try
        {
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
        _onLanViewerConnected(session, signalingSession);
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
