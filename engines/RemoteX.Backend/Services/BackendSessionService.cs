using RemoteX.Contracts.Services;
using RemoteX.Core.Errors;
using RemoteX.Core.Results;

namespace RemoteX.Backend.Services;

public sealed class BackendSessionService : IBackendSessionService
{
    private readonly IBackendApiClient _apiClient;
    private readonly IBackendDeviceService _deviceService;

    public BackendSessionService(IBackendApiClient apiClient, IBackendDeviceService deviceService)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _deviceService = deviceService ?? throw new ArgumentNullException(nameof(deviceService));
    }

    public async Task<OperationResult<BackendSessionDto>> CreateSessionAsync(
        Guid viewerDeviceId,
        Guid? hostDeviceId = null,
        string? hostDeviceCode = null,
        CancellationToken cancellationToken = default,
        string? accessCode = null)
    {
        if (accessCode is not null && _apiClient.BaseAddress.Scheme != Uri.UriSchemeHttps && !_apiClient.BaseAddress.IsLoopback)
        {
            return OperationResult<BackendSessionDto>.Failure(ErrorCode.TransportFailure, "Connections with access codes require an HTTPS backend.");
        }
        string? token = await TryGetDeviceTokenAsync(cancellationToken).ConfigureAwait(false);
        return await _apiClient.SendAsync<BackendSessionDto>(
            HttpMethod.Post,
            "api/v1/sessions",
            new { viewer_device_id = viewerDeviceId, host_device_id = hostDeviceId, host_device_code = hostDeviceCode, access_code = accessCode },
            bearerToken: token,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<OperationResult<IReadOnlyList<BackendSessionDto>>> ListSessionsAsync(CancellationToken cancellationToken = default)
    {
        string? token = await TryGetDeviceTokenAsync(cancellationToken).ConfigureAwait(false);
        OperationResult<List<BackendSessionDto>> res = await _apiClient.SendAsync<List<BackendSessionDto>>(
            HttpMethod.Get,
            "api/v1/sessions",
            bearerToken: token,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return res.IsSuccess && res.Value is not null
            ? OperationResult<IReadOnlyList<BackendSessionDto>>.Success(res.Value)
            : OperationResult<IReadOnlyList<BackendSessionDto>>.Failure(res.Error!);
    }

    public async Task<OperationResult<BackendSessionDto>> GetSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        string? token = await TryGetDeviceTokenAsync(cancellationToken).ConfigureAwait(false);
        return await _apiClient.SendAsync<BackendSessionDto>(
            HttpMethod.Get,
            $"api/v1/sessions/{sessionId}",
            bearerToken: token,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<OperationResult<BackendSessionDto>> AcceptSessionAsync(
        Guid sessionId,
        Guid? deviceId = null,
        CancellationToken cancellationToken = default)
    {
        string? token = await TryGetDeviceTokenAsync(cancellationToken).ConfigureAwait(false);
        return await _apiClient.SendAsync<BackendSessionDto>(
            HttpMethod.Post,
            $"api/v1/sessions/{sessionId}/accept",
            new { device_id = deviceId },
            bearerToken: token,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<OperationResult<BackendSessionDto>> RejectSessionAsync(
        Guid sessionId,
        Guid? deviceId = null,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        string? token = await TryGetDeviceTokenAsync(cancellationToken).ConfigureAwait(false);
        return await _apiClient.SendAsync<BackendSessionDto>(
            HttpMethod.Post,
            $"api/v1/sessions/{sessionId}/reject",
            new { device_id = deviceId, reason },
            bearerToken: token,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<OperationResult<BackendSessionDto>> EndSessionAsync(
        Guid sessionId,
        Guid? deviceId = null,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        string? token = await TryGetDeviceTokenAsync(cancellationToken).ConfigureAwait(false);
        return await _apiClient.SendAsync<BackendSessionDto>(
            HttpMethod.Post,
            $"api/v1/sessions/{sessionId}/end",
            new { device_id = deviceId, reason },
            bearerToken: token,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> TryGetDeviceTokenAsync(CancellationToken ct)
    {
        OperationResult<string> devRes = await _deviceService.GetValidDeviceTokenAsync(ct).ConfigureAwait(false);
        return devRes.IsSuccess ? devRes.Value : null;
    }
}
