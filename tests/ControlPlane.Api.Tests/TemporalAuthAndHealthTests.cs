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

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Fact]
    public async Task TemporalOAuth2TokenProvider_WhenAuthDisabled_ReturnsNull()
    {
        var options = Options.Create(new TemporalOptions
        {
            Auth = new TemporalAuthOptions { Enabled = false }
        });

        var provider = new TemporalOAuth2TokenProvider(
            new StubHttpClientFactory(new MockHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK))),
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

        var httpClientFactory = new StubHttpClientFactory(mockHandler);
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
            httpClientFactory,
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
            new StubHttpClientFactory(mockHandler),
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
            new StubHttpClientFactory(mockHandler),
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
            new StubHttpClientFactory(mockHandler),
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

        var provider = new TemporalOAuth2TokenProvider(new StubHttpClientFactory(mockHandler), options, logger, clock);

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
            new StubHttpClientFactory(mockHandler),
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

    [Fact]
    public async Task AddTemporalOrchestration_TokenProviderIsSingleton_EscalatesFullBackoffScheduleAcrossScopes()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 30, 5, 0, 0, TimeSpan.Zero));
        var shouldSucceed = false;

        var mockHandler = new MockHttpMessageHandler((_, _) =>
        {
            if (shouldSucceed)
            {
                var payload = JsonSerializer.Serialize(new
                {
                    access_token = "recovered-cross-scope-token",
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
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Temporal:Enabled"] = "true",
                ["Temporal:Address"] = "localhost:7233",
                ["Temporal:Auth:Enabled"] = "true",
                ["Temporal:Auth:TokenUrl"] = "https://auth.homelab.local/oauth/v2/token",
                ["Temporal:Auth:ClientId"] = "svc-client",
                ["Temporal:Auth:ClientSecret"] = "svc-secret",
                ["Temporal:Auth:Scopes"] = "openid"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTemporalOrchestration(config);
        services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(mockHandler));
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<ILogger<TemporalOAuth2TokenProvider>>(logger);

        using var sp = services.BuildServiceProvider();

        ITemporalTokenProvider? firstInstance = null;
        var expectedBackoffs = new[]
        {
            TimeSpan.FromMinutes(2),
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(15),
            TimeSpan.FromMinutes(30),
            TimeSpan.FromMinutes(60),
            TimeSpan.FromMinutes(60)
        };

        var expectedCalls = 0;
        for (var i = 0; i < expectedBackoffs.Length; i++)
        {
            using (var scope = sp.CreateScope())
            {
                var provider = scope.ServiceProvider.GetRequiredService<ITemporalTokenProvider>();
                if (firstInstance == null)
                {
                    firstInstance = provider;
                }
                else
                {
                    Assert.Same(firstInstance, provider);
                }

                Assert.Null(await provider.GetAccessTokenAsync());
            }

            expectedCalls += 2; // client_secret_post + client_secret_basic
            Assert.Equal(expectedCalls, mockHandler.CallCount);
            Assert.Contains(
                logger.Entries,
                e => e.Level == LogLevel.Error && e.Message.Contains($"(consecutive failures: {i + 1})"));

            var backoff = expectedBackoffs[i];
            clock.Advance(backoff - TimeSpan.FromMinutes(1));

            using (var skippedScope = sp.CreateScope())
            {
                var skippedProvider = skippedScope.ServiceProvider.GetRequiredService<ITemporalTokenProvider>();
                Assert.Same(firstInstance, skippedProvider);
                Assert.Null(await skippedProvider.GetAccessTokenAsync());
            }

            Assert.Equal(expectedCalls, mockHandler.CallCount);
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        // Subsequent success resets failure count and backoff
        shouldSucceed = true;
        using (var recoveryScope = sp.CreateScope())
        {
            var provider = recoveryScope.ServiceProvider.GetRequiredService<ITemporalTokenProvider>();
            Assert.Equal("recovered-cross-scope-token", await provider.GetAccessTokenAsync());
        }

        Assert.Equal(expectedCalls + 1, mockHandler.CallCount);
    }

    [Fact]
    public async Task AddTemporalOrchestration_CachesValidTokenAcrossScopes_AndPersistsBasicAuthStickiness()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 30, 5, 0, 0, TimeSpan.Zero));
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
                access_token = $"basic-token-{call}",
                token_type = "Bearer",
                expires_in = 3600
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
        });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Temporal:Enabled"] = "true",
                ["Temporal:Address"] = "localhost:7233",
                ["Temporal:Auth:Enabled"] = "true",
                ["Temporal:Auth:TokenUrl"] = "https://auth.homelab.local/oauth/v2/token",
                ["Temporal:Auth:ClientId"] = "svc-client",
                ["Temporal:Auth:ClientSecret"] = "svc-secret",
                ["Temporal:Auth:Scopes"] = "openid"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTemporalOrchestration(config);
        services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(mockHandler));
        services.AddSingleton<TimeProvider>(clock);

        using var sp = services.BuildServiceProvider();

        // Scope 1: post fails with invalid_client, basic succeeds
        using (var scope1 = sp.CreateScope())
        {
            var provider = scope1.ServiceProvider.GetRequiredService<ITemporalTokenProvider>();
            Assert.Equal("basic-token-2", await provider.GetAccessTokenAsync());
        }
        Assert.Equal(2, mockHandler.CallCount);
        Assert.Equal("Basic", mockHandler.CapturedRequests[1].AuthorizationScheme);

        // Scope 2: returns cached token with 0 extra HTTP calls
        using (var scope2 = sp.CreateScope())
        {
            var provider = scope2.ServiceProvider.GetRequiredService<ITemporalTokenProvider>();
            Assert.Equal("basic-token-2", await provider.GetAccessTokenAsync());
        }
        Assert.Equal(2, mockHandler.CallCount);

        // Advance past 60s refresh buffer: Scope 3 goes straight to Basic auth (1 request)
        clock.Advance(TimeSpan.FromSeconds(3550));
        using (var scope3 = sp.CreateScope())
        {
            var provider = scope3.ServiceProvider.GetRequiredService<ITemporalTokenProvider>();
            Assert.Equal("basic-token-3", await provider.GetAccessTokenAsync());
        }
        Assert.Equal(3, mockHandler.CallCount);
        Assert.Equal("Basic", mockHandler.CapturedRequests[2].AuthorizationScheme);
    }

    [Fact]
    public async Task TemporalTokenRefreshService_RefreshOnceAsync_RespectsBackoffAndReusesCachedTokenAcrossTicks()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 30, 5, 0, 0, TimeSpan.Zero));
        var shouldSucceed = false;

        var mockHandler = new MockHttpMessageHandler((_, _) =>
        {
            if (shouldSucceed)
            {
                var payload = JsonSerializer.Serialize(new
                {
                    access_token = "refreshed-token",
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

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Temporal:Enabled"] = "true",
                ["Temporal:Address"] = "localhost:7233",
                ["Temporal:Auth:Enabled"] = "true",
                ["Temporal:Auth:TokenUrl"] = "https://auth.homelab.local/oauth/v2/token",
                ["Temporal:Auth:ClientId"] = "svc-client",
                ["Temporal:Auth:ClientSecret"] = "svc-secret",
                ["Temporal:Auth:Scopes"] = "openid"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTemporalOrchestration(config);
        services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(mockHandler));
        services.AddSingleton<TimeProvider>(clock);

        var (fakeClient, getCapturedApiKey) = CreateFakeTemporalClient();
        services.AddSingleton<Temporalio.Client.ITemporalClient>(fakeClient);

        using var sp = services.BuildServiceProvider();
        var options = sp.GetRequiredService<IOptions<TemporalOptions>>();
        var refreshService = new TemporalTokenRefreshService(
            sp,
            options,
            NullLogger<TemporalTokenRefreshService>.Instance);

        // Tick 1: failure 1 (post + basic = 2 calls), 2m backoff
        await refreshService.RefreshOnceAsync(CancellationToken.None);
        Assert.Equal(2, mockHandler.CallCount);
        Assert.Null(getCapturedApiKey());

        // Tick 2 at +1m: inside 2m backoff -> 0 extra calls
        clock.Advance(TimeSpan.FromMinutes(1));
        await refreshService.RefreshOnceAsync(CancellationToken.None);
        Assert.Equal(2, mockHandler.CallCount);

        // Tick 3 at +2m total: retries -> failure 2 (4 calls total), 5m backoff
        clock.Advance(TimeSpan.FromMinutes(1));
        await refreshService.RefreshOnceAsync(CancellationToken.None);
        Assert.Equal(4, mockHandler.CallCount);

        // Recover after 5m: sets ApiKey on connection, next tick reuses cached token with 0 extra calls
        shouldSucceed = true;
        clock.Advance(TimeSpan.FromMinutes(5));
        await refreshService.RefreshOnceAsync(CancellationToken.None);
        Assert.Equal(5, mockHandler.CallCount);
        Assert.Equal("refreshed-token", getCapturedApiKey());

        await refreshService.RefreshOnceAsync(CancellationToken.None);
        Assert.Equal(5, mockHandler.CallCount);
        Assert.Equal("refreshed-token", getCapturedApiKey());
    }

    private static (Temporalio.Client.ITemporalClient Client, Func<string?> GetApiKey) CreateFakeTemporalClient()
    {
        var connection = System.Reflection.DispatchProxy.Create<Temporalio.Client.ITemporalConnection, FakeTemporalConnectionProxy>();
        var connectionProxy = (FakeTemporalConnectionProxy)(object)connection;

        var client = System.Reflection.DispatchProxy.Create<Temporalio.Client.ITemporalClient, FakeTemporalClientProxy>();
        var clientProxy = (FakeTemporalClientProxy)(object)client;
        clientProxy.Connection = connection;

        return (client, () => connectionProxy.ApiKey);
    }

    public class FakeTemporalClientProxy : System.Reflection.DispatchProxy
    {
        public Temporalio.Client.ITemporalConnection Connection { get; set; } = null!;

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_Connection")
            {
                return Connection;
            }
            throw new NotSupportedException($"Unexpected call to {targetMethod?.Name}");
        }
    }

    public class FakeTemporalConnectionProxy : System.Reflection.DispatchProxy
    {
        public string? ApiKey { get; set; }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_ApiKey")
            {
                return ApiKey;
            }
            if (targetMethod?.Name == "set_ApiKey")
            {
                ApiKey = (string?)args?[0];
                return null;
            }
            throw new NotSupportedException($"Unexpected call to {targetMethod?.Name}");
        }
    }

    [Fact]
    public void AddTemporalOrchestration_IgnoresUnprefixedGenericFallbackKeys()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Temporal:Enabled"] = "true",
                ["Temporal:Address"] = "localhost:7233",
                ["Temporal:Auth:Enabled"] = "true",
                ["client-id"] = "wrong-client-id",
                ["clientId"] = "wrong-client-id-2",
                ["client-secret"] = "wrong-secret",
                ["clientSecret"] = "wrong-secret-2",
                ["client_secret"] = "wrong-secret-3",
                ["token-url"] = "https://wrong.example.com/token",
                ["tokenUrl"] = "https://wrong2.example.com/token"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTemporalOrchestration(config);

        using var sp = services.BuildServiceProvider();
        var temporalOptions = sp.GetRequiredService<IOptions<TemporalOptions>>().Value;
        Assert.Equal(string.Empty, temporalOptions.Auth.ClientId);
        Assert.Equal(string.Empty, temporalOptions.Auth.ClientSecret);
        Assert.Equal(string.Empty, temporalOptions.Auth.TokenUrl);

        var diagnostics = sp.GetRequiredService<TemporalAuthConfigDiagnostics>();
        Assert.Null(diagnostics.TokenUrlSourceKey);
        Assert.Null(diagnostics.ClientIdSourceKey);
        Assert.Null(diagnostics.ClientSecretSourceKey);
        Assert.False(diagnostics.ClientSecretPresent);
    }

    [Fact]
    public void AddTemporalOrchestration_RecordsCanonicalAndTemporalPrefixedSourceKeys()
    {
        // Case 1: canonical Temporal:Auth:* keys
        var canonicalConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Temporal:Enabled"] = "true",
                ["Temporal:Address"] = "localhost:7233",
                ["Temporal:Auth:Enabled"] = "true",
                ["Temporal:Auth:TokenUrl"] = "https://auth.homelab.local/token",
                ["Temporal:Auth:ClientId"] = "svc-client",
                ["Temporal:Auth:ClientSecret"] = "svc-secret"
            })
            .Build();

        var canonicalServices = new ServiceCollection();
        canonicalServices.AddLogging();
        canonicalServices.AddTemporalOrchestration(canonicalConfig);

        using (var sp = canonicalServices.BuildServiceProvider())
        {
            var diagnostics = sp.GetRequiredService<TemporalAuthConfigDiagnostics>();
            Assert.Equal("Temporal:Auth:TokenUrl", diagnostics.TokenUrlSourceKey);
            Assert.False(diagnostics.TokenUrlUsedFallback);
            Assert.Equal("Temporal:Auth:ClientId", diagnostics.ClientIdSourceKey);
            Assert.False(diagnostics.ClientIdUsedFallback);
            Assert.Equal("Temporal:Auth:ClientSecret", diagnostics.ClientSecretSourceKey);
            Assert.False(diagnostics.ClientSecretUsedFallback);
            Assert.True(diagnostics.ClientSecretPresent);
        }

        // Case 2: Temporal-prefixed fallback aliases
        var fallbackConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Temporal:Enabled"] = "true",
                ["Temporal:Address"] = "localhost:7233",
                ["Temporal:Auth:Enabled"] = "true",
                ["TEMPORAL_TOKEN_URL"] = "https://auth.homelab.local/token",
                ["TEMPORAL_CLIENT_ID"] = "svc-client",
                ["TEMPORAL_AUTH_CLIENT_SECRET"] = "svc-secret"
            })
            .Build();

        var fallbackServices = new ServiceCollection();
        fallbackServices.AddLogging();
        fallbackServices.AddTemporalOrchestration(fallbackConfig);

        using (var sp = fallbackServices.BuildServiceProvider())
        {
            var diagnostics = sp.GetRequiredService<TemporalAuthConfigDiagnostics>();
            Assert.Equal("TEMPORAL_TOKEN_URL", diagnostics.TokenUrlSourceKey);
            Assert.True(diagnostics.TokenUrlUsedFallback);
            Assert.Equal("TEMPORAL_CLIENT_ID", diagnostics.ClientIdSourceKey);
            Assert.True(diagnostics.ClientIdUsedFallback);
            Assert.Equal("TEMPORAL_AUTH_CLIENT_SECRET", diagnostics.ClientSecretSourceKey);
            Assert.True(diagnostics.ClientSecretUsedFallback);
            Assert.True(diagnostics.ClientSecretPresent);
        }
    }

    [Fact]
    public async Task TemporalStartupDiagnosticsService_LogsSourceKeysAndPresenceWithoutLeakingSecret_AndWarnsOnFallback()
    {
        const string sentinelSecret = "super-secret-do-not-log-99999";
        var logger = new CapturingLogger<TemporalStartupDiagnosticsService>();

        var options = Options.Create(new TemporalOptions
        {
            Enabled = true,
            Address = "localhost:7233",
            Namespace = "homelab-manager",
            TaskQueue = "homelab-manager-tasks",
            Auth = new TemporalAuthOptions
            {
                Enabled = true,
                TokenUrl = "https://auth.homelab.local/token",
                ClientId = "svc-client",
                ClientSecret = sentinelSecret
            }
        });

        var fallbackDiagnostics = new TemporalAuthConfigDiagnostics(
            TokenUrlSourceKey: "Temporal:Auth:TokenUrl",
            TokenUrlUsedFallback: false,
            ClientIdSourceKey: "Temporal:Auth:ClientId",
            ClientIdUsedFallback: false,
            ClientSecretSourceKey: "TEMPORAL_AUTH_CLIENT_SECRET",
            ClientSecretUsedFallback: true,
            ClientSecretPresent: true);

        var service = new TemporalStartupDiagnosticsService(
            options,
            logger,
            tokenProvider: null,
            client: null,
            authDiagnostics: fallbackDiagnostics);

        await service.StartAsync(CancellationToken.None);

        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(sentinelSecret, StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(sentinelSecret.Length.ToString(), StringComparison.Ordinal));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("TokenUrl Source") && e.Message.Contains("Temporal:Auth:TokenUrl"));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("ClientId Source") && e.Message.Contains("Temporal:Auth:ClientId"));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("present (non-empty)") && e.Message.Contains("TEMPORAL_AUTH_CLIENT_SECRET"));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("TEMPORAL_AUTH_CLIENT_SECRET"));

        // Missing secret case emits warning and reports missing/empty
        var missingLogger = new CapturingLogger<TemporalStartupDiagnosticsService>();
        var missingDiagnostics = new TemporalAuthConfigDiagnostics(
            TokenUrlSourceKey: "Temporal:Auth:TokenUrl",
            TokenUrlUsedFallback: false,
            ClientIdSourceKey: "Temporal:Auth:ClientId",
            ClientIdUsedFallback: false,
            ClientSecretSourceKey: null,
            ClientSecretUsedFallback: false,
            ClientSecretPresent: false);

        var missingService = new TemporalStartupDiagnosticsService(
            options,
            missingLogger,
            tokenProvider: null,
            client: null,
            authDiagnostics: missingDiagnostics);

        await missingService.StartAsync(CancellationToken.None);

        Assert.Contains(missingLogger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Temporal:Auth:ClientSecret"));
        Assert.Contains(missingLogger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("missing/empty"));
    }
}
