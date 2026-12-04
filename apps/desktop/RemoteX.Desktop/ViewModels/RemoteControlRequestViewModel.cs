using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace RemoteX.Desktop.ViewModels;

public sealed partial class RemoteControlRequestViewModel : ViewModelBase
{
    private readonly Func<Task> _allowAction;
    private readonly Func<Task> _denyAction;

    [ObservableProperty]
    private bool _isProcessing;

    public RemoteControlRequestViewModel(
        string requesterName,
        string requesterDeviceId,
        string message,
        Func<Task> allowAction,
        Func<Task> denyAction)
    {
        RequesterName = requesterName;
        RequesterDeviceId = requesterDeviceId;
        Message = message;
        _allowAction = allowAction;
        _denyAction = denyAction;
    }

    public string RequesterName { get; }
    public string RequesterDeviceId { get; }
    public string Message { get; }

    [RelayCommand]
    private async Task AllowAsync()
    {
        if (IsProcessing) return;
        IsProcessing = true;
        try
        {
            await _allowAction();
        }
        finally
        {
            IsProcessing = false;
        }
    }

    [RelayCommand]
    private async Task DenyAsync()
    {
        if (IsProcessing) return;
        IsProcessing = true;
        try
        {
            await _denyAction();
        }
        finally
        {
            IsProcessing = false;
        }
    }
}
