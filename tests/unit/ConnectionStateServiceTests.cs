using Microsoft.Extensions.Logging.Abstractions;
using RemoteX.Application.Services;
using RemoteX.Core.Errors;
using RemoteX.Domain.Enums;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class ConnectionStateServiceTests
{
    [Fact]
    public void TransitionTo_ValidLifecycle_SucceedsAndRaisesEvents()
    {
        var clock = new ControllableTimeProvider();
        var sut = new ConnectionStateService(clock, NullLogger<ConnectionStateService>.Instance);
        var observed = new List<ConnectionState>();
        sut.StateChanged += (_, args) => observed.Add(args.NewState);

        Assert.Equal(ConnectionState.Offline, sut.CurrentState);
        Assert.True(sut.TransitionTo(ConnectionState.Online, "Startup").IsSuccess);
        Assert.True(sut.TransitionTo(ConnectionState.Connecting, "Dialing").IsSuccess);
        Assert.True(sut.TransitionTo(ConnectionState.AwaitingApproval, "Prompt").IsSuccess);
        Assert.True(sut.TransitionTo(ConnectionState.Connected, "Approved").IsSuccess);
        Assert.True(sut.TransitionTo(ConnectionState.Reconnecting, "Network drop").IsSuccess);
        Assert.True(sut.TransitionTo(ConnectionState.Connected, "Recovered").IsSuccess);
        Assert.True(sut.TransitionTo(ConnectionState.Disconnecting, "User closed").IsSuccess);
        Assert.True(sut.TransitionTo(ConnectionState.Online, "Ready").IsSuccess);

        Assert.Equal(
        [
            ConnectionState.Online,
            ConnectionState.Connecting,
            ConnectionState.AwaitingApproval,
            ConnectionState.Connected,
            ConnectionState.Reconnecting,
            ConnectionState.Connected,
            ConnectionState.Disconnecting,
            ConnectionState.Online
        ], observed);
    }

    [Fact]
    public void TransitionTo_InvalidTransitions_AreBlocked()
    {
        var sut = new ConnectionStateService(new ControllableTimeProvider(), NullLogger<ConnectionStateService>.Instance);

        var offlineToConnected = sut.TransitionTo(ConnectionState.Connected, "Invalid jump");
        Assert.True(offlineToConnected.IsFailure);
        Assert.Equal(ErrorCode.InvalidStateTransition, offlineToConnected.Error!.Code);
        Assert.Equal(ConnectionState.Offline, sut.CurrentState);

        Assert.True(sut.TransitionTo(ConnectionState.Online, "Ready").IsSuccess);
        var onlineToConnected = sut.TransitionTo(ConnectionState.Connected, "Bypassed handshake");
        Assert.True(onlineToConnected.IsFailure);
        Assert.Equal(ConnectionState.Online, sut.CurrentState);
    }
}
