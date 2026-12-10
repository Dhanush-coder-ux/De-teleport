using System.Security.Cryptography;
using System.Text;

namespace RemoteX.Core.Security;

/// <summary>
/// Hashes and constant-time verifies user-configured permanent workstation passwords using PBKDF2-SHA256.
/// Never logs or persists plaintext passwords.
/// </summary>
public static class PermanentPasswordHasher
{
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const int Iterations = 100_000;
    private const string Prefix = "v1";

    public static bool TryHashPassword(string? password, out string? encodedHash, out string? validationError)
    {
        encodedHash = null;
        if (string.IsNullOrWhiteSpace(password))
        {
            validationError = "Enter a password (minimum 4 characters).";
            return false;
        }

        string trimmed = password.Trim();
        if (trimmed.Length < 4 || trimmed.Length > 128)
        {
            validationError = "Permanent password must be between 4 and 128 characters.";
            return false;
        }

        byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);
        byte[] derived = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(trimmed),
            salt,
            Iterations,
            HashAlgorithmName.SHA256,
            HashBytes);

        encodedHash = $"{Prefix}:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(derived)}";
        validationError = null;
        return true;
    }

    public static bool Verify(string? candidatePassword, string? encodedHash)
    {
        if (string.IsNullOrWhiteSpace(candidatePassword) || string.IsNullOrWhiteSpace(encodedHash))
        {
            return false;
        }

        string[] parts = encodedHash.Split(':');
        if (parts.Length != 3 || !string.Equals(parts[0], Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            byte[] salt = Convert.FromBase64String(parts[1]);
            byte[] expected = Convert.FromBase64String(parts[2]);
            byte[] actual = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(candidatePassword.Trim()),
                salt,
                Iterations,
                HashAlgorithmName.SHA256,
                expected.Length);

            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
