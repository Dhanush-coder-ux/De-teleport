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
    public async Task MainWindowViewModel_ImmersiveSessionHidesDashboardChrome_AndRestoresOnReturnAndDisconnect()
    {
        var (sp, tempDir) = BuildUiTestContainer();
        try
        {
            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            Assert.True(mainVm.ShowDashboardChrome);
            Assert.False(mainVm.IsImmersiveSessionActive);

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

            // Verify WAN defaults & UI 720p/1080p-only resolution constraint
            var defaults = AppSettings.CreateDefaults();
            Assert.Equal(PreferredResolution.Hd720p, defaults.PreferredResolution);
            Assert.Equal(PreferredFrameRate.Fps30, defaults.PreferredFrameRate);
            Assert.Equal(VideoQualityPreset.Balanced, defaults.VideoQualityPreset);

            Assert.Equal([PreferredResolution.Hd720p, PreferredResolution.Fhd1080p], mainVm.SettingsViewModel.ResolutionOptions);
            Assert.Equal([PreferredResolution.Hd720p, PreferredResolution.Fhd1080p], mainVm.SessionViewerViewModel.ResolutionOptions);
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
}
