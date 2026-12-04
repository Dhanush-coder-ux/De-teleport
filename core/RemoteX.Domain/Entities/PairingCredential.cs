using RemoteX.Domain.ValueObjects;

namespace RemoteX.Domain.Entities;

/// <summary>
/// Represents a single-use, time-limited pairing credential issued by the host.
/// </summary>
public sealed class PairingCredential
{
    public PairingCredential(
        Guid credentialId,
        PairingCode code,
        DateTimeOffset issuedAtUtc,
        DateTimeOffset expiresAtUtc)
    {
        CredentialId = credentialId;
        Code = code;
        IssuedAtUtc = issuedAtUtc;
        ExpiresAtUtc = expiresAtUtc;
    }

    public Guid CredentialId { get; }
    public PairingCode Code { get; }
    public DateTimeOffset IssuedAtUtc { get; }
    public DateTimeOffset ExpiresAtUtc { get; }
    public bool IsConsumed { get; private set; }
    public DateTimeOffset? ConsumedAtUtc { get; private set; }

    public bool IsExpired(DateTimeOffset utcNow) => utcNow >= ExpiresAtUtc;

    public bool IsActive(DateTimeOffset utcNow) => !IsConsumed && !IsExpired(utcNow);

    public TimeSpan GetRemainingLifetime(DateTimeOffset utcNow)
    {
        TimeSpan remaining = ExpiresAtUtc - utcNow;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    public bool TryConsume(DateTimeOffset utcNow)
    {
        if (!IsActive(utcNow))
        {
            return false;
        }

        IsConsumed = true;
        ConsumedAtUtc = utcNow;
        return true;
    }

    public void Revoke(DateTimeOffset utcNow)
    {
        if (!IsConsumed)
        {
            IsConsumed = true;
            ConsumedAtUtc = utcNow;
        }
    }
}
