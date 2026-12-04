using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Services;
using RemoteX.Contracts.Storage;
using RemoteX.Core.Errors;
using RemoteX.Core.Results;
using RemoteX.Domain.Entities;
using RemoteX.Domain.ValueObjects;

namespace RemoteX.Application.Services;

public sealed class RecentSessionService : IRecentSessionService, IDisposable
{
    private readonly IRecentSessionStore _store;
    private readonly ISettingsService _settingsService;
    private readonly ILogger<RecentSessionService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public RecentSessionService(
        IRecentSessionStore store,
        ISettingsService settingsService,
        ILogger<RecentSessionService> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public event EventHandler? HistoryChanged;

    public async Task<IReadOnlyList<RecentSessionRecord>> GetRecentAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load recent session history.");
            return Array.Empty<RecentSessionRecord>();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<OperationResult> RecordAsync(RecentSessionRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (!_settingsService.CurrentSettings.SaveSessionHistory)
        {
            return OperationResult.Success();
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int maxEntries = _settingsService.CurrentSettings.Sanitize().MaxSessionHistoryEntries;
            var current = (await _store.LoadAsync(cancellationToken).ConfigureAwait(false)).ToList();
            current.Insert(0, record);
            if (current.Count > maxEntries)
            {
                current = current.Take(maxEntries).ToList();
            }

            await _store.SaveAsync(current, cancellationToken).ConfigureAwait(false);
            HistoryChanged?.Invoke(this, EventArgs.Empty);
            return OperationResult.Success();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to record recent session {SessionId}", record.SessionId);
            return OperationResult.Failure(ErrorCode.StorageWriteFailed, ex.Message, "Could not save session history.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<OperationResult> ClearAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _store.SaveAsync(Array.Empty<RecentSessionRecord>(), cancellationToken).ConfigureAwait(false);
            HistoryChanged?.Invoke(this, EventArgs.Empty);
            return OperationResult.Success();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to clear recent session history.");
            return OperationResult.Failure(ErrorCode.StorageWriteFailed, ex.Message, "Could not clear session history.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}

public sealed class KnownDeviceService : IKnownDeviceService, IDisposable
{
    private readonly IKnownDeviceStore _store;
    private readonly ILogger<KnownDeviceService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public KnownDeviceService(IKnownDeviceStore store, ILogger<KnownDeviceService> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public event EventHandler? DevicesChanged;

    public async Task<IReadOnlyList<KnownDeviceRecord>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load saved devices.");
            return Array.Empty<KnownDeviceRecord>();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<OperationResult> SaveOrUpdateAsync(KnownDeviceRecord device, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var list = (await _store.LoadAsync(cancellationToken).ConfigureAwait(false)).ToList();
            int existingIndex = list.FindIndex(d => d.DeviceId == device.DeviceId);
            if (existingIndex >= 0)
            {
                list[existingIndex] = device;
            }
            else
            {
                list.Insert(0, device);
            }

            await _store.SaveAsync(list, cancellationToken).ConfigureAwait(false);
            DevicesChanged?.Invoke(this, EventArgs.Empty);
            return OperationResult.Success();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save device {DeviceId}", device.DeviceId);
            return OperationResult.Failure(ErrorCode.StorageWriteFailed, ex.Message, "Could not save device entry.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<OperationResult> RemoveAsync(DeviceId deviceId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var list = (await _store.LoadAsync(cancellationToken).ConfigureAwait(false))
                .Where(d => d.DeviceId != deviceId)
                .ToList();

            await _store.SaveAsync(list, cancellationToken).ConfigureAwait(false);
            DevicesChanged?.Invoke(this, EventArgs.Empty);
            return OperationResult.Success();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove device {DeviceId}", deviceId);
            return OperationResult.Failure(ErrorCode.StorageWriteFailed, ex.Message, "Could not remove device entry.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
