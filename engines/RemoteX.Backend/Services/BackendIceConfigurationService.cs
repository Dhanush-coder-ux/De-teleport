using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Engines;
using RemoteX.Contracts.Services;
using RemoteX.Core.Errors;
using RemoteX.Core.Results;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;

namespace RemoteX.Backend.Services;

/// <summary>
/// Retrieves time-limited STUN/TURN ICE configurations from <c>POST /api/v1/ice-servers</c>,
/// refreshes expiring credentials safely, falls back to local LAN/STUN settings without mutating user preferences,
/// and never logs TURN usernames or credentials.
/// </summary>
public sealed class BackendIceConfigurationService : IIceConfigurationService
{
    private static readonly TimeSpan RefreshSafetyMargin = TimeSpan.FromSeconds(30);

    private readonly IBackendApiClient _apiClient;
    private readonly IBackendAuthenticationService _authService;
    private readonly IBackendDeviceService _deviceService;
    private readonly ISettingsService _settingsService;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BackendIceConfigurationService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private BackendIceServersResponseDto? _cached;
    private Guid? _cachedForSessionId;

    public BackendIceConfigurationService(
        IBackendApiClient apiClient,
        IBackendAuthenticationService authService,
        IBackendDeviceService deviceService,
        ISettingsService settingsService,
        TimeProvider timeProvider,
        ILogger<BackendIceConfigurationService> logger)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _deviceService = deviceService ?? throw new ArgumentNullException(nameof(deviceService));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public BackendIceServersResponseDto? CachedConfiguration => _cached;

    public async Task<OperationResult<BackendIceServersResponseDto>> GetDynamicIceServersAsync(
        Guid? sessionId = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (!forceRefresh &&
                _cached is not null &&
                _cachedForSessionId == sessionId &&
                _cached.ExpiresAt > now.Add(RefreshSafetyMargin))
            {
                return OperationResult<BackendIceServersResponseDto>.Success(_cached);
            }

            if (!_authService.IsAuthenticated && !_deviceService.HasDeviceToken)
            {
                return OperationResult<BackendIceServersResponseDto>.Failure(
                    ErrorCode.TransportFailure,
                    "Backend authentication required for dynamic ICE retrieval.");
            }

            AppSettings settings = _settingsService.CurrentSettings.Sanitize();
            string? bearer = null;
            if (_deviceService.HasDeviceToken)
            {
                OperationResult<string> devTok = await _deviceService.GetValidDeviceTokenAsync(cancellationToken).ConfigureAwait(false);
                if (devTok.IsSuccess)
                {
                    bearer = devTok.Value;
                }
            }

            var body = new
            {
                device_id = _deviceService.CurrentDevice?.Id,
                session_id = sessionId,
                include_tls = settings.PreferTurnTls
            };

            OperationResult<BackendIceServersResponseDto> res = await _apiClient.SendAsync<BackendIceServersResponseDto>(
                HttpMethod.Post,
                "api/v1/ice-servers",
                jsonBody: body,
                bearerToken: bearer,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (res.IsFailure || res.Value is null)
            {
                _logger.LogWarning("Dynamic ICE configuration request failed ({Message}); fallback policy may apply.", res.Error?.Message);
                return OperationResult<BackendIceServersResponseDto>.Failure(res.Error!);
            }

            if (res.Value.ExpiresAt <= now)
            {
                _logger.LogWarning("Rejected already-expired ICE credential payload from backend.");
                return OperationResult<BackendIceServersResponseDto>.Failure(
                    ErrorCode.TransportFailure,
                    "Received expired ICE credentials from backend.");
            }

            _cached = res.Value;
            _cachedForSessionId = sessionId;
            _logger.LogInformation(
                "Retrieved dynamic ICE configuration (ServerEntries={Count}, TurnEnabled={TurnEnabled}, TtlSec={Ttl})",
                res.Value.IceServers.Count,
                res.Value.TurnEnabled,
                res.Value.TtlSeconds);
            return res;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<IceServerConfiguration>> ResolveSessionIceServersAsync(
        Guid? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        AppSettings settings = _settingsService.CurrentSettings.Sanitize();
        if (settings.IceFallbackStrategy == IceFallbackStrategy.LanDirectOnly)
        {
            return BuildStaticFallback(settings, includeTurn: false);
        }

        bool canQueryBackend = _deviceService.HasDeviceToken || _authService.IsAuthenticated;
        bool forceRelay = settings.IceFallbackStrategy == IceFallbackStrategy.PreferTurnRelay;

        if (canQueryBackend && settings.EnableTurnFallback)
        {
            OperationResult<BackendIceServersResponseDto> dynamic = await GetDynamicIceServersAsync(
                sessionId, forceRefresh: true, cancellationToken).ConfigureAwait(false);
            if (dynamic.IsSuccess && dynamic.Value is not null)
            {
                return ConvertToConfigurations(dynamic.Value, forceRelay);
            }
        }

        return BuildStaticFallback(settings, includeTurn: settings.EnableTurnFallback, forceRelay: forceRelay);
    }

    public void ClearCache()
    {
        _cached = null;
        _cachedForSessionId = null;
    }

    internal static IReadOnlyList<IceServerConfiguration> ConvertToConfigurations(
        BackendIceServersResponseDto dto,
        bool forceRelayOnly = false)
    {
        var result = new List<IceServerConfiguration>(dto.IceServers.Count);
        foreach (BackendIceServerEntryDto entry in dto.IceServers)
        {
            IReadOnlyList<string> validUrls = entry.Urls
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Select(u => u.Trim())
                .ToArray();
            if (validUrls.Count == 0)
            {
                continue;
            }

            result.Add(new IceServerConfiguration(
                validUrls,
                string.IsNullOrWhiteSpace(entry.Username) ? null : entry.Username,
                string.IsNullOrWhiteSpace(entry.Credential) ? null : entry.Credential,
                ForceRelayOnly: forceRelayOnly));
        }
        return result;
    }

    private static IReadOnlyList<IceServerConfiguration> BuildStaticFallback(
        AppSettings settings,
        bool includeTurn,
        bool forceRelay = false)
    {
        var list = new List<IceServerConfiguration>();
        if (!string.IsNullOrWhiteSpace(settings.StunServerUrl))
        {
            list.Add(new IceServerConfiguration([settings.StunServerUrl], ForceRelayOnly: forceRelay));
        }

        if (includeTurn && !string.IsNullOrWhiteSpace(settings.TurnServerUrl))
        {
            list.Add(new IceServerConfiguration(
                [settings.TurnServerUrl],
                string.IsNullOrWhiteSpace(settings.TurnUsername) ? null : settings.TurnUsername,
                string.IsNullOrWhiteSpace(settings.TurnCredential) ? null : settings.TurnCredential,
                ForceRelayOnly: forceRelay));
        }

        return list;
    }
}
