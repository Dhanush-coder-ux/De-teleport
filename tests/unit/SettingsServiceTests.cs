using Microsoft.Extensions.Logging.Abstractions;
using RemoteX.Application.Services;
using RemoteX.Domain.Enums;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class SettingsServiceTests
{
    [Fact]
    public async Task LoadAndUpdate_PersistsAndSanitizesSettings()
    {
        var store = new InMemorySettingsStore();
        var sut = new SettingsService(store, NullLogger<SettingsService>.Instance);

        var loaded = await sut.LoadAsync();
        Assert.True(loaded.IsSuccess);
        Assert.Equal(AppThemePreference.Light, loaded.Value!.Theme);
        Assert.True(loaded.Value.RequireExplicitApproval);

        var updated = await sut.UpdateAsync(s => s with
        {
            Theme = AppThemePreference.Dark,
            PreferredResolution = PreferredResolution.Uhd4K,
            PairingCodeExpirationMinutes = 999,
            RequireExplicitApproval = false // Must be overridden to true in M1
        });

        Assert.True(updated.IsSuccess);
        Assert.Equal(AppThemePreference.Dark, updated.Value!.Theme);
        Assert.Equal(PreferredResolution.Uhd4K, updated.Value.PreferredResolution);
        Assert.Equal(60, updated.Value.PairingCodeExpirationMinutes);
        Assert.True(updated.Value.RequireExplicitApproval);

        // Reload in fresh instance
        var sutReloaded = new SettingsService(store, NullLogger<SettingsService>.Instance);
        var reloaded = await sutReloaded.LoadAsync();
        Assert.Equal(AppThemePreference.Dark, reloaded.Value!.Theme);
        Assert.Equal(PreferredResolution.Uhd4K, reloaded.Value.PreferredResolution);
    }
}
