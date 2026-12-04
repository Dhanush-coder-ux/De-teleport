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

    // Display
    [ObservableProperty]
    private PreferredResolution _selectedResolution = PreferredResolution.Fhd1080p;

    [ObservableProperty]
    private PreferredFrameRate _selectedFrameRate = PreferredFrameRate.Fps60;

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
    private string _stunServerUrl = "stun:stun.l.google.com:19302";

    [ObservableProperty]
    private string _turnServerUrl = string.Empty;

    [ObservableProperty]
    private string _turnUsername = string.Empty;

    [ObservableProperty]
    private string _turnCredential = string.Empty;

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
    public IReadOnlyList<PreferredResolution> ResolutionOptions { get; } = Enum.GetValues<PreferredResolution>();
    public IReadOnlyList<PreferredFrameRate> FrameRateOptions { get; } = Enum.GetValues<PreferredFrameRate>();
    public IReadOnlyList<VideoQualityPreset> QualityPresetOptions { get; } = Enum.GetValues<VideoQualityPreset>();
    public IReadOnlyList<int> PairingExpirationMinuteOptions { get; } = [1, 5, 10, 15, 30, 60];
    public IReadOnlyList<int> RequestExpirationSecondOptions { get; } = [15, 30, 45, 60, 90, 120];
    public IReadOnlyList<int> ClipboardMaxKbOptions { get; } = [64, 128, 256, 512, 1024, 2048];
    public IReadOnlyList<int> FileTransferMaxMbOptions { get; } = [50, 100, 250, 500, 1024, 2048, 4096];

    public SettingsViewModel(
        ISettingsService settingsService,
        IRecentSessionService recentSessionService,
        IThemeService themeService,
        Action<string, bool> toastAction)
    {
        _settingsService = settingsService;
        _recentSessionService = recentSessionService;
        _themeService = themeService;
        _toastAction = toastAction;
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
        SelectedResolution = settings.PreferredResolution;
        SelectedFrameRate = settings.PreferredFrameRate;
        SelectedQualityPreset = settings.VideoQualityPreset;
        PairingCodeExpirationMinutes = settings.PairingCodeExpirationMinutes;
        RequestExpirationSeconds = settings.RequestExpirationSeconds;
        SaveSessionHistory = settings.SaveSessionHistory;
        LanSignalingPort = settings.LanSignalingPort;
        StunServerUrl = settings.StunServerUrl;
        TurnServerUrl = settings.TurnServerUrl;
        TurnUsername = settings.TurnUsername;
        TurnCredential = settings.TurnCredential;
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
            LanSignalingPort = LanSignalingPort,
            StunServerUrl = StunServerUrl,
            TurnServerUrl = TurnServerUrl,
            TurnUsername = TurnUsername,
            TurnCredential = TurnCredential,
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
}
