namespace RemoteX.Core.Errors;

/// <summary>
/// Represents a structured application error with both technical diagnostics and user-safe messaging.
/// </summary>
/// <param name="Code">Canonical error code.</param>
/// <param name="Message">Technical diagnostic message (never containing secrets).</param>
/// <param name="UserMessage">Safe, user-facing description suitable for UI presentation.</param>
/// <param name="IsTransient">Indicates whether retrying the operation may succeed.</param>
public sealed record AppError(
    ErrorCode Code,
    string Message,
    string? UserMessage = null,
    bool IsTransient = false)
{
    /// <summary>
    /// Gets the user-facing message, falling back to <see cref="Message"/> when unspecified.
    /// </summary>
    public string DisplayMessage => string.IsNullOrWhiteSpace(UserMessage) ? Message : UserMessage;
}
