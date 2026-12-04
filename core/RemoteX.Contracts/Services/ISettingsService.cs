using RemoteX.Core.Results;
using RemoteX.Domain.Entities;

namespace RemoteX.Contracts.Services;

/// <summary>
/// Manages local user preferences with validation, sanitization, and atomic persistence.
/// </summary>
public interface ISettingsService
{
    AppSettings CurrentSettings { get; }

    event EventHandler<AppSettings>? SettingsChanged;

    Task<OperationResult<AppSettings>> LoadAsync(CancellationToken cancellationToken = default);

    Task<OperationResult<AppSettings>> UpdateAsync(
        Func<AppSettings, AppSettings> updater,
        CancellationToken cancellationToken = default);

    Task<OperationResult<AppSettings>> ResetToDefaultsAsync(CancellationToken cancellationToken = default);
}
