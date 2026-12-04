using System.Runtime.InteropServices;

namespace RemoteX.Desktop.ViewModels;

public sealed class AboutViewModel : ViewModelBase
{
    public string ApplicationName => "RemoteX";
    public string Version => "0.3.0 (Milestone 3 — WebRTC H.264 Streaming)";
    public string BuildConfiguration =>
#if DEBUG
        "Debug";
#else
        "Release";
#endif

    public string RuntimeInfo => $".NET {Environment.Version} · {RuntimeInformation.OSDescription}";
    public string ArchitectureInfo => $"{RuntimeInformation.ProcessArchitecture} · Avalonia UI 12.2.1 · Media Foundation · SIPSorcery";

    public IReadOnlyList<LicenseEntry> OpenSourceLicenses { get; } =
    [
        new("RemoteX", "MIT License", "Cross-platform remote desktop architecture, native WGC/DXGI/MF engines."),
        new("Avalonia UI", "MIT License", "Cross-platform .NET XAML UI framework."),
        new("CommunityToolkit.Mvvm", "MIT License", "Source-generated MVVM observable properties and commands."),
        new("Microsoft.Extensions.*", "MIT License", "Dependency injection, structured logging, and configuration."),
        new("SIPSorcery", "BSD-3-Clause (with ethical clause)", "Managed .NET WebRTC DTLS-SRTP, ICE, RTP/RTCP, and DataChannel stack.")
    ];
}

public sealed record LicenseEntry(string Name, string License, string Description);
