using System.Globalization;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RemoteX.Application;
using RemoteX.Backend;
using RemoteX.Capture;
using RemoteX.Codec;
using RemoteX.Contracts.Services;
using RemoteX.Core.Results;
using RemoteX.Desktop.Converters;
using RemoteX.Desktop.Services;
using RemoteX.Desktop.ViewModels;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using RemoteX.Domain.ValueObjects;
using RemoteX.Infrastructure;
using RemoteX.Input;
using RemoteX.Transfer;
using RemoteX.WebRTC;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class UiRedesignViewModelTests
{
    private sealed class FakeClipboardService : IClipboardService
    {
        public Task<OperationResult> CopyTextAsync(string text, string label, CancellationToken cancellationToken = default)
            => Task.FromResult(OperationResult.Success());
    }

    private sealed class FakeFileDialogService : IFileDialogService
    {
        public Task<string?> PickOpenFileAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> PickSaveFileAsync(string title, string suggestedFileName, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string title, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
    }

    private sealed class FakeThemeService : IThemeService
    {
        public AppThemePreference AppliedTheme { get; private set; } = AppThemePreference.Light;
        public void ApplyTheme(AppThemePreference preference) => AppliedTheme = preference;
    }

    private sealed class FakeWindowStateService : IWindowStateService
    {
        public bool IsFullScreen { get; private set; }
        public void SetFullScreen(bool fullScreen) => IsFullScreen = fullScreen;
        public void MinimizeToTrayOrTaskbar() { }
    }

    private static (ServiceProvider Provider, string TempDir) BuildUiTestContainer()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"detele-ui-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services
            .AddRemoteXInfrastructure(opt => opt.DataDirectory = tempDir)
            .AddRemoteXApplication(useMockConnectionTransport: true)
            .AddRemoteXCaptureModule()
            .AddRemoteXInputModule()
            .AddRemoteXCodecModule()
            .AddRemoteXTransferModule()
            .AddRemoteXWebRtcModule()
            .AddRemoteXBackendModule();

        services.AddSingleton<IClipboardService, FakeClipboardService>();
        services.AddSingleton<IFileDialogService, FakeFileDialogService>();
        services.AddSingleton<IThemeService, FakeThemeService>();
        services.AddSingleton<IWindowStateService, FakeWindowStateService>();
        services.AddSingleton<MainWindowViewModel>();

        return (services.BuildServiceProvider(), tempDir);
    }

    [Fact]
    public async Task HomeDisplaysRegisteredDeviceIdWhenOnlineSignalingFails()
    {
        var (sp, tempDir) = BuildUiTestContainer();
        try
        {
            var main = sp.GetRequiredService<MainWindowViewModel>();
            sp.GetRequiredService<IConnectionStateService>().TransitionTo(ConnectionState.Online, "Test");
            var home = main.HomeViewModel;
            home.UpdateOnlineDevice(true, "111-222-333", BackendConnectionState.Faulted, "WebSocket unreachable", false);

            Assert.Equal("111-222-333", home.DeviceIdText);
            Assert.True(home.CopyDeviceIdCommand.CanExecute(null));
            Assert.True(home.CanRetryOnlineConnection);
            Assert.Equal(ConnectionState.Offline, home.DisplayConnectionState);
            Assert.Equal("WebSocket unreachable", home.OnlineDeviceStatus);

            home.UpdateOnlineDevice(true, "111-222-333", BackendConnectionState.Connected, "Old error", false);
            Assert.Equal(ConnectionState.Online, home.DisplayConnectionState);
            Assert.Null(home.OnlineDeviceStatus);
        }
        finally
        {
            await sp.DisposeAsync();
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort cleanup */ }
        }
    }

    [Fact]
    public async Task MainWindowViewModel_ImmersiveSessionHidesDashboardChrome_AndRestoresOnReturnAndDisconnect()
    {
        var (sp, tempDir) = BuildUiTestContainer();
        try
        {
            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            Assert.True(mainVm.ShowDashboardChrome);
            Assert.False(mainVm.IsImmersiveSessionActive);
            Assert.Null(mainVm.DashboardPage);
            mainVm.ShowSignIn = false;
            Assert.Same(mainVm.HomeViewModel, mainVm.DashboardPage);

            var hostId = DeviceId.Parse("111-222-333");
            var peerId = DeviceId.Parse("444-555-666");
            var now = DateTimeOffset.UtcNow;
            var session = new ConnectionSession(
                Guid.NewGuid(),
                Guid.NewGuid(),
                hostId,
                peerId,
                ConnectionDirection.Outgoing,
                new ConnectionApproval(Guid.NewGuid(), hostId, now),
                now,
                now.AddHours(1),
                new RemoteDeviceInfo(peerId, "Remote Workstation", "Windows", "0.7.0"),
                isMockSession: true);

            mainVm.SessionViewerViewModel.AttachSession(session);
            mainVm.HasActiveSession = true;
            mainVm.NavigateTo(NavigationSection.SessionViewer, null);

            Assert.True(mainVm.IsImmersiveSessionActive);
            Assert.False(mainVm.ShowDashboardChrome);

            mainVm.SessionViewerViewModel.ReturnToDashboardCommand.Execute(null);
            Assert.Equal(NavigationSection.Home, mainVm.SelectedSection);
            Assert.True(mainVm.ShowDashboardChrome);
            Assert.False(mainVm.IsImmersiveSessionActive);

            mainVm.OpenActiveSessionViewerCommand.Execute(null);
            Assert.True(mainVm.IsImmersiveSessionActive);

            await mainVm.SessionViewerViewModel.DisconnectCommand.ExecuteAsync(null);
            Assert.False(mainVm.HasActiveSession);
            Assert.False(mainVm.IsImmersiveSessionActive);
            Assert.True(mainVm.ShowDashboardChrome);
            Assert.Equal(NavigationSection.Home, mainVm.SelectedSection);

            await mainVm.DisposeAsync();
        }
        finally
        {
            await sp.DisposeAsync();
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort cleanup */ }
        }
    }

    [Fact]
    public async Task SessionViewerViewModel_PopoversMutuallyExclude_ViewModesSwitch_AndDetachResets()
    {
        var (sp, tempDir) = BuildUiTestContainer();
        try
        {
            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            SessionViewerViewModel vm = mainVm.SessionViewerViewModel;

            Assert.False(vm.IsControlsPopoverOpen);
            Assert.False(vm.IsMorePopoverOpen);
            Assert.Equal(Stretch.Uniform, vm.VideoStretch);
            Assert.Equal(ScrollBarVisibility.Disabled, vm.VideoScrollVisibility);

            vm.ToggleControlsPopoverCommand.Execute(null);
            Assert.True(vm.IsControlsPopoverOpen);
            Assert.False(vm.IsMorePopoverOpen);
            Assert.True(vm.HasAnyPopoverOpen);

            vm.ToggleMorePopoverCommand.Execute(null);
            Assert.False(vm.IsControlsPopoverOpen);
            Assert.True(vm.IsMorePopoverOpen);
            Assert.True(vm.HasAnyPopoverOpen);

            vm.ClosePopoversCommand.Execute(null);
            Assert.False(vm.IsControlsPopoverOpen);
            Assert.False(vm.IsMorePopoverOpen);
            Assert.False(vm.HasAnyPopoverOpen);

            vm.SetActualSizeViewCommand.Execute(null);
            Assert.Equal(Stretch.None, vm.VideoStretch);
            Assert.Equal(ScrollBarVisibility.Auto, vm.VideoScrollVisibility);

            vm.SetFitToWindowCommand.Execute(null);
            Assert.Equal(Stretch.Uniform, vm.VideoStretch);
            Assert.Equal(ScrollBarVisibility.Disabled, vm.VideoScrollVisibility);

            vm.DetachSession();
            Assert.False(vm.IsActualSizeView);
            Assert.True(vm.IsToolbarVisible);
            Assert.True(vm.IsViewerMouseInputEnabled);
            Assert.True(vm.IsViewerKeyboardInputEnabled);

            await mainVm.DisposeAsync();
        }
        finally
        {
            await sp.DisposeAsync();
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort cleanup */ }
        }
    }

    [Fact]
    public async Task MyDevicesViewModel_EditLoadsFormFields_AndIntIsZeroConverterWorks()
    {
        Assert.Equal(true, IntIsZeroConverter.Instance.Convert(0, typeof(bool), null, CultureInfo.InvariantCulture));
        Assert.Equal(false, IntIsZeroConverter.Instance.Convert(2, typeof(bool), null, CultureInfo.InvariantCulture));

        var (sp, tempDir) = BuildUiTestContainer();
        try
        {
            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            var rec = new KnownDeviceRecord(
                DeviceId.Parse("482-910-374"),
                "Lab PC",
                "Testing machine",
                DateTimeOffset.UtcNow);

            mainVm.MyDevicesViewModel.EditDeviceCommand.Execute(rec);
            Assert.Equal("482-910-374", mainVm.MyDevicesViewModel.NewDeviceId);
            Assert.Equal("Lab PC", mainVm.MyDevicesViewModel.NewDeviceLabel);
            Assert.Equal("Testing machine", mainVm.MyDevicesViewModel.NewDeviceNotes);

            // Verify WAN defaults & 4K60 options
            var defaults = AppSettings.CreateDefaults();
            Assert.Equal(PreferredResolution.Uhd4K, defaults.PreferredResolution);
            Assert.Equal(PreferredFrameRate.Fps60, defaults.PreferredFrameRate);
            Assert.Equal(VideoQualityPreset.HighQuality, defaults.VideoQualityPreset);

            PreferredResolution[] expectedResolutions =
            [
                PreferredResolution.Hd720p,
                PreferredResolution.Fhd1080p,
                PreferredResolution.Qhd1440p,
                PreferredResolution.Uhd4K
            ];
            Assert.Equal(expectedResolutions, mainVm.SettingsViewModel.ResolutionOptions);
            Assert.Equal(expectedResolutions, mainVm.SessionViewerViewModel.ResolutionOptions);
            Assert.Equal([PreferredFrameRate.Fps30, PreferredFrameRate.Fps60], mainVm.SettingsViewModel.FrameRateOptions);
            Assert.Equal("Performance", EnumDisplayConverter.Instance.Convert(VideoQualityPreset.LowBandwidth, typeof(string), null, CultureInfo.InvariantCulture));
            Assert.Equal("Balanced", EnumDisplayConverter.Instance.Convert(VideoQualityPreset.Balanced, typeof(string), null, CultureInfo.InvariantCulture));
            Assert.Equal("Quality", EnumDisplayConverter.Instance.Convert(VideoQualityPreset.HighQuality, typeof(string), null, CultureInfo.InvariantCulture));

            await mainVm.DisposeAsync();
        }
        finally
        {
            await sp.DisposeAsync();
            try { Directory.Delete(tempDir, recursive: true); } catch { /* best effort cleanup */ }
        }
    }

    [Fact]
    public void PersistentCode_And_PermanentPasswordHasher_WorkAndVerify()
    {
        Assert.True(RemoteX.Core.Security.PermanentPasswordHasher.TryHashPassword("MySecret#2026", out string? hash, out string? error));
        Assert.Null(error);
        Assert.False(string.IsNullOrWhiteSpace(hash));
        Assert.True(RemoteX.Core.Security.PermanentPasswordHasher.Verify("MySecret#2026", hash));
        Assert.False(RemoteX.Core.Security.PermanentPasswordHasher.Verify("WrongPass", hash));

        var pairing = new RemoteX.Application.Services.PairingCodeService(
            new PersistentCodeTestSettingsService(),
            TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RemoteX.Application.Services.PairingCodeService>.Instance);
        var persistent = pairing.GetOrIssuePersistentCredential();
        Assert.True(persistent.IsSuccess);
        Assert.Equal(DateTimeOffset.MaxValue, persistent.Value!.ExpiresAtUtc);
        string code = persistent.Value!.Code.ExposeFormatted();
        Assert.True(pairing.VerifyPersistentCode(code).IsSuccess);
        // Persistent code stays valid across multiple connections until rotated or closed
        Assert.True(pairing.VerifyPersistentCode(code).IsSuccess);
    }

    private sealed class PersistentCodeTestSettingsService : ISettingsService
    {
        public AppSettings CurrentSettings { get; } = AppSettings.CreateDefaults();
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task<RemoteX.Core.Results.OperationResult<AppSettings>> LoadAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(RemoteX.Core.Results.OperationResult<AppSettings>.Success(CurrentSettings));
        public Task<RemoteX.Core.Results.OperationResult<AppSettings>> UpdateAsync(Func<AppSettings, AppSettings> updater, CancellationToken cancellationToken = default)
            => Task.FromResult(RemoteX.Core.Results.OperationResult<AppSettings>.Success(updater(CurrentSettings)));
        public Task<RemoteX.Core.Results.OperationResult<AppSettings>> ResetToDefaultsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(RemoteX.Core.Results.OperationResult<AppSettings>.Success(AppSettings.CreateDefaults()));
    }
}
