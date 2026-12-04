using Microsoft.Extensions.Logging.Abstractions;
using RemoteX.Application.Services;
using RemoteX.Domain.ValueObjects;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class DeviceIdentityServiceTests
{
    [Fact]
    public async Task GetOrCreateIdentityAsync_GeneratesValidId_AndReusesAcrossRestarts()
    {
        var store = new InMemoryDeviceIdentityStore();
        var clock = new ControllableTimeProvider();

        var firstService = new DeviceIdentityService(store, clock, NullLogger<DeviceIdentityService>.Instance);
        var firstResult = await firstService.GetOrCreateIdentityAsync();

        Assert.True(firstResult.IsSuccess);
        Assert.NotNull(firstResult.Value);
        Assert.True(DeviceId.IsValid(firstResult.Value.DeviceId.Value));
        Assert.Equal(1, store.SaveCount);

        // Simulate app restart with a fresh service instance sharing the same persistence store
        var secondService = new DeviceIdentityService(store, clock, NullLogger<DeviceIdentityService>.Instance);
        var secondResult = await secondService.GetOrCreateIdentityAsync();

        Assert.True(secondResult.IsSuccess);
        Assert.Equal(firstResult.Value.DeviceId, secondResult.Value!.DeviceId);
        Assert.Equal(1, store.SaveCount);
    }

    [Theory]
    [InlineData("482910374", true, "482-910-374")]
    [InlineData("482-910-374", true, "482-910-374")]
    [InlineData("482 910 374", true, "482-910-374")]
    [InlineData("000-000-000", false, null)]
    [InlineData("111-111-111", false, null)]
    [InlineData("12345678", false, null)]
    [InlineData("1234567890", false, null)]
    [InlineData("482-91A-374", false, null)]
    [InlineData("", false, null)]
    public void ValidateDeviceIdFormat_ValidatesAndNormalizes(string input, bool expectedValid, string? expectedFormatted)
    {
        var service = new DeviceIdentityService(
            new InMemoryDeviceIdentityStore(),
            new ControllableTimeProvider(),
            NullLogger<DeviceIdentityService>.Instance);

        bool actual = service.ValidateDeviceIdFormat(input, out DeviceId normalized);

        Assert.Equal(expectedValid, actual);
        if (expectedValid)
        {
            Assert.Equal(expectedFormatted, normalized.Value);
        }
    }

    [Fact]
    public async Task UpdateDeviceAliasAsync_ChangesAliasWithoutChangingDeviceId()
    {
        var store = new InMemoryDeviceIdentityStore();
        var service = new DeviceIdentityService(store, new ControllableTimeProvider(), NullLogger<DeviceIdentityService>.Instance);

        var initial = await service.GetOrCreateIdentityAsync();
        var updated = await service.UpdateDeviceAliasAsync("Engineering Desktop");

        Assert.True(updated.IsSuccess);
        Assert.Equal(initial.Value!.DeviceId, updated.Value!.DeviceId);
        Assert.Equal("Engineering Desktop", updated.Value.DeviceAlias);
    }
}
