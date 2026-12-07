using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteX.Contracts.Services;
using RemoteX.Desktop.Services;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;

namespace RemoteX.Desktop.ViewModels;

public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly ISettingsService _settingsService;
    private readonly IRecentSessionService _recentSessionService;
    private readonly IThemeService _themeService;
    private readonly IDeviceIdentityService _identityService;
    private readonly IBackendApiClient _backendApiClient;
    private readonly IBackendAuthenticationService _backendAuth;
    private readonly IBackendDeviceService _backendDevices;
    private readonly IBackendSignalingClient _backendSignaling;
    private readonly Action<string, bool> _toastAction;

    // General
    [ObservableProperty]
    private bool _launchOnStartup;

    [ObservableProperty]
    private bool _minimizeToTray = true;

    [ObservableProperty]
    private AppThemePreference _selectedTheme = AppThemePreference.Light;

    [ObservableProperty]
    private string _selectedLanguage = "English (US)";

    // Display (WAN-optimized default: 720p @ 30 FPS Balanced; UI restricted to 720p/1080p)
    [ObservableProperty]
    private PreferredResolution _selectedResolution = PreferredResolution.Hd720p;

    [ObservableProperty]
    private PreferredFrameRate _selectedFrameRate = PreferredFrameRate.Fps30;

    [ObservableProperty]
    private VideoQualityPreset _selectedQualityPreset = VideoQualityPreset.Balanced;

    // Security
    [ObservableProperty]
    private int _pairingCodeExpirationMinutes = 5;

    [ObservableProperty]
    private int _requestExpirationSeconds = 45;

    [ObservableProperty]
    private bool _saveSessionHistory = true;

    // Network & WebRTC
    [ObservableProperty]
    private int _lanSignalingPort = 47920;

    [ObservableProperty]
    private SignalingConnectionMode _selectedSignalingMode = SignalingConnectionMode.LanDirect;

    [ObservableProperty]
    private string _backendBaseUrl = "http://157.180.41.252:8090";

    [ObservableProperty]
    private string _backendEmail = string.Empty;

    [ObservableProperty]
    private string _backendPassword = string.Empty;

    [ObservableProperty]
    private bool _isBackendBusy;

    [ObservableProperty]
    private bool _isBackendAuthenticated;

    [ObservableProperty]
    private string _backendAccountStatus = "Signed out (LAN Direct mode works without backend)";

    [ObservableProperty]
    private string _backendDeviceStatus = "Not registered";

    [ObservableProperty]
    private string _backendSignalingStateText = "Disconnected";

    [ObservableProperty]
    private string _stunServerUrl = "stun:stun.l.google.com:19302";

    [ObservableProperty]
    private string _turnServerUrl = string.Empty;

    [ObservableProperty]
    private string _turnUsername = string.Empty;

    [ObservableProperty]
    private string _turnCredential = string.Empty;

    [ObservableProperty]
    private IceFallbackStrategy _selectedIceFallbackStrategy = IceFallbackStrategy.AutoDirectWithTurnFallback;

    [ObservableProperty]
    private bool _enableTurnFallback = true;

    [ObservableProperty]
    private bool _preferTurnTls = true;

    // Milestone 5 Feature Policies (never auto-enable sharing in a new session)
    [ObservableProperty]
    private bool _allowClipboardSync;

    [ObservableProperty]
    private int _maxClipboardTextKb = 256;

    [ObservableProperty]
    private int _maxFileTransferSizeMb = 500;

    [ObservableProperty]
    private bool _allowRemoteAudioSharing;

    public bool RequireExplicitApproval => true;

    public IReadOnlyList<AppThemePreference> ThemeOptions { get; } = Enum.GetValues<AppThemePreference>();
    public IReadOnlyList<string> LanguageOptions { get; } = ["English (US)"];
    public IReadOnlyList<PreferredResolution> ResolutionOptions { get; } = [PreferredResolution.Hd720p, PreferredResolution.Fhd1080p];
    public IReadOnlyList<PreferredFrameRate> FrameRateOptions { get; } = [PreferredFrameRate.Fps30, PreferredFrameRate.Fps60];
    public IReadOnlyList<VideoQualityPreset> QualityPresetOptions { get; } = Enum.GetValues<VideoQualityPreset>();
    public IReadOnlyList<int> PairingExpirationMinuteOptions { get; } = [1, 5, 10, 15, 30, 60];
    public IReadOnlyList<int> RequestExpirationSecondOptions { get; } = [15, 30, 45, 60, 90, 120];
    public IReadOnlyList<int> ClipboardMaxKbOptions { get; } = [64, 128, 256, 512, 1024, 2048];
    public IReadOnlyList<int> FileTransferMaxMbOptions { get; } = [50, 100, 250, 500, 1024, 2048, 4096];
    public IReadOnlyList<SignalingConnectionMode> SignalingModeOptions { get; } = Enum.GetValues<SignalingConnectionMode>();
    public IReadOnlyList<IceFallbackStrategy> IceFallbackStrategyOptions { get; } = Enum.GetValues<IceFallbackStrategy>();

    public SettingsViewModel(
        ISettingsService settingsService,
        IRecentSessionService recentSessionService,
        IThemeService themeService,
        IDeviceIdentityService identityService,
        IBackendApiClient backendApiClient,
        IBackendAuthenticationService backendAuth,
        IBackendDeviceService backendDevices,
        IBackendSignalingClient backendSignaling,
        Action<string, bool> toastAction)
    {
        _settingsService = settingsService;
        _recentSessionService = recentSessionService;
        _themeService = themeService;
        _identityService = identityService;
        _backendApiClient = backendApiClient;
        _backendAuth = backendAuth;
        _backendDevices = backendDevices;
        _backendSignaling = backendSignaling;
        _toastAction = toastAction;

        _backendAuth.AuthenticationChanged += (_, _) => RefreshBackendLabels();
        _backendSignaling.ConnectionStateChanged += (_, state) => BackendSignalingStateText = state.ToString();
        RefreshBackendLabels();
    }

    public async Task LoadAsync()
    {
        await _settingsService.LoadAsync();
        ApplyFromModel(_settingsService.CurrentSettings);
    }

    private void ApplyFromModel(AppSettings settings)
    {
        LaunchOnStartup = settings.LaunchOnStartup;
        MinimizeToTray = settings.MinimizeToTray;
        SelectedTheme = settings.Theme;
        SelectedLanguage = "English (US)";
        SelectedResolution = settings.PreferredResolution == PreferredResolution.Fhd1080p
            ? PreferredResolution.Fhd1080p
            : PreferredResolution.Hd720p;
        SelectedFrameRate = settings.PreferredFrameRate == PreferredFrameRate.Fps60
            ? PreferredFrameRate.Fps60
            : PreferredFrameRate.Fps30;
        SelectedQualityPreset = settings.VideoQualityPreset;
        PairingCodeExpirationMinutes = settings.PairingCodeExpirationMinutes;
        RequestExpirationSeconds = settings.RequestExpirationSeconds;
        SaveSessionHistory = settings.SaveSessionHistory;
        SelectedSignalingMode = settings.SignalingMode;
        BackendBaseUrl = settings.BackendBaseUrl;
        _backendApiClient.SetBaseUrl(settings.BackendBaseUrl);
        LanSignalingPort = settings.LanSignalingPort;
        StunServerUrl = settings.StunServerUrl;
        TurnServerUrl = settings.TurnServerUrl;
        TurnUsername = settings.TurnUsername;
        TurnCredential = settings.TurnCredential;
        SelectedIceFallbackStrategy = settings.IceFallbackStrategy;
        EnableTurnFallback = settings.EnableTurnFallback;
        PreferTurnTls = settings.PreferTurnTls;
        AllowClipboardSync = settings.AllowClipboardSync;
        MaxClipboardTextKb = settings.MaxClipboardTextKb;
        MaxFileTransferSizeMb = settings.MaxFileTransferSizeMb;
        AllowRemoteAudioSharing = settings.AllowRemoteAudioSharing;
        _themeService.ApplyTheme(settings.Theme);
    }

    partial void OnSelectedThemeChanged(AppThemePreference value)
    {
        _themeService.ApplyTheme(value);
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        var result = await _settingsService.UpdateAsync(current => current with
        {
            LaunchOnStartup = LaunchOnStartup,
            MinimizeToTray = MinimizeToTray,
            Theme = SelectedTheme,
            Language = "en-US",
            PreferredResolution = SelectedResolution,
            PreferredFrameRate = SelectedFrameRate,
            VideoQualityPreset = SelectedQualityPreset,
            PairingCodeExpirationMinutes = PairingCodeExpirationMinutes,
            RequestExpirationSeconds = RequestExpirationSeconds,
            RequireExplicitApproval = true,
            SaveSessionHistory = SaveSessionHistory,
            SignalingMode = SelectedSignalingMode,
            BackendBaseUrl = BackendBaseUrl,
            LanSignalingPort = LanSignalingPort,
            StunServerUrl = StunServerUrl,
            TurnServerUrl = TurnServerUrl,
            TurnUsername = TurnUsername,
            TurnCredential = TurnCredential,
            IceFallbackStrategy = SelectedIceFallbackStrategy,
            EnableTurnFallback = EnableTurnFallback,
            PreferTurnTls = PreferTurnTls,
            AllowClipboardSync = AllowClipboardSync,
            MaxClipboardTextKb = MaxClipboardTextKb,
            MaxFileTransferSizeMb = MaxFileTransferSizeMb,
            AllowRemoteAudioSharing = AllowRemoteAudioSharing
        });

        if (result.IsSuccess && result.Value is not null)
        {
            ApplyFromModel(result.Value);
            _toastAction("Settings saved.", false);
        }
        else
        {
            _toastAction(result.Error?.DisplayMessage ?? "Could not save settings.", true);
        }
    }

    [RelayCommand]
    private async Task ResetDefaultsAsync()
    {
        var result = await _settingsService.ResetToDefaultsAsync();
        if (result.IsSuccess && result.Value is not null)
        {
            ApplyFromModel(result.Value);
            _toastAction("Settings restored to safe defaults.", false);
        }
        else
        {
            _toastAction(result.Error?.DisplayMessage ?? "Could not reset settings.", true);
        }
    }

    [RelayCommand]
    private async Task ClearSessionHistoryAsync()
    {
        var result = await _recentSessionService.ClearAsync();
        _toastAction(result.IsSuccess ? "Session history cleared." : result.Error!.DisplayMessage, result.IsFailure);
    }

    [RelayCommand]
    private async Task SignInBackendAsync() => await AuthenticateBackendAsync(isRegister: false);

    [RelayCommand]
    private async Task RegisterBackendAsync() => await AuthenticateBackendAsync(isRegister: true);

    [RelayCommand]
    private async Task SignOutBackendAsync()
    {
        await _backendSignaling.DisconnectAsync();
        await _backendAuth.LogoutAsync();
        _backendDevices.ClearDeviceCredentials();
        RefreshBackendLabels();
        _toastAction("Signed out of backend server.", false);
    }

    [RelayCommand]
    private async Task ConnectBackendSignalingAsync()
    {
        if (IsBackendBusy) return;
        IsBackendBusy = true;
        try
        {
            _backendApiClient.SetBaseUrl(BackendBaseUrl);
            if (!_backendDevices.HasDeviceToken)
            {
                var idRes = await _identityService.GetOrCreateIdentityAsync();
                if (idRes.IsFailure || idRes.Value is null)
                {
                    _toastAction("Local device identity unavailable.", true);
                    return;
                }

                string os = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";
                var reg = await _backendDevices.RegisterCurrentDeviceAsync(
                    idRes.Value.DeviceAlias,
                    idRes.Value.DeviceId.Value,
                    os,
                    idRes.Value.DeviceId.Value);
                if (reg.IsFailure)
                {
                    _toastAction(reg.Error!.DisplayMessage, true);
                    return;
                }
            }

            var wsRes = await _backendSignaling.ConnectAsync();
            RefreshBackendLabels();
            _toastAction(
                wsRes.IsSuccess ? "Connected to centralized backend signaling." : wsRes.Error!.DisplayMessage,
                wsRes.IsFailure);
        }
        finally
        {
            IsBackendBusy = false;
        }
    }

    private async Task AuthenticateBackendAsync(bool isRegister)
    {
        if (IsBackendBusy) return;
        if (string.IsNullOrWhiteSpace(BackendEmail) || string.IsNullOrWhiteSpace(BackendPassword))
        {
            _toastAction("Enter account email and password.", true);
            return;
        }

        IsBackendBusy = true;
        try
        {
            _backendApiClient.SetBaseUrl(BackendBaseUrl);
            var res = isRegister
                ? await _backendAuth.RegisterAsync(BackendEmail.Trim(), BackendPassword)
                : await _backendAuth.LoginAsync(BackendEmail.Trim(), BackendPassword);

            BackendPassword = string.Empty; // Never retain plaintext password in VM state
            RefreshBackendLabels();

            if (res.IsFailure)
            {
                _toastAction(res.Error!.DisplayMessage, true);
                return;
            }

            _toastAction(isRegister ? "Registered and signed in to backend." : "Signed in to backend.", false);
        }
        finally
        {
            IsBackendBusy = false;
        }
    }

    private void RefreshBackendLabels()
    {
        IsBackendAuthenticated = _backendAuth.IsAuthenticated;
        BackendAccountStatus = _backendAuth.IsAuthenticated && _backendAuth.CurrentUser is not null
            ? $"Signed in as {_backendAuth.CurrentUser.Email}"
            : "Signed out (LAN Direct mode works without backend)";
        BackendDeviceStatus = _backendDevices.CurrentDevice is not null
            ? $"{_backendDevices.CurrentDevice.DeviceName} ({_backendDevices.CurrentDevice.DeviceCode})"
            : "Not registered";
        BackendSignalingStateText = _backendSignaling.ConnectionState.ToString();
    }
}
