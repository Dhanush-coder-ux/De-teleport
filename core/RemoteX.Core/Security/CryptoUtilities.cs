using System.Security.Cryptography;
using System.Text;

namespace RemoteX.Core.Security;

/// <summary>
/// Cryptographic helpers for token generation and constant-time secret verification.
/// </summary>
public static class CryptoUtilities
{
    /// <summary>
    /// Generates a cryptographically random string from the provided alphabet.
    /// </summary>
    public static string GenerateRandomFromAlphabet(int length, ReadOnlySpan<char> alphabet)
    {
        if (length <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "Length must be positive.");
        }

        if (alphabet.Length < 2)
        {
            throw new ArgumentException("Alphabet must contain at least two characters.", nameof(alphabet));
        }

        Span<char> buffer = length <= 128 ? stackalloc char[length] : new char[length];
        for (int i = 0; i < length; i++)
        {
            buffer[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }

        return new string(buffer);
    }

    /// <summary>
    /// Performs a constant-time equality check on two UTF-8 strings to prevent timing side-channels.
    /// </summary>
    public static bool FixedTimeEquals(string? left, string? right)
    {
        if (left is null || right is null)
        {
            return false;
        }

        byte[] leftBytes = Encoding.UTF8.GetBytes(left);
        byte[] rightBytes = Encoding.UTF8.GetBytes(right);

        if (leftBytes.Length != rightBytes.Length)
        {
            // Compare against dummy buffer of same length to keep constant-time behavior for length mismatches
            CryptographicOperations.FixedTimeEquals(leftBytes, leftBytes);
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }
}
