namespace RemoteX.Core.Security;

/// <summary>
/// Redacts sensitive credential values before diagnostic formatting or logging.
/// </summary>
public static class SecretRedactor
{
    public const string RedactedPlaceholder = "[REDACTED]";

    public static string Redact(string? secret)
        => string.IsNullOrEmpty(secret) ? string.Empty : RedactedPlaceholder;
}
