using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using RemoteX.Desktop.ViewModels;

namespace RemoteX.Desktop.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel? _model;
    private Window? _fileApproval;
    private Window? _controlApproval;

    public MainWindow() => InitializeComponent();

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        if (Screens?.ScreenFromWindow(this) is { } screen && screen.WorkingArea.Width > 0 && screen.WorkingArea.Height > 0)
        {
            double scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
            double maxDipWidth = (screen.WorkingArea.Width / scale) * 0.94;
            double maxDipHeight = (screen.WorkingArea.Height / scale) * 0.94;

            if (MinWidth > maxDipWidth)
            {
                MinWidth = Math.Max(480, Math.Floor(maxDipWidth));
            }
            if (MinHeight > maxDipHeight)
            {
                MinHeight = Math.Max(360, Math.Floor(maxDipHeight));
            }
            if (Width > maxDipWidth)
            {
                Width = Math.Floor(maxDipWidth);
            }
            if (Height > maxDipHeight)
            {
                Height = Math.Floor(maxDipHeight);
            }
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model is not null)
        {
            _model.SessionViewerViewModel.FileApprovalPromptChanged -= OnFileApprovalPromptChanged;
            _model.SessionViewerViewModel.HostControlPromptChanged -= OnHostControlPromptChanged;
        }
        _model = DataContext as MainWindowViewModel;
        if (_model is not null)
        {
            _model.SessionViewerViewModel.FileApprovalPromptChanged += OnFileApprovalPromptChanged;
            _model.SessionViewerViewModel.HostControlPromptChanged += OnHostControlPromptChanged;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_model is not null)
        {
            _model.SessionViewerViewModel.FileApprovalPromptChanged -= OnFileApprovalPromptChanged;
            _model.SessionViewerViewModel.HostControlPromptChanged -= OnHostControlPromptChanged;
        }
        OnFileApprovalPromptChanged(this, null);
        OnHostControlPromptChanged(this, null);
        base.OnClosed(e);
    }

    private void OnFileApprovalPromptChanged(object? sender, RemoteControlRequestViewModel? prompt)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnFileApprovalPromptChanged(sender, prompt));
            return;
        }
        ShowFloatingPromptWindow(ref _fileApproval, "DTele incoming file", prompt);
    }

    private void OnHostControlPromptChanged(object? sender, RemoteControlRequestViewModel? prompt)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnHostControlPromptChanged(sender, prompt));
            return;
        }
        ShowFloatingPromptWindow(ref _controlApproval, prompt?.Title ?? "DTele permission request", prompt);
    }

    private static void ShowFloatingPromptWindow(ref Window? slot, string title, RemoteControlRequestViewModel? prompt)
    {
        Window? prior = slot;
        slot = null;
        prior?.Close();

        if (prompt is null)
        {
            return;
        }

        var window = new Window
        {
            Title = title,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowDecorations = Avalonia.Controls.WindowDecorations.None,
            Background = Brushes.Transparent,
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
            ShowInTaskbar = false,
            CanResize = false,
            Topmost = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new RemoteControlRequestOverlay { DataContext = prompt }
        };

        window.Tag = "active";
        window.Closing += (_, _) =>
        {
            if (ReferenceEquals(window.Tag, "active"))
            {
                window.Tag = null;
                _ = prompt.DenyCommand.ExecuteAsync(null);
            }
        };
        window.Closed += (_, _) => window.Tag = null;
        slot = window;
        window.Show();
        window.Activate();
    }
}
