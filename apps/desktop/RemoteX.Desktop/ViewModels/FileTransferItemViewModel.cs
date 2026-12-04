using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteX.Contracts.Engines;

namespace RemoteX.Desktop.ViewModels;

public sealed partial class FileTransferItemViewModel : ViewModelBase
{
    private readonly Func<Guid, Task> _pauseAction;
    private readonly Func<Guid, Task> _resumeAction;
    private readonly Func<Guid, Task> _cancelAction;

    [ObservableProperty]
    private FileTransferState _state;

    [ObservableProperty]
    private long _bytesTransferred;

    [ObservableProperty]
    private double _progressPercent;

    [ObservableProperty]
    private string _statusText = "Pending";

    [ObservableProperty]
    private string _bytesSummary = string.Empty;

    [ObservableProperty]
    private string _speedText = string.Empty;

    public FileTransferItemViewModel(
        FileTransferProgress initial,
        Func<Guid, Task> pauseAction,
        Func<Guid, Task> resumeAction,
        Func<Guid, Task> cancelAction)
    {
        TransferId = initial.TransferId;
        FileName = initial.SanitizedFileName;
        DirectionLabel = initial.Direction == FileTransferDirection.Outgoing ? "Sending" : "Receiving";
        TotalBytes = initial.TotalBytes;
        _pauseAction = pauseAction;
        _resumeAction = resumeAction;
        _cancelAction = cancelAction;
        Update(initial);
    }

    public Guid TransferId { get; }
    public string FileName { get; }
    public string DirectionLabel { get; }
    public long TotalBytes { get; }

    public bool CanPause => State == FileTransferState.Transferring;
    public bool CanResume => State == FileTransferState.Paused;
    public bool CanCancel => State is FileTransferState.Offered or FileTransferState.AwaitingAcceptance or FileTransferState.Transferring or FileTransferState.Paused;

    public void Update(FileTransferProgress progress)
    {
        State = progress.State;
        BytesTransferred = progress.BytesTransferred;
        ProgressPercent = progress.TotalBytes > 0
            ? Math.Clamp((progress.BytesTransferred * 100.0) / progress.TotalBytes, 0, 100)
            : (progress.State == FileTransferState.Completed ? 100 : 0);

        BytesSummary = $"{FormatSize(progress.BytesTransferred)} / {FormatSize(progress.TotalBytes)}";
        SpeedText = progress.BytesPerSecond > 0
            ? $"{progress.BytesPerSecond / (1024.0 * 1024.0):F2} MB/s"
            : string.Empty;

        StatusText = progress.State switch
        {
            FileTransferState.Offered => "Waiting acceptance...",
            FileTransferState.AwaitingAcceptance => "Awaiting your acceptance",
            FileTransferState.Transferring => string.IsNullOrEmpty(SpeedText) ? "Transferring..." : $"Transferring · {SpeedText}",
            FileTransferState.Paused => "Paused",
            FileTransferState.VerifyingHash => "Verifying SHA-256...",
            FileTransferState.Completed => "Verified (SHA-256 OK)",
            FileTransferState.Rejected => "Rejected",
            FileTransferState.Cancelled => "Cancelled",
            FileTransferState.Failed => progress.ErrorMessage ?? "Failed",
            _ => progress.State.ToString()
        };

        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanResume));
        OnPropertyChanged(nameof(CanCancel));
    }

    [RelayCommand]
    private Task PauseAsync() => _pauseAction(TransferId);

    [RelayCommand]
    private Task ResumeAsync() => _resumeAction(TransferId);

    [RelayCommand]
    private Task CancelAsync() => _cancelAction(TransferId);

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):F2} MB",
        _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB"
    };
}
