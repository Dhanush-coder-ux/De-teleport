using RemoteX.Domain.Entities;

namespace RemoteX.Contracts.Storage;

public interface IDeviceIdentityStore
{
    Task<DeviceIdentity?> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(DeviceIdentity identity, CancellationToken cancellationToken = default);
}

public interface ISettingsStore
{
    Task<AppSettings?> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);
}

public interface IRecentSessionStore
{
    Task<IReadOnlyList<RecentSessionRecord>> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(IReadOnlyList<RecentSessionRecord> records, CancellationToken cancellationToken = default);
}

public interface IKnownDeviceStore
{
    Task<IReadOnlyList<KnownDeviceRecord>> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(IReadOnlyList<KnownDeviceRecord> devices, CancellationToken cancellationToken = default);
}
