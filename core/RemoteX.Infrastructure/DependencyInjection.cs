using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Storage;
using RemoteX.Infrastructure.Logging;
using RemoteX.Infrastructure.Storage;

namespace RemoteX.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddRemoteXInfrastructure(
        this IServiceCollection services,
        Action<StorageOptions>? configureStorage = null,
        bool enableFileLogging = true)
    {
        services.AddOptions<StorageOptions>();
        if (configureStorage is not null)
        {
            services.Configure(configureStorage);
        }

        services.AddSingleton<IDeviceIdentityStore, JsonDeviceIdentityStore>();
        services.AddSingleton<ISettingsStore, JsonSettingsStore>();
        services.AddSingleton<IRecentSessionStore, JsonRecentSessionStore>();
        services.AddSingleton<IKnownDeviceStore, JsonKnownDeviceStore>();

        if (enableFileLogging)
        {
            services.AddSingleton<ILoggerProvider, StructuredFileLoggerProvider>();
        }

        return services;
    }
}
