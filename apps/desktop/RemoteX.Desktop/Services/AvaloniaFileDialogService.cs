using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RemoteX.Contracts.Services;

namespace RemoteX.Desktop.Services;

/// <summary>
/// Implements native OS file open/save dialogs via Avalonia <see cref="IStorageProvider"/>.
/// </summary>
public sealed class AvaloniaFileDialogService : IFileDialogService
{
    public async Task<string?> PickOpenFileAsync(string title, CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            IStorageProvider? provider = ResolveStorageProvider();
            if (provider is null)
            {
                return null;
            }

            IReadOnlyList<IStorageFile> files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = false
            }).ConfigureAwait(true);

            return files.Count > 0 ? files[0].TryGetLocalPath() : null;
        });
    }

    public async Task<string?> PickSaveFileAsync(string title, string suggestedFileName, CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (global::Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                desktop.MainWindow is { } owner)
            {
                if (owner.WindowState == WindowState.Minimized)
                    owner.WindowState = WindowState.Normal;
                owner.Activate();
            }
            IStorageProvider? provider = ResolveStorageProvider();
            if (provider is null)
            {
                return null;
            }

            IStorageFile? file = await provider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = title,
                SuggestedFileName = suggestedFileName,
                ShowOverwritePrompt = true
            }).ConfigureAwait(true);

            return file?.TryGetLocalPath();
        });
    }

    public async Task<string?> PickFolderAsync(string title, CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            IStorageProvider? provider = ResolveStorageProvider();
            if (provider is null)
            {
                return null;
            }

            IReadOnlyList<IStorageFolder> folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title,
                AllowMultiple = false
            }).ConfigureAwait(true);

            return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        });
    }

    private static IStorageProvider? ResolveStorageProvider()
    {
        if (global::Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
            desktop.MainWindow is { } window)
        {
            return TopLevel.GetTopLevel(window)?.StorageProvider;
        }

        return null;
    }
}
