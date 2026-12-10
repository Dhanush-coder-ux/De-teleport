using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Services;
using RemoteX.Core.Errors;
using RemoteX.Core.Results;
using RemoteX.Domain.Entities;

namespace RemoteX.Backend.Services;

public sealed class BackendApiClient : IBackendApiClient
{
    public const string HttpClientName = "RemoteXBackend";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IBackendAuthenticationService _authService;
    private readonly ILogger<BackendApiClient> _logger;
    private readonly Lock _uriLock = new();
    private Uri _baseAddress;

    public BackendApiClient(
        IHttpClientFactory httpClientFactory,
        IBackendAuthenticationService authService,
        ISettingsService settingsService,
        ILogger<BackendApiClient> logger)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        string rawUrl = settingsService.CurrentSettings.Sanitize().BackendBaseUrl;
        _baseAddress = Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? parsed)
            ? parsed
            : new Uri(AppSettings.DefaultBackendBaseUrl);
    }

    public Uri BaseAddress
    {
        get { lock (_uriLock) return _baseAddress; }
    }

    public void SetBaseUrl(string baseUrl)
    {
        if (Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out Uri? parsed) &&
            (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
        {
            lock (_uriLock)
            {
                _baseAddress = parsed;
            }
        }
    }

    public async Task<OperationResult<TResponse>> SendAsync<TResponse>(
        HttpMethod method,
        string relativePath,
        object? jsonBody = null,
        string? bearerToken = null,
        bool retryOnUnauthorized = true,
        CancellationToken cancellationToken = default)
    {
        string? effectiveToken = bearerToken;
        bool usingUserToken = string.IsNullOrWhiteSpace(effectiveToken);
        if (usingUserToken)
        {
            OperationResult<string> tokenRes = await _authService.GetValidAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            if (tokenRes.IsFailure || string.IsNullOrWhiteSpace(tokenRes.Value))
            {
                return OperationResult<TResponse>.Failure(tokenRes.Error ?? new AppError(ErrorCode.TransportFailure, "Authentication required."));
            }
            effectiveToken = tokenRes.Value;
        }

        HttpResponseMessage? response = await ExecuteOnceAsync(method, relativePath, jsonBody, effectiveToken!, cancellationToken).ConfigureAwait(false);
        if (response is null)
        {
            return OperationResult<TResponse>.Failure(
                ErrorCode.TransportFailure,
                "Backend server unreachable.",
                $"Could not reach backend at {BaseAddress}. LAN Direct mode remains available.",
                isTransient: true);
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized && retryOnUnauthorized && usingUserToken)
        {
            response.Dispose();
            OperationResult<BackendAuthResponse> refreshed = await _authService.RefreshAsync(cancellationToken).ConfigureAwait(false);
            if (refreshed.IsSuccess && refreshed.Value is not null)
            {
                response = await ExecuteOnceAsync(method, relativePath, jsonBody, refreshed.Value.AccessToken, cancellationToken).ConfigureAwait(false);
                if (response is null)
                {
                    return OperationResult<TResponse>.Failure(
                        ErrorCode.TransportFailure,
                        "Backend unreachable on retry.",
                        "Backend server could not be reached.",
                        isTransient: true);
                }
            }
            else
            {
                return OperationResult<TResponse>.Failure(
                    ErrorCode.TransportFailure,
                    "Session expired.",
                    "Backend login session expired. Please sign in again.");
            }
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                AppError err = await ParseErrorAsync(response, cancellationToken).ConfigureAwait(false);
                return OperationResult<TResponse>.Failure(err);
            }

            try
            {
                TResponse? parsed = await response.Content.ReadFromJsonAsync<TResponse>(BackendJson.SnakeCaseOptions, cancellationToken).ConfigureAwait(false);
                if (parsed is null)
                {
                    return OperationResult<TResponse>.Failure(ErrorCode.TransportFailure, "Empty JSON response from backend.");
                }
                return OperationResult<TResponse>.Success(parsed);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to deserialize backend response from {Path}", relativePath);
                return OperationResult<TResponse>.Failure(ErrorCode.TransportFailure, "Invalid backend response format.");
            }
        }
    }

    public async Task<OperationResult> SendNoContentAsync(
        HttpMethod method,
        string relativePath,
        object? jsonBody = null,
        string? bearerToken = null,
        bool retryOnUnauthorized = true,
        CancellationToken cancellationToken = default)
    {
        string? effectiveToken = bearerToken;
        bool usingUserToken = string.IsNullOrWhiteSpace(effectiveToken);
        if (usingUserToken)
        {
            OperationResult<string> tokenRes = await _authService.GetValidAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            if (tokenRes.IsFailure || string.IsNullOrWhiteSpace(tokenRes.Value))
            {
                return OperationResult.Failure(tokenRes.Error ?? new AppError(ErrorCode.TransportFailure, "Authentication required."));
            }
            effectiveToken = tokenRes.Value;
        }

        HttpResponseMessage? response = await ExecuteOnceAsync(method, relativePath, jsonBody, effectiveToken!, cancellationToken).ConfigureAwait(false);
        if (response is null)
        {
            return OperationResult.Failure(ErrorCode.TransportFailure, "Backend unreachable.", isTransient: true);
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized && retryOnUnauthorized && usingUserToken)
        {
            response.Dispose();
            OperationResult<BackendAuthResponse> refreshed = await _authService.RefreshAsync(cancellationToken).ConfigureAwait(false);
            if (refreshed.IsSuccess && refreshed.Value is not null)
            {
                response = await ExecuteOnceAsync(method, relativePath, jsonBody, refreshed.Value.AccessToken, cancellationToken).ConfigureAwait(false);
                if (response is null)
                {
                    return OperationResult.Failure(ErrorCode.TransportFailure, "Backend unreachable.", isTransient: true);
                }
            }
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                return OperationResult.Failure(await ParseErrorAsync(response, cancellationToken).ConfigureAwait(false));
            }
            return OperationResult.Success();
        }
    }

    private async Task<HttpResponseMessage?> ExecuteOnceAsync(
        HttpMethod method,
        string relativePath,
        object? jsonBody,
        string bearerToken,
        CancellationToken cancellationToken)
    {
        try
        {
            HttpClient client = _httpClientFactory.CreateClient(HttpClientName);
            Uri targetUri = new(BaseAddress, relativePath.TrimStart('/'));
            using var req = new HttpRequestMessage(method, targetUri);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            if (jsonBody is not null)
            {
                req.Content = JsonContent.Create(jsonBody, options: BackendJson.SnakeCaseOptions);
            }
            return await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Backend HTTP call failed for {Method} {Path}", method, relativePath);
            return null;
        }
    }

    internal static async Task<AppError> ParseErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string raw = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("error", out JsonElement errElem))
            {
                string code = errElem.TryGetProperty("code", out JsonElement c) ? c.GetString() ?? "BACKEND_ERROR" : "BACKEND_ERROR";
                string msg = errElem.TryGetProperty("message", out JsonElement m) ? m.GetString() ?? "Backend request failed." : "Backend request failed.";
                return new AppError(ErrorCode.TransportFailure, $"{code}: {msg}", msg);
            }
        }
        catch
        {
            // Ignore unparseable body
        }

        return new AppError(ErrorCode.TransportFailure, $"HTTP {(int)response.StatusCode}", $"Backend returned HTTP {(int)response.StatusCode}.");
    }
}
