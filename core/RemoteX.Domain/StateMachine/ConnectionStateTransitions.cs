using RemoteX.Domain.Enums;

namespace RemoteX.Domain.StateMachine;

/// <summary>
/// Defines the deterministic allowed state transitions for <see cref="ConnectionState"/>.
/// </summary>
public static class ConnectionStateTransitions
{
    private static readonly IReadOnlyDictionary<ConnectionState, IReadOnlySet<ConnectionState>> AllowedMap =
        new Dictionary<ConnectionState, IReadOnlySet<ConnectionState>>
        {
            [ConnectionState.Offline] = new HashSet<ConnectionState>
            {
                ConnectionState.Online,
                ConnectionState.Failed
            },
            [ConnectionState.Online] = new HashSet<ConnectionState>
            {
                ConnectionState.Offline,
                ConnectionState.Connecting,
                ConnectionState.AwaitingApproval,
                ConnectionState.Failed
            },
            [ConnectionState.Connecting] = new HashSet<ConnectionState>
            {
                ConnectionState.AwaitingApproval,
                ConnectionState.Connected,
                ConnectionState.Disconnecting,
                ConnectionState.Online,
                ConnectionState.Failed
            },
            [ConnectionState.AwaitingApproval] = new HashSet<ConnectionState>
            {
                ConnectionState.Connected,
                ConnectionState.Disconnecting,
                ConnectionState.Online,
                ConnectionState.Failed
            },
            [ConnectionState.Connected] = new HashSet<ConnectionState>
            {
                ConnectionState.Reconnecting,
                ConnectionState.Disconnecting,
                ConnectionState.Failed
            },
            [ConnectionState.Reconnecting] = new HashSet<ConnectionState>
            {
                ConnectionState.Connected,
                ConnectionState.Disconnecting,
                ConnectionState.Failed,
                ConnectionState.Online
            },
            [ConnectionState.Disconnecting] = new HashSet<ConnectionState>
            {
                ConnectionState.Online,
                ConnectionState.Offline,
                ConnectionState.Failed
            },
            [ConnectionState.Failed] = new HashSet<ConnectionState>
            {
                ConnectionState.Online,
                ConnectionState.Offline,
                ConnectionState.Connecting
            }
        };

    public static bool CanTransition(ConnectionState from, ConnectionState to)
        => from == to || (AllowedMap.TryGetValue(from, out var targets) && targets.Contains(to));

    public static IReadOnlyCollection<ConnectionState> GetAllowedTargets(ConnectionState from)
        => AllowedMap.TryGetValue(from, out var targets) ? targets : Array.Empty<ConnectionState>();
}
