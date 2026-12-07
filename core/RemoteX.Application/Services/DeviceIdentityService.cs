using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Services;
using RemoteX.Contracts.Storage;
using RemoteX.Core.Errors;
using RemoteX.Core.Results;
using RemoteX.Domain.Entities;
using RemoteX.Domain.ValueObjects;

namespace RemoteX.Application.Services;

/// <summary>
/// Manages local Device ID generation, format validation, and persistence across restarts.
/// Never derives identifiers from hardware serial numbers or personally identifying system attributes.
/// </summary>
public sealed class DeviceIdentityService : IDeviceIdentityService, IDisposable
{
    private readonly IDeviceIdentityStore _store;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DeviceIdentityService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public DeviceIdentityService(
        IDeviceIdentityStore store,
        TimeProvider timeProvider,
        ILogger<DeviceIdentityService> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public DeviceIdentity? CurrentIdentity { get; private set; }

    public async Task<OperationResult<DeviceIdentity>> GetOrCreateIdentityAsync(CancellationToken cancellationToken = default)
    {
        if (CurrentIdentity is not null)
        {
            return OperationResult<DeviceIdentity>.Success(CurrentIdentity);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (CurrentIdentity is not null)
            {
                return OperationResult<DeviceIdentity>.Success(CurrentIdentity);
            }

            DeviceIdentity? persisted = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (persisted is not null && DeviceId.IsValid(persisted.DeviceId.Value))
            {
                CurrentIdentity = persisted;
                _logger.LogInformation("Loaded existing device identity {DeviceId}", persisted.DeviceId);
                return OperationResult<DeviceIdentity>.Success(persisted);
            }

            string defaultAlias = GetSafeDefaultAlias();
            var created = new DeviceIdentity(
                DeviceId.GenerateRandom(),
                defaultAlias,
                _timeProvider.GetUtcNow());

            await _store.SaveAsync(created, cancellationToken).ConfigureAwait(false);
            CurrentIdentity = created;
            _logger.LogInformation("Generated and persisted new device identity {DeviceId}", created.DeviceId);
            return OperationResult<DeviceIdentity>.Success(created);
        }
        catch (OperationCanceledException)
        {
            return OperationResult<DeviceIdentity>.Failure(ErrorCode.OperationCancelled, "Device identity initialization was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load or persist device identity.");
            return OperationResult<DeviceIdentity>.Failure(
                ErrorCode.StorageReadFailed,
                ex.Message,
                "Unable to initialize local device identity from storage.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<OperationResult<DeviceIdentity>> UpdateDeviceAliasAsync(string alias, CancellationToken cancellationToken = default)
    {
        string trimmed = (alias ?? string.Empty).Trim();
        if (trimmed.Length is < 2 or > 48)
        {
            return OperationResult<DeviceIdentity>.Failure(
                ErrorCode.ValidationFailed,
                "Device alias length out of range.",
                "Device name must be between 2 and 48 characters.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DeviceIdentity current = CurrentIdentity ?? (await _store.LoadAsync(cancellationToken).ConfigureAwait(false))
                ?? new DeviceIdentity(DeviceId.GenerateRandom(), trimmed, _timeProvider.GetUtcNow());

            DeviceIdentity updated = current with { DeviceAlias = trimmed };
            await _store.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
            CurrentIdentity = updated;
            _logger.LogInformation("Updated local device alias for {DeviceId}", updated.DeviceId);
            return OperationResult<DeviceIdentity>.Success(updated);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update device alias.");
            return OperationResult<DeviceIdentity>.Failure(
                ErrorCode.StorageWriteFailed,
                ex.Message,
                "Could not save updated device name.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public bool ValidateDeviceIdFormat(string? rawDeviceId, out DeviceId normalizedId)
        => DeviceId.TryParse(rawDeviceId, out normalizedId);

    private static string GetSafeDefaultAlias()
    {
        string machine = Environment.MachineName;
        return string.IsNullOrWhiteSpace(machine) ? "De-Tele-Device" : machine.Trim();
    }

    public void Dispose() => _gate.Dispose();
}
