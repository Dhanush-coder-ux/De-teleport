using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Engines;
using RemoteX.Contracts.Services;
using RemoteX.Core.Security;
using RemoteX.Desktop.Services;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using RemoteX.Domain.ValueObjects;
using RemoteX.WebRTC.Signaling;

namespace RemoteX.Desktop.ViewModels;

public sealed partial class MainWindowViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly IConnectionStateService _stateService;
    private readonly IConnectionRequestService _requestService;
    private readonly ISettingsService _settingsService;
    private readonly AuthenticatedLanSignalingServer _lanServer;
    private readonly IBackendSessionService _backendSessions;
    private readonly IBackendDeviceService _backendDevices;
    private readonly IBackendSignalingClient _backendSignaling;
    private readonly IBackendAuthenticationService _backendAuth;
    private readonly IPairingCodeService _pairingCodes;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MainWindowViewModel> _logger;

    private ConnectionSession? _pendingStartedSession;
    private bool _acceptingCodeSession;
    private TaskCompletionSource<string>? _legacyPasswordReply;

    [ObservableProperty]
    private bool _isLegacyPasswordRequired;

    [ObservableProperty]
    private string _legacyPassword = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DashboardPage))]
    private bool _showSignIn = true;

    [ObservableProperty]
    private string? _signInMessage;

    [ObservableProperty]
    private bool _isRestoringSignIn = true;

    private readonly CancellationTokenSource _tickerCts = new();
    private Task? _tickerTask;
    private bool _disposed;

    [ObservableProperty]
    private NavigationSection _selectedSection = NavigationSection.Home;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DashboardPage))]
    private ViewModelBase _currentPage;

    [ObservableProperty]
    private ConnectionState _connectionState = ConnectionState.Offline;

    [ObservableProperty]
    private bool _hasActiveSession;

    [ObservableProperty]
    private string _activeSessionBannerText = string.Empty;

    [ObservableProperty]
    private IncomingRequestViewModel? _activeIncomingRequest;

    [ObservableProperty]
    private RemoteControlRequestViewModel? _activeControlRequest;

    [ObservableProperty]
    private bool _isHostRemoteControlActive;

    [ObservableProperty]
    private string? _toastMessage;

    [ObservableProperty]
    private bool _toastIsError;

    [ObservableProperty]
    private bool _hasToast;

    private DateTimeOffset _toastExpiresAtUtc;

    public HomeViewModel HomeViewModel { get; }
    public RecentSessionsViewModel RecentSessionsViewModel { get; }
    public MyDevicesViewModel MyDevicesViewModel { get; }
    public SettingsViewModel SettingsViewModel { get; }
    public AboutViewModel AboutViewModel { get; }
    public ConnectViewModel ConnectViewModel { get; }
    public SessionViewerViewModel SessionViewerViewModel { get; }

    public MainWindowViewModel(
        IDeviceIdentityService identityService,
        IPairingCodeService pairingCodeService,
        IClipboardService clipboardService,
        IConnectionStateService stateService,
        IConnectionRequestService requestService,
        ISettingsService settingsService,
        IRecentSessionService recentSessionService,
        IKnownDeviceService knownDeviceService,
        IThemeService themeService,
        IWindowStateService windowStateService,
        IMonitorProvider monitorProvider,
        IScreenCaptureService screenCaptureService,
        AuthenticatedLanSignalingServer lanServer,
        IBackendApiClient backendApiClient,
        IBackendAuthenticationService backendAuth,
        IBackendDeviceService backendDevices,
        IBackendSessionService backendSessions,
        IBackendSignalingClient backendSignaling,
        IServiceProvider serviceProvider,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        ILogger<MainWindowViewModel> logger)
    {
        _stateService = stateService;
        _requestService = requestService;
        _settingsService = settingsService;
        _lanServer = lanServer;
        _backendSessions = backendSessions;
        _backendDevices = backendDevices;
        _backendSignaling = backendSignaling;
        _backendAuth = backendAuth;
        _pairingCodes = pairingCodeService;
        _timeProvider = timeProvider;
        _logger = logger;

        HomeViewModel = new HomeViewModel(
            identityService, pairingCodeService, clipboardService, stateService,
            requestService, recentSessionService, settingsService, lanServer, timeProvider, NavigateTo, ShowToast);

        RecentSessionsViewModel = new RecentSessionsViewModel(
            recentSessionService, NavigateTo, ShowToast);

        MyDevicesViewModel = new MyDevicesViewModel(
            knownDeviceService, identityService, timeProvider, NavigateTo, ShowToast);

        SettingsViewModel = new SettingsViewModel(
            settingsService, recentSessionService, themeService, identityService,
            backendApiClient, backendAuth, backendDevices, backendSignaling, ShowToast);
        HomeViewModel.ReconnectOnlineDeviceAsync = () => SettingsViewModel.ConnectBackendSignalingCommand.ExecuteAsync(null);

        AboutViewModel = new AboutViewModel();

        ConnectViewModel = new ConnectViewModel(
            identityService,
            requestService,
            stateService,
            settingsService,
            backendAuth,
            backendDevices,
            backendSessions,
            backendSignaling,
            loggerFactory,
            NavigateTo,
            ShowToast,
            OnViewerStreamingApproved);

        SessionViewerViewModel = new SessionViewerViewModel(
            requestService,
            stateService,
            settingsService,
            windowStateService,
            monitorProvider,
            screenCaptureService,
            serviceProvider,
            timeProvider,
            loggerFactory.CreateLogger<SessionViewerViewModel>(),
            ShowToast);

        _currentPage = HomeViewModel;

        _stateService.StateChanged += (_, args) => DispatchToUi(() => ConnectionState = args.NewState);
        _requestService.IncomingRequestReceived += OnIncomingRequestReceived;
        _requestService.RequestUpdated += OnRequestUpdated;
        _requestService.SessionStarted += OnSessionStarted;
        _requestService.SessionEnded += OnSessionEnded;
        _lanServer.AuthenticatedSessionReady += OnLanAuthenticatedSessionReady;
        _backendSignaling.IncomingSessionInviteReceived += OnBackendIncomingInviteReceived;
        _backendSignaling.SessionEndedReceived += OnBackendSessionEndedReceived;
        _backendAuth.AuthenticationChanged += (_, authenticated) => DispatchToUi(() =>
        {
            if (!authenticated)
            {
                ShowSignIn = true;
                if (HasActiveSession)
                    _ = SessionViewerViewModel.DisconnectCommand.ExecuteAsync(null);
            }
        });
        _backendSignaling.ConnectionStateChanged += (_, _) => DispatchToUi(UpdateHomeDevice);
        _settingsService.SettingsChanged += (_, _) => DispatchToUi(UpdateHomeDevice);
        SettingsViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(SettingsViewModel.BackendDeviceCode) or
                nameof(SettingsViewModel.BackendConnectionError) or nameof(SettingsViewModel.IsBackendBusy))
                DispatchToUi(UpdateHomeDevice);
        };

        SessionViewerViewModel.HostControlPromptChanged += (_, prompt) =>
            DispatchToUi(() => ActiveControlRequest = prompt);
        SessionViewerViewModel.HostControlActiveChanged += (_, active) =>
            DispatchToUi(() => IsHostRemoteControlActive = active);
        SessionViewerViewModel.ReturnToDashboardRequested += (_, _) =>
            DispatchToUi(() => NavigateTo(NavigationSection.Home, null));
        SessionViewerViewModel.LanViewerSessionDisconnected += (_, _) =>
            DispatchToUi(() =>
            {
                HasActiveSession = false;
                ActiveSessionBannerText = string.Empty;
                ActiveControlRequest = null;
                IsHostRemoteControlActive = false;
                if (SelectedSection == NavigationSection.SessionViewer)
                {
                    NavigateTo(NavigationSection.Home, null);
                }
            });
    }

    public bool IsHomeSelected => SelectedSection == NavigationSection.Home;
    public bool IsRecentSelected => SelectedSection == NavigationSection.RecentSessions;
    public bool IsDevicesSelected => SelectedSection == NavigationSection.MyDevices;
    public bool IsSettingsSelected => SelectedSection == NavigationSection.Settings;
    public bool IsAboutSelected => SelectedSection == NavigationSection.About;

    public bool IsImmersiveSessionActive => SelectedSection == NavigationSection.SessionViewer && HasActiveSession;
    public bool ShowDashboardChrome => !IsImmersiveSessionActive;
    public ViewModelBase? DashboardPage => ShowSignIn ? null : CurrentPage;

    partial void OnSelectedSectionChanged(NavigationSection value)
    {
        OnPropertyChanged(nameof(IsImmersiveSessionActive));
        OnPropertyChanged(nameof(ShowDashboardChrome));
    }

    partial void OnHasActiveSessionChanged(bool value)
    {
        OnPropertyChanged(nameof(IsImmersiveSessionActive));
        OnPropertyChanged(nameof(ShowDashboardChrome));
    }

    public async Task InitializeAsync()
    {
        if (_disposed)
            return;

        CancellationToken ct = _tickerCts.Token;
        try
        {
            await SettingsViewModel.LoadAsync(ct);
            ct.ThrowIfCancellationRequested();

            Task<bool> restoreSession = _backendAuth.RestoreDAuthSessionAsync(ct);
            await Task.WhenAll(HomeViewModel.InitializeAsync(ct), restoreSession);
            ct.ThrowIfCancellationRequested();
            UpdateHomeDevice();

            if (_stateService.CurrentState == ConnectionState.Offline)
            {
                _stateService.TransitionTo(ConnectionState.Online, "Desktop application initialized.");
            }

            _tickerTask = RunTickerLoopAsync(ct);
            if (await restoreSession)
            {
                await StartSignedInDeviceAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The window closed during startup.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Initialization error in MainWindowViewModel.");
            ShowToast("Startup completed with warnings. Check logs for details.", true);
        }
        finally
        {
            IsRestoringSignIn = false;
        }
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task SignInWithDAuthAsync(CancellationToken ct)
    {
        SignInMessage = null;
        string rawServer = SettingsViewModel.BackendBaseUrl.Trim();
        if (!Uri.TryCreate(rawServer, UriKind.Absolute, out Uri? server) ||
            !string.IsNullOrEmpty(server.UserInfo) || !string.IsNullOrEmpty(server.Query) ||
            !string.IsNullOrEmpty(server.Fragment) ||
            (server.Scheme != Uri.UriSchemeHttps && !(server.IsLoopback && server.Scheme == Uri.UriSchemeHttp)))
        {
            SignInMessage = "Enter the HTTPS address of the DTele server.";
            return;
        }

        var saved = await _settingsService.UpdateAsync(settings => settings with
        {
            BackendBaseUrl = rawServer,
            SignalingMode = SignalingConnectionMode.CentralizedBackend
        }, ct);
        if (saved.IsFailure)
        {
            SignInMessage = saved.Error!.DisplayMessage;
            return;
        }

        SignInMessage = "Complete sign-in in your browser, then return to DTele.";
        try
        {
            var result = await _backendAuth.SignInWithDAuthAsync(
                uri => Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }), ct,
                RequestLegacyPasswordAsync);
            if (result.IsFailure)
            {
                SignInMessage = result.Error!.DisplayMessage;
                return;
            }
            SettingsViewModel.ApplyCurrentSettings();
            await StartSignedInDeviceAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SignInMessage = "Sign-in cancelled.";
        }
    }

    [RelayCommand]
    private void LinkExistingAccount()
    {
        if (string.IsNullOrEmpty(LegacyPassword) || LegacyPassword.Length > 128)
        {
            SignInMessage = "Enter your existing DTele password.";
            return;
        }
        _legacyPasswordReply?.TrySetResult(LegacyPassword);
        LegacyPassword = string.Empty;
    }

    private async Task<string> RequestLegacyPasswordAsync(string message, CancellationToken ct)
    {
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _legacyPasswordReply = reply;
            SignInMessage = message;
            IsLegacyPasswordRequired = true;
        });
        try
        {
            return await reply.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _legacyPasswordReply = null;
                LegacyPassword = string.Empty;
                IsLegacyPasswordRequired = false;
            });
        }
    }

    private void UpdateHomeDevice()
    {
        HomeViewModel.UpdateOnlineDevice(
            _settingsService.CurrentSettings.SignalingMode == SignalingConnectionMode.CentralizedBackend,
            _backendDevices.CurrentDevice?.DeviceCode, _backendSignaling.ConnectionState,
            SettingsViewModel.BackendConnectionError, SettingsViewModel.IsBackendBusy);
    }

    private async Task StartSignedInDeviceAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ConnectViewModel.SyncModeFromSettings();
        SignInMessage = null;
        ShowSignIn = false;
        IsRestoringSignIn = false;
        UpdateHomeDevice();

        // Let the signed-in dashboard render before registering the device.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background, ct);
        Task connect = SettingsViewModel.ConnectBackendSignalingAsync(ct);
        try
        {
            await Task.WhenAll(connect, HomeViewModel.LoadRecentPreviewAsync());
        }
        finally
        {
            UpdateHomeDevice();
            SignInMessage = null;
            ShowSignIn = !_backendAuth.IsAuthenticated;
        }
    }

    [RelayCommand]
    private void Navigate(NavigationSection section) => NavigateTo(section, null);

    public void NavigateTo(NavigationSection section, string? parameter)
    {
        if (SelectedSection == NavigationSection.SessionViewer &&
            section != NavigationSection.SessionViewer &&
            !HasActiveSession &&
            SessionViewerViewModel.IsCapturing)
        {
            _ = SessionViewerViewModel.StopCaptureAsync();
        }

        SelectedSection = section;
        switch (section)
        {
            case NavigationSection.Home:
                CurrentPage = HomeViewModel;
                break;
            case NavigationSection.RecentSessions:
                CurrentPage = RecentSessionsViewModel;
                _ = RecentSessionsViewModel.LoadAsync();
                break;
            case NavigationSection.MyDevices:
                CurrentPage = MyDevicesViewModel;
                _ = MyDevicesViewModel.LoadAsync();
                break;
            case NavigationSection.Settings:
                CurrentPage = SettingsViewModel;
                break;
            case NavigationSection.About:
                CurrentPage = AboutViewModel;
                break;
            case NavigationSection.Connect:
                ConnectViewModel.Prefill(parameter);
                CurrentPage = ConnectViewModel;
                if (parameter?.Contains('|') == true && ConnectViewModel.IsCentralizedBackendMode &&
                    !string.IsNullOrEmpty(ConnectViewModel.AccessCode))
                    _ = ConnectViewModel.ConnectCommand.ExecuteAsync(null);
                break;
            case NavigationSection.SessionViewer:
                CurrentPage = SessionViewerViewModel;
                if (!HasActiveSession)
                    _ = SessionViewerViewModel.PrepareLocalPreviewAsync();
                break;
        }

        OnPropertyChanged(nameof(IsHomeSelected));
        OnPropertyChanged(nameof(IsRecentSelected));
        OnPropertyChanged(nameof(IsDevicesSelected));
        OnPropertyChanged(nameof(IsSettingsSelected));
        OnPropertyChanged(nameof(IsAboutSelected));
    }

    [RelayCommand]
    private void OpenActiveSessionViewer()
    {
        if (HasActiveSession)
        {
            NavigateTo(NavigationSection.SessionViewer, null);
        }
    }

    [RelayCommand]
    private async Task DisconnectBannerSessionAsync()
    {
        await SessionViewerViewModel.DisconnectCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private async Task StopRemoteControlFromBannerAsync()
    {
        await SessionViewerViewModel.StopRemoteControlCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void DismissToast()
    {
        HasToast = false;
        ToastMessage = null;
    }

    public void ShowToast(string message, bool isError)
    {
        DispatchToUi(() =>
        {
            ToastMessage = message;
            ToastIsError = isError;
            HasToast = true;
            _toastExpiresAtUtc = _timeProvider.GetUtcNow().AddSeconds(isError ? 6 : 3.5);
        });
    }

    private void OnIncomingRequestReceived(object? sender, ConnectionRequestEventArgs args)
    {
        DispatchToUi(() =>
        {
            ActiveIncomingRequest = new IncomingRequestViewModel(
                args.Request, _requestService, _timeProvider, ShowToast);
        });
    }

    private void OnRequestUpdated(object? sender, ConnectionRequestEventArgs args)
    {
        DispatchToUi(() =>
        {
            if (ActiveIncomingRequest is not null &&
                ActiveIncomingRequest.RequestId == args.Request.RequestId &&
                args.Request.IsTerminal)
            {
                if (args.Request.Status == ConnectionRequestStatus.Expired)
                {
                    ShowToast($"Incoming request from {args.Request.RequesterDeviceId} expired.", true);
                }

                ActiveIncomingRequest = null;
            }
        });
    }

    private void OnSessionStarted(object? sender, ConnectionSessionEventArgs args)
    {
        _pendingStartedSession = args.Session;
        DispatchToUi(() =>
        {
            ActiveIncomingRequest = null;
            HasActiveSession = true;
            ActiveSessionBannerText = $"Active remote session with {args.Session.RemoteDeviceId} ({args.Session.Direction})";
            SessionViewerViewModel.AttachSession(args.Session);
            NavigateTo(NavigationSection.SessionViewer, null);
        });
    }

    private void OnLanAuthenticatedSessionReady(object? sender, LanSignalingSession signaling)
    {
        DispatchToUi(async () =>
        {
            ConnectionSession? session = _requestService.ActiveSession ?? _pendingStartedSession;
            if (session is not null && session.SessionId == signaling.SessionId)
            {
                await SessionViewerViewModel.AttachLanStreamingSessionAsync(session, signaling);
            }
        });
    }

    private void OnViewerStreamingApproved(ConnectionSession session, ISignalingChannel signaling)
    {
        DispatchToUi(async () =>
        {
            HasActiveSession = true;
            ActiveSessionBannerText = $"Active WebRTC session with {session.RemoteDeviceId} (Viewer)";
            NavigateTo(NavigationSection.SessionViewer, null);
            await SessionViewerViewModel.AttachStreamingSessionAsync(session, signaling);
        });
    }

    private void OnBackendIncomingInviteReceived(object? sender, BackendIncomingInvite invite)
    {
        DispatchToUi(async () =>
        {
            if (HasActiveSession || ActiveIncomingRequest is not null || _acceptingCodeSession ||
                _stateService.CurrentState != ConnectionState.Online)
            {
                await _backendSessions.RejectSessionAsync(
                    invite.SessionId, _backendDevices.CurrentDevice?.Id, "Host busy in another session.");
                return;
            }

            bool authorizedByCodeOrPassword =
                _pairingCodes.VerifyPersistentCode(invite.AccessCode).IsSuccess ||
                PermanentPasswordHasher.Verify(invite.AccessCode, _settingsService.CurrentSettings.PermanentPasswordHash);
            if (!authorizedByCodeOrPassword)
            {
                await _backendSessions.RejectSessionAsync(
                    invite.SessionId, _backendDevices.CurrentDevice?.Id, "Access code or permanent password is missing or invalid.");
                return;
            }

            _acceptingCodeSession = true;
            try
            {
                await AcceptCodeSessionAsync(invite);
            }
            finally
            {
                _acceptingCodeSession = false;
            }
        });
    }

    private async Task AcceptCodeSessionAsync(BackendIncomingInvite invite)
    {
        if (_backendDevices.CurrentDevice is not { } device ||
            !DeviceId.TryParse(device.DeviceCode, out DeviceId localId) ||
            !DeviceId.TryParse(invite.ViewerDeviceCode, out DeviceId requesterId))
        {
            return;
        }

        ISignalingChannel channel = _backendSignaling.CreateSessionChannel(invite.SessionId);
        var accepted = await _backendSessions.AcceptSessionAsync(invite.SessionId, device.Id);
        if (accepted.IsFailure)
        {
            await channel.DisposeAsync();
            ShowToast(accepted.Error!.DisplayMessage, true);
            return;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        var session = new ConnectionSession(
            invite.SessionId, invite.SessionId, localId, requesterId, ConnectionDirection.Incoming,
            new ConnectionApproval(invite.SessionId, localId, now), now, now.AddHours(4),
            new RemoteDeviceInfo(requesterId, invite.ViewerName, "De-Tele Peer", "0.6.0"),
            authorizedByAccessCode: true);

        HasActiveSession = true;
        _stateService.TransitionTo(ConnectionState.Connecting, "Access code verified.");
        _stateService.TransitionTo(ConnectionState.Connected, "Remote session authenticated.");
        ActiveSessionBannerText = $"Active remote session with {requesterId}";
        NavigateTo(NavigationSection.SessionViewer, null);
        await SessionViewerViewModel.AttachStreamingSessionAsync(session, channel);
    }

    private void OnBackendSessionEndedReceived(object? sender, (Guid SessionId, string Reason) e)
    {
        DispatchToUi(() =>
        {
            if (ActiveIncomingRequest?.RequestId == e.SessionId)
            {
                ActiveIncomingRequest = null;
                ShowToast($"Incoming request ended: {e.Reason}", false);
            }
        });
    }

    private void OnSessionEnded(object? sender, ConnectionSessionEventArgs args)
    {
        _pendingStartedSession = null;
        DispatchToUi(() =>
        {
            HasActiveSession = false;
            ActiveSessionBannerText = string.Empty;
            SessionViewerViewModel.DetachSession();
            if (SelectedSection == NavigationSection.SessionViewer)
            {
                NavigateTo(NavigationSection.Home, null);
            }
        });
    }

    private async Task RunTickerLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await _requestService.ExpireStaleRequestsAsync(ct).ConfigureAwait(false);

                DispatchToUi(() =>
                {
                    HomeViewModel.RefreshCountdownTick();
                    ActiveIncomingRequest?.UpdateCountdown();

                    if (HasActiveSession || SessionViewerViewModel.IsCapturing)
                    {
                        SessionViewerViewModel.UpdateDurationTick();
                    }

                    if (HasToast && _timeProvider.GetUtcNow() >= _toastExpiresAtUtc)
                    {
                        DismissToast();
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }
    }

    private static void DispatchToUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _tickerCts.Cancel();
        await SessionViewerViewModel.StopStreamingAsync().ConfigureAwait(false);
        await SessionViewerViewModel.StopCaptureAsync().ConfigureAwait(false);
        await _lanServer.StopAsync().ConfigureAwait(false);
        await _backendSignaling.DisconnectAsync().ConfigureAwait(false);
        if (_tickerTask is not null)
        {
            try { await _tickerTask.ConfigureAwait(false); } catch { /* ignore */ }
        }

        _tickerCts.Dispose();
    }
}
