using RemoteX.Core.Results;

namespace RemoteX.Contracts.Services;

/// <summary>
/// Abstracts platform clipboard operations so ViewModels and services remain testable and resilient to OS clipboard locks.
/// </summary>
public interface IClipboardService
{
    Task<OperationResult> CopyTextAsync(string text, string label, CancellationToken cancellationToken = default);
}
