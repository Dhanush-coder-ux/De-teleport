using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteX.Contracts.Services;
using RemoteX.Domain.Entities;

namespace RemoteX.Desktop.ViewModels;

public sealed partial class RecentSessionsViewModel : ViewModelBase
{
    private readonly IRecentSessionService _recentSessionService;
    private readonly Action<NavigationSection, string?> _navigateAction;
    private readonly Action<string, bool> _toastAction;

    [ObservableProperty]
    private bool _isEmpty = true;

    public ObservableCollection<RecentSessionRecord> Sessions { get; } = [];

    public RecentSessionsViewModel(
        IRecentSessionService recentSessionService,
        Action<NavigationSection, string?> navigateAction,
        Action<string, bool> toastAction)
    {
        _recentSessionService = recentSessionService;
        _navigateAction = navigateAction;
        _toastAction = toastAction;

        _recentSessionService.HistoryChanged += (_, _) =>
        {
            if (Dispatcher.UIThread.CheckAccess())
                _ = LoadAsync();
            else
                Dispatcher.UIThread.Post(() => _ = LoadAsync());
        };
    }

    public async Task LoadAsync()
    {
        var items = await _recentSessionService.GetRecentAsync();
        Sessions.Clear();
        foreach (var item in items)
        {
            Sessions.Add(item);
        }

        IsEmpty = Sessions.Count == 0;
    }

    [RelayCommand]
    private async Task RefreshAsync() => await LoadAsync();

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        var result = await _recentSessionService.ClearAsync();
        _toastAction(result.IsSuccess ? "Session history cleared." : result.Error!.DisplayMessage, result.IsFailure);
    }

    [RelayCommand]
    private void Reconnect(RecentSessionRecord? record)
    {
        if (record is null)
        {
            return;
        }

        _navigateAction(NavigationSection.Connect, record.RemoteDeviceId.Value);
    }
}
