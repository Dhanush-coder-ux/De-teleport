using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Storage;
using RemoteX.Domain.Entities;

namespace RemoteX.UnitTests;

internal sealed class ControllableTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow;

    public ControllableTimeProvider(DateTimeOffset? initialUtc = null)
    {
        _utcNow = initialUtc ?? new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    }

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
}

internal sealed class InMemoryDeviceIdentityStore : IDeviceIdentityStore
{
    public DeviceIdentity? Stored { get; set; }
    public int SaveCount { get; private set; }

    public Task<DeviceIdentity?> LoadAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(Stored);

    public Task SaveAsync(DeviceIdentity identity, CancellationToken cancellationToken = default)
    {
        Stored = identity;
        SaveCount++;
        return Task.CompletedTask;
    }
}

internal sealed class InMemorySettingsStore : ISettingsStore
{
    public AppSettings? Stored { get; set; }

    public Task<AppSettings?> LoadAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(Stored);

    public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        Stored = settings;
        return Task.CompletedTask;
    }
}

internal sealed class InMemoryRecentSessionStore : IRecentSessionStore
{
    public List<RecentSessionRecord> Stored { get; set; } = [];

    public Task<IReadOnlyList<RecentSessionRecord>> LoadAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<RecentSessionRecord>>(Stored.ToList());

    public Task SaveAsync(IReadOnlyList<RecentSessionRecord> records, CancellationToken cancellationToken = default)
    {
        Stored = records.ToList();
        return Task.CompletedTask;
    }
}

internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<string> Messages { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        Messages.Add(formatter(state, exception));
    }
}
