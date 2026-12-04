using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Threading;
using RemoteX.Domain.Enums;

namespace RemoteX.Desktop.Services;

public interface IThemeService
{
    void ApplyTheme(AppThemePreference preference);
}

public sealed class AvaloniaThemeService : IThemeService
{
    public void ApplyTheme(AppThemePreference preference)
    {
        ThemeVariant target = preference == AppThemePreference.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
        if (global::Avalonia.Application.Current is not { } app)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            app.RequestedThemeVariant = target;
        }
        else
        {
            Dispatcher.UIThread.Post(() => app.RequestedThemeVariant = target);
        }
    }
}

public interface IWindowStateService
{
    bool IsFullScreen { get; }
    void SetFullScreen(bool fullScreen);
    void MinimizeToTrayOrTaskbar();
}

public sealed class AvaloniaWindowStateService : IWindowStateService
{
    public bool IsFullScreen
    {
        get
        {
            if (global::Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                desktop.MainWindow is { } window)
            {
                return window.WindowState == WindowState.FullScreen;
            }

            return false;
        }
    }

    public void SetFullScreen(bool fullScreen)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (global::Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                desktop.MainWindow is { } window)
            {
                window.WindowState = fullScreen ? WindowState.FullScreen : WindowState.Normal;
            }
        });
    }

    public void MinimizeToTrayOrTaskbar()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (global::Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                desktop.MainWindow is { } window)
            {
                window.WindowState = WindowState.Minimized;
            }
        });
    }
}
