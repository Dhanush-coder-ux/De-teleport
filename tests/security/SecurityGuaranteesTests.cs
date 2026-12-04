using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteX.Application.Development;
using RemoteX.Application.Services;
using RemoteX.Contracts.Engines;
using RemoteX.Contracts.Storage;
using RemoteX.Core.Security;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using RemoteX.Domain.ValueObjects;
using RemoteX.Input.Protocol;
using RemoteX.Input.Windows;
using Xunit;

namespace RemoteX.SecurityTests;

public sealed class SecurityGuaranteesTests
{
    private sealed class SpyLogger<T> : ILogger<T>
    {
        public List<string> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add(formatter(state, exception));
    }

    private sealed class StubSettingsStore : ISettingsStore
    {
        private AppSettings? _settings = AppSettings.CreateDefaults();
        public Task<AppSettings?> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(_settings);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            _settings = settings;
            return Task.CompletedTask;
        }
    }

    private sealed class StubIdentityStore : IDeviceIdentityStore
    {
        private DeviceIdentity? _id;
        public Task<DeviceIdentity?> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(_id);
        public Task SaveAsync(DeviceIdentity identity, CancellationToken cancellationToken = default)
        {
            _id = identity;
            return Task.CompletedTask;
        }
    }

    private sealed class StubHistoryStore : IRecentSessionStore
    {
        public Task<IReadOnlyList<RecentSessionRecord>> LoadAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RecentSessionRecord>>([]);
        public Task SaveAsync(IReadOnlyList<RecentSessionRecord> records, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    [Fact]
    public void PairingCode_ToString_AlwaysRedactsSecret()
    {
        PairingCode code = PairingCode.GenerateRandom();
        string formatted = code.ExposeFormatted();
        string compact = code.ExposeCompact();

        Assert.Equal(SecretRedactor.RedactedPlaceholder, code.ToString());
        Assert.DoesNotContain(formatted, $"{code}", StringComparison.Ordinal);
        Assert.DoesNotContain(compact, $"{code}", StringComparison.Ordinal);
    }

    [Fact]
    public async Task PairingAndConnectionWorkflow_NeverLogsPairingSecret()
    {
        var pairingLogger = new SpyLogger<PairingCodeService>();
        var requestLogger = new SpyLogger<ConnectionRequestService>();

        var settings = new SettingsService(new StubSettingsStore(), NullLogger<SettingsService>.Instance);
        await settings.LoadAsync();

        var identity = new DeviceIdentityService(new StubIdentityStore(), TimeProvider.System, NullLogger<DeviceIdentityService>.Instance);
        await identity.GetOrCreateIdentityAsync();

        var pairing = new PairingCodeService(settings, TimeProvider.System, pairingLogger);
        var state = new ConnectionStateService(TimeProvider.System, NullLogger<ConnectionStateService>.Instance);
        state.TransitionTo(ConnectionState.Online, "Ready");

        var requests = new ConnectionRequestService(
            identity,
            pairing,
            state,
            settings,
            new RecentSessionService(new StubHistoryStore(), settings, NullLogger<RecentSessionService>.Instance),
            new MockConnectionService(NullLogger<MockConnectionService>.Instance) { SimulatedHandshakeDelay = TimeSpan.Zero },
            TimeProvider.System,
            requestLogger);

        var issued = pairing.GetOrIssueActiveCredential().Value!;
        string formattedSecret = issued.Code.ExposeFormatted();
        string compactSecret = issued.Code.ExposeCompact();

        var incoming = await requests.ReceiveIncomingRequestAsync("482-910-374", formattedSecret);
        Assert.True(incoming.IsSuccess);
        await requests.ApproveIncomingRequestAsync(incoming.Value!.RequestId);

        // Attempt reuse and mismatch
        pairing.VerifyAndConsume(formattedSecret);
        pairing.RotateCredential();

        IEnumerable<string> allLogs = pairingLogger.Entries.Concat(requestLogger.Entries);
        foreach (string entry in allLogs)
        {
            Assert.DoesNotContain(formattedSecret, entry, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(compactSecret, entry, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void AppSettings_Sanitize_EnforcesExplicitApprovalInMilestone1()
    {
        var unsafeAttempt = new AppSettings
        {
            RequireExplicitApproval = false,
            PairingCodeExpirationMinutes = 0,
            RequestExpirationSeconds = 1
        };

        var sanitized = unsafeAttempt.Sanitize();
        Assert.True(sanitized.RequireExplicitApproval);
        Assert.InRange(sanitized.PairingCodeExpirationMinutes, 1, 60);
        Assert.InRange(sanitized.RequestExpirationSeconds, 15, 120);
    }

    [Fact]
    public void DeviceId_GenerateRandom_IsNonDeterministicAcrossCalls()
    {
        var generated = Enumerable.Range(0, 20).Select(_ => DeviceId.GenerateRandom().Value).ToHashSet();
        Assert.True(generated.Count > 15);
    }

    [Fact]
    public async Task RemoteInput_IsDisabledByDefault_RequiresExplicitGrant_AndAuditsRevocation()
    {
        var auditLogger = new SpyLogger<WindowsInputInjector>();
        await using var injector = new WindowsInputInjector(auditLogger, new NoOpDispatcher());
        Guid approvedSession = Guid.NewGuid();
        Guid wrongSession = Guid.NewGuid();

        Assert.False(injector.IsSessionAuthorized(approvedSession));

        // 1. Input rejected while disabled by default
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            injector.InjectKeyAsync(approvedSession, new RemoteKeyEvent(0x41, true, false, false, false, false)).AsTask());

        // 2. Grant logs audit entry; different session ID still rejected
        injector.AuthorizeSession(approvedSession, "Host explicit allow");
        Assert.True(injector.IsSessionAuthorized(approvedSession));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            injector.InjectKeyAsync(wrongSession, new RemoteKeyEvent(0x41, true, false, false, false, false)).AsTask());

        // 3. Protocol validates session binding & prevents unauthorized replay
        byte[] forged = RemoteInputProtocol.EncodeKey(wrongSession, 1, new RemoteKeyEvent(0x41, true, false, false, false, false));
        Assert.True(RemoteInputProtocol.TryDecode(forged, out var decodedForged, out _));
        var validator = new RemoteInputSessionValidator(approvedSession);
        Assert.Equal(InputRejectionReason.WrongSession, validator.Validate(decodedForged!));

        // 4. Revocation logs audit entry and immediately blocks subsequent input
        injector.RevokeSession(approvedSession, "Host clicked Stop Remote Control");
        Assert.False(injector.IsSessionAuthorized(approvedSession));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            injector.InjectMouseButtonAsync(approvedSession, new RemoteMouseButtonEvent(RemoteMouseButton.Left, true, 0.5, 0.5)).AsTask());

        Assert.Contains(auditLogger.Entries, e => e.Contains("ENABLED", StringComparison.Ordinal));
        Assert.Contains(auditLogger.Entries, e => e.Contains("REVOKED", StringComparison.Ordinal));
    }

    private sealed class NoOpDispatcher : INativeInputDispatcher
    {
        public bool TryGetVirtualDesktop(out RemoteX.Input.Coordinates.VirtualDesktopBounds bounds)
        {
            bounds = new(0, 0, 1920, 1080);
            return true;
        }
        public int InjectMouseMove(RemoteX.Input.Coordinates.VirtualDesktopBounds d, RemoteX.Input.Coordinates.HostPixelPoint p) => 0;
        public int InjectMouseButton(RemoteMouseButton b, bool p, RemoteX.Input.Coordinates.VirtualDesktopBounds d, RemoteX.Input.Coordinates.HostPixelPoint t) => 0;
        public int InjectScroll(int dx, int dy) => 0;
        public int InjectKey(ushort vk, ushort sc, bool p, bool ext) => 0;
        public string GetLastErrorMessage() => string.Empty;
    }
}
