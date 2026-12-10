using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RemoteX.Application;
using RemoteX.Backend;
using RemoteX.Capture;
using RemoteX.Codec;
using RemoteX.Contracts.Services;
using RemoteX.Desktop.Services;
using RemoteX.Desktop.ViewModels;
using RemoteX.Desktop.Views;
using RemoteX.Infrastructure;
using RemoteX.Infrastructure.Storage;
using RemoteX.Input;
using RemoteX.Transfer;
using RemoteX.WebRTC;

namespace RemoteX.Desktop;

public sealed partial class App : global::Avalonia.Application
{
    private ServiceProvider? _serviceProvider;
    private ILogger<App>? _logger;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        ConfigureServices();
        RegisterGlobalExceptionHandlers();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && _serviceProvider is not null)
        {
            var mainViewModel = _serviceProvider.GetRequiredService<MainWindowViewModel>();
            var mainWindow = new MainWindow
            {
                DataContext = mainViewModel
            };

            desktop.MainWindow = mainWindow;
            desktop.ShutdownRequested += OnShutdownRequested;

            // Let the initial window layout run before doing any startup I/O.
            Dispatcher.UIThread.Post(() => _ = InitializeAsync(mainViewModel), DispatcherPriority.Background);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void ConfigureServices()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddConfiguration(configuration.GetSection("Logging"));
            builder.AddConsole();
            builder.AddDebug();
        });

        services
            .AddRemoteXInfrastructure(options =>
            {
                string? configuredDir = configuration["RemoteX:Storage:DataDirectory"];
                if (!string.IsNullOrWhiteSpace(configuredDir))
                {
                    options.DataDirectory = configuredDir;
                }
            })
            .AddRemoteXApplication(useMockConnectionTransport: true)
            .AddRemoteXCaptureModule()
            .AddRemoteXInputModule()
            .AddRemoteXCodecModule()
            .AddRemoteXTransferModule()
            .AddRemoteXWebRtcModule()
            .AddRemoteXBackendModule();

        services.AddSingleton<IClipboardService, AvaloniaClipboardService>();
        services.AddSingleton<IFileDialogService, AvaloniaFileDialogService>();
        services.AddSingleton<IThemeService, AvaloniaThemeService>();
        services.AddSingleton<IWindowStateService, AvaloniaWindowStateService>();
        services.AddSingleton<MainWindowViewModel>();

        _serviceProvider = services.BuildServiceProvider();
        _logger = _serviceProvider.GetRequiredService<ILogger<App>>();
    }

    private async Task InitializeAsync(MainWindowViewModel mainViewModel)
    {
        try
        {
            await mainViewModel.InitializeAsync();
            _logger?.LogInformation("De-Tele Desktop initialized successfully.");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Unhandled exception during startup initialization.");
            mainViewModel.ShowToast("De-Tele encountered a startup issue. Check diagnostic logs.", true);
        }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                _logger?.LogCritical(ex, "Unhandled AppDomain exception (IsTerminating={IsTerminating}).", args.IsTerminating);
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _logger?.LogError(args.Exception, "Unobserved background task exception.");
            args.SetObserved();
        };

        Dispatcher.UIThread.UnhandledException += (_, args) =>
        {
            _logger?.LogError(args.Exception, "Unhandled UI thread exception.");
            args.Handled = true;
            if (_serviceProvider?.GetService<MainWindowViewModel>() is { } vm)
            {
                vm.ShowToast("An unexpected interface error occurred. See logs for details.", true);
            }
        };
    }

    private async void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        if (_serviceProvider is null)
        {
            return;
        }

        _logger?.LogInformation("De-Tele Desktop shutting down gracefully.");

        try
        {
            if (_serviceProvider.GetService<IConnectionRequestService>() is { ActiveSession: not null } requestService)
            {
                await requestService.DisconnectActiveSessionAsync("Application closed by user.");
            }

            if (_serviceProvider.GetService<MainWindowViewModel>() is { } vm)
            {
                await vm.DisposeAsync();
            }

            await _serviceProvider.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error during graceful shutdown.");
        }
        finally
        {
            _serviceProvider = null;
        }
    }
}
