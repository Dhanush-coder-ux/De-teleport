using System.Text.Json;
using RemoteX.Contracts.Engines;
using RemoteX.Core.Results;

namespace RemoteX.Contracts.Services;

public enum BackendConnectionState
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    Reconnecting = 3,
    Unauthorized = 4,
    Faulted = 5
}

public sealed record BackendUserDto(
    Guid Id,
    string Email,
    bool IsActive,
    DateTimeOffset CreatedAt);

public sealed record BackendAuthResponse(
    string AccessToken,
    string RefreshToken,
    string TokenType,
    int ExpiresIn,
    BackendUserDto User);

public sealed record BackendDeviceDto(
    Guid Id,
    Guid UserId,
    string DeviceCode,
    string DeviceName,
    string DeviceFingerprint,
    string OperatingSystem,
    bool IsTrusted,
    bool IsRevoked,
    bool IsOnline,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset CreatedAt);

public sealed record BackendDeviceRegistrationDto(
    BackendDeviceDto Device,
    string DeviceSecret);

public sealed record BackendDeviceTokenDto(
    string DeviceToken,
    string TokenType,
    int ExpiresIn,
    BackendDeviceDto Device);

public sealed record BackendSessionDto(
    Guid Id,
    Guid HostDeviceId,
    Guid ViewerDeviceId,
    string SessionStatus,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    string? EndedReason);

public sealed record BackendSignalingEnvelope
{
    public string EventId { get; init; } = Guid.NewGuid().ToString("D");
    public required string Type { get; init; }
    public Guid? SessionId { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public Dictionary<string, JsonElement> Payload { get; init; } = [];
}

public sealed record BackendIncomingInvite(
    Guid SessionId,
    Guid ViewerDeviceId,
    string ViewerDeviceCode,
    string ViewerName,
    DateTimeOffset ExpiresAtUtc,
    string? AccessCode = null);

public sealed record BackendIceServerEntryDto(
    IReadOnlyList<string> Urls,
    string? Username,
    string? Credential);

public sealed record BackendIceServersResponseDto(
    IReadOnlyList<BackendIceServerEntryDto> IceServers,
    int TtlSeconds,
    DateTimeOffset ExpiresAt,
    string Realm,
    bool TurnEnabled);

public interface IIceConfigurationService
{
    BackendIceServersResponseDto? CachedConfiguration { get; }

    Task<OperationResult<BackendIceServersResponseDto>> GetDynamicIceServersAsync(
        Guid? sessionId = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<IceServerConfiguration>> ResolveSessionIceServersAsync(
        Guid? sessionId = null,
        CancellationToken cancellationToken = default);

    void ClearCache();
}

public interface IBackendApiClient
{
    Uri BaseAddress { get; }
    void SetBaseUrl(string baseUrl);

    Task<OperationResult<TResponse>> SendAsync<TResponse>(
        HttpMethod method,
        string relativePath,
        object? jsonBody = null,
        string? bearerToken = null,
        bool retryOnUnauthorized = true,
        CancellationToken cancellationToken = default);

    Task<OperationResult> SendNoContentAsync(
        HttpMethod method,
        string relativePath,
        object? jsonBody = null,
        string? bearerToken = null,
        bool retryOnUnauthorized = true,
        CancellationToken cancellationToken = default);
}

public interface IBackendAuthenticationService
{
    bool IsAuthenticated { get; }
    BackendUserDto? CurrentUser { get; }

    event EventHandler<bool>? AuthenticationChanged;

    Task<OperationResult<BackendAuthResponse>> SignInWithDAuthAsync(
        Action<Uri> openBrowser, CancellationToken cancellationToken = default,
        Func<string, CancellationToken, Task<string>>? requestLegacyPassword = null);
    Task<bool> RestoreDAuthSessionAsync(CancellationToken cancellationToken = default);

    Task<OperationResult<BackendAuthResponse>> RegisterAsync(
        string email,
        string password,
        CancellationToken cancellationToken = default);

    Task<OperationResult<BackendAuthResponse>> LoginAsync(
        string email,
        string password,
        CancellationToken cancellationToken = default);

    Task<OperationResult<BackendAuthResponse>> RefreshAsync(CancellationToken cancellationToken = default);
    Task<OperationResult<string>> GetValidAccessTokenAsync(CancellationToken cancellationToken = default);
    Task<OperationResult> LogoutAsync(bool revokeAll = false, CancellationToken cancellationToken = default);
}

public interface IBackendDeviceService
{
    BackendDeviceDto? CurrentDevice { get; }
    bool HasDeviceToken { get; }

    Task<OperationResult<BackendDeviceRegistrationDto>> RegisterCurrentDeviceAsync(
        string deviceName,
        string deviceFingerprint,
        string operatingSystem,
        string? preferredDeviceCode = null,
        CancellationToken cancellationToken = default);

    Task<OperationResult<BackendDeviceTokenDto>> AuthenticateDeviceAsync(
        Guid deviceId,
        string deviceSecret,
        CancellationToken cancellationToken = default);

    Task<OperationResult<string>> GetValidDeviceTokenAsync(CancellationToken cancellationToken = default);
    Task<OperationResult<IReadOnlyList<BackendDeviceDto>>> ListDevicesAsync(CancellationToken cancellationToken = default);
    Task<OperationResult<BackendDeviceDto>> GetDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default);
    Task<OperationResult> RevokeDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default);
    void ClearDeviceCredentials();
}

public interface IBackendSessionService
{
    Task<OperationResult<BackendSessionDto>> CreateSessionAsync(
        Guid viewerDeviceId,
        Guid? hostDeviceId = null,
        string? hostDeviceCode = null,
        CancellationToken cancellationToken = default,
        string? accessCode = null);

    Task<OperationResult<IReadOnlyList<BackendSessionDto>>> ListSessionsAsync(CancellationToken cancellationToken = default);
    Task<OperationResult<BackendSessionDto>> GetSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);

    Task<OperationResult<BackendSessionDto>> AcceptSessionAsync(
        Guid sessionId,
        Guid? deviceId = null,
        CancellationToken cancellationToken = default);

    Task<OperationResult<BackendSessionDto>> RejectSessionAsync(
        Guid sessionId,
        Guid? deviceId = null,
        string? reason = null,
        CancellationToken cancellationToken = default);

    Task<OperationResult<BackendSessionDto>> EndSessionAsync(
        Guid sessionId,
        Guid? deviceId = null,
        string? reason = null,
        CancellationToken cancellationToken = default);
}

public interface IBackendSignalingClient : IAsyncDisposable
{
    BackendConnectionState ConnectionState { get; }

    event EventHandler<BackendConnectionState>? ConnectionStateChanged;
    event EventHandler<BackendIncomingInvite>? IncomingSessionInviteReceived;
    event EventHandler<(Guid SessionId, string HostName)>? SessionAcceptedReceived;
    event EventHandler<(Guid SessionId, string Reason)>? SessionRejectedReceived;
    event EventHandler<(Guid SessionId, string Reason)>? SessionEndedReceived;
    event EventHandler<(Guid? SessionId, string Code, string Message)>? SignalingErrorReceived;
    event EventHandler<(Guid SessionId, string Sdp)>? OfferSdpReceived;
    event EventHandler<(Guid SessionId, string Sdp)>? AnswerSdpReceived;
    event EventHandler<(Guid SessionId, IceCandidateInfo Candidate)>? IceCandidateReceived;

    Task<OperationResult> ConnectAsync(CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
    Task<OperationResult> SendEnvelopeAsync(BackendSignalingEnvelope envelope, CancellationToken cancellationToken = default);
    ISignalingChannel CreateSessionChannel(Guid sessionId);
}
