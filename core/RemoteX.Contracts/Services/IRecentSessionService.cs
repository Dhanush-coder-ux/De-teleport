using RemoteX.Core.Results;
using RemoteX.Domain.Entities;

namespace RemoteX.Contracts.Services;

/// <summary>
/// Records and queries recent remote session history.
/// </summary>
public interface IRecentSessionService
{
    event EventHandler? HistoryChanged;

    Task<IReadOnlyList<RecentSessionRecord>> GetRecentAsync(CancellationToken cancellationToken = default);

    Task<OperationResult> RecordAsync(RecentSessionRecord record, CancellationToken cancellationToken = default);

    Task<OperationResult> ClearAsync(CancellationToken cancellationToken = default);
}
