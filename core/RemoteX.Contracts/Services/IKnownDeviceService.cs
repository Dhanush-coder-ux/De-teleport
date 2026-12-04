using RemoteX.Core.Results;
using RemoteX.Domain.Entities;
using RemoteX.Domain.ValueObjects;

namespace RemoteX.Contracts.Services;

/// <summary>
/// Manages user-bookmarked remote devices for quick connection selection.
/// </summary>
public interface IKnownDeviceService
{
    event EventHandler? DevicesChanged;

    Task<IReadOnlyList<KnownDeviceRecord>> GetAllAsync(CancellationToken cancellationToken = default);

    Task<OperationResult> SaveOrUpdateAsync(KnownDeviceRecord device, CancellationToken cancellationToken = default);

    Task<OperationResult> RemoveAsync(DeviceId deviceId, CancellationToken cancellationToken = default);
}
