using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using RemoteX.Contracts.Engines;
using RemoteX.Desktop.Input;
using RemoteX.Desktop.ViewModels;
using RemoteX.Input.Coordinates;

namespace RemoteX.Desktop.Views;

public partial class SessionViewerView : UserControl
{
    private TopLevel? _hookedTopLevel;

    public SessionViewerView()
    {
        InitializeComponent();
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _hookedTopLevel = TopLevel.GetTopLevel(this);
        if (_hookedTopLevel is Window window)
        {
            window.Deactivated += OnHostWindowDeactivated;
        }
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_hookedTopLevel is Window window)
        {
            window.Deactivated -= OnHostWindowDeactivated;
        }
        _hookedTopLevel = null;

        if (DataContext is SessionViewerViewModel vm)
        {
            vm.ReleaseViewerHeldInputs();
        }
    }

    private void OnHostWindowDeactivated(object? sender, EventArgs e)
    {
        if (DataContext is SessionViewerViewModel vm)
        {
            vm.ReleaseViewerHeldInputs();
        }
    }

    private bool TryGetNormalizedPointer(PointerEventArgs e, out double normX, out double normY)
    {
        normX = 0;
        normY = 0;

        if (DataContext is not SessionViewerViewModel vm ||
            !vm.IsViewerSession ||
            !vm.IsControlEnabled ||
            vm.PreviewPixelWidth <= 0 ||
            vm.PreviewPixelHeight <= 0)
        {
            return false;
        }

        Point pos = e.GetPosition(RemoteVideoImage);
        return DisplayCoordinateMapper.TryMapViewerPointerToNormalized(
            pos.X,
            pos.Y,
            RemoteVideoImage.Bounds.Width,
            RemoteVideoImage.Bounds.Height,
            vm.PreviewPixelWidth,
            vm.PreviewPixelHeight,
            out normX,
            out normY,
            out _);
    }

    private void OnRemoteSurfacePointerMoved(object? sender, PointerEventArgs e)
    {
        if (DataContext is SessionViewerViewModel vm && TryGetNormalizedPointer(e, out double nx, out double ny))
        {
            vm.SendViewerPointerMove(nx, ny);
        }
    }

    private void OnRemoteSurfacePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not SessionViewerViewModel vm || !vm.IsViewerSession || !vm.IsControlEnabled)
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
        if (DataContext is not SessionViewerViewModel vm || !TryGetNormalizedPointer(e, out double nx, out double ny))
        {
            return;
        }

        // Avalonia positive Delta.Y = wheel up (+120 Win32 WHEEL_DELTA); Delta.X = horizontal wheel
        double deltaX = e.Delta.X * 120.0;
        double deltaY = e.Delta.Y * 120.0;
        vm.SendViewerScroll(deltaX, deltaY, nx, ny);
        e.Handled = true;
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

    private void OnRemoteSurfaceLostFocus(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is SessionViewerViewModel vm)
        {
            vm.ReleaseViewerHeldInputs();
        }
    }
}
