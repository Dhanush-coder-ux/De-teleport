using Microsoft.Extensions.DependencyInjection;
using RemoteX.Backend.Services;
using RemoteX.Backend.Signaling;
using RemoteX.Contracts.Services;

namespace RemoteX.Backend;

public static class BackendModule
{
    public static IServiceCollection AddRemoteXBackendModule(this IServiceCollection services)
    {
        services.AddHttpClient(BackendApiClient.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

        services.AddSingleton<IBackendAuthenticationService, BackendAuthenticationService>();
        services.AddSingleton<IBackendApiClient, BackendApiClient>();
        services.AddSingleton<IBackendDeviceService, BackendDeviceService>();
        services.AddSingleton<IBackendSessionService, BackendSessionService>();
        services.AddSingleton<IIceConfigurationService, BackendIceConfigurationService>();
        services.AddSingleton<IBackendSignalingClient, BackendSignalingClient>();
        return services;
    }
}
