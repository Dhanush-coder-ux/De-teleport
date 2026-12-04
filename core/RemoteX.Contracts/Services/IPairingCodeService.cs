using RemoteX.Core.Results;
using RemoteX.Domain.Entities;

namespace RemoteX.Contracts.Services;

/// <summary>
/// Issues, rotates, and validates single-use, short-lived pairing credentials.
/// Implementations must never log the raw or formatted pairing secret.
/// </summary>
public interface IPairingCodeService
{
    PairingCredential? CurrentCredential { get; }

    event EventHandler<PairingCredential?>? CredentialChanged;

    /// <summary>
    /// Gets the active non-expired, unconsumed credential, or generates a fresh one if missing/expired/consumed.
    /// </summary>
    OperationResult<PairingCredential> GetOrIssueActiveCredential();

    /// <summary>
    /// Revokes any existing credential and generates a brand-new cryptographically random pairing code.
    /// </summary>
    OperationResult<PairingCredential> RotateCredential();

    /// <summary>
    /// Validates and atomically consumes the active pairing code on a single-use basis.
    /// </summary>
    OperationResult VerifyAndConsume(string? candidateCode);

    /// <summary>
    /// Invalidates the current credential immediately.
    /// </summary>
    void RevokeCurrentCredential();
}
