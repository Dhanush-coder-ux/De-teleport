using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Services;
using RemoteX.Core.Errors;
using RemoteX.Core.Results;

namespace RemoteX.Backend.Services;

public sealed class BackendDeviceService : IBackendDeviceService
{
    private readonly IBackendApiClient _apiClient;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BackendDeviceService> _logger;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);

    private BackendDeviceDto? _currentDevice;
    private string? _deviceSecret;
    private string? _deviceToken;
    private DateTimeOffset _deviceTokenExpiresAtUtc;

    public BackendDeviceService(
        IBackendApiClient apiClient,
        IHttpClientFactory httpClientFactory,
        TimeProvider timeProvider,
        ILogger<BackendDeviceService> logger)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public BackendDeviceDto? CurrentDevice => _currentDevice;
    public bool HasDeviceToken => !string.IsNullOrWhiteSpace(_deviceToken) && _currentDevice is not null;

    public async Task<OperationResult<BackendDeviceRegistrationDto>> RegisterCurrentDeviceAsync(
        string deviceName,
        string deviceFingerprint,
        string operatingSystem,
        string? preferredDeviceCode = null,
        CancellationToken cancellationToken = default)
    {
        var body = new
        {
            device_name = deviceName,
            device_fingerprint = deviceFingerprint,
            operating_system = operatingSystem,
            preferred_device_code = preferredDeviceCode
        };

        OperationResult<BackendDeviceRegistrationDto> regRes = await _apiClient.SendAsync<BackendDeviceRegistrationDto>(
            HttpMethod.Post,
            "api/v1/devices/register",
            body,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (regRes.IsFailure || regRes.Value is null)
        {
            return regRes;
        }

        _currentDevice = regRes.Value.Device;
        _deviceSecret = regRes.Value.DeviceSecret;
        _logger.LogInformation("Registered backend device {DeviceId} ({DeviceCode})", _currentDevice.Id, _currentDevice.DeviceCode);

        OperationResult<BackendDeviceTokenDto> tokenRes = await AuthenticateDeviceAsync(
            _currentDevice.Id,
            _deviceSecret,
            cancellationToken).ConfigureAwait(false);

        if (tokenRes.IsFailure)
        {
            return OperationResult<BackendDeviceRegistrationDto>.Failure(tokenRes.Error!);
        }

        return regRes;
    }

    public async Task<OperationResult<BackendDeviceTokenDto>> AuthenticateDeviceAsync(
        Guid deviceId,
        string deviceSecret,
        CancellationToken cancellationToken = default)
    {
        try
        {
            HttpClient client = _httpClientFactory.CreateClient(BackendApiClient.HttpClientName);
            Uri uri = new(_apiClient.BaseAddress, "api/v1/devices/token");
            using var req = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = JsonContent.Create(
                    new { device_id = deviceId, device_secret = deviceSecret },
                    options: BackendJson.SnakeCaseOptions)
            };

            using HttpResponseMessage response = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return OperationResult<BackendDeviceTokenDto>.Failure(
                    await BackendApiClient.ParseErrorAsync(response, cancellationToken).ConfigureAwait(false));
            }

            BackendDeviceTokenDto? parsed = await response.Content
                .ReadFromJsonAsync<BackendDeviceTokenDto>(BackendJson.SnakeCaseOptions, cancellationToken)
                .ConfigureAwait(false);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.DeviceToken))
            {
                return OperationResult<BackendDeviceTokenDto>.Failure(ErrorCode.TransportFailure, "Empty device token response.");
            }

            _currentDevice = parsed.Device;
            _deviceSecret = deviceSecret;
            _deviceToken = parsed.DeviceToken;
            _deviceTokenExpiresAtUtc = _timeProvider.GetUtcNow().AddSeconds(Math.Max(60, parsed.ExpiresIn));
            return OperationResult<BackendDeviceTokenDto>.Success(parsed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Device token exchange failed for device {DeviceId}", deviceId);
            return OperationResult<BackendDeviceTokenDto>.Failure(ErrorCode.TransportFailure, "Device authentication failed.", isTransient: true);
        }
    }

    public async Task<OperationResult<string>> GetValidDeviceTokenAsync(CancellationToken cancellationToken = default)
    {
        await _tokenGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_currentDevice is null || string.IsNullOrWhiteSpace(_deviceSecret))
            {
                return OperationResult<string>.Failure(
                    ErrorCode.TransportFailure,
                    "Device is not registered with backend.",
                    "Register this device with the backend in Settings first.");
            }

            if (string.IsNullOrWhiteSpace(_deviceToken) || _timeProvider.GetUtcNow().AddSeconds(60) >= _deviceTokenExpiresAtUtc)
            {
                OperationResult<BackendDeviceTokenDto> authRes = await AuthenticateDeviceAsync(
                    _currentDevice.Id,
                    _deviceSecret,
                    cancellationToken).ConfigureAwait(false);
                if (authRes.IsFailure || string.IsNullOrWhiteSpace(_deviceToken))
                {
                    return OperationResult<string>.Failure(authRes.Error!);
                }
            }

            return OperationResult<string>.Success(_deviceToken);
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    public async Task<OperationResult<IReadOnlyList<BackendDeviceDto>>> ListDevicesAsync(CancellationToken cancellationToken = default)
    {
        OperationResult<List<BackendDeviceDto>> res = await _apiClient.SendAsync<List<BackendDeviceDto>>(
            HttpMethod.Get,
            "api/v1/devices",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return res.IsSuccess && res.Value is not null
            ? OperationResult<IReadOnlyList<BackendDeviceDto>>.Success(res.Value)
            : OperationResult<IReadOnlyList<BackendDeviceDto>>.Failure(res.Error!);
    }

    public Task<OperationResult<BackendDeviceDto>> GetDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default)
        => _apiClient.SendAsync<BackendDeviceDto>(HttpMethod.Get, $"api/v1/devices/{deviceId}", cancellationToken: cancellationToken);

    public async Task<OperationResult> RevokeDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        OperationResult res = await _apiClient.SendNoContentAsync(
            HttpMethod.Delete,
            $"api/v1/devices/{deviceId}",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (res.IsSuccess && _currentDevice?.Id == deviceId)
        {
            ClearDeviceCredentials();
        }
        return res;
    }

    public void ClearDeviceCredentials()
    {
        _currentDevice = null;
        _deviceSecret = null;
        _deviceToken = null;
        _deviceTokenExpiresAtUtc = DateTimeOffset.MinValue;
    }
}
