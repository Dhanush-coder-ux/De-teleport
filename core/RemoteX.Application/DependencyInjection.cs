using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RemoteX.Application.Development;
using RemoteX.Application.Services;
using RemoteX.Contracts.Services;
using RemoteX.Contracts.Transport;

namespace RemoteX.Application;

public static class DependencyInjection
{
    /// <summary>
    /// Registers RemoteX core application services and optional Milestone 1 development mock transport.
    /// </summary>
    public static IServiceCollection AddRemoteXApplication(
        this IServiceCollection services,
        bool useMockConnectionTransport = true)
    {
        services.TryAddSingleton(TimeProvider.System);

        services.AddSingleton<IDeviceIdentityService, DeviceIdentityService>();
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IPairingCodeService, PairingCodeService>();
        services.AddSingleton<IConnectionStateService, ConnectionStateService>();
        services.AddSingleton<IRecentSessionService, RecentSessionService>();
        services.AddSingleton<IKnownDeviceService, KnownDeviceService>();
        services.AddSingleton<IConnectionRequestService, ConnectionRequestService>();

        if (useMockConnectionTransport)
        {
            services.AddSingleton<MockConnectionService>();
            services.AddSingleton<IConnectionTransport>(sp => sp.GetRequiredService<MockConnectionService>());
        }

        return services;
    }
}
