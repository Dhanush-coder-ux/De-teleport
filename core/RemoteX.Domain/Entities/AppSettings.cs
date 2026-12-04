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

    // Display
    public PreferredResolution PreferredResolution { get; init; } = PreferredResolution.Fhd1080p;
    public PreferredFrameRate PreferredFrameRate { get; init; } = PreferredFrameRate.Fps60;
    public VideoQualityPreset VideoQualityPreset { get; init; } = VideoQualityPreset.Balanced;

    // Security
    public int PairingCodeExpirationMinutes { get; init; } = 5;
    public int RequestExpirationSeconds { get; init; } = 45;
    public bool RequireExplicitApproval { get; init; } = true;
    public bool SaveSessionHistory { get; init; } = true;
    public int MaxSessionHistoryEntries { get; init; } = 50;

    // Network & WebRTC (STUN / TURN / LAN)
    public int LanSignalingPort { get; init; } = 47920;
    public string StunServerUrl { get; init; } = "stun:stun.l.google.com:19302";
    public string TurnServerUrl { get; init; } = string.Empty;
    public string TurnUsername { get; init; } = string.Empty;
    public string TurnCredential { get; init; } = string.Empty;

    public int SchemaVersion { get; init; } = 2;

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
        LanSignalingPort = Math.Clamp(LanSignalingPort, 1024, 65535),
        StunServerUrl = (StunServerUrl ?? string.Empty).Trim(),
        TurnServerUrl = (TurnServerUrl ?? string.Empty).Trim(),
        TurnUsername = (TurnUsername ?? string.Empty).Trim()
    };
}
