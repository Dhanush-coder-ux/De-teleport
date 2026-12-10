using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteX.Contracts.Services;
using RemoteX.Core.Security;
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

    // Display (WAN-optimized default: 4K @ 60 FPS Quality)
    [ObservableProperty]
    private PreferredResolution _selectedResolution = PreferredResolution.Uhd4K;

    [ObservableProperty]
    private PreferredFrameRate _selectedFrameRate = PreferredFrameRate.Fps60;

    [ObservableProperty]
    private VideoQualityPreset _selectedQualityPreset = VideoQualityPreset.HighQuality;

    // Security
    [ObservableProperty]
    private string _permanentPasswordInput = string.Empty;

    [ObservableProperty]
    private bool _hasPermanentPassword;

    [ObservableProperty]
    private string _permanentPasswordStatusText = "Not set";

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
    private string _backendBaseUrl = AppSettings.DefaultBackendBaseUrl;

    [ObservableProperty]
    private string? _backendDeviceCode;

    [ObservableProperty]
    private string? _backendConnectionError;

    [ObservableProperty]
    private bool _isBackendBusy;

    [ObservableProperty]
    private bool _isBackendAuthenticated;

    [ObservableProperty]
    private string _backendAccountStatus = "Signed out";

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


    public IReadOnlyList<AppThemePreference> ThemeOptions { get; } = Enum.GetValues<AppThemePreference>();
    public IReadOnlyList<string> LanguageOptions { get; } = ["English (US)"];
    public IReadOnlyList<PreferredResolution> ResolutionOptions { get; } =
        [PreferredResolution.Hd720p, PreferredResolution.Fhd1080p, PreferredResolution.Qhd1440p, PreferredResolution.Uhd4K];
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

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _settingsService.LoadAsync(ct);
        ct.ThrowIfCancellationRequested();
        ApplyCurrentSettings();
    }

    internal void ApplyCurrentSettings() => ApplyFromModel(_settingsService.CurrentSettings);

    private void ApplyFromModel(AppSettings settings)
    {
        LaunchOnStartup = settings.LaunchOnStartup;
        MinimizeToTray = settings.MinimizeToTray;
        SelectedTheme = settings.Theme;
        SelectedLanguage = "English (US)";
        SelectedResolution = settings.PreferredResolution == PreferredResolution.Auto
            ? PreferredResolution.Uhd4K
            : settings.PreferredResolution;
        SelectedFrameRate = settings.PreferredFrameRate == PreferredFrameRate.Fps60
            ? PreferredFrameRate.Fps60
            : PreferredFrameRate.Fps30;
        SelectedQualityPreset = settings.VideoQualityPreset;
        HasPermanentPassword = !string.IsNullOrWhiteSpace(settings.PermanentPasswordHash);
        PermanentPasswordStatusText = HasPermanentPassword ? "Active" : "Not set";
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
        var result = await _settingsService.UpdateAsync(current => AppSettings.CreateDefaults() with
        {
            BackendBaseUrl = current.BackendBaseUrl,
            SignalingMode = current.SignalingMode,
            PermanentPasswordHash = current.PermanentPasswordHash
        });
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
    private async Task SavePermanentPasswordAsync()
    {
        if (!PermanentPasswordHasher.TryHashPassword(PermanentPasswordInput, out string? hash, out string? error))
        {
            _toastAction(error ?? "Invalid password.", true);
            return;
        }

        var result = await _settingsService.UpdateAsync(current => current with { PermanentPasswordHash = hash });
        if (result.IsSuccess && result.Value is not null)
        {
            PermanentPasswordInput = string.Empty;
            ApplyFromModel(result.Value);
            _toastAction("Permanent password saved.", false);
        }
        else
        {
            _toastAction(result.Error?.DisplayMessage ?? "Could not save permanent password.", true);
        }
    }

    [RelayCommand]
    private async Task ClearPermanentPasswordAsync()
    {
        var result = await _settingsService.UpdateAsync(current => current with { PermanentPasswordHash = null });
        if (result.IsSuccess && result.Value is not null)
        {
            PermanentPasswordInput = string.Empty;
            ApplyFromModel(result.Value);
            _toastAction("Permanent password cleared.", false);
        }
        else
        {
            _toastAction(result.Error?.DisplayMessage ?? "Could not clear permanent password.", true);
        }
    }

    [RelayCommand]
    private async Task ClearSessionHistoryAsync()
    {
        var result = await _recentSessionService.ClearAsync();
        _toastAction(result.IsSuccess ? "Session history cleared." : result.Error!.DisplayMessage, result.IsFailure);
    }

    [RelayCommand]
    private async Task SignOutBackendAsync()
    {
        if (IsBackendBusy) return;
        await _backendSignaling.DisconnectAsync();
        await _backendAuth.LogoutAsync();
        _backendDevices.ClearDeviceCredentials();
        RefreshBackendLabels();
        _toastAction("Signed out of backend server.", false);
    }

    [RelayCommand]
    public async Task ConnectBackendSignalingAsync(CancellationToken cancellationToken = default)
    {
        if (IsBackendBusy) return;
        IsBackendBusy = true;
        BackendConnectionError = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        CancellationToken ct = timeout.Token;
        try
        {
            _backendApiClient.SetBaseUrl(BackendBaseUrl);
            if (!_backendDevices.HasDeviceToken)
            {
                var idRes = await _identityService.GetOrCreateIdentityAsync(ct);
                if (idRes.IsFailure || idRes.Value is null)
                {
                    BackendConnectionError = "Local device identity unavailable.";
                    _toastAction(BackendConnectionError, true);
                    return;
                }

                string os = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";
                var reg = await _backendDevices.RegisterCurrentDeviceAsync(
                    idRes.Value.DeviceAlias,
                    idRes.Value.DeviceId.Value,
                    os,
                    idRes.Value.DeviceId.Value, ct);
                if (reg.IsFailure)
                {
                    BackendConnectionError = reg.Error!.DisplayMessage;
                    _toastAction(BackendConnectionError, true);
                    return;
                }
            }

            RefreshBackendLabels();
            var wsRes = await _backendSignaling.ConnectAsync(ct);
            BackendConnectionError = wsRes.Error?.DisplayMessage;
            _toastAction(
                wsRes.IsSuccess ? "Connected to centralized backend signaling." : wsRes.Error!.DisplayMessage,
                wsRes.IsFailure);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            BackendConnectionError = "The online connection timed out. You can retry from Home.";
            _toastAction(BackendConnectionError, true);
        }
        finally
        {
            RefreshBackendLabels();
            IsBackendBusy = false;
        }
    }

    private void RefreshBackendLabels()
    {
        IsBackendAuthenticated = _backendAuth.IsAuthenticated;
        BackendAccountStatus = _backendAuth.IsAuthenticated && _backendAuth.CurrentUser is not null
            ? $"Signed in as {_backendAuth.CurrentUser.Email}"
            : "Signed out";
        BackendDeviceStatus = _backendDevices.CurrentDevice is not null
            ? $"{_backendDevices.CurrentDevice.DeviceName} ({_backendDevices.CurrentDevice.DeviceCode})"
            : "Not registered";
        BackendDeviceCode = _backendDevices.CurrentDevice?.DeviceCode;
        BackendSignalingStateText = _backendSignaling.ConnectionState.ToString();
    }
}
