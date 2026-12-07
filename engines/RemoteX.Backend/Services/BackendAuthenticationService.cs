using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Services;
using RemoteX.Core.Errors;
using RemoteX.Core.Results;

namespace RemoteX.Backend.Services;

public sealed class BackendAuthenticationService : IBackendAuthenticationService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISettingsService _settingsService;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BackendAuthenticationService> _logger;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    private string? _accessToken;
    private string? _refreshToken;
    private DateTimeOffset _accessTokenExpiresAtUtc;
    private BackendUserDto? _currentUser;

    public BackendAuthenticationService(
        IHttpClientFactory httpClientFactory,
        ISettingsService settingsService,
        TimeProvider timeProvider,
        ILogger<BackendAuthenticationService> logger)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool IsAuthenticated => !string.IsNullOrWhiteSpace(_accessToken) && _currentUser is not null;
    public BackendUserDto? CurrentUser => _currentUser;

    public event EventHandler<bool>? AuthenticationChanged;

    public Task<OperationResult<BackendAuthResponse>> RegisterAsync(
        string email,
        string password,
        CancellationToken cancellationToken = default)
        => AuthenticateAsync("api/v1/auth/register", new { email, password }, cancellationToken);

    public Task<OperationResult<BackendAuthResponse>> LoginAsync(
        string email,
        string password,
        CancellationToken cancellationToken = default)
        => AuthenticateAsync("api/v1/auth/login", new { email, password }, cancellationToken);

    public async Task<OperationResult<BackendAuthResponse>> RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (string.IsNullOrWhiteSpace(_refreshToken))
            {
                ClearTokens();
                return OperationResult<BackendAuthResponse>.Failure(
                    ErrorCode.TransportFailure,
                    "No refresh token available.",
                    "Please sign in to the backend server.");
            }

            return await AuthenticateInternalAsync(
                "api/v1/auth/refresh",
                new { refresh_token = _refreshToken },
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public async Task<OperationResult<string>> GetValidAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_accessToken))
        {
            return OperationResult<string>.Failure(
                ErrorCode.TransportFailure,
                "Not signed in to backend.",
                "Sign in to the De-Tele backend in Settings before using Centralized Signaling.");
        }

        if (_timeProvider.GetUtcNow().AddSeconds(30) >= _accessTokenExpiresAtUtc)
        {
            OperationResult<BackendAuthResponse> refreshed = await RefreshAsync(cancellationToken).ConfigureAwait(false);
            if (refreshed.IsFailure || string.IsNullOrWhiteSpace(_accessToken))
            {
                return OperationResult<string>.Failure(refreshed.Error!);
            }
        }

        return OperationResult<string>.Success(_accessToken);
    }

    public async Task<OperationResult> LogoutAsync(bool revokeAll = false, CancellationToken cancellationToken = default)
    {
        string? access = _accessToken;
        string? refresh = _refreshToken;
        ClearTokens();

        if (string.IsNullOrWhiteSpace(access))
        {
            return OperationResult.Success();
        }

        try
        {
            HttpClient client = _httpClientFactory.CreateClient(BackendApiClient.HttpClientName);
            Uri uri = new(GetBaseUri(), "api/v1/auth/logout");
            using var req = new HttpRequestMessage(HttpMethod.Post, uri);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            req.Content = JsonContent.Create(
                new { refresh_token = refresh, revoke_all = revokeAll },
                options: BackendJson.SnakeCaseOptions);
            using HttpResponseMessage _ = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Remote logout notification ignored during offline cleanup.");
        }

        return OperationResult.Success();
    }

    private async Task<OperationResult<BackendAuthResponse>> AuthenticateAsync(
        string path,
        object body,
        CancellationToken ct)
    {
        await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await AuthenticateInternalAsync(path, body, ct).ConfigureAwait(false);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<OperationResult<BackendAuthResponse>> AuthenticateInternalAsync(
        string path,
        object body,
        CancellationToken ct)
    {
        try
        {
            HttpClient client = _httpClientFactory.CreateClient(BackendApiClient.HttpClientName);
            Uri uri = new(GetBaseUri(), path);
            using var req = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = JsonContent.Create(body, options: BackendJson.SnakeCaseOptions)
            };

            using HttpResponseMessage response = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (path.Contains("refresh", StringComparison.Ordinal))
                {
                    ClearTokens();
                }
                return OperationResult<BackendAuthResponse>.Failure(
                    await BackendApiClient.ParseErrorAsync(response, ct).ConfigureAwait(false));
            }

            BackendAuthResponse? parsed = await response.Content
                .ReadFromJsonAsync<BackendAuthResponse>(BackendJson.SnakeCaseOptions, ct)
                .ConfigureAwait(false);

            if (parsed is null || string.IsNullOrWhiteSpace(parsed.AccessToken))
            {
                return OperationResult<BackendAuthResponse>.Failure(ErrorCode.TransportFailure, "Empty authentication response.");
            }

            _accessToken = parsed.AccessToken;
            _refreshToken = parsed.RefreshToken;
            _currentUser = parsed.User;
            _accessTokenExpiresAtUtc = _timeProvider.GetUtcNow().AddSeconds(Math.Max(60, parsed.ExpiresIn));
            AuthenticationChanged?.Invoke(this, true);
            _logger.LogInformation("Authenticated backend account {UserId}", parsed.User.Id);
            return OperationResult<BackendAuthResponse>.Success(parsed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Backend authentication request failed for {Path}", path);
            return OperationResult<BackendAuthResponse>.Failure(
                ErrorCode.TransportFailure,
                "Backend server unreachable.",
                $"Could not connect to backend at {GetBaseUri()}. LAN Direct mode remains available.",
                isTransient: true);
        }
    }

    private Uri GetBaseUri()
    {
        string raw = _settingsService.CurrentSettings.Sanitize().BackendBaseUrl;
        return Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri)
            ? uri
            : new Uri("http://157.180.41.252:8090");
    }

    private void ClearTokens()
    {
        bool wasAuth = IsAuthenticated;
        _accessToken = null;
        _refreshToken = null;
        _currentUser = null;
        _accessTokenExpiresAtUtc = DateTimeOffset.MinValue;
        if (wasAuth)
        {
            AuthenticationChanged?.Invoke(this, false);
        }
    }
}
