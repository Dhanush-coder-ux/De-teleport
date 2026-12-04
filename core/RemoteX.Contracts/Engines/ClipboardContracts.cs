namespace RemoteX.Contracts.Engines;

/// <summary>
/// Per-session authorization state for bidirectional clipboard synchronization (Milestone 5 Phase 5A).
/// Always initializes to <see cref="Disabled"/> on every new or reconnected session.
/// </summary>
public enum ClipboardSyncState
{
    Disabled = 0,
    Requested = 1,
    Enabled = 2,
    Revoked = 3
}

public sealed record ClipboardSyncStateChangedEventArgs(
    Guid SessionId,
    ClipboardSyncState State,
    string Reason);

public sealed record ClipboardTextCapturedEventArgs(
    string Text,
    string Sha256Hex,
    uint OsSequenceNumber,
    DateTimeOffset CapturedAtUtc);

public sealed record ClipboardSyncMetrics(
    long OutboundSent,
    long OutboundSkippedDuplicate,
    long OutboundSkippedLoopGuard,
    long OutboundRejectedSizeOrRate,
    long InboundApplied,
    long InboundSkippedDuplicate,
    long InboundRejectedUnauthorized,
    long InboundRejectedMalformed,
    int MaxTextBytes);

/// <summary>
/// OS-level event-driven clipboard monitor and safe programmatic writer (Windows <c>AddClipboardFormatListener</c>).
/// Implementations must never log clipboard text content.
/// </summary>
public interface IClipboardMonitor : IAsyncDisposable
{
    string AdapterName { get; }
    bool IsSupportedOnCurrentPlatform { get; }
    bool IsMonitoring { get; }

    event EventHandler<ClipboardTextCapturedEventArgs>? LocalClipboardTextChanged;

    Task StartMonitoringAsync(int maxTextBytes, CancellationToken cancellationToken = default);
    Task StopMonitoringAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes remote text to the local OS clipboard while tagging/recording the write so the resulting
    /// OS notification does not trigger an outbound echo loop.
    /// </summary>
    Task<bool> TrySetClipboardTextAsync(string text, CancellationToken cancellationToken = default);

    uint GetSequenceNumber();
}
