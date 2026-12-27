using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ControlPlane.Api.Features.Adapters.Cloudflare;
using ControlPlane.Api.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ControlPlane.Api.Tests;

public class CloudflareClientAndEndpointsTests
{
    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public StubHttpClientFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;
        public List<(HttpMethod Method, string Url, string? Body)> Requests { get; } = [];

        public RecordingHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
            => _responder = responder;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            Requests.Add((request.Method, request.RequestUri?.ToString() ?? string.Empty, body));
            return _responder(request, body);
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task PurgeCacheAsync_WithFilesAndHosts_SendsSeparateRequestsForBoth()
    {
        var handler = new RecordingHandler((_, _) =>
            JsonResponse(HttpStatusCode.OK, """{"success":true,"result":{"id":"z1"}}"""));
        var client = new CloudflareClient(new StubHttpClientFactory(handler), NullLogger<CloudflareClient>.Instance);

        var result = await client.PurgeCacheAsync(
            "tok",
            "z1",
            new CloudflarePurgeCacheRequest(
                PurgeEverything: false,
                Files: ["https://example.com/app.js", " https://example.com/app.js ", ""],
                Hosts: ["app.example.com", "APP.EXAMPLE.COM", "api.example.com"]));

        Assert.True(result.Success);
        Assert.Equal("files+hosts", result.Scope);
        Assert.Equal(3, result.ItemCount);
        Assert.Equal(2, handler.Requests.Count);

        using var filesDoc = JsonDocument.Parse(handler.Requests[0].Body!);
        Assert.True(filesDoc.RootElement.TryGetProperty("files", out var filesEl));
        Assert.False(filesDoc.RootElement.TryGetProperty("hosts", out _));
        Assert.Equal(["https://example.com/app.js"], filesEl.EnumerateArray().Select(e => e.GetString()!).ToArray());

        using var hostsDoc = JsonDocument.Parse(handler.Requests[1].Body!);
        Assert.True(hostsDoc.RootElement.TryGetProperty("hosts", out var hostsEl));
        Assert.False(hostsDoc.RootElement.TryGetProperty("files", out _));
        Assert.Equal(["app.example.com", "api.example.com"], hostsEl.EnumerateArray().Select(e => e.GetString()!).ToArray());
    }

    [Fact]
    public async Task PurgeCacheAsync_WithFilesAndHosts_ReportsPartialFailure()
    {
        var call = 0;
        var handler = new RecordingHandler((_, _) =>
        {
            call++;
            return call == 1
                ? JsonResponse(HttpStatusCode.OK, """{"success":true}""")
                : JsonResponse(HttpStatusCode.BadRequest, """{"success":false,"errors":[{"code":1094,"message":"Purge by hostname requires Enterprise"}]}""");
        });
        var client = new CloudflareClient(new StubHttpClientFactory(handler), NullLogger<CloudflareClient>.Instance);

        var result = await client.PurgeCacheAsync(
            "tok",
            "z1",
            new CloudflarePurgeCacheRequest(false, ["https://example.com/a.css"], ["cdn.example.com"]));

        Assert.False(result.Success);
        Assert.Equal("files+hosts", result.Scope);
        Assert.Equal(2, result.ItemCount);
        Assert.Contains("files (1) accepted", result.Message);
        Assert.Contains("hosts failed", result.Message);
        Assert.Contains("Enterprise", result.Message);
    }

    [Fact]
    public async Task PurgeCacheAsync_SingleScopeAndEmptyValidation()
    {
        var handler = new RecordingHandler((_, _) => JsonResponse(HttpStatusCode.OK, """{"success":true}"""));
        var client = new CloudflareClient(new StubHttpClientFactory(handler), NullLogger<CloudflareClient>.Instance);

        var empty = await client.PurgeCacheAsync("tok", "z1", new CloudflarePurgeCacheRequest());
        Assert.False(empty.Success);
        Assert.Equal("none", empty.Scope);
        Assert.Empty(handler.Requests);

        var hostsOnly = await client.PurgeCacheAsync("tok", "z1", new CloudflarePurgeCacheRequest(false, null, ["app.example.com"]));
        Assert.True(hostsOnly.Success);
        Assert.Equal("hosts", hostsOnly.Scope);
        Assert.Single(handler.Requests);
    }

    private sealed class AdminAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public AdminAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder) : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "admin"), new Claim(ClaimTypes.Role, AuthConstants.RoleAdmin)],
                "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private sealed class ThrowingCloudflareService : ICloudflareService
    {
        public Exception ExceptionToThrow { get; set; } = new KeyNotFoundException("Zone missing.");

        public Task<CloudflareConfigDto> GetConfigAsync(CancellationToken ct = default) => throw ExceptionToThrow;
        public Task<CloudflareTestTokenResultDto> TestTokenAsync(string? overrideApiToken, CancellationToken ct = default) => throw ExceptionToThrow;
        public Task<CloudflareConfigDto> SaveConfigAsync(SaveCloudflareConfigRequest request, CancellationToken ct = default) => throw ExceptionToThrow;
        public Task<bool> DeleteConfigAsync(CancellationToken ct = default) => throw ExceptionToThrow;
        public Task<List<CloudflareZoneDto>> ListZonesAsync(CancellationToken ct = default) => throw ExceptionToThrow;
        public Task<CloudflareZoneDto?> UpdateZoneAsync(string zoneId, UpdateCloudflareZoneRequest request, CancellationToken ct = default) => throw ExceptionToThrow;
        public Task<List<CloudflareDnsRecordDto>> GetDnsRecordsAsync(string zoneId, string source = "cache", string? search = null, string? type = null, bool? proxied = null, CancellationToken ct = default) => throw ExceptionToThrow;
        public Task<CloudflareZoneStatusDto?> GetZoneStatusAsync(string zoneId, CancellationToken ct = default) => throw ExceptionToThrow;
        public Task<CloudflareSyncResultDto> SyncZoneAsync(string zoneId, string trigger = "manual", string? initiatedBy = null, CancellationToken ct = default) => throw ExceptionToThrow;
        public Task<CloudflareDnsRecordDto> CreateDnsRecordAsync(string zoneId, UpsertCloudflareDnsRecordRequest request, string initiatedBy, CancellationToken ct = default) => throw ExceptionToThrow;
        public Task<CloudflareDnsRecordDto> UpdateDnsRecordAsync(string zoneId, string recordId, UpsertCloudflareDnsRecordRequest request, string initiatedBy, CancellationToken ct = default) => throw ExceptionToThrow;
        public Task<bool> DeleteDnsRecordAsync(string zoneId, string recordId, string initiatedBy, CancellationToken ct = default) => throw ExceptionToThrow;
        public Task<CloudflarePurgeCacheResultDto> PurgeCacheAsync(string zoneId, CloudflarePurgeCacheRequest request, string initiatedBy, CancellationToken ct = default) => throw ExceptionToThrow;
        public Task<List<CloudflareSnapshotSummaryDto>> ListSnapshotsAsync(string zoneId, CancellationToken ct = default) => throw ExceptionToThrow;
        public Task<CloudflareSnapshotDiffDto> DiffSnapshotsAsync(string zoneId, Guid fromSnapshotId, Guid? toSnapshotId, CancellationToken ct = default) => throw ExceptionToThrow;
        public Task<CloudflareRestorePreviewDto> PreviewRestoreAsync(string zoneId, Guid snapshotId, CancellationToken ct = default) => throw ExceptionToThrow;
        public Task<CloudflareRestoreResultDto> RestoreSnapshotAsync(string zoneId, Guid snapshotId, CloudflareRestoreRequest request, string initiatedBy, CancellationToken ct = default) => throw ExceptionToThrow;
    }

    private sealed class StubDriftAuditService : ICloudflareDriftAuditService
    {
        public Task<CloudflareDriftAuditResultDto> RunDriftAuditAsync(string? zoneId = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<NetworkOverviewDto> GetNetworkOverviewAsync(CancellationToken ct = default) => throw new NotImplementedException();
    }

    [Fact]
    public async Task CloudflareEndpoints_MapKeyNotFoundAndHttpRequestExceptionsProperly()
    {
        var stubService = new ThrowingCloudflareService();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, AdminAuthHandler>("Test", _ => { });
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthConstants.RequireAdmin, p => p.RequireRole(AuthConstants.RoleAdmin));
            options.AddPolicy(AuthConstants.RequireOperator, p => p.RequireRole(AuthConstants.RoleAdmin, AuthConstants.RoleOperator));
            options.AddPolicy(AuthConstants.RequireViewer, p => p.RequireRole(AuthConstants.RoleAdmin, AuthConstants.RoleOperator, AuthConstants.RoleViewer));
        });
        builder.Services.AddSingleton<ICloudflareService>(stubService);
        builder.Services.AddSingleton<ICloudflareDriftAuditService, StubDriftAuditService>();

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapCloudflareEndpoints();
        await app.StartAsync();

        var client = app.GetTestClient();
        var snapId = Guid.NewGuid();
        var dnsBody = new UpsertCloudflareDnsRecordRequest("app.example.com", "A", "203.0.113.10");

        // KeyNotFoundException -> 404 NotFound
        stubService.ExceptionToThrow = new KeyNotFoundException("Cloudflare zone 'missing' not found.");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/network/cloudflare/zones/missing/records?source=live")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/v1/network/cloudflare/zones/missing/records", dnsBody)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync("/api/v1/network/cloudflare/zones/missing/records/r1", dnsBody)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync("/api/v1/network/cloudflare/zones/missing/records/r1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/v1/network/cloudflare/zones/missing/purge-cache", new CloudflarePurgeCacheRequest(true))).StatusCode);

        // HttpRequestException -> upstream status or 502 BadGateway
        stubService.ExceptionToThrow = new HttpRequestException("Cloudflare upstream failure", null, HttpStatusCode.BadGateway);
        Assert.Equal(HttpStatusCode.BadGateway, (await client.GetAsync("/api/v1/network/cloudflare/zones/z1/records?source=live")).StatusCode);
        Assert.Equal(HttpStatusCode.BadGateway, (await client.GetAsync($"/api/v1/network/cloudflare/zones/z1/snapshots/diff?from={snapId}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadGateway, (await client.PostAsync($"/api/v1/network/cloudflare/zones/z1/snapshots/{snapId}/preview-restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadGateway, (await client.PostAsJsonAsync($"/api/v1/network/cloudflare/zones/z1/snapshots/{snapId}/restore", new CloudflareRestoreRequest())).StatusCode);
        Assert.Equal(HttpStatusCode.BadGateway, (await client.PostAsJsonAsync("/api/v1/network/cloudflare/zones/z1/purge-cache", new CloudflarePurgeCacheRequest(true))).StatusCode);
    }

    [Fact]
    public async Task VerifyTokenAndListZonesAsync_SupportsAccountApiTokenWithoutUserVerify()
    {
        var handler = new RecordingHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/user/tokens/verify", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.Unauthorized, """{"success":false,"errors":[{"code":1000,"message":"Invalid API Token"}]}""");
            }
            if (url.Contains("/zones?", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """
                    {"success":true,"result":[{"id":"z1","name":"example.com","status":"active","account":{"id":"acct-123"},"plan":{"name":"Free"}}],"result_info":{"total_pages":1}}
                    """);
            }
            if (url.EndsWith("/accounts/acct-123/tokens/verify", StringComparison.Ordinal))
            {
                var ok = JsonResponse(HttpStatusCode.OK, """{"success":true,"result":{"id":"tok-1","status":"active"}}""");
                ok.Headers.Add("X-Auth-Scopes", "dns:edit,zone:read");
                return ok;
            }
            return JsonResponse(HttpStatusCode.NotFound, """{"success":false}""");
        });

        var client = new CloudflareClient(new StubHttpClientFactory(handler), NullLogger<CloudflareClient>.Instance);
        var result = await client.VerifyTokenAndListZonesAsync("  cfat_dummy_test_token_value  ");

        Assert.True(result.Success);
        Assert.Equal("active", result.TokenStatus);
        Assert.Equal(1, result.DiscoveredZonesCount);
        Assert.Equal(["example.com"], result.ZoneNames);
        Assert.Equal(["dns:edit", "zone:read"], result.TokenScopes);
        Assert.DoesNotContain(handler.Requests, r => r.Url.EndsWith("/user/tokens/verify", StringComparison.Ordinal));
        Assert.Contains(handler.Requests, r => r.Url.EndsWith("/accounts/acct-123/tokens/verify", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VerifyTokenAndListZonesAsync_FallsBackForNonPrefixedAccountToken_AndRejectsInvalidTokens()
    {
        var nonPrefixedHandler = new RecordingHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/user/tokens/verify", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.Unauthorized, """{"success":false,"errors":[{"code":1000,"message":"Invalid API Token"}]}""");
            }
            if (url.Contains("/zones?", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """
                    {"success":true,"result":[{"id":"z2","name":"example.org","status":"active","account":{"id":"acct-999"}}],"result_info":{"total_pages":1}}
                    """);
            }
            if (url.EndsWith("/accounts/acct-999/tokens/verify", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"success":true,"result":{"status":"active"}}""");
            }
            return JsonResponse(HttpStatusCode.Unauthorized, """{"success":false}""");
        });

        var okClient = new CloudflareClient(new StubHttpClientFactory(nonPrefixedHandler), NullLogger<CloudflareClient>.Instance);
        var okRes = await okClient.VerifyTokenAndListZonesAsync("opaque_account_token");
        Assert.True(okRes.Success);
        Assert.Equal(["example.org"], okRes.ZoneNames);

        var invalidHandler = new RecordingHandler((_, _) =>
            JsonResponse(HttpStatusCode.Unauthorized, """{"success":false,"errors":[{"code":1000,"message":"Invalid API Token"}]}"""));
        var badClient = new CloudflareClient(new StubHttpClientFactory(invalidHandler), NullLogger<CloudflareClient>.Instance);
        var badRes = await badClient.VerifyTokenAndListZonesAsync("bad_token");
        Assert.False(badRes.Success);
        Assert.Equal("invalid", badRes.TokenStatus);
        Assert.Contains("Invalid API Token", badRes.Message);
    }

    [Fact]
    public async Task VerifyTokenAndListZonesAsync_ActiveAccountTokenWithoutZoneRead_ReturnsActionableError()
    {
        var handler = new RecordingHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/zones?", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.Forbidden, """{"success":false,"errors":[{"code":9109,"message":"Unauthorized to access requested resource"}]}""");
            }
            if (url.Contains("/accounts?", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"success":true,"result":[{"id":"acct-555"}]}""");
            }
            if (url.EndsWith("/accounts/acct-555/tokens/verify", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"success":true,"result":{"status":"active"}}""");
            }
            return JsonResponse(HttpStatusCode.Unauthorized, """{"success":false}""");
        });

        var client = new CloudflareClient(new StubHttpClientFactory(handler), NullLogger<CloudflareClient>.Instance);
        var res = await client.VerifyTokenAndListZonesAsync("cfat_no_zone_read");

        Assert.False(res.Success);
        Assert.Equal("active", res.TokenStatus);
        Assert.Contains("Zone:Read", res.Message);
    }
}
