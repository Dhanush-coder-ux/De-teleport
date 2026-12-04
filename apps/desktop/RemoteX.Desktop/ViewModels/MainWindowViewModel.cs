using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Engines;
using RemoteX.Contracts.Services;
using RemoteX.Desktop.Services;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using RemoteX.WebRTC.Signaling;

namespace RemoteX.Desktop.ViewModels;

public sealed partial class MainWindowViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly IConnectionStateService _stateService;
    private readonly IConnectionRequestService _requestService;
    private readonly ISettingsService _settingsService;
    private readonly IThemeService _themeService;
    private readonly AuthenticatedLanSignalingServer _lanServer;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MainWindowViewModel> _logger;

    private ConnectionSession? _pendingStartedSession;

    private readonly CancellationTokenSource _tickerCts = new();
    private Task? _tickerTask;
    private bool _disposed;

    [ObservableProperty]
    private NavigationSection _selectedSection = NavigationSection.Home;

    [ObservableProperty]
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
        IServiceProvider serviceProvider,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        ILogger<MainWindowViewModel> logger)
    {
        _stateService = stateService;
        _requestService = requestService;
        _settingsService = settingsService;
        _themeService = themeService;
        _lanServer = lanServer;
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
            settingsService, recentSessionService, themeService, ShowToast);

        AboutViewModel = new AboutViewModel();

        ConnectViewModel = new ConnectViewModel(
            identityService,
            requestService,
            stateService,
            settingsService,
            loggerFactory,
            NavigateTo,
            ShowToast,
            OnLanViewerSessionApproved);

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

        SessionViewerViewModel.HostControlPromptChanged += (_, prompt) =>
            DispatchToUi(() => ActiveControlRequest = prompt);
        SessionViewerViewModel.HostControlActiveChanged += (_, active) =>
            DispatchToUi(() => IsHostRemoteControlActive = active);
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

    public async Task InitializeAsync()
    {
        try
        {
            await SettingsViewModel.LoadAsync();
            _themeService.ApplyTheme(_settingsService.CurrentSettings.Theme);
            await HomeViewModel.InitializeAsync();
            await RecentSessionsViewModel.LoadAsync();
            await MyDevicesViewModel.LoadAsync();

            if (_stateService.CurrentState == ConnectionState.Offline)
            {
                _stateService.TransitionTo(ConnectionState.Online, "Desktop application initialized.");
            }

            _tickerTask = RunTickerLoopAsync(_tickerCts.Token);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Initialization error in MainWindowViewModel.");
            ShowToast("Startup completed with warnings. Check logs for details.", true);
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
                break;
            case NavigationSection.SessionViewer:
                CurrentPage = SessionViewerViewModel;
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

    private void OnLanViewerSessionApproved(ConnectionSession session, LanSignalingSession signaling)
    {
        DispatchToUi(async () =>
        {
            HasActiveSession = true;
            ActiveSessionBannerText = $"Active WebRTC session with {session.RemoteDeviceId} (Viewer)";
            NavigateTo(NavigationSection.SessionViewer, null);
            await SessionViewerViewModel.AttachLanStreamingSessionAsync(session, signaling);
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
        await SessionViewerViewModel.StopStreamingAsync().ConfigureAwait(false);
        await SessionViewerViewModel.StopCaptureAsync().ConfigureAwait(false);
        await _lanServer.StopAsync().ConfigureAwait(false);
        _tickerCts.Cancel();
        if (_tickerTask is not null)
        {
            try { await _tickerTask.ConfigureAwait(false); } catch { /* ignore */ }
        }

        _tickerCts.Dispose();
    }
}
