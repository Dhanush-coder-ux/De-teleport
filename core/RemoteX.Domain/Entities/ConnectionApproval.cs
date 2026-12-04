using RemoteX.Domain.ValueObjects;

namespace RemoteX.Domain.Entities;

/// <summary>
/// Represents explicit host authorization for a specific <see cref="ConnectionRequest"/>.
/// </summary>
public sealed record ConnectionApproval(
    Guid RequestId,
    DeviceId ApprovedByDeviceId,
    DateTimeOffset ApprovedAtUtc,
    bool AllowRemoteInput = false,
    bool AllowClipboardSync = false,
    bool AllowFileTransfer = false);
