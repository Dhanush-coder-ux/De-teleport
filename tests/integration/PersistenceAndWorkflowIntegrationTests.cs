using Microsoft.Extensions.DependencyInjection;
using RemoteX.Application;
using RemoteX.Application.Development;
using RemoteX.Capture;
using RemoteX.Codec;
using RemoteX.Contracts.Services;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using RemoteX.Domain.ValueObjects;
using RemoteX.Infrastructure;
using RemoteX.Input;
using RemoteX.WebRTC;
using Xunit;

namespace RemoteX.IntegrationTests;

public sealed class PersistenceAndWorkflowIntegrationTests : IDisposable
{
    private readonly string _tempDir;

    public PersistenceAndWorkflowIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"RemoteX_IntTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    private ServiceProvider BuildContainer()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services
            .AddRemoteXInfrastructure(o => o.DataDirectory = _tempDir, enableFileLogging: true)
            .AddRemoteXApplication(useMockConnectionTransport: true)
            .AddRemoteXCaptureModule()
            .AddRemoteXInputModule()
            .AddRemoteXCodecModule()
            .AddRemoteXWebRtcModule();

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task FullContainer_PersistsIdentitySettingsHistoryAndKnownDevicesAcrossRestarts()
    {
        DeviceId firstDeviceId;

        await using (ServiceProvider sp1 = BuildContainer())
        {
            var settings = sp1.GetRequiredService<ISettingsService>();
            var identity = sp1.GetRequiredService<IDeviceIdentityService>();
            var knownDevices = sp1.GetRequiredService<IKnownDeviceService>();
            var state = sp1.GetRequiredService<IConnectionStateService>();
            var requests = sp1.GetRequiredService<IConnectionRequestService>();
            var pairing = sp1.GetRequiredService<IPairingCodeService>();
            var mockTransport = sp1.GetRequiredService<MockConnectionService>();
            mockTransport.SimulatedHandshakeDelay = TimeSpan.Zero;

            await settings.LoadAsync();
            await settings.UpdateAsync(s => s with { PreferredResolution = PreferredResolution.Qhd1440p });

            var idRes = await identity.GetOrCreateIdentityAsync();
            Assert.True(idRes.IsSuccess);
            firstDeviceId = idRes.Value!.DeviceId;

            await knownDevices.SaveOrUpdateAsync(
                new KnownDeviceRecord(DeviceId.Parse("482-910-374"), "Lab PC", "Test", DateTimeOffset.UtcNow));

            state.TransitionTo(ConnectionState.Online, "Integration startup");

            string code = pairing.GetOrIssueActiveCredential().Value!.Code.ExposeFormatted();
            var incoming = await requests.ReceiveIncomingRequestAsync("519-204-881", code);
            Assert.True(incoming.IsSuccess);
            var approved = await requests.ApproveIncomingRequestAsync(incoming.Value!.RequestId);
            Assert.True(approved.IsSuccess);
            await requests.DisconnectActiveSessionAsync("Done");
        }

        // Simulate restart with a brand new DI container pointing at the same directory
        await using (ServiceProvider sp2 = BuildContainer())
        {
            var settings = sp2.GetRequiredService<ISettingsService>();
            var identity = sp2.GetRequiredService<IDeviceIdentityService>();
            var knownDevices = sp2.GetRequiredService<IKnownDeviceService>();
            var history = sp2.GetRequiredService<IRecentSessionService>();

            var loadedSettings = await settings.LoadAsync();
            Assert.Equal(PreferredResolution.Qhd1440p, loadedSettings.Value!.PreferredResolution);

            var loadedIdentity = await identity.GetOrCreateIdentityAsync();
            Assert.Equal(firstDeviceId, loadedIdentity.Value!.DeviceId);

            var devices = await knownDevices.GetAllAsync();
            Assert.Single(devices);
            Assert.Equal("Lab PC", devices[0].Label);

            var sessions = await history.GetRecentAsync();
            Assert.Single(sessions);
            Assert.Equal("519-204-881", sessions[0].RemoteDeviceId.Value);
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }
}
