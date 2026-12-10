using Avalonia.Controls;
using Avalonia.Threading;
using RemoteX.Desktop.ViewModels;

namespace RemoteX.Desktop.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel? _model;
    private Window? _fileApproval;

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
            _model.SessionViewerViewModel.FileApprovalPromptChanged -= OnFileApprovalPromptChanged;
        _model = DataContext as MainWindowViewModel;
        if (_model is not null)
            _model.SessionViewerViewModel.FileApprovalPromptChanged += OnFileApprovalPromptChanged;
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_model is not null)
            _model.SessionViewerViewModel.FileApprovalPromptChanged -= OnFileApprovalPromptChanged;
        OnFileApprovalPromptChanged(this, null);
        base.OnClosed(e);
    }

    private void OnFileApprovalPromptChanged(object? sender, RemoteControlRequestViewModel? prompt)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnFileApprovalPromptChanged(sender, prompt));
            return;
        }

        Window? prior = _fileApproval;
        _fileApproval = null;
        prior?.Close();
        if (prompt is null)
        {
            return;
        }

        var window = new Window
        {
            Title = "DTele incoming file",
            Width = 510,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            Topmost = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new RemoteControlRequestOverlay { DataContext = prompt, Margin = new Avalonia.Thickness(0, 16) }
        };
        window.Closing += (_, _) =>
        {
            if (_fileApproval == window)
            {
                _fileApproval = null;
                _ = prompt.DenyCommand.ExecuteAsync(null);
            }
        };
        _fileApproval = window;
        window.Show();
        window.Activate();
    }
}
