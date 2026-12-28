using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Orchestration.Temporal;
using ControlPlane.Api.Features.Orchestration.Temporal.Auth;
using ControlPlane.Api.Storage;
using EFCore.NamingConventions;
using ControlPlane.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

public class TemporalAuthAndHealthTests
{
    private sealed record CapturedRequest(
        Uri? RequestUri,
        string? AuthorizationScheme,
        string? AuthorizationParameter,
        string Body);

    private class MockHttpMessageHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public HttpRequestMessage? LastRequest { get; private set; }
        public List<CapturedRequest> CapturedRequests { get; } = [];
        private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _responder;

        public MockHttpMessageHandler(HttpResponseMessage response)
            : this((_, _) => response)
        {
        }

        public MockHttpMessageHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastRequest = request;
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            CapturedRequests.Add(new CapturedRequest(
                request.RequestUri,
                request.Headers.Authorization?.Scheme,
                request.Headers.Authorization?.Parameter,
                body));
            return _responder(request, CallCount);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    [Fact]
    public async Task TemporalOAuth2TokenProvider_WhenAuthDisabled_ReturnsNull()
    {
        var options = Options.Create(new TemporalOptions
        {
            Auth = new TemporalAuthOptions { Enabled = false }
        });

        var provider = new TemporalOAuth2TokenProvider(
            new HttpClient(),
            options,
            NullLogger<TemporalOAuth2TokenProvider>.Instance);

        var token = await provider.GetAccessTokenAsync();
        Assert.Null(token);
    }

    [Fact]
    public async Task TemporalOAuth2TokenProvider_WhenAuthEnabled_FetchesTokenAndCachesResponse()
    {
        var jsonPayload = JsonSerializer.Serialize(new
        {
            access_token = "mock-oauth2-m2m-token-12345",
            token_type = "Bearer",
            expires_in = 3600
        });

        var mockHandler = new MockHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        });

        var httpClient = new HttpClient(mockHandler);
        var options = Options.Create(new TemporalOptions
        {
            Auth = new TemporalAuthOptions
            {
                Enabled = true,
                TokenUrl = "https://auth.homelab.local/oauth/v2/token",
                ClientId = "client-id-abc",
                ClientSecret = "client-secret-xyz",
                Scopes = "openid"
            }
        });

        var provider = new TemporalOAuth2TokenProvider(
            httpClient,
            options,
            NullLogger<TemporalOAuth2TokenProvider>.Instance);

        // First call should execute HTTP request
        var token1 = await provider.GetAccessTokenAsync();
        Assert.Equal("mock-oauth2-m2m-token-12345", token1);
        Assert.Equal(1, mockHandler.CallCount);

        // Second call within expiry should return cached token without second HTTP request
        var token2 = await provider.GetAccessTokenAsync();
        Assert.Equal("mock-oauth2-m2m-token-12345", token2);
        Assert.Equal(1, mockHandler.CallCount);
    }

    [Fact]
    public async Task TemporalHealthCheck_WhenTemporalDisabled_ReturnsHealthy()
    {
        var options = Options.Create(new TemporalOptions { Enabled = false });
        var healthCheck = new TemporalHealthCheck(
            options,
            NullLogger<TemporalHealthCheck>.Instance,
            client: null);

        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Contains("disabled", result.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TemporalHealthCheck_WhenClientMissing_ReturnsUnhealthy()
    {
        var options = Options.Create(new TemporalOptions
        {
            Enabled = true,
            Address = "localhost:7233",
            Namespace = "homelab-manager"
        });

        var healthCheck = new TemporalHealthCheck(
            options,
            NullLogger<TemporalHealthCheck>.Instance,
            client: null);

        var result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("not registered", result.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TemporalOAuth2TokenProvider_TrimsWhitespaceAndNewlinesFromCredentials()
    {
        var jsonPayload = JsonSerializer.Serialize(new
        {
            access_token = "trimmed-token",
            token_type = "Bearer",
            expires_in = 3600
        });

        var mockHandler = new MockHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        });

        var options = Options.Create(new TemporalOptions
        {
            Auth = new TemporalAuthOptions
            {
                Enabled = true,
                TokenUrl = "  https://auth.homelab.local/oauth/v2/token\r\n",
                ClientId = "  my-client-id\n",
                ClientSecret = "\tmy-client-secret\r\n",
                Scopes = " openid profile \n"
            }
        });

        var provider = new TemporalOAuth2TokenProvider(
            new HttpClient(mockHandler),
            options,
            NullLogger<TemporalOAuth2TokenProvider>.Instance);

        var token = await provider.GetAccessTokenAsync();

        Assert.Equal("trimmed-token", token);
        Assert.Equal(1, mockHandler.CallCount);

        var sent = mockHandler.CapturedRequests.Single();
        Assert.Equal("https://auth.homelab.local/oauth/v2/token", sent.RequestUri?.ToString());
        Assert.Contains("client_id=my-client-id", sent.Body);
        Assert.Contains("client_secret=my-client-secret", sent.Body);
        Assert.Contains("scope=openid+profile", sent.Body);
        Assert.DoesNotContain("%0A", sent.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("%0D", sent.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TemporalOAuth2TokenProvider_WhenClientSecretEmpty_ReturnsNullWithoutHttpCalls()
    {
        var mockHandler = new MockHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK));
        var logger = new CapturingLogger<TemporalOAuth2TokenProvider>();

        var options = Options.Create(new TemporalOptions
        {
            Auth = new TemporalAuthOptions
            {
                Enabled = true,
                TokenUrl = "https://auth.homelab.local/oauth/v2/token",
                ClientId = "my-client-id",
                ClientSecret = "   \n"
            }
        });

        var provider = new TemporalOAuth2TokenProvider(
            new HttpClient(mockHandler),
            options,
            logger);

        var token = await provider.GetAccessTokenAsync();

        Assert.Null(token);
        Assert.Equal(0, mockHandler.CallCount);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("Temporal__Auth__ClientSecret"));
    }

    [Fact]
    public async Task TemporalOAuth2TokenProvider_WhenPostReturnsInvalidClient_FallsBackToBasicAuthAndRemembersIt()
    {
        var mockHandler = new MockHttpMessageHandler((req, call) =>
        {
            if (call == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":\"invalid_client\"}", Encoding.UTF8, "application/json")
                };
            }

            if (call == 2)
            {
                // Short expiry (< 60s refresh buffer) so the subsequent call triggers a fresh request
                var payload = JsonSerializer.Serialize(new
                {
                    access_token = "basic-auth-token-1",
                    token_type = "Bearer",
                    expires_in = 30
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
            }

            var payload2 = JsonSerializer.Serialize(new
            {
                access_token = "basic-auth-token-2",
                token_type = "Bearer",
                expires_in = 3600
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload2, Encoding.UTF8, "application/json")
            };
        });

        var options = Options.Create(new TemporalOptions
        {
            Auth = new TemporalAuthOptions
            {
                Enabled = true,
                TokenUrl = "https://auth.homelab.local/oauth/v2/token",
                ClientId = "client-basic",
                ClientSecret = "secret-basic",
                Scopes = "openid"
            }
        });

        var provider = new TemporalOAuth2TokenProvider(
            new HttpClient(mockHandler),
            options,
            NullLogger<TemporalOAuth2TokenProvider>.Instance);

        var expectedBasic = Convert.ToBase64String(Encoding.UTF8.GetBytes("client-basic:secret-basic"));

        var token1 = await provider.GetAccessTokenAsync();
        Assert.Equal("basic-auth-token-1", token1);
        Assert.Equal(2, mockHandler.CallCount);

        // Request 1 was client_secret_post
        var req1 = mockHandler.CapturedRequests[0];
        Assert.Null(req1.AuthorizationScheme);
        Assert.Contains("client_id=client-basic", req1.Body);
        Assert.Contains("client_secret=secret-basic", req1.Body);

        // Request 2 fell back to client_secret_basic without credentials in form body
        var req2 = mockHandler.CapturedRequests[1];
        Assert.Equal("Basic", req2.AuthorizationScheme);
        Assert.Equal(expectedBasic, req2.AuthorizationParameter);
        Assert.Contains("grant_type=client_credentials", req2.Body);
        Assert.Contains("scope=openid", req2.Body);
        Assert.DoesNotContain("client_id=", req2.Body);
        Assert.DoesNotContain("client_secret=", req2.Body);

        // Subsequent fetch should immediately use Basic auth without retrying client_secret_post
        var token2 = await provider.GetAccessTokenAsync();
        Assert.Equal("basic-auth-token-2", token2);
        Assert.Equal(3, mockHandler.CallCount);

        var req3 = mockHandler.CapturedRequests[2];
        Assert.Equal("Basic", req3.AuthorizationScheme);
        Assert.Equal(expectedBasic, req3.AuthorizationParameter);
        Assert.DoesNotContain("client_id=", req3.Body);
        Assert.DoesNotContain("client_secret=", req3.Body);
    }

    [Fact]
    public void AddTemporalOrchestration_TrimsAuthOptions_AndTagsHealthCheckAsDependencies()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Temporal:Enabled"] = "true",
                ["Temporal:Address"] = "localhost:7233",
                ["Temporal:Auth:Enabled"] = "true",
                ["Temporal:Auth:ClientId"] = "  svc-client\n",
                ["Temporal:Auth:ClientSecret"] = "  svc-secret\r\n",
                ["Temporal:Auth:TokenUrl"] = " https://auth.homelab.local/token \n"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTemporalOrchestration(config);

        using var sp = services.BuildServiceProvider();
        var temporalOptions = sp.GetRequiredService<IOptions<TemporalOptions>>().Value;
        Assert.Equal("svc-client", temporalOptions.Auth.ClientId);
        Assert.Equal("svc-secret", temporalOptions.Auth.ClientSecret);
        Assert.Equal("https://auth.homelab.local/token", temporalOptions.Auth.TokenUrl);

        var hcOptions = sp.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value;
        var temporalCheck = Assert.Single(hcOptions.Registrations, r => r.Name == "temporal");
        Assert.Contains("dependencies", temporalCheck.Tags);
        Assert.DoesNotContain("ready", temporalCheck.Tags);
    }

    [Fact]
    public async Task AgentHeartbeatHandler_ThrottlesHostnameMismatchWarnings_AndResetsWhenMatched()
    {
        await using var connection = SharedTestPostgres.CreateDatabase();
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddDbContext<ControlPlaneDbContext>(o =>
            o.UseNpgsql(connection.ConnectionString).UseSnakeCaseNamingConvention());
        using var sp = services.BuildServiceProvider();

        var hostId = Guid.NewGuid();
        using (var initScope = sp.CreateScope())
        {
            var db = initScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Hosts.Add(new HostEntity
            {
                Id = hostId,
                Hostname = "network-host-linux",
                IpAddress = "10.0.0.50",
                OsFamily = "linux_ubuntu",
                TargetType = "baremetal"
            });
            await db.SaveChangesAsync();
        }

        var logger = new CapturingLogger<AgentHeartbeatHandler>();
        var connectionManager = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);
        var handler = new AgentHeartbeatHandler(
            sp.GetRequiredService<IServiceScopeFactory>(),
            connectionManager,
            logger,
            TimeSpan.FromHours(1));

        var mismatchMsg = new AgentHeartbeatMessage
        {
            Hostname = "different-hostname",
            AgentVersion = "1.0.0"
        };

        // First mismatched heartbeat logs Warning
        await handler.HandleHeartbeatAsync(hostId, mismatchMsg);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Agent hostname mismatch"));

        // Immediate second mismatched heartbeat is throttled to Debug (no second Warning)
        await handler.HandleHeartbeatAsync(hostId, mismatchMsg);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Agent hostname mismatch"));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Debug && e.Message.Contains("Agent hostname mismatch"));

        // Matching heartbeat clears throttle state so a future mismatch warns again
        await handler.HandleHeartbeatAsync(hostId, new AgentHeartbeatMessage
        {
            Hostname = "network-host-linux",
            AgentVersion = "1.0.0"
        });
        await handler.HandleHeartbeatAsync(hostId, mismatchMsg);
        Assert.Equal(2, logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("Agent hostname mismatch")));
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    [Fact]
    public async Task TemporalOAuth2TokenProvider_WhenInvalidClientPersists_AppliesExponentialBackoffAndResetsOnSuccess()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 1, 0, 0, TimeSpan.Zero));
        var shouldSucceed = false;

        var mockHandler = new MockHttpMessageHandler((_, _) =>
        {
            if (shouldSucceed)
            {
                var payload = JsonSerializer.Serialize(new
                {
                    access_token = "recovered-token",
                    token_type = "Bearer",
                    expires_in = 3600
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("{\"error\":\"invalid_client\"}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new CapturingLogger<TemporalOAuth2TokenProvider>();
        var options = Options.Create(new TemporalOptions
        {
            Auth = new TemporalAuthOptions
            {
                Enabled = true,
                TokenUrl = "https://auth.homelab.local/oauth/v2/token",
                ClientId = "bad-client",
                ClientSecret = "bad-secret",
                Scopes = "openid"
            }
        });

        var provider = new TemporalOAuth2TokenProvider(new HttpClient(mockHandler), options, logger, clock);

        // Failure 1 -> triggers post + basic (2 calls), sets 2m backoff
        Assert.Null(await provider.GetAccessTokenAsync());
        Assert.Equal(2, mockHandler.CallCount);
        Assert.Equal(1, logger.Entries.Count(e => e.Level == LogLevel.Error));

        // 1m later: still in backoff -> 0 extra HTTP calls, 0 extra Error logs
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(await provider.GetAccessTokenAsync());
        Assert.Equal(2, mockHandler.CallCount);
        Assert.Equal(1, logger.Entries.Count(e => e.Level == LogLevel.Error));

        // 2m total: retry allowed -> Failure 2 -> sets 5m backoff
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(await provider.GetAccessTokenAsync());
        Assert.Equal(4, mockHandler.CallCount);
        Assert.Equal(2, logger.Entries.Count(e => e.Level == LogLevel.Error));

        // 3m later (inside 5m backoff): skipped
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Null(await provider.GetAccessTokenAsync());
        Assert.Equal(4, mockHandler.CallCount);

        // After 5m: succeeds and resets backoff
        clock.Advance(TimeSpan.FromMinutes(2));
        shouldSucceed = true;
        var token = await provider.GetAccessTokenAsync();
        Assert.Equal("recovered-token", token);
        Assert.Equal(5, mockHandler.CallCount);
    }

    [Fact]
    public async Task TemporalOAuth2TokenProvider_BasicAuth_UrlEncodesSpecialCharactersPerRfc6749()
    {
        var mockHandler = new MockHttpMessageHandler((_, call) =>
        {
            if (call == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":\"invalid_client\"}", Encoding.UTF8, "application/json")
                };
            }

            var payload = JsonSerializer.Serialize(new
            {
                access_token = "encoded-basic-token",
                token_type = "Bearer",
                expires_in = 3600
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
        });

        var options = Options.Create(new TemporalOptions
        {
            Auth = new TemporalAuthOptions
            {
                Enabled = true,
                TokenUrl = "https://auth.homelab.local/oauth/v2/token",
                ClientId = "svc:client+1",
                ClientSecret = "sec/ret+val%20==",
                Scopes = "openid"
            }
        });

        var provider = new TemporalOAuth2TokenProvider(
            new HttpClient(mockHandler),
            options,
            NullLogger<TemporalOAuth2TokenProvider>.Instance);

        var token = await provider.GetAccessTokenAsync();
        Assert.Equal("encoded-basic-token", token);

        var expected = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            $"{Uri.EscapeDataString("svc:client+1")}:{Uri.EscapeDataString("sec/ret+val%20==")}"));
        Assert.Equal("Basic", mockHandler.CapturedRequests[1].AuthorizationScheme);
        Assert.Equal(expected, mockHandler.CapturedRequests[1].AuthorizationParameter);
    }

    [Fact]
    public void AddTemporalOrchestration_IgnoresGenericSecretConfigKey()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Temporal:Enabled"] = "true",
                ["Temporal:Address"] = "localhost:7233",
                ["Temporal:Auth:Enabled"] = "true",
                ["Temporal:Auth:ClientId"] = "svc-client",
                ["Temporal:Auth:TokenUrl"] = "https://auth.homelab.local/token",
                ["secret"] = "unrelated-global-secret"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTemporalOrchestration(config);

        using var sp = services.BuildServiceProvider();
        var temporalOptions = sp.GetRequiredService<IOptions<TemporalOptions>>().Value;
        Assert.Equal(string.Empty, temporalOptions.Auth.ClientSecret);
    }
}
