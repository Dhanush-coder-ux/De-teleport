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
    StorageReadFailed = 400,
    StorageWriteFailed = 401,
    TransportFailure = 500,
    OperationCancelled = 600
}
