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
        Func<Task> denyAction,
        string title = "Remote Control Permission Request",
        string subtitle = "Remote input is disabled until you explicitly allow it.",
        string warningText = "Allowing grants keyboard and mouse control of this computer. You can click Stop Remote Control at any time to revoke immediately.",
        string allowLabel = "Allow Remote Control",
        string denyLabel = "Deny Control")
    {
        RequesterName = requesterName;
        RequesterDeviceId = requesterDeviceId;
        Message = message;
        _allowAction = allowAction;
        _denyAction = denyAction;
        Title = title;
        Subtitle = subtitle;
        WarningText = warningText;
        AllowLabel = allowLabel;
        DenyLabel = denyLabel;
    }

    public string RequesterName { get; }
    public string RequesterDeviceId { get; }
    public string Message { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public string WarningText { get; }
    public string AllowLabel { get; }
    public string DenyLabel { get; }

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
