using RemoteX.Core.Results;
using RemoteX.Domain.Enums;

namespace RemoteX.Contracts.Services;

public sealed record ConnectionStateChangedEventArgs(
    ConnectionState PreviousState,
    ConnectionState NewState,
    string Reason,
    DateTimeOffset TimestampUtc);

/// <summary>
/// Enforces valid <see cref="ConnectionState"/> transitions and notifies observers.
/// </summary>
public interface IConnectionStateService
{
    ConnectionState CurrentState { get; }

    event EventHandler<ConnectionStateChangedEventArgs>? StateChanged;

    bool CanTransitionTo(ConnectionState targetState);

    OperationResult TransitionTo(ConnectionState targetState, string reason);
}
