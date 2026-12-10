using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Services;
using RemoteX.Core.Errors;
using RemoteX.Core.Results;
using RemoteX.Domain.Entities;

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
    private Uri? _dauthServer;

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

    public async Task<OperationResult<BackendAuthResponse>> SignInWithDAuthAsync(
        Action<Uri> openBrowser, CancellationToken cancellationToken = default,
        Func<string, CancellationToken, Task<string>>? requestLegacyPassword = null)
    {
        Uri server = GetBaseUri();
        if (!CanUseDAuth(server))
        {
            return OperationResult<BackendAuthResponse>.Failure(
                ErrorCode.TransportFailure, "Enter the HTTPS address of the DTele backend.");
        }

        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        CancellationToken ct = timeout.Token;
        try
        {
            HttpClient client = _httpClientFactory.CreateClient(BackendApiClient.HttpClientName);
            using HttpResponseMessage started = await client.PostAsync(new Uri(server, "api/v1/auth/dauth/start"), null, ct)
                .ConfigureAwait(false);
            if (!started.IsSuccessStatusCode)
            {
                return OperationResult<BackendAuthResponse>.Failure(
                    await BackendApiClient.ParseErrorAsync(started, ct).ConfigureAwait(false));
            }

            var attempt = await started.Content.ReadFromJsonAsync<DAuthAttempt>(BackendJson.SnakeCaseOptions, ct)
                .ConfigureAwait(false);
            if (attempt is null || string.IsNullOrWhiteSpace(attempt.Attempt) ||
                !Uri.TryCreate(attempt.SignInUrl, UriKind.Absolute, out Uri? signIn) ||
                signIn.Scheme != Uri.UriSchemeHttps || signIn.Authority != "dauth.debuggerstechnologies.com" ||
                !string.IsNullOrEmpty(signIn.UserInfo))
            {
                return OperationResult<BackendAuthResponse>.Failure(ErrorCode.TransportFailure, "DAuth returned an invalid sign-in link.");
            }

            openBrowser(signIn);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
            string? legacyPassword = null;
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                object body = legacyPassword is null
                    ? new { attempt = attempt.Attempt }
                    : new { attempt = attempt.Attempt, legacy_password = legacyPassword };
                using HttpResponseMessage completed = await client.PostAsJsonAsync(
                    new Uri(server, "api/v1/auth/dauth/complete"), body, ct).ConfigureAwait(false);
                legacyPassword = null;
                if (completed.StatusCode == HttpStatusCode.NoContent)
                {
                    continue;
                }
                if (!completed.IsSuccessStatusCode)
                {
                    AppError error = await BackendApiClient.ParseErrorAsync(completed, ct).ConfigureAwait(false);
                    if (requestLegacyPassword is not null &&
                        (error.Message.StartsWith("DAUTH_LEGACY_PASSWORD_REQUIRED:", StringComparison.Ordinal) ||
                         error.Message.StartsWith("DAUTH_LEGACY_PASSWORD_INVALID:", StringComparison.Ordinal)))
                    {
                        legacyPassword = await requestLegacyPassword(error.DisplayMessage, ct).ConfigureAwait(false);
                        continue;
                    }
                    return OperationResult<BackendAuthResponse>.Failure(error);
                }

                BackendAuthResponse? tokens = await completed.Content.ReadFromJsonAsync<BackendAuthResponse>(
                    BackendJson.SnakeCaseOptions, ct).ConfigureAwait(false);
                _dauthServer = server;
                return ApplyTokens(tokens);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return OperationResult<BackendAuthResponse>.Failure(ErrorCode.TransportFailure, "DAuth sign-in timed out.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not complete DAuth sign-in.");
        }
        finally
        {
            _refreshGate.Release();
        }
        return OperationResult<BackendAuthResponse>.Failure(ErrorCode.TransportFailure, "Could not complete DAuth sign-in.");
    }

    public async Task<bool> RestoreDAuthSessionAsync(CancellationToken cancellationToken = default)
    {
        Uri server = GetBaseUri();
        if (!OperatingSystem.IsWindows() || !CanUseDAuth(server))
        {
            return false;
        }

        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            string? saved = await Task.Run(() => OperatingSystem.IsWindows()
                ? WindowsRefreshTokenStore.Load(server) : null, timeout.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(saved))
            {
                return false;
            }
            _dauthServer = server;
            _refreshToken = saved;
            return (await AuthenticateInternalAsync(
                "api/v1/auth/refresh", new { refresh_token = saved }, timeout.Token).ConfigureAwait(false)).IsSuccess;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Saved DAuth session restore timed out.");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not restore the encrypted DAuth session.");
            return false;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private static bool CanUseDAuth(Uri server) =>
        string.IsNullOrEmpty(server.UserInfo) &&
        (server.Scheme == Uri.UriSchemeHttps || (server.Scheme == Uri.UriSchemeHttp && server.IsLoopback));

    private sealed record DAuthAttempt(string Attempt, string SignInUrl);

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
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? access;
        string? refresh;
        Uri server;
        try
        {
            access = _accessToken;
            refresh = _refreshToken;
            server = _dauthServer ?? GetBaseUri();
            ClearTokens(deleteSaved: true);
        }
        finally
        {
            _refreshGate.Release();
        }

        if (string.IsNullOrWhiteSpace(access))
        {
            return OperationResult.Success();
        }

        try
        {
            HttpClient client = _httpClientFactory.CreateClient(BackendApiClient.HttpClientName);
            Uri uri = new(server, "api/v1/auth/logout");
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
            Uri uri = new(_dauthServer ?? GetBaseUri(), path);
            using var req = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = JsonContent.Create(body, options: BackendJson.SnakeCaseOptions)
            };

            using HttpResponseMessage response = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (path.EndsWith("/refresh", StringComparison.Ordinal) &&
                    response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    ClearTokens(deleteSaved: true);
                }
                return OperationResult<BackendAuthResponse>.Failure(
                    await BackendApiClient.ParseErrorAsync(response, ct).ConfigureAwait(false));
            }

            BackendAuthResponse? parsed = await response.Content
                .ReadFromJsonAsync<BackendAuthResponse>(BackendJson.SnakeCaseOptions, ct)
                .ConfigureAwait(false);

            return ApplyTokens(parsed);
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

    private OperationResult<BackendAuthResponse> ApplyTokens(BackendAuthResponse? tokens)
    {
        if (tokens is null || tokens.User is null || string.IsNullOrWhiteSpace(tokens.AccessToken) ||
            string.IsNullOrWhiteSpace(tokens.RefreshToken))
        {
            return OperationResult<BackendAuthResponse>.Failure(ErrorCode.TransportFailure, "Empty authentication response.");
        }

        if (_dauthServer is not null && OperatingSystem.IsWindows())
        {
            WindowsRefreshTokenStore.Save(_dauthServer, tokens.RefreshToken);
        }
        bool changed = !IsAuthenticated || tokens.User.Id != _currentUser?.Id;
        _accessToken = tokens.AccessToken;
        _refreshToken = tokens.RefreshToken;
        _currentUser = tokens.User;
        _accessTokenExpiresAtUtc = _timeProvider.GetUtcNow().AddSeconds(tokens.ExpiresIn);
        if (changed)
        {
            AuthenticationChanged?.Invoke(this, true);
        }
        _logger.LogInformation("Authenticated backend account {UserId}", tokens.User.Id);
        return OperationResult<BackendAuthResponse>.Success(tokens);
    }

    private Uri GetBaseUri()
    {
        string raw = _settingsService.CurrentSettings.Sanitize().BackendBaseUrl;
        return Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri)
            ? uri
            : new Uri(AppSettings.DefaultBackendBaseUrl);
    }

    private void ClearTokens(bool deleteSaved = false)
    {
        bool wasAuth = IsAuthenticated;
        if (deleteSaved && _dauthServer is not null && OperatingSystem.IsWindows())
        {
            try
            {
                WindowsRefreshTokenStore.Delete(_dauthServer);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not remove the encrypted DAuth session.");
            }
        }
        _dauthServer = null;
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
