using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RemoteX.Application;
using RemoteX.Capture;
using RemoteX.Codec;
using RemoteX.Contracts.Services;
using RemoteX.Domain.Enums;
using RemoteX.Infrastructure;
using RemoteX.Input;
using RemoteX.Transfer;
using RemoteX.WebRTC;

namespace RemoteX.Host;

/// <summary>
/// Headless host-agent entry point prepared for future Milestones 2-6.
/// Strictly enforces Milestone 1 security policy: no unattended control or silent remote access.
/// </summary>
public static class Program
{
    public static async Task Main(string[] args)
    {
        HostApplicationBuilder builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(args);

        builder.Services
            .AddRemoteXInfrastructure()
            .AddRemoteXApplication(useMockConnectionTransport: true)
            .AddRemoteXCaptureModule()
            .AddRemoteXInputModule()
            .AddRemoteXCodecModule()
            .AddRemoteXTransferModule()
            .AddRemoteXWebRtcModule();

        builder.Services.AddHostedService<HostAgentWorker>();

        using IHost host = builder.Build();
        await host.RunAsync();
    }
}

internal sealed class HostAgentWorker(
    IDeviceIdentityService identityService,
    ISettingsService settingsService,
    IConnectionStateService stateService,
    ILogger<HostAgentWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await settingsService.LoadAsync(stoppingToken).ConfigureAwait(false);
        var identityResult = await identityService.GetOrCreateIdentityAsync(stoppingToken).ConfigureAwait(false);

        if (identityResult.IsSuccess && identityResult.Value is not null)
        {
            stateService.TransitionTo(ConnectionState.Online, "Host agent initialized.");
            logger.LogInformation(
                "RemoteX Host Agent ready (DeviceId={DeviceId}, State={State}). Unattended mode disabled in Milestone 1.",
                identityResult.Value.DeviceId,
                stateService.CurrentState);
        }

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Graceful shutdown
        }
        finally
        {
            if (stateService.CanTransitionTo(ConnectionState.Offline))
            {
                stateService.TransitionTo(ConnectionState.Offline, "Host agent stopping.");
            }
        }
    }
}
