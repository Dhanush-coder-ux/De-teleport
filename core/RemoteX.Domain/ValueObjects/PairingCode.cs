using RemoteX.Core.Security;

namespace RemoteX.Domain.ValueObjects;

/// <summary>
/// Represents a normalized temporary pairing access code formatted as <c>XXXX-XXXX</c>.
/// <see cref="ToString"/> intentionally returns <see cref="SecretRedactor.RedactedPlaceholder"/>
/// so accidental logging or string interpolation never leaks the credential.
/// </summary>
public readonly record struct PairingCode
{
    public const int RawLength = 8;
    private const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";

    private readonly string _normalizedRaw;

    private PairingCode(string normalizedRaw)
    {
        _normalizedRaw = normalizedRaw;
    }

    public static PairingCode GenerateRandom()
    {
        string raw = CryptoUtilities.GenerateRandomFromAlphabet(RawLength, Alphabet);
        return new PairingCode(raw);
    }

    /// <summary>
    /// Attempts to normalize and validate a user-entered pairing code.
    /// Accepts spaces or hyphens and normalizes to uppercase.
    /// </summary>
    public static bool TryParse(string? input, out PairingCode code)
    {
        code = default;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        Span<char> chars = stackalloc char[RawLength];
        int count = 0;

        foreach (char ch in input.Trim())
        {
            if (ch is '-' or ' ')
            {
                continue;
            }

            char upper = char.ToUpperInvariant(ch);
            if (!Alphabet.Contains(upper, StringComparison.Ordinal))
            {
                return false;
            }

            if (count >= RawLength)
            {
                return false;
            }

            chars[count++] = upper;
        }

        if (count != RawLength)
        {
            return false;
        }

        code = new PairingCode(new string(chars));
        return true;
    }

    /// <summary>
    /// Explicitly exposes the formatted secret (<c>XXXX-XXXX</c>) for UI display, clipboard copy, or constant-time verification.
    /// </summary>
    public string ExposeFormatted()
        => string.IsNullOrEmpty(_normalizedRaw)
            ? string.Empty
            : $"{_normalizedRaw[..4]}-{_normalizedRaw[4..8]}";

    /// <summary>
    /// Explicitly exposes the normalized compact secret for constant-time comparison.
    /// </summary>
    public string ExposeCompact() => _normalizedRaw ?? string.Empty;

    public bool ConstantTimeEquals(PairingCode other)
        => !string.IsNullOrEmpty(_normalizedRaw)
           && CryptoUtilities.FixedTimeEquals(_normalizedRaw, other._normalizedRaw);

    public override string ToString() => SecretRedactor.RedactedPlaceholder;
}
