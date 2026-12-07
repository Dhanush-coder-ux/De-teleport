using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteX.Contracts.Services;
using RemoteX.Domain.Entities;
using RemoteX.Domain.ValueObjects;

namespace RemoteX.Desktop.ViewModels;

public sealed partial class MyDevicesViewModel : ViewModelBase
{
    private readonly IKnownDeviceService _knownDeviceService;
    private readonly IDeviceIdentityService _identityService;
    private readonly TimeProvider _timeProvider;
    private readonly Action<NavigationSection, string?> _navigateAction;
    private readonly Action<string, bool> _toastAction;

    [ObservableProperty]
    private string _newDeviceId = string.Empty;

    [ObservableProperty]
    private string _newDeviceLabel = string.Empty;

    [ObservableProperty]
    private string _newDeviceNotes = string.Empty;

    [ObservableProperty]
    private string? _validationError;

    [ObservableProperty]
    private bool _isEmpty = true;

    public ObservableCollection<KnownDeviceRecord> Devices { get; } = [];

    public MyDevicesViewModel(
        IKnownDeviceService knownDeviceService,
        IDeviceIdentityService identityService,
        TimeProvider timeProvider,
        Action<NavigationSection, string?> navigateAction,
        Action<string, bool> toastAction)
    {
        _knownDeviceService = knownDeviceService;
        _identityService = identityService;
        _timeProvider = timeProvider;
        _navigateAction = navigateAction;
        _toastAction = toastAction;

        _knownDeviceService.DevicesChanged += async (_, _) => await LoadAsync();
    }

    public async Task LoadAsync()
    {
        var items = await _knownDeviceService.GetAllAsync();
        Devices.Clear();
        foreach (var item in items)
        {
            Devices.Add(item);
        }

        IsEmpty = Devices.Count == 0;
    }

    [RelayCommand]
    private async Task AddDeviceAsync()
    {
        ValidationError = null;
        if (!_identityService.ValidateDeviceIdFormat(NewDeviceId, out DeviceId normalized))
        {
            ValidationError = "Enter a valid 9-digit Device ID (e.g. 482-910-374).";
            return;
        }

        if (_identityService.CurrentIdentity is { } local && local.DeviceId == normalized)
        {
            ValidationError = "Cannot bookmark your own local Device ID.";
            return;
        }

        string label = string.IsNullOrWhiteSpace(NewDeviceLabel) ? $"Device {normalized}" : NewDeviceLabel.Trim();
        var record = new KnownDeviceRecord(
            normalized,
            label,
            NewDeviceNotes.Trim(),
            _timeProvider.GetUtcNow());

        var result = await _knownDeviceService.SaveOrUpdateAsync(record);
        if (result.IsFailure)
        {
            ValidationError = result.Error!.DisplayMessage;
            return;
        }

        NewDeviceId = string.Empty;
        NewDeviceLabel = string.Empty;
        NewDeviceNotes = string.Empty;
        _toastAction($"Saved {label} ({normalized.Value}).", false);
    }

    [RelayCommand]
    private void EditDevice(KnownDeviceRecord? device)
    {
        if (device is null)
        {
            return;
        }

        ValidationError = null;
        NewDeviceId = device.DeviceId.Value;
        NewDeviceLabel = device.Label;
        NewDeviceNotes = device.Notes;
        _toastAction($"Loaded {device.Label} for editing — click Save Device to update.", false);
    }

    [RelayCommand]
    private async Task RemoveDeviceAsync(KnownDeviceRecord? device)
    {
        if (device is null)
        {
            return;
        }

        var result = await _knownDeviceService.RemoveAsync(device.DeviceId);
        _toastAction(result.IsSuccess ? $"Removed {device.Label}." : result.Error!.DisplayMessage, result.IsFailure);
    }

    [RelayCommand]
    private void ConnectToDevice(KnownDeviceRecord? device)
    {
        if (device is null)
        {
            return;
        }

        _navigateAction(NavigationSection.Connect, device.DeviceId.Value);
    }
}
