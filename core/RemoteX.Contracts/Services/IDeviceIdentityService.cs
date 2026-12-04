using RemoteX.Core.Results;
using RemoteX.Domain.Entities;
using RemoteX.Domain.ValueObjects;

namespace RemoteX.Contracts.Services;

/// <summary>
/// Manages generation, validation, and persistence of the local RemoteX device identity.
/// </summary>
public interface IDeviceIdentityService
{
    /// <summary>
    /// Gets the cached local device identity after initialization.
    /// </summary>
    DeviceIdentity? CurrentIdentity { get; }

    /// <summary>
    /// Loads the persisted device identity or generates and saves a new random one on first run.
    /// </summary>
    Task<OperationResult<DeviceIdentity>> GetOrCreateIdentityAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates the human-friendly local device alias (does not alter the Device ID).
    /// </summary>
    Task<OperationResult<DeviceIdentity>> UpdateDeviceAliasAsync(string alias, CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates whether the provided text is a well-formed RemoteX Device ID.
    /// </summary>
    bool ValidateDeviceIdFormat(string? rawDeviceId, out DeviceId normalizedId);
}
