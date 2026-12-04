using Microsoft.Extensions.Logging.Abstractions;
using RemoteX.Application.Development;
using RemoteX.Application.Services;
using RemoteX.Core.Errors;
using RemoteX.Domain.Enums;
using RemoteX.Domain.ValueObjects;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class ConnectionRequestServiceTests
{
    private static async Task<(
        ConnectionRequestService RequestService,
        DeviceIdentityService IdentityService,
        PairingCodeService PairingService,
        ConnectionStateService StateService,
        RecentSessionService HistoryService,
        MockConnectionService Transport,
        ControllableTimeProvider Clock)> CreateSutAsync()
    {
        var clock = new ControllableTimeProvider();
        var settings = new SettingsService(new InMemorySettingsStore(), NullLogger<SettingsService>.Instance);
        await settings.LoadAsync();

        var identity = new DeviceIdentityService(new InMemoryDeviceIdentityStore(), clock, NullLogger<DeviceIdentityService>.Instance);
        await identity.GetOrCreateIdentityAsync();

        var pairing = new PairingCodeService(settings, clock, NullLogger<PairingCodeService>.Instance);
        pairing.GetOrIssueActiveCredential();

        var state = new ConnectionStateService(clock, NullLogger<ConnectionStateService>.Instance);
        state.TransitionTo(ConnectionState.Online, "Test ready");

        var history = new RecentSessionService(new InMemoryRecentSessionStore(), settings, NullLogger<RecentSessionService>.Instance);
        var transport = new MockConnectionService(NullLogger<MockConnectionService>.Instance)
        {
            SimulatedHandshakeDelay = TimeSpan.Zero
        };

        var requests = new ConnectionRequestService(
            identity, pairing, state, settings, history, transport, clock, NullLogger<ConnectionRequestService>.Instance);

        return (requests, identity, pairing, state, history, transport, clock);
    }

    [Fact]
    public async Task OutgoingRequest_ValidatesDeviceId_SelfConnection_AndPairingCode()
    {
        var (sut, identity, _, _, _, _, _) = await CreateSutAsync();
        string localId = identity.CurrentIdentity!.DeviceId.Value;

        var badId = await sut.RequestOutgoingConnectionAsync("123", "K7M9-P2XQ");
        Assert.Equal(ErrorCode.InvalidDeviceId, badId.Error!.Code);

        var missingCode = await sut.RequestOutgoingConnectionAsync("482-910-374", "");
        Assert.Equal(ErrorCode.PairingCodeMissing, missingCode.Error!.Code);

        var selfConnect = await sut.RequestOutgoingConnectionAsync(localId, "K7M9-P2XQ");
        Assert.Equal(ErrorCode.SelfConnectionNotAllowed, selfConnect.Error!.Code);
    }

    [Fact]
    public async Task IncomingRequest_RequiresExplicitApproval_ConsumesPairingCode_AndDisconnectRecordsHistory()
    {
        var (sut, _, pairing, state, history, _, _) = await CreateSutAsync();
        string validCode = pairing.CurrentCredential!.Code.ExposeFormatted();

        var incoming = await sut.ReceiveIncomingRequestAsync("519-204-881", validCode);
        Assert.True(incoming.IsSuccess);
        Assert.Equal(ConnectionState.AwaitingApproval, state.CurrentState);
        Assert.Null(sut.ActiveSession);

        var approval = await sut.ApproveIncomingRequestAsync(incoming.Value!.RequestId);
        Assert.True(approval.IsSuccess);
        Assert.Equal(ConnectionState.Connected, state.CurrentState);
        Assert.NotNull(sut.ActiveSession);
        Assert.True(pairing.CurrentCredential!.IsConsumed);

        var disconnect = await sut.DisconnectActiveSessionAsync("Finished test");
        Assert.True(disconnect.IsSuccess);
        Assert.Equal(ConnectionState.Online, state.CurrentState);
        Assert.Null(sut.ActiveSession);

        var recent = await history.GetRecentAsync();
        Assert.Single(recent);
        Assert.Equal("519-204-881", recent[0].RemoteDeviceId.Value);
    }

    [Fact]
    public async Task IncomingRequest_RejectsWrongOrExpiredPairingCode()
    {
        var (sut, _, pairing, state, _, _, clock) = await CreateSutAsync();
        string code = pairing.CurrentCredential!.Code.ExposeFormatted();
        string wrongCode = code[0] == '2' ? "3" + code[1..] : "2" + code[1..];

        var wrongResult = await sut.ReceiveIncomingRequestAsync("519-204-881", wrongCode);
        Assert.True(wrongResult.IsFailure);
        Assert.Equal(ErrorCode.InvalidPairingCode, wrongResult.Error!.Code);
        Assert.Equal(ConnectionState.Online, state.CurrentState);

        clock.Advance(TimeSpan.FromMinutes(6));
        var expiredResult = await sut.ReceiveIncomingRequestAsync("519-204-881", code);
        Assert.True(expiredResult.IsFailure);
        Assert.Equal(ErrorCode.PairingCodeExpired, expiredResult.Error!.Code);
    }

    [Fact]
    public async Task IncomingRequest_CanBeRejected_AndExpiredRequestsCannotBeApproved()
    {
        var (sut, _, pairing, state, _, _, clock) = await CreateSutAsync();
        string code1 = pairing.CurrentCredential!.Code.ExposeFormatted();

        var req1 = await sut.ReceiveIncomingRequestAsync("519-204-881", code1);
        Assert.True(req1.IsSuccess);

        var rejected = await sut.RejectIncomingRequestAsync(req1.Value!.RequestId, "No thanks");
        Assert.True(rejected.IsSuccess);
        Assert.Equal(ConnectionRequestStatus.Rejected, req1.Value.Status);
        Assert.Equal(ConnectionState.Online, state.CurrentState);

        // Second request expires before approval
        string code2 = pairing.RotateCredential().Value!.Code.ExposeFormatted();
        var req2 = await sut.ReceiveIncomingRequestAsync("619-204-882", code2);
        Assert.True(req2.IsSuccess);

        clock.Advance(TimeSpan.FromSeconds(50));
        var lateApprove = await sut.ApproveIncomingRequestAsync(req2.Value!.RequestId);
        Assert.True(lateApprove.IsFailure);
        Assert.Equal(ErrorCode.ConnectionRequestExpired, lateApprove.Error!.Code);
        Assert.Equal(ConnectionState.Online, state.CurrentState);
    }

    [Fact]
    public async Task OutgoingRequest_CancelReturnsToOnline()
    {
        var (sut, _, _, state, _, transport, _) = await CreateSutAsync();
        transport.SimulatedHandshakeDelay = TimeSpan.FromSeconds(5);

        Task<Core.Results.OperationResult<Domain.Entities.ConnectionRequest>> connectTask =
            sut.RequestOutgoingConnectionAsync("482-910-374", PairingCode.GenerateRandom().ExposeFormatted());

        // Wait until request enters AwaitingApproval
        for (int i = 0; i < 50 && sut.ActiveRequest is null; i++)
        {
            await Task.Delay(10);
        }

        Assert.NotNull(sut.ActiveRequest);
        var cancelResult = await sut.CancelOutgoingRequestAsync(sut.ActiveRequest!.RequestId, "User cancelled");
        Assert.True(cancelResult.IsSuccess);

        var outcome = await connectTask;
        Assert.True(outcome.IsFailure);
        Assert.Equal(ConnectionState.Online, state.CurrentState);
    }
}
