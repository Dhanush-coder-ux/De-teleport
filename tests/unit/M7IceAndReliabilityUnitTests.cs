using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RemoteX.Backend.Services;
using RemoteX.Contracts.Engines;
using RemoteX.Contracts.Services;
using RemoteX.Core.Results;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class M7IceAndReliabilityUnitTests
{
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FakeSettingsService(AppSettings initial) : ISettingsService
    {
        public AppSettings CurrentSettings { get; private set; } = initial;
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task<OperationResult<AppSettings>> LoadAsync(CancellationToken ct = default) => Task.FromResult(OperationResult<AppSettings>.Success(CurrentSettings));
        public Task<OperationResult<AppSettings>> UpdateAsync(Func<AppSettings, AppSettings> updater, CancellationToken ct = default)
        {
            CurrentSettings = updater(CurrentSettings);
            return Task.FromResult(OperationResult<AppSettings>.Success(CurrentSettings));
        }
        public Task<OperationResult<AppSettings>> ResetToDefaultsAsync(CancellationToken ct = default)
            => Task.FromResult(OperationResult<AppSettings>.Success(AppSettings.CreateDefaults()));
    }

    [Fact]
    public async Task IceConfigurationService_RetrievesParsesMultipleUrls_RefreshesNearExpiry_AndRedactsCredentialsFromLogs()
    {
        int iceCalls = 0;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        const string secretUser = "1796400000:device-xyz";
        const string secretCred = "VerySecretHmacBase64CredentialValue=";

        var handler = new StubHttpMessageHandler(req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/v1/auth/login", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    access_token = "user-access",
                    refresh_token = "user-refresh",
                    token_type = "Bearer",
                    expires_in = 900,
                    user = new { id = Guid.NewGuid(), email = "m7@example.com", is_active = true, created_at = now }
                });
            }

            if (path.EndsWith("/api/v1/ice-servers", StringComparison.Ordinal))
            {
                iceCalls++;
                DateTimeOffset exp = iceCalls == 1 ? now.AddSeconds(10) : now.AddMinutes(10);
                return JsonResponse(HttpStatusCode.OK, new
                {
                    ice_servers = new object[]
                    {
                        new { urls = new[] { "stun:127.0.0.1:3478", "stun:stun.l.google.com:19302" }, username = (string?)null, credential = (string?)null },
                        new { urls = new[] { "turn:127.0.0.1:3478?transport=udp", "turn:127.0.0.1:3478?transport=tcp", "turns:turn.example.com:5349?transport=tcp" }, username = secretUser, credential = secretCred }
                    },
                    ttl_seconds = 600,
                    expires_at = exp,
                    realm = "remotex.local",
                    turn_enabled = true
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var factory = new StubHttpClientFactory(handler);
        var settings = new FakeSettingsService(AppSettings.CreateDefaults() with
        {
            SignalingMode = SignalingConnectionMode.CentralizedBackend,
            IceFallbackStrategy = IceFallbackStrategy.AutoDirectWithTurnFallback
        });
        var auth = new BackendAuthenticationService(factory, settings, TimeProvider.System, new CapturingLogger<BackendAuthenticationService>());
        var api = new BackendApiClient(factory, auth, settings, new CapturingLogger<BackendApiClient>());
        var dev = new BackendDeviceService(api, factory, TimeProvider.System, new CapturingLogger<BackendDeviceService>());
        var iceLogger = new CapturingLogger<BackendIceConfigurationService>();
        var ice = new BackendIceConfigurationService(api, auth, dev, settings, TimeProvider.System, iceLogger);

        Assert.True((await auth.LoginAsync("m7@example.com", "StrongPassword#2026")).IsSuccess);

        // First call returns short TTL (10s <= 30s safety margin), second call refreshes automatically
        var res1 = await ice.GetDynamicIceServersAsync(Guid.NewGuid());
        Assert.True(res1.IsSuccess);
        var res2 = await ice.GetDynamicIceServersAsync(res1.IsSuccess ? null : null);
        Assert.True(res2.IsSuccess);
        Assert.Equal(2, iceCalls);

        IReadOnlyList<IceServerConfiguration> parsed = BackendIceConfigurationService.ConvertToConfigurations(res2.Value!);
        Assert.Equal(2, parsed.Count);
        Assert.Contains("turn:127.0.0.1:3478?transport=udp", parsed[1].Urls);
        Assert.Contains("turn:127.0.0.1:3478?transport=tcp", parsed[1].Urls);
        Assert.Contains("turns:turn.example.com:5349?transport=tcp", parsed[1].Urls);
        Assert.Equal(secretUser, parsed[1].Username);
        Assert.Equal(secretCred, parsed[1].Credential);

        // Credentials & usernames must NEVER appear in logs
        Assert.DoesNotContain(iceLogger.Messages, m => m.Contains(secretCred, StringComparison.Ordinal) || m.Contains(secretUser, StringComparison.Ordinal));
    }

    [Fact]
    public async Task IceConfigurationService_PreservesLanDirectFallback_AndRejectsExpiredPayload()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var handler = new StubHttpMessageHandler(req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/v1/auth/login", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    access_token = "a",
                    refresh_token = "r",
                    token_type = "Bearer",
                    expires_in = 900,
                    user = new { id = Guid.NewGuid(), email = "u@example.com", is_active = true, created_at = now }
                });
            }

            return JsonResponse(HttpStatusCode.OK, new
            {
                ice_servers = Array.Empty<object>(),
                ttl_seconds = 60,
                expires_at = now.AddSeconds(-30), // Already expired
                realm = "remotex.local",
                turn_enabled = false
            });
        });

        var factory = new StubHttpClientFactory(handler);
        var settings = new FakeSettingsService(AppSettings.CreateDefaults() with
        {
            IceFallbackStrategy = IceFallbackStrategy.LanDirectOnly,
            StunServerUrl = "stun:stun.l.google.com:19302"
        });
        var auth = new BackendAuthenticationService(factory, settings, TimeProvider.System, new CapturingLogger<BackendAuthenticationService>());
        var api = new BackendApiClient(factory, auth, settings, new CapturingLogger<BackendApiClient>());
        var dev = new BackendDeviceService(api, factory, TimeProvider.System, new CapturingLogger<BackendDeviceService>());
        var ice = new BackendIceConfigurationService(api, auth, dev, settings, TimeProvider.System, new CapturingLogger<BackendIceConfigurationService>());

        await auth.LoginAsync("u@example.com", "StrongPassword#2026");

        // LanDirectOnly does not query TURN backend and keeps local STUN untouched
        IReadOnlyList<IceServerConfiguration> lanOnly = await ice.ResolveSessionIceServersAsync();
        Assert.Single(lanOnly);
        Assert.False(lanOnly[0].ForceRelayOnly);

        // Expired credential payload from backend is rejected
        var expiredRes = await ice.GetDynamicIceServersAsync(forceRefresh: true);
        Assert.True(expiredRes.IsFailure);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode code, object payload) =>
        new(code)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
}
