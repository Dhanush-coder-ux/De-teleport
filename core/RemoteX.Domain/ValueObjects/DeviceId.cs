using System.Security.Cryptography;

namespace RemoteX.Domain.ValueObjects;

/// <summary>
/// Represents a public, non-secret RemoteX device routing identifier formatted as <c>###-###-###</c>.
/// This identifier is randomly generated and never derived from hardware serials or OS machine IDs.
/// </summary>
public readonly record struct DeviceId
{
    public const int RawLength = 9;
    public const int FormattedLength = 11;

    public string Value { get; }

    private DeviceId(string formattedValue)
    {
        Value = formattedValue;
    }

    /// <summary>
    /// Generates a new cryptographically random 9-digit device ID (first digit 1-9 to avoid leading zero confusion).
    /// </summary>
    public static DeviceId GenerateRandom()
    {
        Span<char> digits = stackalloc char[RawLength];
        digits[0] = (char)('1' + RandomNumberGenerator.GetInt32(9));
        for (int i = 1; i < RawLength; i++)
        {
            digits[i] = (char)('0' + RandomNumberGenerator.GetInt32(10));
        }

        return new DeviceId($"{digits[..3]}-{digits[3..6]}-{digits[6..9]}");
    }

    /// <summary>
    /// Validates and normalizes an input string (accepts <c>123456789</c>, <c>123-456-789</c>, or <c>123 456 789</c>).
    /// </summary>
    public static bool TryParse(string? input, out DeviceId deviceId)
    {
        deviceId = default;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        Span<char> digits = stackalloc char[RawLength];
        int count = 0;

        foreach (char ch in input.Trim())
        {
            if (ch is '-' or ' ')
            {
                continue;
            }

            if (!char.IsAsciiDigit(ch))
            {
                return false;
            }

            if (count >= RawLength)
            {
                return false;
            }

            digits[count++] = ch;
        }

        if (count != RawLength)
        {
            return false;
        }

        // Reject trivial all-identical digit IDs like 000-000-000 or 111-111-111
        bool allSame = true;
        for (int i = 1; i < RawLength; i++)
        {
            if (digits[i] != digits[0])
            {
                allSame = false;
                break;
            }
        }

        if (allSame)
        {
            return false;
        }

        deviceId = new DeviceId($"{digits[..3]}-{digits[3..6]}-{digits[6..9]}");
        return true;
    }

    public static DeviceId Parse(string input)
        => TryParse(input, out var id)
            ? id
            : throw new FormatException($"'{input}' is not a valid De-Tele Device ID (expected 9 digits, e.g. 482-910-374).");

    public static bool IsValid(string? input) => TryParse(input, out _);

    public string Compact => Value.Replace("-", string.Empty, StringComparison.Ordinal);

    public override string ToString() => Value;
}
