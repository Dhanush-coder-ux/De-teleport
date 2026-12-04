namespace RemoteX.Core.Errors;

/// <summary>
/// Canonical error codes used across RemoteX domain, application, and UI layers.
/// </summary>
public enum ErrorCode
{
    None = 0,
    Unknown = 1,
    ValidationFailed = 100,
    InvalidDeviceId = 101,
    InvalidPairingCode = 102,
    PairingCodeExpired = 103,
    PairingCodeAlreadyUsed = 104,
    PairingCodeMissing = 105,
    InvalidStateTransition = 200,
    ConnectionRequestNotFound = 201,
    ConnectionRequestExpired = 202,
    ConnectionRequestRejected = 203,
    ConnectionRequestCancelled = 204,
    SelfConnectionNotAllowed = 205,
    DeviceOffline = 206,
    SessionAlreadyActive = 207,
    NoActiveSession = 208,
    ClipboardUnavailable = 300,
    ClipboardPayloadTooLarge = 301,
    ClipboardUnauthorized = 302,
    FileTransferRejected = 310,
    FileHashMismatch = 311,
    FileSizeLimitExceeded = 312,
    InvalidFileName = 313,
    FileTransferUnauthorized = 314,
    AudioCaptureUnavailable = 320,
    AudioPlaybackUnavailable = 321,
    AudioUnauthorized = 322,
    AudioCodecFailed = 323,
    StorageReadFailed = 400,
    StorageWriteFailed = 401,
    TransportFailure = 500,
    OperationCancelled = 600
}
