using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RemoteX.Contracts.Engines;
using RemoteX.Input.Windows;
using RemoteX.Transfer;
using RemoteX.WebRTC.Signaling;

namespace RemoteX.WebRTC;

/// <summary>
/// Describes the Milestone 3 WebRTC streaming engine integration.
/// Selected library: SIPSorcery 10.0.17 (pure managed .NET WebRTC stack supporting DTLS-SRTP,
/// ICE/STUN/TURN, RFC 6184 H.264 RTP, RTCP feedback, and DataChannels).
/// License note: BSD-3-Clause with ethical restriction clause; isolated behind <see cref="IWebRtcPeerTransport"/>.
/// </summary>
public sealed record WebRtcEngineDescriptor(
    string CandidateNativeEngine,
    string TransportSecurity,
    string RelayFallback,
    bool IsImplementedInCurrentMilestone);

public static class WebRtcModule
{
    public static WebRtcEngineDescriptor GetDescriptor() => new(
        CandidateNativeEngine: "SIPSorcery 10.0.17 (Managed .NET WebRTC + RFC 6184 H.264)",
        TransportSecurity: "DTLS-SRTP (Mandatory) + TLS LAN Signaling",
        RelayFallback: "STUN / coturn TURN configurable",
        IsImplementedInCurrentMilestone: true);

    public static IServiceCollection AddRemoteXWebRtcModule(this IServiceCollection services)
    {
        services.AddSingleton(GetDescriptor());
        services.TryAddTransient<IInputInjector, WindowsInputInjector>();
        services.AddRemoteXTransferModule();
        services.AddTransient<IWebRtcPeerTransport, SIPSorceryWebRtcPeerTransport>();
        services.AddSingleton<AuthenticatedLanSignalingServer>();
        services.AddTransient<StreamingSessionCoordinator>();
        return services;
    }
}
