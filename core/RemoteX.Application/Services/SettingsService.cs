using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Services;
using RemoteX.Contracts.Storage;
using RemoteX.Core.Errors;
using RemoteX.Core.Results;
using RemoteX.Domain.Entities;

namespace RemoteX.Application.Services;

/// <summary>
/// Loads, validates, and atomically persists local application settings.
/// </summary>
public sealed class SettingsService : ISettingsService, IDisposable
{
    private readonly ISettingsStore _store;
    private readonly ILogger<SettingsService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private AppSettings _currentSettings = AppSettings.CreateDefaults();

    public SettingsService(ISettingsStore store, ILogger<SettingsService> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public AppSettings CurrentSettings => _currentSettings;

    public event EventHandler<AppSettings>? SettingsChanged;

    public async Task<OperationResult<AppSettings>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            AppSettings? loaded = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            AppSettings sanitized = (loaded ?? AppSettings.CreateDefaults()).Sanitize();

            if (loaded is null)
            {
                await _store.SaveAsync(sanitized, cancellationToken).ConfigureAwait(false);
            }

            _currentSettings = sanitized;
            _logger.LogInformation("Loaded application settings (Theme={Theme}, Resolution={Resolution}, Fps={Fps})",
                sanitized.Theme, sanitized.PreferredResolution, sanitized.PreferredFrameRate);

            SettingsChanged?.Invoke(this, sanitized);
            return OperationResult<AppSettings>.Success(sanitized);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load application settings; falling back to safe defaults.");
            _currentSettings = AppSettings.CreateDefaults();
            return OperationResult<AppSettings>.Failure(
                ErrorCode.StorageReadFailed,
                ex.Message,
                "Could not load saved settings. Safe defaults have been applied.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<OperationResult<AppSettings>> UpdateAsync(
        Func<AppSettings, AppSettings> updater,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updater);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            AppSettings updated = updater(_currentSettings).Sanitize();
            await _store.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
            _currentSettings = updated;

            _logger.LogInformation("Saved updated application settings.");
            SettingsChanged?.Invoke(this, updated);
            return OperationResult<AppSettings>.Success(updated);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist application settings.");
            return OperationResult<AppSettings>.Failure(
                ErrorCode.StorageWriteFailed,
                ex.Message,
                "Unable to save settings changes.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<OperationResult<AppSettings>> ResetToDefaultsAsync(CancellationToken cancellationToken = default)
        => UpdateAsync(_ => AppSettings.CreateDefaults(), cancellationToken);

    public void Dispose() => _gate.Dispose();
}
