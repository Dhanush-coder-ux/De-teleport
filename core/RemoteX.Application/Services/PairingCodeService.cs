using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Services;
using RemoteX.Core.Errors;
using RemoteX.Core.Results;
using RemoteX.Domain.Entities;
using RemoteX.Domain.ValueObjects;

namespace RemoteX.Application.Services;

/// <summary>
/// Generates, expires, and atomically consumes single-use temporary pairing credentials.
/// Never logs raw or formatted pairing codes.
/// </summary>
public sealed class PairingCodeService : IPairingCodeService
{
    private readonly ISettingsService _settingsService;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PairingCodeService> _logger;
    private readonly Lock _sync = new();

    private PairingCredential? _currentCredential;

    public PairingCodeService(
        ISettingsService settingsService,
        TimeProvider timeProvider,
        ILogger<PairingCodeService> logger)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public PairingCredential? CurrentCredential
    {
        get
        {
            lock (_sync)
            {
                return _currentCredential;
            }
        }
    }

    public event EventHandler<PairingCredential?>? CredentialChanged;

    public OperationResult<PairingCredential> GetOrIssueActiveCredential()
    {
        PairingCredential issued;
        bool changed = false;

        lock (_sync)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (_currentCredential is not null && _currentCredential.IsActive(now))
            {
                return OperationResult<PairingCredential>.Success(_currentCredential);
            }

            issued = IssueNewCredentialInternal(now);
            _currentCredential = issued;
            changed = true;
        }

        if (changed)
        {
            _logger.LogInformation(
                "Issued active pairing credential {CredentialId} expiring at {ExpiresAtUtc:O}",
                issued.CredentialId,
                issued.ExpiresAtUtc);
            CredentialChanged?.Invoke(this, issued);
        }

        return OperationResult<PairingCredential>.Success(issued);
    }

    public OperationResult<PairingCredential> RotateCredential()
    {
        PairingCredential issued;
        Guid? previousId;

        lock (_sync)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            previousId = _currentCredential?.CredentialId;
            _currentCredential?.Revoke(now);
            issued = IssueNewCredentialInternal(now);
            _currentCredential = issued;
        }

        _logger.LogInformation(
            "Rotated pairing credential from {PreviousCredentialId} to {CredentialId} expiring at {ExpiresAtUtc:O}",
            previousId,
            issued.CredentialId,
            issued.ExpiresAtUtc);

        CredentialChanged?.Invoke(this, issued);
        return OperationResult<PairingCredential>.Success(issued);
    }

    public OperationResult VerifyAndConsume(string? candidateCode)
    {
        if (string.IsNullOrWhiteSpace(candidateCode))
        {
            return OperationResult.Failure(
                ErrorCode.PairingCodeMissing,
                "Pairing code was not provided.",
                "Please enter the temporary access code.");
        }

        if (!PairingCode.TryParse(candidateCode, out PairingCode parsedCandidate))
        {
            _logger.LogWarning("Rejected malformed pairing code attempt.");
            return OperationResult.Failure(
                ErrorCode.InvalidPairingCode,
                "Malformed pairing code format.",
                "The access code format is invalid. Check the code and try again.");
        }

        PairingCredential? updatedCredential = null;
        Guid? credentialId;

        lock (_sync)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (_currentCredential is null)
            {
                _logger.LogWarning("Pairing verification failed because no credential is active.");
                return OperationResult.Failure(
                    ErrorCode.PairingCodeExpired,
                    "No active pairing credential exists.",
                    "The temporary access code has expired. Request a new code.");
            }

            credentialId = _currentCredential.CredentialId;

            if (_currentCredential.IsConsumed)
            {
                _logger.LogWarning("Blocked reuse of consumed pairing credential {CredentialId}", credentialId);
                return OperationResult.Failure(
                    ErrorCode.PairingCodeAlreadyUsed,
                    "Pairing credential has already been used.",
                    "This single-use access code has already been used. Request a new code.");
            }

            if (_currentCredential.IsExpired(now))
            {
                _logger.LogWarning("Rejected expired pairing credential {CredentialId}", credentialId);
                return OperationResult.Failure(
                    ErrorCode.PairingCodeExpired,
                    "Pairing credential expired.",
                    "The temporary access code has expired. Request a new code.");
            }

            if (!_currentCredential.Code.ConstantTimeEquals(parsedCandidate))
            {
                _logger.LogWarning("Pairing code mismatch against credential {CredentialId}", credentialId);
                return OperationResult.Failure(
                    ErrorCode.InvalidPairingCode,
                    "Pairing code verification failed.",
                    "The temporary access code is incorrect.");
            }

            if (!_currentCredential.TryConsume(now))
            {
                return OperationResult.Failure(
                    ErrorCode.PairingCodeAlreadyUsed,
                    "Pairing credential could not be consumed.",
                    "This access code is no longer valid.");
            }

            // Automatically issue a fresh code after single-use consumption so host stays ready if desired
            updatedCredential = _currentCredential;
        }

        _logger.LogInformation("Consumed single-use pairing credential {CredentialId}", credentialId);
        CredentialChanged?.Invoke(this, updatedCredential);
        return OperationResult.Success();
    }

    public void RevokeCurrentCredential()
    {
        Guid? revokedId = null;
        lock (_sync)
        {
            if (_currentCredential is not null)
            {
                revokedId = _currentCredential.CredentialId;
                _currentCredential.Revoke(_timeProvider.GetUtcNow());
                _currentCredential = null;
            }
        }

        if (revokedId is not null)
        {
            _logger.LogInformation("Revoked pairing credential {CredentialId}", revokedId);
            CredentialChanged?.Invoke(this, null);
        }
    }

    public OperationResult<PairingCredential> GetOrIssuePersistentCredential()
    {
        PairingCredential issued;
        bool changed = false;

        lock (_sync)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (_currentCredential is not null && !_currentCredential.IsConsumed &&
                _currentCredential.ExpiresAtUtc == DateTimeOffset.MaxValue)
            {
                return OperationResult<PairingCredential>.Success(_currentCredential);
            }

            issued = new PairingCredential(Guid.NewGuid(), PairingCode.GenerateRandom(), now, DateTimeOffset.MaxValue);
            _currentCredential = issued;
            changed = true;
        }

        if (changed)
        {
            _logger.LogInformation("Issued session-persistent pairing credential {CredentialId}", issued.CredentialId);
            CredentialChanged?.Invoke(this, issued);
        }

        return OperationResult<PairingCredential>.Success(issued);
    }

    public OperationResult<PairingCredential> RotatePersistentCredential()
    {
        PairingCredential issued;
        lock (_sync)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            _currentCredential?.Revoke(now);
            issued = new PairingCredential(Guid.NewGuid(), PairingCode.GenerateRandom(), now, DateTimeOffset.MaxValue);
            _currentCredential = issued;
        }

        _logger.LogInformation("Rotated session-persistent pairing credential {CredentialId}", issued.CredentialId);
        CredentialChanged?.Invoke(this, issued);
        return OperationResult<PairingCredential>.Success(issued);
    }

    public OperationResult VerifyPersistentCode(string? candidateCode)
    {
        if (string.IsNullOrWhiteSpace(candidateCode))
        {
            return OperationResult.Failure(
                ErrorCode.PairingCodeMissing,
                "Access code was not provided.",
                "Please enter the session access code or permanent password.");
        }

        if (!PairingCode.TryParse(candidateCode, out PairingCode parsedCandidate))
        {
            return OperationResult.Failure(
                ErrorCode.InvalidPairingCode,
                "Invalid access code format.",
                "The access code or password is invalid.");
        }

        lock (_sync)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (_currentCredential is null || !_currentCredential.IsActive(now))
            {
                return OperationResult.Failure(
                    ErrorCode.PairingCodeExpired,
                    "No active session access code exists.",
                    "The access code is inactive.");
            }

            if (!_currentCredential.Code.ConstantTimeEquals(parsedCandidate))
            {
                return OperationResult.Failure(
                    ErrorCode.InvalidPairingCode,
                    "Access code verification failed.",
                    "The access code is incorrect.");
            }
        }

        return OperationResult.Success();
    }

    private PairingCredential IssueNewCredentialInternal(DateTimeOffset now)
    {
        int ttlMinutes = _settingsService.CurrentSettings.Sanitize().PairingCodeExpirationMinutes;
        return new PairingCredential(
            Guid.NewGuid(),
            PairingCode.GenerateRandom(),
            now,
            now.AddMinutes(ttlMinutes));
    }
}
