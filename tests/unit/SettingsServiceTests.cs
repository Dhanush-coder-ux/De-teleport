using Microsoft.Extensions.Logging.Abstractions;
using RemoteX.Application.Services;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class SettingsServiceTests
{
    [Theory]
    [InlineData("http://157.180.41.252:8090/", AppSettings.DefaultBackendBaseUrl)]
    [InlineData("https://private.example.com/", "https://private.example.com")]
    public void MigratesPreviousDefaultAndPreservesCustomServers(string saved, string expected)
    {
        Assert.Equal(expected, (new AppSettings { BackendBaseUrl = saved }).Sanitize().BackendBaseUrl);
    }

    [Fact]
    public async Task LoadAndUpdate_PersistsAndSanitizesSettings()
    {
        var store = new InMemorySettingsStore();
        var sut = new SettingsService(store, NullLogger<SettingsService>.Instance);

        var loaded = await sut.LoadAsync();
        Assert.True(loaded.IsSuccess);
        Assert.Equal(AppThemePreference.Light, loaded.Value!.Theme);
        Assert.True(loaded.Value.RequireExplicitApproval);
        Assert.False(loaded.Value.AllowClipboardSync);
        Assert.False(loaded.Value.AllowRemoteAudioSharing);
        Assert.Equal(256, loaded.Value.MaxClipboardTextKb);
        Assert.Equal(500, loaded.Value.MaxFileTransferSizeMb);

        var updated = await sut.UpdateAsync(s => s with
        {
            Theme = AppThemePreference.Dark,
            PreferredResolution = PreferredResolution.Uhd4K,
            PairingCodeExpirationMinutes = 999,
            MaxClipboardTextKb = 999999,
            MaxFileTransferSizeMb = 999999,
            AllowClipboardSync = true,
            RequireExplicitApproval = false // Must be overridden to true in M1
        });

        Assert.True(updated.IsSuccess);
        Assert.Equal(AppThemePreference.Dark, updated.Value!.Theme);
        Assert.Equal(PreferredResolution.Uhd4K, updated.Value.PreferredResolution);
        Assert.Equal(60, updated.Value.PairingCodeExpirationMinutes);
        Assert.Equal(2048, updated.Value.MaxClipboardTextKb);
        Assert.Equal(4096, updated.Value.MaxFileTransferSizeMb);
        Assert.True(updated.Value.AllowClipboardSync);
        Assert.True(updated.Value.RequireExplicitApproval);

        // Reload in fresh instance
        var sutReloaded = new SettingsService(store, NullLogger<SettingsService>.Instance);
        var reloaded = await sutReloaded.LoadAsync();
        Assert.Equal(AppThemePreference.Dark, reloaded.Value!.Theme);
        Assert.Equal(PreferredResolution.Uhd4K, reloaded.Value.PreferredResolution);
        Assert.Equal(2048, reloaded.Value.MaxClipboardTextKb);
        Assert.True(reloaded.Value.AllowClipboardSync);
    }
}
