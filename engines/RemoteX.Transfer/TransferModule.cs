using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RemoteX.Contracts.Engines;
using RemoteX.Transfer.Audio;
using RemoteX.Transfer.Clipboard;
using RemoteX.Transfer.Files;

namespace RemoteX.Transfer;

public static class TransferModule
{
    public static IServiceCollection AddRemoteXTransferModule(this IServiceCollection services)
    {
        services.TryAddTransient<IClipboardMonitor, WindowsClipboardMonitor>();
        services.AddTransient<ClipboardSyncCoordinator>();
        services.AddTransient<FileTransferManager>();
        services.AddTransient<RemoteAudioCoordinator>();
        return services;
    }
}
