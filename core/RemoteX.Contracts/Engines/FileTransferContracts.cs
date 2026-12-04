namespace RemoteX.Contracts.Engines;

public enum FileTransferDirection
{
    Outgoing = 0,
    Incoming = 1
}

public enum FileTransferState
{
    Offered = 0,
    AwaitingAcceptance = 1,
    Transferring = 2,
    Paused = 3,
    VerifyingHash = 4,
    Completed = 5,
    Rejected = 6,
    Cancelled = 7,
    Failed = 8
}

public sealed record FileTransferProgress(
    Guid TransferId,
    string SanitizedFileName,
    FileTransferDirection Direction,
    FileTransferState State,
    long BytesTransferred,
    long TotalBytes,
    double BytesPerSecond,
    string Sha256Hex,
    string? DestinationPath = null,
    string? ErrorMessage = null);

public sealed record IncomingFileOfferEventArgs(
    Guid TransferId,
    Guid SessionId,
    string SanitizedFileName,
    long TotalBytes,
    string ExpectedSha256Hex);

public sealed record FileTransferMetrics(
    long TransfersOffered,
    long TransfersCompleted,
    long TransfersRejectedOrCancelled,
    long TransfersFailedHashOrSize,
    long TotalBytesTransferred,
    long RejectedUnauthorized);
