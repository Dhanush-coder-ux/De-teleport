using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteX.Contracts.Services;
using RemoteX.Core.Results;
using RemoteX.Domain.Entities;

namespace RemoteX.Desktop.ViewModels;

public sealed partial class IncomingRequestViewModel : ViewModelBase
{
    private readonly IConnectionRequestService _requestService;
    private readonly TimeProvider _timeProvider;
    private readonly Action<string, bool> _toastAction;
    private readonly Func<Task<OperationResult>>? _customApproveAction;
    private readonly Func<string, Task<OperationResult>>? _customRejectAction;
    private readonly double _totalDurationSeconds;

    [ObservableProperty]
    private int _remainingSeconds;

    [ObservableProperty]
    private double _remainingProgress = 1.0;

    [ObservableProperty]
    private bool _isProcessing;

    public IncomingRequestViewModel(
        ConnectionRequest request,
        IConnectionRequestService requestService,
        TimeProvider timeProvider,
        Action<string, bool> toastAction,
        Func<Task<OperationResult>>? customApproveAction = null,
        Func<string, Task<OperationResult>>? customRejectAction = null)
    {
        Request = request ?? throw new ArgumentNullException(nameof(request));
        _requestService = requestService;
        _timeProvider = timeProvider;
        _toastAction = toastAction;
        _customApproveAction = customApproveAction;
        _customRejectAction = customRejectAction;

        _totalDurationSeconds = Math.Max(1.0, (request.ExpiresAtUtc - request.CreatedAtUtc).TotalSeconds);
        UpdateCountdown();
    }

    public ConnectionRequest Request { get; }
    public Guid RequestId => Request.RequestId;
    public string RequesterDeviceId => Request.RequesterDeviceId.Value;
    public string RequesterName => Request.RequesterInfo?.DisplayName ?? $"Device {Request.RequesterDeviceId}";
    public string RequesterOs => Request.RequesterInfo?.OperatingSystem ?? "Unknown OS";
    public string RequesterAppVersion => Request.RequesterInfo?.AppVersion ?? "0.1.0";
    public bool IsMockSimulation => Request.IsMockSimulation;

    public void UpdateCountdown()
    {
        TimeSpan remaining = Request.GetRemainingTime(_timeProvider.GetUtcNow());
        RemainingSeconds = Math.Max(0, (int)Math.Ceiling(remaining.TotalSeconds));
        RemainingProgress = Math.Clamp(remaining.TotalSeconds / _totalDurationSeconds, 0.0, 1.0);
    }

    [RelayCommand]
    private async Task AcceptAsync()
    {
        if (IsProcessing)
        {
            return;
        }

        IsProcessing = true;
        try
        {
            OperationResult result = _customApproveAction is not null
                ? await _customApproveAction()
                : await _requestService.ApproveIncomingRequestAsync(RequestId);
            if (result.IsFailure)
            {
                _toastAction(result.Error!.DisplayMessage, true);
            }
            else
            {
                _toastAction($"Approved incoming session from {RequesterDeviceId}.", false);
            }
        }
        finally
        {
            IsProcessing = false;
        }
    }

    [RelayCommand]
    private async Task RejectAsync()
    {
        if (IsProcessing)
        {
            return;
        }

        IsProcessing = true;
        try
        {
            OperationResult result = _customRejectAction is not null
                ? await _customRejectAction("Declined by host.")
                : await _requestService.RejectIncomingRequestAsync(RequestId, "Declined by host.");
            if (result.IsFailure)
            {
                _toastAction(result.Error!.DisplayMessage, true);
            }
            else
            {
                _toastAction($"Rejected incoming request from {RequesterDeviceId}.", false);
            }
        }
        finally
        {
            IsProcessing = false;
        }
    }
}
