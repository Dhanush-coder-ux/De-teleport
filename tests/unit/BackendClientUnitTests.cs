using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteX.Backend.Services;
using RemoteX.Backend.Signaling;
using RemoteX.Contracts.Engines;
using RemoteX.Contracts.Services;
using RemoteX.Core.Results;
using RemoteX.Domain.Entities;
using RemoteX.Domain.Enums;
using Xunit;

namespace RemoteX.UnitTests;

public sealed class BackendClientUnitTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        public AppSettings CurrentSettings { get; private set; } = AppSettings.CreateDefaults();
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
    public void AppSettings_DefaultsToLanDirectMode_PreservingOfflineAndLanWorkflows()
    {
        var defaults = AppSettings.CreateDefaults().Sanitize();
        Assert.Equal(SignalingConnectionMode.LanDirect, defaults.SignalingMode);
        Assert.Equal("https://api.dtele.debuggerstechnologies.com", defaults.BackendBaseUrl);
    }

    [Fact]
    public async Task BackendApiClient_RefreshesTokenOn401_AndFailsGracefullyWhenOffline()
    {
        int devicesCalls = 0;
        var handler = new StubHttpMessageHandler(req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/v1/auth/login", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    access_token = "acc-1",
                    refresh_token = "ref-1",
                    token_type = "Bearer",
                    expires_in = 900,
                    user = new { id = Guid.NewGuid(), email = "u@example.com", is_active = true, created_at = DateTimeOffset.UtcNow }
                });
            }

            if (path.EndsWith("/api/v1/auth/refresh", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    access_token = "acc-2",
                    refresh_token = "ref-2",
                    token_type = "Bearer",
                    expires_in = 900,
                    user = new { id = Guid.NewGuid(), email = "u@example.com", is_active = true, created_at = DateTimeOffset.UtcNow }
                });
            }

            if (path.EndsWith("/api/v1/devices", StringComparison.Ordinal))
            {
                devicesCalls++;
                if (devicesCalls == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent("{\"error\":{\"code\":\"TOKEN_INVALID\",\"message\":\"expired\"}}", Encoding.UTF8, "application/json")
                    };
                }

                Assert.Equal("acc-2", req.Headers.Authorization?.Parameter);
                return JsonResponse(HttpStatusCode.OK, Array.Empty<object>());
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var factory = new StubHttpClientFactory(handler);
        var settings = new FakeSettingsService();
        var auth = new BackendAuthenticationService(factory, settings, TimeProvider.System, NullLogger<BackendAuthenticationService>.Instance);
        var api = new BackendApiClient(factory, auth, settings, NullLogger<BackendApiClient>.Instance);

        var login = await auth.LoginAsync("u@example.com", "StrongPassword#2026");
        Assert.True(login.IsSuccess);

        var devices = await api.SendAsync<List<BackendDeviceDto>>(HttpMethod.Get, "api/v1/devices");
        Assert.True(devices.IsSuccess);
        Assert.Equal(2, devicesCalls);

        // Verify graceful failure when server is unreachable (never blocks LAN mode)
        var brokenFactory = new StubHttpClientFactory(new StubHttpMessageHandler(_ => throw new HttpRequestException("Connection refused")));
        var offlineApi = new BackendApiClient(brokenFactory, auth, settings, NullLogger<BackendApiClient>.Instance);
        var failed = await offlineApi.SendAsync<List<BackendDeviceDto>>(HttpMethod.Get, "api/v1/devices");
        Assert.True(failed.IsFailure);
    }

    [Fact]
    public async Task BackendSignalingChannel_BuffersEarlyOfferAndIceUntilReplayPendingSignals()
    {
        var sessionId = Guid.NewGuid();
        var factory = new StubHttpClientFactory(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        var settings = new FakeSettingsService();
        var auth = new BackendAuthenticationService(factory, settings, TimeProvider.System, NullLogger<BackendAuthenticationService>.Instance);
        var api = new BackendApiClient(factory, auth, settings, NullLogger<BackendApiClient>.Instance);
        var dev = new BackendDeviceService(api, factory, TimeProvider.System, NullLogger<BackendDeviceService>.Instance);
        await using var client = new BackendSignalingClient(api, dev, NullLoggerFactory.Instance);

        ISignalingChannel channel = client.CreateSessionChannel(sessionId);
        var concrete = Assert.IsType<BackendSignalingChannel>(channel);
        concrete.DispatchOrBufferOffer("v=0 early offer");
        concrete.DispatchOrBufferCandidate(new IceCandidateInfo("candidate:1 host", "0", 0));

        string? receivedOffer = null;
        IceCandidateInfo? receivedIce = null;
        channel.OfferSdpReceived += (_, s) => receivedOffer = s;
        channel.IceCandidateReceived += (_, c) => receivedIce = c;

        channel.ReplayPendingSignals();
        Assert.Equal("v=0 early offer", receivedOffer);
        Assert.NotNull(receivedIce);
        Assert.Equal("candidate:1 host", receivedIce!.Candidate);
        await channel.DisposeAsync();
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode code, object payload) =>
        new(code)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
}
