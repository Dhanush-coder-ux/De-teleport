using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using RemoteX.Contracts.Engines;
using RemoteX.Desktop.Input;
using RemoteX.Desktop.ViewModels;

namespace RemoteX.Desktop.Views;

public partial class SessionViewerView : UserControl
{
    private TopLevel? _hookedTopLevel;
    private DispatcherTimer? _toolbarAutoHideTimer;
    private SessionViewerViewModel? _hookedVm;
    private bool _isPointerInsideToolbar;

    public SessionViewerView()
    {
        InitializeComponent();
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        DataContextChanged += OnDataContextChanged;
        AddHandler(KeyDownEvent, OnRootTunnelKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_hookedVm is not null)
        {
            _hookedVm.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _hookedVm = DataContext as SessionViewerViewModel;
        if (_hookedVm is not null)
        {
            _hookedVm.PropertyChanged += OnViewModelPropertyChanged;
            OnVideoScalingChanged(null, EventArgs.Empty);
            ApplyRemoteCursorPreference(_hookedVm);
            RestartAutoHideTimerIfNeeded();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not SessionViewerViewModel vm)
        {
            return;
        }

        if (e.PropertyName == nameof(SessionViewerViewModel.ShowRemoteCursor))
        {
            ApplyRemoteCursorPreference(vm);
        }
        else if (e.PropertyName is nameof(SessionViewerViewModel.HasCapturedFrame)
                 or nameof(SessionViewerViewModel.AutoHideToolbar)
                 or nameof(SessionViewerViewModel.HasAnyPopoverOpen)
                 or nameof(SessionViewerViewModel.IsToolbarVisible))
        {
            RestartAutoHideTimerIfNeeded();
        }
    }

    private void ApplyRemoteCursorPreference(SessionViewerViewModel vm)
    {
        RemoteInputSurface.Cursor = vm.ShowRemoteCursor
            ? Cursor.Default
            : new Cursor(StandardCursorType.None);
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _hookedTopLevel = TopLevel.GetTopLevel(this);
        if (_hookedTopLevel is not null)
        {
            _hookedTopLevel.ScalingChanged += OnVideoScalingChanged;
            OnVideoScalingChanged(null, EventArgs.Empty);
        }
        if (_hookedTopLevel is Window window)
        {
            window.Deactivated += OnHostWindowDeactivated;
        }

        _toolbarAutoHideTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _toolbarAutoHideTimer.Tick += OnAutoHideTimerTick;
        RestartAutoHideTimerIfNeeded();
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_hookedTopLevel is not null)
            _hookedTopLevel.ScalingChanged -= OnVideoScalingChanged;
        if (_hookedTopLevel is Window window)
        {
            window.Deactivated -= OnHostWindowDeactivated;
        }
        _hookedTopLevel = null;

        if (_toolbarAutoHideTimer is not null)
        {
            _toolbarAutoHideTimer.Stop();
            _toolbarAutoHideTimer.Tick -= OnAutoHideTimerTick;
        }

        if (DataContext is SessionViewerViewModel vm)
        {
            vm.ReleaseViewerHeldInputs();
            vm.ClosePopoversCommand.Execute(null);
        }
    }

    private void OnVideoScalingChanged(object? sender, EventArgs e)
    {
        if (_hookedTopLevel is { } topLevel && _hookedVm is { } vm)
            vm.SetVideoRenderScaling(topLevel.RenderScaling);
    }

    private void OnHostWindowDeactivated(object? sender, EventArgs e)
    {
        if (DataContext is SessionViewerViewModel vm)
        {
            vm.ReleaseViewerHeldInputs();
            vm.ClosePopoversCommand.Execute(null);
        }
    }

    private void OnRootTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is SessionViewerViewModel vm && vm.HasAnyPopoverOpen)
        {
            vm.ClosePopoversCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnPopoverBackdropPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is SessionViewerViewModel vm && vm.HasAnyPopoverOpen)
        {
            vm.ClosePopoversCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnTopHotspotPointerEntered(object? sender, PointerEventArgs e)
    {
        RevealToolbar();
    }

    private void OnTopHotspotPointerMoved(object? sender, PointerEventArgs e)
    {
        RevealToolbar();
    }

    private void OnToolbarPointerEntered(object? sender, PointerEventArgs e)
    {
        _isPointerInsideToolbar = true;
        _toolbarAutoHideTimer?.Stop();
        if (DataContext is SessionViewerViewModel vm)
        {
            vm.IsToolbarVisible = true;
        }
    }

    private void OnToolbarPointerExited(object? sender, PointerEventArgs e)
    {
        _isPointerInsideToolbar = false;
        RestartAutoHideTimerIfNeeded();
    }

    private void RevealToolbar()
    {
        if (DataContext is SessionViewerViewModel vm)
        {
            vm.IsToolbarVisible = true;
        }

        RestartAutoHideTimerIfNeeded();
    }

    private void RestartAutoHideTimerIfNeeded()
    {
        if (_toolbarAutoHideTimer is null || DataContext is not SessionViewerViewModel vm)
        {
            return;
        }

        _toolbarAutoHideTimer.Stop();
        if (vm.AutoHideToolbar &&
            vm.HasCapturedFrame &&
            !vm.HasAnyPopoverOpen &&
            !_isPointerInsideToolbar &&
            vm.IsToolbarVisible)
        {
            _toolbarAutoHideTimer.Start();
        }
    }

    private void OnAutoHideTimerTick(object? sender, EventArgs e)
    {
        _toolbarAutoHideTimer?.Stop();
        if (DataContext is SessionViewerViewModel vm &&
            vm.AutoHideToolbar &&
            vm.HasCapturedFrame &&
            !vm.HasAnyPopoverOpen &&
            !_isPointerInsideToolbar)
        {
            vm.IsToolbarVisible = false;
        }
    }

    private bool TryGetNormalizedPointer(PointerEventArgs e, out double normX, out double normY)
    {
        normX = 0;
        normY = 0;

        if (DataContext is not SessionViewerViewModel vm ||
            !vm.IsViewerSession ||
            !vm.IsControlEnabled ||
            !RemoteVideoImage.IsVisible)
        {
            return false;
        }

        Rect video = RemoteVideoImage.GetVideoRect();
        if (video.Width <= 0 || video.Height <= 0)
        {
            return false;
        }

        Point pos = e.GetPosition(RemoteVideoImage);
        normX = Math.Clamp((pos.X - video.X) / video.Width, 0, 1);
        normY = Math.Clamp((pos.Y - video.Y) / video.Height, 0, 1);
        return true;
    }

    private void OnRemoteSurfacePointerMoved(object? sender, PointerEventArgs e)
    {
        if (e.GetPosition(this).Y <= 22)
        {
            RevealToolbar();
        }

        if (DataContext is SessionViewerViewModel vm && TryGetNormalizedPointer(e, out double nx, out double ny))
        {
            vm.SendViewerPointerMove(nx, ny);
        }
    }

    private void OnRemoteSurfacePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not SessionViewerViewModel vm)
        {
            return;
        }

        if (vm.HasAnyPopoverOpen)
        {
            vm.ClosePopoversCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (!vm.IsViewerSession || !vm.IsControlEnabled)
        {
            return;
        }

        RemoteInputSurface.Focus();
        PointerPoint point = e.GetCurrentPoint(RemoteVideoImage);
        if (!AvaloniaKeyTranslator.TryMapPointerUpdateKind(point.Properties.PointerUpdateKind, out RemoteMouseButton button, out bool isPressed))
        {
            return;
        }

        if (TryGetNormalizedPointer(e, out double nx, out double ny))
        {
            vm.SendViewerPointerButton(button, isPressed, nx, ny);
            e.Handled = true;
        }
    }

    private void OnRemoteSurfacePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (DataContext is not SessionViewerViewModel vm || !vm.IsViewerSession || !vm.IsControlEnabled)
        {
            return;
        }

        PointerPoint point = e.GetCurrentPoint(RemoteVideoImage);
        if (!AvaloniaKeyTranslator.TryMapPointerUpdateKind(point.Properties.PointerUpdateKind, out RemoteMouseButton button, out bool isPressed))
        {
            return;
        }

        if (TryGetNormalizedPointer(e, out double nx, out double ny))
        {
            vm.SendViewerPointerButton(button, isPressed, nx, ny);
            e.Handled = true;
        }
    }

    private void OnRemoteSurfacePointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (DataContext is SessionViewerViewModel vm && TryGetNormalizedPointer(e, out double nx, out double ny))
        {
            // Avalonia positive Delta.Y = wheel up (+120 Win32 WHEEL_DELTA); Delta.X = horizontal wheel
            double deltaX = e.Delta.X * 120.0;
            double deltaY = e.Delta.Y * 120.0;
            vm.SendViewerScroll(deltaX, deltaY, nx, ny);
            e.Handled = true;
        }
    }

    private void OnRemoteSurfacePointerExited(object? sender, PointerEventArgs e)
    {
        // Keep focus unless lost, but do not inject out-of-surface movement
    }

    private void OnRemoteSurfaceKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not SessionViewerViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Escape && vm.HasAnyPopoverOpen)
        {
            vm.ClosePopoversCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.M &&
            e.KeyModifiers.HasFlag(KeyModifiers.Control) &&
            e.KeyModifiers.HasFlag(KeyModifiers.Alt) &&
            vm.HasMultipleMonitors)
        {
            vm.ReleaseViewerHeldInputs();
            vm.CycleMonitorCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (!vm.IsViewerSession || !vm.IsControlEnabled)
        {
            return;
        }

        if (AvaloniaKeyTranslator.TryTranslateKey(e.Key, e.KeyModifiers, isPressed: true, out RemoteKeyEvent? remoteKey) &&
            remoteKey is not null)
        {
            vm.SendViewerKey(remoteKey);
            e.Handled = true;
        }
    }

    private void OnRemoteSurfaceKeyUp(object? sender, KeyEventArgs e)
    {
        if (DataContext is not SessionViewerViewModel vm || !vm.IsViewerSession || !vm.IsControlEnabled)
        {
            return;
        }

        if (AvaloniaKeyTranslator.TryTranslateKey(e.Key, e.KeyModifiers, isPressed: false, out RemoteKeyEvent? remoteKey) &&
            remoteKey is not null)
        {
            vm.SendViewerKey(remoteKey);
            e.Handled = true;
        }
    }

    private void OnRemoteSurfaceLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SessionViewerViewModel vm)
        {
            vm.ReleaseViewerHeldInputs();
        }
    }
}
