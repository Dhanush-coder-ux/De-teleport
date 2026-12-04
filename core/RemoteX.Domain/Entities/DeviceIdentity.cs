using RemoteX.Domain.ValueObjects;

namespace RemoteX.Domain.Entities;

/// <summary>
/// Persisted local identity for this RemoteX installation.
/// </summary>
public sealed record DeviceIdentity(
    DeviceId DeviceId,
    string DeviceAlias,
    DateTimeOffset CreatedAtUtc,
    int SchemaVersion = 1);
