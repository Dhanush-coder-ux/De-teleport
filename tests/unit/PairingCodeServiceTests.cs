using Microsoft.Extensions.Logging.Abstractions;
using RemoteX.Application.Services;
using RemoteX.Core.Errors;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class PairingCodeServiceTests
{
    private static async Task<(PairingCodeService Service, SettingsService Settings, ControllableTimeProvider Clock)> CreateSutAsync(int ttlMinutes = 5)
    {
        var clock = new ControllableTimeProvider();
        var settingsStore = new InMemorySettingsStore();
        var settings = new SettingsService(settingsStore, NullLogger<SettingsService>.Instance);
        await settings.LoadAsync();
        await settings.UpdateAsync(s => s with { PairingCodeExpirationMinutes = ttlMinutes });

        var logger = NullLogger<PairingCodeService>.Instance;
        var service = new PairingCodeService(settings, clock, logger);
        return (service, settings, clock);
    }

    [Fact]
    public async Task GetOrIssueActiveCredential_GeneratesUniqueFormattedCode()
    {
        var (service, _, _) = await CreateSutAsync();
        var first = service.GetOrIssueActiveCredential();
        Assert.True(first.IsSuccess);
        string code1 = first.Value!.Code.ExposeFormatted();
        Assert.Matches("^[23456789ABCDEFGHJKLMNPQRSTUVWXYZ]{4}-[23456789ABCDEFGHJKLMNPQRSTUVWXYZ]{4}$", code1);

        var rotated = service.RotateCredential();
        string code2 = rotated.Value!.Code.ExposeFormatted();
        Assert.NotEqual(code1, code2);
    }

    [Fact]
    public async Task VerifyAndConsume_EnforcesSingleUse()
    {
        var (service, _, _) = await CreateSutAsync();
        var issued = service.GetOrIssueActiveCredential().Value!;
        string secret = issued.Code.ExposeFormatted();

        var firstAttempt = service.VerifyAndConsume(secret);
        Assert.True(firstAttempt.IsSuccess);
        Assert.True(issued.IsConsumed);

        var secondAttempt = service.VerifyAndConsume(secret);
        Assert.True(secondAttempt.IsFailure);
        Assert.Equal(ErrorCode.PairingCodeAlreadyUsed, secondAttempt.Error!.Code);
    }

    [Fact]
    public async Task VerifyAndConsume_RejectsExpiredCode()
    {
        var (service, _, clock) = await CreateSutAsync(ttlMinutes: 5);
        var issued = service.GetOrIssueActiveCredential().Value!;
        string secret = issued.Code.ExposeFormatted();

        clock.Advance(TimeSpan.FromMinutes(5));

        var result = service.VerifyAndConsume(secret);
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorCode.PairingCodeExpired, result.Error!.Code);
    }

    [Fact]
    public async Task VerifyAndConsume_RejectsIncorrectCodeWithoutConsuming()
    {
        var (service, _, _) = await CreateSutAsync();
        var issued = service.GetOrIssueActiveCredential().Value!;
        string validSecret = issued.Code.ExposeFormatted();
        string wrongSecret = validSecret[0] == '2' ? "3" + validSecret[1..] : "2" + validSecret[1..];

        var wrongAttempt = service.VerifyAndConsume(wrongSecret);
        Assert.True(wrongAttempt.IsFailure);
        Assert.Equal(ErrorCode.InvalidPairingCode, wrongAttempt.Error!.Code);
        Assert.False(issued.IsConsumed);

        var validAttempt = service.VerifyAndConsume(validSecret);
        Assert.True(validAttempt.IsSuccess);
    }
}
