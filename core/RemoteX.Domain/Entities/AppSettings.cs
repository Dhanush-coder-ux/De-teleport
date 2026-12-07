using RemoteX.Domain.Enums;

namespace RemoteX.Domain.Entities;

/// <summary>
/// Persisted local application preferences with safe security defaults.
/// Unattended access is intentionally unsupported in Milestone 1.
/// </summary>
public sealed record AppSettings
{
    // General
    public bool LaunchOnStartup { get; init; }
    public bool MinimizeToTray { get; init; } = true;
    public AppThemePreference Theme { get; init; } = AppThemePreference.Light;
    public string Language { get; init; } = "en-US";

    // Display (WAN-optimized defaults: 720p @ 30 FPS Balanced)
    public PreferredResolution PreferredResolution { get; init; } = PreferredResolution.Hd720p;
    public PreferredFrameRate PreferredFrameRate { get; init; } = PreferredFrameRate.Fps30;
    public VideoQualityPreset VideoQualityPreset { get; init; } = VideoQualityPreset.Balanced;

    // Security
    public int PairingCodeExpirationMinutes { get; init; } = 5;
    public int RequestExpirationSeconds { get; init; } = 45;
    public bool RequireExplicitApproval { get; init; } = true;
    public bool SaveSessionHistory { get; init; } = true;
    public int MaxSessionHistoryEntries { get; init; } = 50;

    // Network & WebRTC (STUN / TURN / LAN / Centralized Backend)
    public SignalingConnectionMode SignalingMode { get; init; } = SignalingConnectionMode.LanDirect;
    public string BackendBaseUrl { get; init; } = "http://157.180.41.252:8090";
    public int LanSignalingPort { get; init; } = 47920;
    public string StunServerUrl { get; init; } = "stun:stun.l.google.com:19302";
    public string TurnServerUrl { get; init; } = string.Empty;
    public string TurnUsername { get; init; } = string.Empty;
    public string TurnCredential { get; init; } = string.Empty;
    public IceFallbackStrategy IceFallbackStrategy { get; init; } = IceFallbackStrategy.AutoDirectWithTurnFallback;
    public bool EnableTurnFallback { get; init; } = true;
    public bool PreferTurnTls { get; init; } = true;

    // Advanced Session Features (Milestone 5 — always OFF by default; never auto-enable in new sessions)
    public bool AllowClipboardSync { get; init; } = false;
    public int MaxClipboardTextKb { get; init; } = 256;
    public int MaxFileTransferSizeMb { get; init; } = 500;
    public bool AllowRemoteAudioSharing { get; init; } = false;

    public int SchemaVersion { get; init; } = 3;

    public static AppSettings CreateDefaults() => new();

    /// <summary>
    /// Enforces Milestone 1-3 safety bounds (explicit consent mandatory, bounded TTLs).
    /// </summary>
    public AppSettings Sanitize() => this with
    {
        Language = string.IsNullOrWhiteSpace(Language) ? "en-US" : Language.Trim(),
        PairingCodeExpirationMinutes = Math.Clamp(PairingCodeExpirationMinutes, 1, 60),
        RequestExpirationSeconds = Math.Clamp(RequestExpirationSeconds, 15, 120),
        RequireExplicitApproval = true, // Mandatory: no unattended access
        MaxSessionHistoryEntries = Math.Clamp(MaxSessionHistoryEntries, 5, 200),
        BackendBaseUrl = string.IsNullOrWhiteSpace(BackendBaseUrl) ? "http://157.180.41.252:8090" : BackendBaseUrl.Trim().TrimEnd('/'),
        LanSignalingPort = Math.Clamp(LanSignalingPort, 1024, 65535),
        StunServerUrl = (StunServerUrl ?? string.Empty).Trim(),
        TurnServerUrl = (TurnServerUrl ?? string.Empty).Trim(),
        TurnUsername = (TurnUsername ?? string.Empty).Trim(),
        MaxClipboardTextKb = Math.Clamp(MaxClipboardTextKb, 16, 2048),
        MaxFileTransferSizeMb = Math.Clamp(MaxFileTransferSizeMb, 1, 4096)
    };
}
