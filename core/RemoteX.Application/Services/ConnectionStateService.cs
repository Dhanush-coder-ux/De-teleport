using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Services;
using RemoteX.Core.Errors;
using RemoteX.Core.Results;
using RemoteX.Domain.Enums;
using RemoteX.Domain.StateMachine;

namespace RemoteX.Application.Services;

/// <summary>
/// Thread-safe connection state coordinator enforcing valid state transitions.
/// </summary>
public sealed class ConnectionStateService : IConnectionStateService
{
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ConnectionStateService> _logger;
    private readonly Lock _sync = new();

    private ConnectionState _currentState = ConnectionState.Offline;

    public ConnectionStateService(
        TimeProvider timeProvider,
        ILogger<ConnectionStateService> logger)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public ConnectionState CurrentState
    {
        get
        {
            lock (_sync)
            {
                return _currentState;
            }
        }
    }

    public event EventHandler<ConnectionStateChangedEventArgs>? StateChanged;

    public bool CanTransitionTo(ConnectionState targetState)
    {
        lock (_sync)
        {
            return ConnectionStateTransitions.CanTransition(_currentState, targetState);
        }
    }

    public OperationResult TransitionTo(ConnectionState targetState, string reason)
    {
        ConnectionStateChangedEventArgs? changeArgs = null;
        ConnectionState previous;

        lock (_sync)
        {
            previous = _currentState;
            if (!ConnectionStateTransitions.CanTransition(previous, targetState))
            {
                _logger.LogWarning(
                    "Blocked invalid connection state transition {FromState} -> {ToState} ({Reason})",
                    previous,
                    targetState,
                    reason);

                return OperationResult.Failure(
                    ErrorCode.InvalidStateTransition,
                    $"Cannot transition connection state from {previous} to {targetState}.",
                    $"Invalid connection state change ({previous} to {targetState}).");
            }

            if (previous == targetState)
            {
                return OperationResult.Success();
            }

            _currentState = targetState;
            changeArgs = new ConnectionStateChangedEventArgs(
                previous,
                targetState,
                string.IsNullOrWhiteSpace(reason) ? "State updated." : reason,
                _timeProvider.GetUtcNow());
        }

        if (changeArgs is not null)
        {
            _logger.LogInformation(
                "Connection state transitioned {FromState} -> {ToState}: {Reason}",
                changeArgs.PreviousState,
                changeArgs.NewState,
                changeArgs.Reason);

            StateChanged?.Invoke(this, changeArgs);
        }

        return OperationResult.Success();
    }
}
