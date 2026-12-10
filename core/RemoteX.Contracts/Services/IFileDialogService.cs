namespace RemoteX.Contracts.Services;

/// <summary>
/// Abstracts native OS open/save file dialogs cleanly away from ViewModels.
/// </summary>
public interface IFileDialogService
{
    Task<string?> PickOpenFileAsync(string title, CancellationToken cancellationToken = default);
    Task<string?> PickSaveFileAsync(string title, string suggestedFileName, CancellationToken cancellationToken = default);
    Task<string?> PickFolderAsync(string title, CancellationToken cancellationToken = default);
}
