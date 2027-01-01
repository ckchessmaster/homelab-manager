using System.Net;
using System.Reflection;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using ControlPlane.Api.Features.Adapters.Authentik;
using ControlPlane.Api.Features.Adapters.Cloudflare;
using ControlPlane.Api.Features.Adapters.Proxmox;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Hosts;
using ControlPlane.Api.Features.Mcp;
using ControlPlane.Api.Features.Orchestration.Temporal;
using ControlPlane.Api.Features.Orchestration.Temporal.Scheduling;
using ControlPlane.Api.Features.Security;
using ControlPlane.Api.Features.SecurityAudit;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Xunit;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Regression + behavior coverage for the Authentik identity adapter (PR #35 review fixes):
///  - endpoints authorize via registered POLICY names (RequireViewer/RequireOperator/RequireAdmin),
///  - POST /sync binds ITemporalClient via [FromServices] (in-process when Temporal is disabled),
///  - drift-rule validation (RuleType allowlist, trimmed duplicate check, protected-app delete confirm),
///  - protected-app guardrail is case-insensitive and fails closed for uncached providers,
///  - SyncNowAsync persists an error snapshot even when the change tracker holds failed entities,
///  - Temporal schedule reconciler includes AuthentikSync; fallback runner only registers when disabled,
///  - MCP Authentik tools are registered, gated by AllowAuthentikWrites, and never surface client secrets.
/// All DB work runs on SQLite (dual-topology portable, no Docker required).
/// </summary>
public class AuthentikIntegrationTests
{
    // ------------------------------------------------------------------
    // Shared stubs
    // ------------------------------------------------------------------

    private sealed class StubEncryption : ISecretEncryptionService
    {
        public List<string> Encrypted { get; } = [];

        public string Encrypt(string? plainText)
        {
            Encrypted.Add(plainText ?? string.Empty);
            return "enc:v1:" + plainText;
        }

        public string Decrypt(string? cipherTextOrPlain) =>
            cipherTextOrPlain != null && cipherTextOrPlain.StartsWith("enc:v1:", StringComparison.Ordinal)
                ? cipherTextOrPlain["enc:v1:".Length..]
                : cipherTextOrPlain ?? string.Empty;

        public bool IsEncrypted(string? value) =>
            value != null && value.StartsWith("enc:v1:", StringComparison.Ordinal);
    }

    private sealed class StubReadClient : IAuthentikReadClient
    {
        public List<AuthentikApplicationRaw> Applications { get; set; } = [];
        public List<AuthentikOAuth2ProviderRaw> OAuth2Providers { get; set; } = [];
        public List<AuthentikGroupRaw> Groups { get; set; } = [];
        public Exception? ThrowOn { get; set; }

        public Task<AuthentikTestConnectionResult> TestReadTokenAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default)
            => Task.FromResult(new AuthentikTestConnectionResult(true, "ok"));

        public Task<List<AuthentikApplicationRaw>> ListApplicationsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default)
            => ThrowOn is null ? Task.FromResult(Applications) : Task.FromException<List<AuthentikApplicationRaw>>(ThrowOn);

        public Task<List<AuthentikOAuth2ProviderRaw>> ListOAuth2ProvidersAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default)
            => Task.FromResult(OAuth2Providers);

        public Task<List<AuthentikProxyProviderRaw>> ListProxyProvidersAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default)
            => Task.FromResult(new List<AuthentikProxyProviderRaw>());

        public Task<List<AuthentikOutpostRaw>> ListOutpostsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default)
            => Task.FromResult(new List<AuthentikOutpostRaw>());

        public Task<List<AuthentikCertKeypairRaw>> ListCertificateKeypairsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default)
            => Task.FromResult(new List<AuthentikCertKeypairRaw>());

        public Task<List<AuthentikGroupRaw>> ListGroupsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default)
            => Task.FromResult(Groups);

        public Task<List<AuthentikFlowRaw>> ListFlowsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default)
            => Task.FromResult(new List<AuthentikFlowRaw>());

        public Task<List<AuthentikScopeMappingRaw>> ListScopeMappingsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default)
            => Task.FromResult(new List<AuthentikScopeMappingRaw>());

        public Task<List<AuthentikPolicyBindingRaw>> ListPolicyBindingsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default)
            => Task.FromResult(new List<AuthentikPolicyBindingRaw>());

        public Task<int> CountFailedLoginsSinceAsync(string baseUrl, string token, bool allowSelfSigned, DateTimeOffset since, CancellationToken ct = default)
            => Task.FromResult(0);
    }

    private sealed class StubWriteClient : IAuthentikWriteClient
    {
        public List<int> DeletedProvidersForRollback { get; } = [];
        public List<string> DeletedApplicationsForRollback { get; } = [];
        public List<int> PatchedRedirectUriProviders { get; } = [];
        public Exception? ThrowOnAppCreate { get; set; }
        public Exception? ThrowOnBindingCreate { get; set; }

        public Task<AuthentikTestConnectionResult> TestWriteTokenAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default)
            => Task.FromResult(new AuthentikTestConnectionResult(true, "ok"));

        public Task<CreatedOAuth2ProviderResponse> CreateOAuth2ProviderAsync(string baseUrl, string token, bool allowSelfSigned, object payload, CancellationToken ct = default)
            => Task.FromResult(new CreatedOAuth2ProviderResponse(42, "Test OIDC", "client-abc", "SUPER-SECRET-VALUE", "confidential"));

        public Task<CreatedApplicationResponse> CreateApplicationAsync(string baseUrl, string token, bool allowSelfSigned, object payload, CancellationToken ct = default)
            => ThrowOnAppCreate is not null
                ? Task.FromException<CreatedApplicationResponse>(ThrowOnAppCreate)
                : Task.FromResult(new CreatedApplicationResponse("77", "my-app", "My App"));

        public Task CreatePolicyBindingAsync(string baseUrl, string token, bool allowSelfSigned, object payload, CancellationToken ct = default)
            => ThrowOnBindingCreate is not null
                ? Task.FromException(ThrowOnBindingCreate)
                : Task.CompletedTask;

        public Task PatchOAuth2ProviderRedirectUrisAsync(string baseUrl, string token, bool allowSelfSigned, int providerPk, List<AuthentikRedirectUriItem> redirectUris, CancellationToken ct = default)
        {
            PatchedRedirectUriProviders.Add(providerPk);
            return Task.CompletedTask;
        }

        public Task DeleteOAuth2ProviderForRollbackAsync(string baseUrl, string token, bool allowSelfSigned, int providerPk, CancellationToken ct = default)
        {
            DeletedProvidersForRollback.Add(providerPk);
            return Task.CompletedTask;
        }

        public Task DeleteApplicationForRollbackAsync(string baseUrl, string token, bool allowSelfSigned, string slug, CancellationToken ct = default)
        {
            DeletedApplicationsForRollback.Add(slug);
            return Task.CompletedTask;
        }
    }

    private sealed class StubSyncService : IAuthentikSyncService
    {
        public List<(string Trigger, string? InitiatedBy)> Calls { get; } = [];
        public AuthentikSnapshot Result { get; set; } = new() { Status = "ok" };

        public Task<AuthentikSnapshot> SyncNowAsync(string trigger = "scheduled", string? initiatedBy = null, CancellationToken ct = default)
        {
            Calls.Add((trigger, initiatedBy));
            return Task.FromResult(Result);
        }

        public Task EnsureSelfProtectedRuleAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubOnboardingService : IAuthentikOnboardingService
    {
        public OidcAppCreateResult CreateResult { get; set; } =
            new(true, "my-app", 42, "client-abc", "SUPER-SECRET-VALUE", "https://auth.example.com/application/o/my-app/", null, null, null, []);

        public UpdateRedirectUrisResult UpdateResult { get; set; } =
            new(true, false, "my-app", null, [], []);

        public Task<OidcAppPreviewResponse> PreviewOidcAppAsync(OidcAppPreviewRequest request, CancellationToken ct = default)
            => Task.FromResult(new OidcAppPreviewResponse(true, [], [], "my-app", "Test", "https://issuer", new { }, new { }, []));

        public Task<OidcAppCreateResult> CreateOidcAppAsync(OidcAppPreviewRequest request, string initiatedBy, CancellationToken ct = default)
            => Task.FromResult(CreateResult);

        public Task<UpdateRedirectUrisResult> UpdateRedirectUrisAsync(int providerPk, UpdateRedirectUrisRequest request, string initiatedBy, CancellationToken ct = default)
            => Task.FromResult(UpdateResult);
    }

    private sealed class StubDriftCorrelation : IAuthentikDriftCorrelationService
    {
        public int Calls { get; private set; }

        public Task<int> ReconcileFindingsAsync(AuthentikConfig config, List<AuthentikCertSummaryDto> certs, AuthentikEventMetricsDto eventMetrics, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(0);
        }
    }

    private sealed class RecordingScheduleService : ITemporalScheduleService
    {
        public List<(string ScheduleId, string WorkflowType, TimeSpan Interval, bool Paused)> Ensured { get; } = [];
        public List<string> Deleted { get; } = [];

        public Task EnsureIntervalScheduleAsync(string scheduleId, string workflowType, object[] args, TimeSpan interval, bool paused, CancellationToken ct = default)
        {
            Ensured.Add((scheduleId, workflowType, interval, paused));
            return Task.CompletedTask;
        }

        public Task PauseScheduleAsync(string scheduleId, string? note = null, CancellationToken ct = default) => Task.CompletedTask;

        public Task DeleteScheduleAsync(string scheduleId, CancellationToken ct = default)
        {
            Deleted.Add(scheduleId);
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingCloudflareService : ICloudflareService
    {
        public Task<CloudflareConfigDto> GetConfigAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudflareTestTokenResultDto> TestTokenAsync(string? apiToken, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudflareConfigDto> SaveConfigAsync(SaveCloudflareConfigRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteConfigAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<List<CloudflareZoneDto>> ListZonesAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudflareZoneDto?> UpdateZoneAsync(string zoneId, UpdateCloudflareZoneRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<List<CloudflareDnsRecordDto>> GetDnsRecordsAsync(string zoneId, string source = "cache", string? search = null, string? type = null, bool? proxied = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudflareZoneStatusDto?> GetZoneStatusAsync(string zoneId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudflareSyncResultDto> SyncZoneAsync(string zoneId, string trigger = "manual", string? initiatedBy = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudflareDnsRecordDto> CreateDnsRecordAsync(string zoneId, UpsertCloudflareDnsRecordRequest request, string initiatedBy, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudflareDnsRecordDto> UpdateDnsRecordAsync(string zoneId, string recordId, UpsertCloudflareDnsRecordRequest request, string initiatedBy, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteDnsRecordAsync(string zoneId, string recordId, string initiatedBy, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudflarePurgeCacheResultDto> PurgeCacheAsync(string zoneId, CloudflarePurgeCacheRequest request, string initiatedBy, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<List<CloudflareSnapshotSummaryDto>> ListSnapshotsAsync(string zoneId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudflareSnapshotDiffDto> DiffSnapshotsAsync(string zoneId, Guid fromSnapshotId, Guid? toSnapshotId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudflareRestorePreviewDto> PreviewRestoreAsync(string zoneId, Guid snapshotId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudflareRestoreResultDto> RestoreSnapshotAsync(string zoneId, Guid snapshotId, CloudflareRestoreRequest request, string initiatedBy, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class StubSecurityAuditService : ISecurityAuditService
    {
        public Task<SecuritySummaryDto> GetSummaryAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<PagedSecurityFindingsDto> QueryFindingsAsync(string? assetType = null, string? severity = null, string? status = null, string? search = null, bool? fixAvailable = null, string? findingType = null, bool? isKev = null, bool? isInternetFacing = null, bool includeSuppressed = false, int page = 1, int pageSize = 50, string? cveId = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CveAffectedHostsDto> GetCveAffectedHostsAsync(string cveId, string? osType = null, string status = "Open", CancellationToken ct = default) => throw new NotImplementedException();
        public Task<List<SecurityAssetSummaryDto>> GetAssetSummariesAsync(string? assetType = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<List<SecurityScanRunDto>> GetRecentScansAsync(int take = 10, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<StartSecurityScanResponse?> StartScanAsync(string? scope = null, string triggeredBy = "Manual", CancellationToken ct = default) => Task.FromResult<StartSecurityScanResponse?>(null);
        public Task<SecurityFindingDto?> UpdateFindingStatusAsync(Guid id, string status, string? reason = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<SecurityAuditSettingsDto> GetSettingsAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<SecurityAuditSettingsDto> UpdateSettingsAsync(UpdateSecurityAuditSettingsRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<SecurityScanRunDto?> GetRunAsync(Guid id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<List<SecuritySuppressionRuleDto>> GetSuppressionRulesAsync(bool includeInactive = false, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<SuppressionRuleApplyResultDto> CreateSuppressionRuleAsync(CreateSuppressionRuleRequest request, string createdBy, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<SecuritySuppressionRuleDto> UpdateSuppressionRuleAsync(Guid id, UpdateSuppressionRuleRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<int> DeleteSuppressionRuleAsync(Guid id, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class RecordingRetentionService : ISnapshotRetentionService
    {
        public int PruneCalls { get; private set; }

        public Task<List<HostSnapshotItemDto>> GetSnapshotsAsync(Guid? hostId = null, CancellationToken ct = default) => Task.FromResult(new List<HostSnapshotItemDto>());

        public Task<SnapshotPruneResultDto> PruneExpiredSnapshotsAsync(Guid? hostId = null, bool dryRun = false, CancellationToken ct = default)
        {
            PruneCalls++;
            return Task.FromResult(new SnapshotPruneResultDto(0, 0, 0, 0, dryRun, [], []));
        }

        public Task<bool> DeleteSnapshotAsync(Guid hostId, string snapshotName, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class RecordingAgentBinarySync : IAgentBinarySyncService
    {
        public int SyncCalls { get; private set; }

        public Task<AgentBinaryStatusDto> GetStatusAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new AgentBinaryStatusDto("1.0.0", null, null, null, "ok", null, false, true, 6, "repo", []));

        public Task<AgentBinarySyncResultDto> SyncBinariesAsync(bool force = false, CancellationToken cancellationToken = default)
        {
            SyncCalls++;
            return Task.FromResult(new AgentBinarySyncResultDto(true, "1.0.0", "ok", [], new AgentBinaryStatusDto("1.0.0", null, null, null, "ok", null, false, true, 6, "repo", [])));
        }
    }

    private sealed class RecordingAuthentikSyncForFallback : IAuthentikSyncService
    {
        public List<string> InitiatedByValues { get; } = [];

        public Task<AuthentikSnapshot> SyncNowAsync(string trigger = "scheduled", string? initiatedBy = null, CancellationToken ct = default)
        {
            InitiatedByValues.Add(initiatedBy ?? string.Empty);
            return Task.FromResult(new AuthentikSnapshot { Status = "ok" });
        }

        public Task EnsureSelfProtectedRuleAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    // ------------------------------------------------------------------
    // DB helpers
    // ------------------------------------------------------------------

    private static (ControlPlaneDbContext db, string path) CreateSqliteDb(Action<ControlPlaneDbContext>? seed = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"cp-authentik-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseSqlite($"Data Source={path}")
            .Options;
        var db = new ControlPlaneDbContext(options);
        db.Database.EnsureCreated();
        seed?.Invoke(db);
        db.SaveChanges();
        db.ChangeTracker.Clear();
        return (db, path);
    }

    private static IConfiguration ConfigWith(params (string Key, string Value)[] entries) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(entries.ToDictionary(e => e.Key, e => (string?)e.Value))
            .Build();

    private static AuthentikConfig SeedConfig(
        string readToken = "enc:v1:read-token",
        string? writeToken = "enc:v1:write-token",
        int syncIntervalMinutes = 60) => new()
        {
            Id = 1,
            BaseUrl = "https://auth.example.com",
            IssuerUrlTemplate = "https://auth.example.com/application/o/{slug}/",
            ReadTokenEncrypted = readToken,
            WriteTokenEncrypted = writeToken,
            SyncIntervalMinutes = syncIntervalMinutes
        };

    // ==================================================================
    // 1. Endpoint authorization, binding & rules validation (TestServer)
    // ==================================================================

    private sealed class RoleAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        // Tests within this class run sequentially (xUnit), so a static role is safe here
        // and avoids AsyncLocal flow concerns inside the in-process TestServer.
        public static string[] CurrentRoles { get; set; } = [AuthConstants.RoleViewer];

        public RoleAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
            : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var claims = CurrentRoles.Select(r => (Claim)new Claim(ClaimTypes.Role, r)).ToList();
            claims.Add(new Claim(ClaimTypes.Name, "test-user"));
            var identity = new ClaimsIdentity(claims, "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private sealed class EndpointHarness : IAsyncDisposable
    {
        public WebApplication App = null!;
        public HttpClient Client = null!;
        public StubEncryption Encryption = null!;
        public RecordingScheduleService Schedules = null!;
        public StubSyncService Sync = null!;
        public string DbPath = null!;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
            if (File.Exists(DbPath))
            {
                try { File.Delete(DbPath); } catch { }
            }
        }
    }

    private static async Task<EndpointHarness> BuildEndpointAppAsync(string role)
    {
        var path = Path.Combine(Path.GetTempPath(), $"cp-authentik-ep-{Guid.NewGuid():N}.db");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddLogging();
        builder.Services.AddOptions();
        builder.Services.AddDbContext<ControlPlaneDbContext>(opts => opts.UseSqlite($"Data Source={path}"));

        var encryption = new StubEncryption();
        var schedules = new RecordingScheduleService();
        var sync = new StubSyncService();
        builder.Services.AddSingleton<ISecretEncryptionService>(encryption);
        builder.Services.AddSingleton<ITemporalScheduleService>(schedules);
        builder.Services.AddSingleton<IAuthentikSyncService>(sync);
        builder.Services.AddSingleton<IAuthentikReadClient, StubReadClient>();
        builder.Services.AddSingleton<IAuthentikWriteClient, StubWriteClient>();
        builder.Services.AddSingleton<IAuthentikOnboardingService, StubOnboardingService>();
        builder.Services.AddSingleton<IAuthentikDriftCorrelationService, StubDriftCorrelation>();

        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, RoleAuthHandler>("Test", _ => { });
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthConstants.RequireAdmin, p => p.RequireRole(AuthConstants.RoleAdmin));
            options.AddPolicy(AuthConstants.RequireOperator, p => p.RequireRole(AuthConstants.RoleAdmin, AuthConstants.RoleOperator));
            options.AddPolicy(AuthConstants.RequireViewer, p => p.RequireRole(AuthConstants.RoleAdmin, AuthConstants.RoleOperator, AuthConstants.RoleViewer));
        });
        // NOTE: ITemporalClient is deliberately NOT registered (Temporal:Enabled=false scenario).

        var app = builder.Build();
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Database.EnsureCreated();
        }

        RoleAuthHandler.CurrentRoles = role switch
        {
            "admin" => [AuthConstants.RoleAdmin],
            "operator" => [AuthConstants.RoleOperator],
            _ => [AuthConstants.RoleViewer]
        };

        app.UseAuthentication();
        app.UseAuthorization();
        app.MapAuthentikEndpoints();
        await app.StartAsync();

        return new EndpointHarness
        {
            App = app,
            Client = app.GetTestClient(),
            Encryption = encryption,
            Schedules = schedules,
            Sync = sync,
            DbPath = path
        };
    }

    [Fact]
    public async Task ViewerReadEndpoints_AuthorizedByPolicyNames_Return200Not500()
    {
        // Regression: endpoints previously passed ROLE names to RequireAuthorization(...)
        // which are not registered policies -> InvalidOperationException -> HTTP 500 on
        // every request. With policy names a Viewer must get 200 on read endpoints.
        await using var h = await BuildEndpointAppAsync("viewer");

        var failures = new List<string>();
        foreach (var url in new[]
        {
            "/api/v1/security/authentik/config",
            "/api/v1/security/authentik/health",
            "/api/v1/security/authentik/apps",
            "/api/v1/security/authentik/providers",
            "/api/v1/security/authentik/rules",
            "/api/v1/security/authentik/drift-findings",
            "/api/v1/security/authentik/groups"
        })
        {
            var response = await h.Client.GetAsync(url);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                failures.Add($"{url} -> {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            }
        }
        Assert.True(failures.Count == 0, string.Join(" | ", failures));
    }

    [Fact]
    public async Task WriteEndpoints_Return403ForViewer_NotServerError()
    {
        await using var h = await BuildEndpointAppAsync("viewer");

        var postConfig = await h.Client.PostAsJsonAsync("/api/v1/security/authentik/config", new { baseUrl = "https://auth.example.com", readToken = "tok" });
        Assert.Equal(HttpStatusCode.Forbidden, postConfig.StatusCode);

        var postSync = await h.Client.PostAsJsonAsync("/api/v1/security/authentik/sync", new { });
        Assert.Equal(HttpStatusCode.Forbidden, postSync.StatusCode);

        var postRule = await h.Client.PostAsJsonAsync("/api/v1/security/authentik/rules", new { ruleType = "public_allowlist", matchPattern = "x" });
        Assert.Equal(HttpStatusCode.Forbidden, postRule.StatusCode);

        var deleteRule = await h.Client.DeleteAsync("/api/v1/security/authentik/rules/1");
        Assert.Equal(HttpStatusCode.Forbidden, deleteRule.StatusCode);
    }

    [Fact]
    public async Task SyncEndpoint_BindsTemporalClientFromServices_RunsInProcessWhenUnregistered()
    {
        // Regression: 'ITemporalClient? temporalClient' without [FromServices] was treated
        // as a body parameter; with Temporal disabled (client unregistered) the endpoint
        // misbound and failed. It must run the in-process sync path instead.
        await using var h = await BuildEndpointAppAsync("operator");

        var response = await h.Client.PostAsJsonAsync("/api/v1/security/authentik/sync", new { someIgnoredField = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"status\":\"ok\"", body.Replace(" ", ""));
        var call = Assert.Single(h.Sync.Calls);
        Assert.Equal("manual", call.Trigger);
    }

    [Fact]
    public async Task AdminConfigLifecycle_MasksTokenEncryptsAndManagesSchedule()
    {
        await using var h = await BuildEndpointAppAsync("admin");

        var save = await h.Client.PostAsJsonAsync("/api/v1/security/authentik/config", new
        {
            baseUrl = "https://auth.example.com/",
            readToken = "secret-read-token",
            allowSelfSignedCert = true,
            syncIntervalMinutes = 45
        });
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);

        // Token encrypted via ISecretEncryptionService (trimmed), never stored raw.
        Assert.Contains("secret-read-token", h.Encryption.Encrypted);

        // Schedule reconciled with the persisted interval.
        var ensure = Assert.Single(h.Schedules.Ensured);
        Assert.Equal(TemporalScheduleIds.AuthentikSync, ensure.ScheduleId);
        Assert.Equal("AuthentikSyncWorkflow", ensure.WorkflowType);
        Assert.Equal(TimeSpan.FromMinutes(45), ensure.Interval);
        Assert.False(ensure.Paused);

        var configJson = await (await h.Client.GetAsync("/api/v1/security/authentik/config")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("secret-read-token", configJson);
        Assert.Contains(AuthentikConstants.MaskedPlaceholder, configJson);
        Assert.Contains("\"configured\":true", configJson.Replace(" ", ""));

        // Seed cached projections of the "previous deployment": apps cache, snapshots,
        // Authentik drift findings, and a Cloudflare finding that must survive removal.
        using (var seedScope = h.App.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            seedDb.AuthentikSnapshots.Add(new AuthentikSnapshot { Status = "ok", Trigger = "scheduled" });
            seedDb.SaveChanges();
            var snapshotId = seedDb.AuthentikSnapshots.Select(s => s.Id).First();
            seedDb.AuthentikAppsCache.Add(new AuthentikAppCache
            {
                AppSlug = "grafana",
                AppPk = "5",
                Name = "Grafana",
                SnapshotId = snapshotId
            });
            seedDb.NetworkDriftFindings.Add(new NetworkDriftFinding
            {
                Id = "authentik:cert_expiry:1",
                Source = "authentik",
                Category = "cert_expiry_warning",
                Severity = "warning"
            });
            seedDb.NetworkDriftFindings.Add(new NetworkDriftFinding
            {
                Id = "cloudflare:record:1",
                Source = "cloudflare",
                Category = "proxy_warning",
                Severity = "warning"
            });
            seedDb.SaveChanges();
        }

        var delete = await h.Client.DeleteAsync("/api/v1/security/authentik/config");
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        Assert.Contains(TemporalScheduleIds.AuthentikSync, h.Schedules.Deleted);

        // Regression: DELETE /config used to leave the apps cache, snapshots, and
        // Authentik drift findings behind even though the UI promises they are cleared.
        using (var verifyScope = h.App.Services.CreateScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            Assert.Equal(0, await verifyDb.AuthentikConfigs.CountAsync());
            Assert.Equal(0, await verifyDb.AuthentikAppsCache.CountAsync());
            Assert.Equal(0, await verifyDb.AuthentikSnapshots.CountAsync());
            Assert.Equal(0, await verifyDb.NetworkDriftFindings.CountAsync(f => f.Source == "authentik"));
            // Cloudflare findings share the unified table and must not be touched.
            Assert.Equal(1, await verifyDb.NetworkDriftFindings.CountAsync(f => f.Source == "cloudflare"));
        }
    }

    [Fact]
    public async Task ConfigDefaults_EmptyStringClearsSavedFlowAndKeyDefaults()
    {
        // Regression: the UI "Not set" selection used to be omitted from the PATCH
        // payload (|| undefined), and the endpoint only updated on != null, so saved
        // defaults were stuck forever. '' (and whitespace) must clear to null.
        await using var h = await BuildEndpointAppAsync("admin");

        var save = await h.Client.PostAsJsonAsync("/api/v1/security/authentik/config", new
        {
            baseUrl = "https://auth.example.com",
            readToken = "read-token"
        });
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);

        var setDefaults = await h.Client.PatchAsJsonAsync("/api/v1/security/authentik/config/defaults", new
        {
            defaultAuthFlowId = "flow-1",
            defaultInvalFlowId = "inval-1",
            defaultSigningKeyId = "key-1"
        });
        Assert.Equal(HttpStatusCode.OK, setDefaults.StatusCode);

        var configured = await (await h.Client.GetAsync("/api/v1/security/authentik/config")).Content.ReadAsStringAsync();
        Assert.Contains("flow-1", configured);
        Assert.Contains("key-1", configured);

        // Clear the auth flow with '' and the signing key with whitespace.
        var clearDefaults = await h.Client.PatchAsJsonAsync("/api/v1/security/authentik/config/defaults", new
        {
            defaultAuthFlowId = "",
            defaultSigningKeyId = "   "
        });
        Assert.Equal(HttpStatusCode.OK, clearDefaults.StatusCode);

        using (var scope = h.App.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var cfg = await db.AuthentikConfigs.AsNoTracking().SingleAsync();
            Assert.Null(cfg.DefaultAuthFlowId);
            Assert.Null(cfg.DefaultSigningKeyId);
            // Untouched field (omitted from the patch) keeps its value.
            Assert.Equal("inval-1", cfg.DefaultInvalFlowId);
        }

        var afterClear = await (await h.Client.GetAsync("/api/v1/security/authentik/config")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("flow-1", afterClear);
        Assert.Contains("inval-1", afterClear);
    }

    [Fact]
    public async Task Preview_NormalizesEmptyFlowRefsToNullInProviderPayload()
    {
        // '' stored in the config (legacy data) must never reach Authentik as
        // authorization_flow / invalidation_flow / signing_key.
        var (db, path) = CreateSqliteDb(d =>
        {
            var cfg = SeedConfig();
            cfg.DefaultAuthFlowId = "";
            cfg.DefaultInvalFlowId = "  ";
            cfg.DefaultSigningKeyId = "key-9";
            d.AuthentikConfigs.Add(cfg);
            d.SaveChanges();
        });

        try
        {
            var service = BuildOnboarding(db, new StubWriteClient());
            var preview = await service.PreviewOidcAppAsync(
                new OidcAppPreviewRequest("My App", null, null, null, null, ["https://app.example.com/cb"], []));

            var payloadJson = JsonSerializer.Serialize(preview.ProviderPayload);
            Assert.Contains("\"authorization_flow\":null", payloadJson);
            Assert.Contains("\"invalidation_flow\":null", payloadJson);
            Assert.Contains("\"signing_key\":\"key-9\"", payloadJson);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task RulesEndpoint_ValidateAllowlistTrimDuplicatesAndProtectedDelete()
    {
        await using var h = await BuildEndpointAppAsync("admin");

        // Invalid RuleType -> 400 (allowlist validation).
        var invalid = await h.Client.PostAsJsonAsync("/api/v1/security/authentik/rules", new { ruleType = "bogus_type", matchPattern = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        // Missing fields -> 400.
        var missing = await h.Client.PostAsJsonAsync("/api/v1/security/authentik/rules", new { ruleType = "protected_app", matchPattern = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        // Untrimmed input is trimmed once and used for both the duplicate check and storage.
        var created = await h.Client.PostAsJsonAsync("/api/v1/security/authentik/rules", new { ruleType = " protected_app ", matchPattern = " Grafana " });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        using (var scope = h.App.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var rule = await db.AuthentikDriftRules.SingleAsync();
            Assert.Equal("protected_app", rule.RuleType);
            Assert.Equal("grafana", rule.MatchPattern);
            var ruleId = rule.Id;

            // Duplicate with different whitespace/casing of the same logical rule -> 409.
            var duplicate = await h.Client.PostAsJsonAsync("/api/v1/security/authentik/rules", new { ruleType = "protected_app", matchPattern = "grafana" });
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

            // Deleting a protected_app rule requires explicit confirmation.
            var unconfirmed = await h.Client.DeleteAsync($"/api/v1/security/authentik/rules/{ruleId}");
            Assert.Equal(HttpStatusCode.Conflict, unconfirmed.StatusCode);
            var conflictBody = await unconfirmed.Content.ReadAsStringAsync();
            Assert.Contains("requiresProtectedConfirmation", conflictBody);

            var confirmed = await h.Client.DeleteAsync($"/api/v1/security/authentik/rules/{ruleId}?confirmRemoveProtected=true");
            Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
            Assert.Equal(0, await db.AuthentikDriftRules.CountAsync());
        }
    }

    // ==================================================================
    // 2. Sync service: error snapshot persistence & protected-app matching
    // ==================================================================

    [Fact]
    public async Task SyncNow_Failure_PersistsErrorSnapshot_EvenWithPoisonedChangeTracker()
    {
        // Regression: the catch block called SaveChangesAsync without detaching failed
        // tracked entities. A previously failed SaveChanges (simulated here with a
        // duplicate-key entity tracked on the context) would make the error-snapshot
        // write throw as well, swallowing the error record and rethrowing.
        var (db, path) = CreateSqliteDb(d =>
        {
            d.AuthentikConfigs.Add(SeedConfig());
            d.AuthentikDriftRules.Add(new AuthentikDriftRule { RuleType = "public_allowlist", MatchPattern = "dup" });
            d.SaveChanges();
        });

        try
        {
            // Poison the change tracker with a duplicate (RuleType, MatchPattern) row so
            // any SaveChanges over tracked state fails (unique index violation).
            db.AuthentikDriftRules.Add(new AuthentikDriftRule { RuleType = "public_allowlist", MatchPattern = "dup" });

            var readClient = new StubReadClient { ThrowOn = new HttpRequestException("upstream down") };
            var service = new AuthentikSyncService(
                db,
                readClient,
                new StubEncryption(),
                new StubDriftCorrelation(),
                ConfigWith(),
                NullLogger<AuthentikSyncService>.Instance);

            var snapshot = await service.SyncNowAsync(trigger: "manual", initiatedBy: "tester");

            Assert.Equal("error", snapshot.Status);
            Assert.Contains("upstream down", snapshot.ErrorMessage);

            await using var verify = new ControlPlaneDbContext(new DbContextOptionsBuilder<ControlPlaneDbContext>()
                .UseSqlite($"Data Source={path}").Options);
            var row = await verify.AuthentikSnapshots.SingleAsync();
            Assert.Equal("error", row.Status);
            Assert.Contains("upstream down", row.ErrorMessage);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task SyncNow_Success_MarksProtectedAppCaseInsensitively()
    {
        var (db, path) = CreateSqliteDb(d =>
        {
            d.AuthentikConfigs.Add(SeedConfig());
            // Rule seeded with different casing than the Authentik slug.
            d.AuthentikDriftRules.Add(new AuthentikDriftRule { RuleType = "protected_app", MatchPattern = "HOMELAB-MANAGER" });
            d.SaveChanges();
        });

        try
        {
            var readClient = new StubReadClient
            {
                Applications = [new AuthentikApplicationRaw("1", "Homelab Manager", "homelab-manager", 10, "https://manage.example.com", null, null)],
                OAuth2Providers =
                [
                    new AuthentikOAuth2ProviderRaw(10, "Homelab Manager OIDC", "client-1", "confidential",
                        [new AuthentikRedirectUriItem("https://manage.example.com/oauth2/callback")], null, null)
                ]
            };
            var drift = new StubDriftCorrelation();
            var service = new AuthentikSyncService(
                db,
                readClient,
                new StubEncryption(),
                drift,
                ConfigWith(),
                NullLogger<AuthentikSyncService>.Instance);

            var snapshot = await service.SyncNowAsync();

            Assert.True(snapshot.Status == "ok", $"sync failed: {snapshot.ErrorMessage}");
            Assert.Equal(1, snapshot.AppCount);
            Assert.Equal(1, snapshot.ProviderCount);
            Assert.Equal(1, drift.Calls);

            var cached = await db.AuthentikAppsCache.AsNoTracking().SingleAsync();
            Assert.Equal("homelab-manager", cached.AppSlug);
            Assert.True(cached.IsProtected, "protected_app rule must match the app slug case-insensitively");
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task SyncNow_RepeatedSyncs_RefreshCacheWithoutDuplicateKeyFailure()
    {
        // Regression: the apps-cache refresh used to RemoveRange(existing) and re-Add the
        // same AppSlug primary keys in one change tracker before SaveChanges. EF Core
        // throws InvalidOperationException (duplicate tracked key) on every sync after
        // the first, which permanently degraded syncs to error snapshots and skipped
        // drift correlation + retention. The deletions must be committed first.
        var (db, path) = CreateSqliteDb(d => d.AuthentikConfigs.Add(SeedConfig()));

        try
        {
            var readClient = new StubReadClient
            {
                Applications = [new AuthentikApplicationRaw("1", "Homelab Manager", "homelab-manager", 10, "https://manage.example.com", null, null)],
                OAuth2Providers =
                [
                    new AuthentikOAuth2ProviderRaw(10, "Homelab Manager OIDC", "client-1", "confidential",
                        [new AuthentikRedirectUriItem("https://manage.example.com/oauth2/callback")], null, null)
                ]
            };
            var drift = new StubDriftCorrelation();
            var service = new AuthentikSyncService(
                db,
                readClient,
                new StubEncryption(),
                drift,
                ConfigWith(),
                NullLogger<AuthentikSyncService>.Instance);

            var first = await service.SyncNowAsync();
            Assert.True(first.Status == "ok", $"first sync failed: {first.ErrorMessage}");

            var second = await service.SyncNowAsync();
            Assert.True(second.Status == "ok", $"second sync failed: {second.ErrorMessage}");

            var third = await service.SyncNowAsync();
            Assert.True(third.Status == "ok", $"third sync failed: {third.ErrorMessage}");

            // Drift correlation must run on every sync, not just the first.
            Assert.Equal(3, drift.Calls);

            // Cache is fully refreshed (no duplicates, no stale rows).
            var cached = await db.AuthentikAppsCache.AsNoTracking().ToListAsync();
            var row = Assert.Single(cached);
            Assert.Equal("homelab-manager", row.AppSlug);
            Assert.Equal("client-1", row.ClientId);

            // All three snapshots were retained.
            Assert.Equal(3, await db.AuthentikSnapshots.CountAsync());
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task EnsureSelfProtectedRule_CaseInsensitiveDedup_NormalizesSlug()
    {
        var (db, path) = CreateSqliteDb(d =>
        {
            // Pre-existing lowercase rule (as stored by the API, which lowercases patterns).
            d.AuthentikDriftRules.Add(new AuthentikDriftRule { RuleType = "protected_app", MatchPattern = "homelab-manager" });
            d.SaveChanges();
        });

        try
        {
            var configuration = ConfigWith(("Oidc:Authority", "https://auth.example.com/application/o/Homelab-Manager/"));
            var service = new AuthentikSyncService(
                db,
                new StubReadClient(),
                new StubEncryption(),
                new StubDriftCorrelation(),
                configuration,
                NullLogger<AuthentikSyncService>.Instance);

            // Mixed-case authority must not duplicate the existing lowercase rule.
            await service.EnsureSelfProtectedRuleAsync();
            await service.EnsureSelfProtectedRuleAsync();

            var rules = await db.AuthentikDriftRules.AsNoTracking().ToListAsync();
            var single = Assert.Single(rules);
            Assert.Equal("homelab-manager", single.MatchPattern);
            Assert.Equal("protected_app", single.RuleType);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    // ==================================================================
    // 3. Onboarding: protected-app guardrail & atomic rollback
    // ==================================================================

    private static AuthentikOnboardingService BuildOnboarding(
        ControlPlaneDbContext db,
        StubWriteClient writeClient,
        StubSyncService? syncService = null) => new(
        db,
        new StubReadClient(),
        writeClient,
        syncService ?? new StubSyncService(),
        new StubEncryption(),
        NullLogger<AuthentikOnboardingService>.Instance);

    [Fact]
    public async Task UpdateRedirectUris_CaseInsensitiveProtectedRule_RequiresConfirmation()
    {
        var (db, path) = CreateSqliteDb(d =>
        {
            d.AuthentikConfigs.Add(SeedConfig());
            d.AuthentikAppsCache.Add(new AuthentikAppCache { AppSlug = "grafana", AppPk = "5", Name = "Grafana", ProviderPk = "42", ProviderType = "oauth2", IsProtected = false });
            // Mixed-case rule pattern vs lowercase slug.
            d.AuthentikDriftRules.Add(new AuthentikDriftRule { RuleType = "protected_app", MatchPattern = "Grafana" });
            d.SaveChanges();
        });

        try
        {
            var writeClient = new StubWriteClient();
            var service = BuildOnboarding(db, writeClient);

            var denied = await service.UpdateRedirectUrisAsync(42, new UpdateRedirectUrisRequest(["https://grafana.example.com/login/generic_oauth"], false), "tester");
            Assert.False(denied.Success);
            Assert.True(denied.RequiresProtectedConfirmation);
            Assert.Equal("grafana", denied.AppSlug);
            Assert.Empty(writeClient.PatchedRedirectUriProviders);

            var confirmed = await service.UpdateRedirectUrisAsync(42, new UpdateRedirectUrisRequest(["https://grafana.example.com/login/generic_oauth"], true), "tester");
            Assert.True(confirmed.Success);
            Assert.Contains(42, writeClient.PatchedRedirectUriProviders);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task UpdateRedirectUris_UnknownProvider_FailsClosed_RequiringConfirmation()
    {
        // Regression: providers missing from the local apps cache skipped the protected-app
        // check entirely. Unknown providers must fail closed behind an explicit confirmation.
        var (db, path) = CreateSqliteDb(d => d.AuthentikConfigs.Add(SeedConfig()));

        try
        {
            var writeClient = new StubWriteClient();
            var service = BuildOnboarding(db, writeClient);

            var denied = await service.UpdateRedirectUrisAsync(999, new UpdateRedirectUrisRequest(["https://app.example.com/cb"], false), "tester");
            Assert.False(denied.Success);
            Assert.True(denied.RequiresProtectedConfirmation);
            Assert.Empty(writeClient.PatchedRedirectUriProviders);

            var confirmed = await service.UpdateRedirectUrisAsync(999, new UpdateRedirectUrisRequest(["https://app.example.com/cb"], true), "tester");
            Assert.True(confirmed.Success);
            Assert.Contains(999, writeClient.PatchedRedirectUriProviders);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task UpdateRedirectUris_UnprotectedApp_ProceedsWithoutConfirmation()
    {
        var (db, path) = CreateSqliteDb(d =>
        {
            d.AuthentikConfigs.Add(SeedConfig());
            d.AuthentikAppsCache.Add(new AuthentikAppCache { AppSlug = "wiki", AppPk = "6", Name = "Wiki", ProviderPk = "43", ProviderType = "oauth2", IsProtected = false });
            d.SaveChanges();
        });

        try
        {
            var writeClient = new StubWriteClient();
            var service = BuildOnboarding(db, writeClient);

            var result = await service.UpdateRedirectUrisAsync(43, new UpdateRedirectUrisRequest(["https://wiki.example.com/cb"], false), "tester");
            Assert.True(result.Success);
            Assert.False(result.RequiresProtectedConfirmation);
            Assert.Contains(43, writeClient.PatchedRedirectUriProviders);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task UpdateRedirectUris_NonOauth2Provider_RejectedWithoutPatch()
    {
        // Regression: the write client targets /api/v3/providers/oauth2/{pk}/, so proxy
        // or other provider types must never be offered/allowed for redirect-URI edits.
        var (db, path) = CreateSqliteDb(d =>
        {
            d.AuthentikConfigs.Add(SeedConfig());
            d.AuthentikAppsCache.Add(new AuthentikAppCache
            {
                AppSlug = "argo",
                AppPk = "7",
                Name = "Argo CD",
                ProviderPk = "44",
                ProviderType = "proxy",
                IsProtected = false
            });
            d.SaveChanges();
        });

        try
        {
            var writeClient = new StubWriteClient();
            var service = BuildOnboarding(db, writeClient);

            var result = await service.UpdateRedirectUrisAsync(44, new UpdateRedirectUrisRequest(["https://argo.example.com/cb"], false), "tester");

            Assert.False(result.Success);
            Assert.False(result.RequiresProtectedConfirmation);
            Assert.Contains(result.Errors, e => e.Contains("OAuth2", StringComparison.Ordinal));
            Assert.Empty(writeClient.PatchedRedirectUriProviders);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task UpdateRedirectUris_Success_RefreshesCacheAndTriggersSync()
    {
        // Regression: after patching redirect URIs in Authentik the local cache and the
        // drift/health projections went stale until the next scheduled sync, while the UI
        // and MCP read tools refetch immediately.
        var (db, path) = CreateSqliteDb(d =>
        {
            d.AuthentikConfigs.Add(SeedConfig());
            d.AuthentikAppsCache.Add(new AuthentikAppCache
            {
                AppSlug = "grafana",
                AppPk = "5",
                Name = "Grafana",
                ProviderPk = "42",
                ProviderType = "oauth2",
                RedirectUrisJson = """[{"url":"https://old.example.com/cb","matching_mode":"strict","redirect_uri_type":"authorization"}]"""
            });
            d.SaveChanges();
        });

        try
        {
            var writeClient = new StubWriteClient();
            var syncStub = new StubSyncService();
            var service = BuildOnboarding(db, writeClient, syncStub);

            var result = await service.UpdateRedirectUrisAsync(42, new UpdateRedirectUrisRequest(["https://grafana.example.com/new/cb"], false), "tester");

            Assert.True(result.Success);
            Assert.Contains(42, writeClient.PatchedRedirectUriProviders);

            // Cache row updated in place so immediate refetches see the new URIs.
            var cached = await db.AuthentikAppsCache.AsNoTracking().SingleAsync();
            Assert.Contains("https://grafana.example.com/new/cb", cached.RedirectUrisJson);
            Assert.DoesNotContain("https://old.example.com/cb", cached.RedirectUrisJson);

            // Best-effort full sync triggered to reconcile drift findings & health.
            var call = Assert.Single(syncStub.Calls);
            Assert.Equal("manual", call.Trigger);
            Assert.Equal("tester", call.InitiatedBy);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task SyncNow_CacheRefreshFailure_RollsBackToPreviousCacheGeneration()
    {
        // Regression: the delete→re-add cache refresh was committed without a wrapping
        // transaction, so a failure between the two SaveChanges left authentik_apps_cache
        // completely empty until the next successful sync. The refreshed rows here carry
        // a duplicate AppSlug, which throws inside the foreach (between the saves); the
        // transaction must roll the deletion back so the previous generation survives.
        var (db, path) = CreateSqliteDb(d =>
        {
            d.AuthentikConfigs.Add(SeedConfig());
            d.AuthentikAppsCache.Add(new AuthentikAppCache
            {
                AppSlug = "old-app",
                AppPk = "1",
                Name = "Old App",
                ProviderType = "oauth2"
            });
            d.SaveChanges();
        });

        try
        {
            var readClient = new StubReadClient
            {
                // Two applications sharing one slug -> duplicate tracked-key throw while
                // adding refreshed rows, i.e. after the stale-row deletion was staged.
                Applications =
                [
                    new AuthentikApplicationRaw("8", "Dup A", "dup-app", null, null, null, null),
                    new AuthentikApplicationRaw("9", "Dup B", "dup-app", null, null, null, null)
                ]
            };
            var service = new AuthentikSyncService(
                db,
                readClient,
                new StubEncryption(),
                new StubDriftCorrelation(),
                ConfigWith(),
                NullLogger<AuthentikSyncService>.Instance);

            var snapshot = await service.SyncNowAsync();
            Assert.Equal("error", snapshot.Status);

            // The rollback restored the previous cache generation.
            var cached = await db.AuthentikAppsCache.AsNoTracking().ToListAsync();
            var row = Assert.Single(cached);
            Assert.Equal("old-app", row.AppSlug);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    /// <summary>
    /// Minimal <see cref="Microsoft.EntityFrameworkCore.Storage.IExecutionStrategy"/> for the
    /// Authentik sync test. EF Core 10 routes all async DB work — including the
    /// <c>Database.CreateExecutionStrategy().ExecuteAsync(...)</c> wrapper around the
    /// transactional cache refresh — through the internal
    /// <c>ExecuteAsync&lt;TState,TResult&gt;</c> member, where a retrying strategy performs
    /// its retry loop. This stand-in mirrors that: every operation is a pass-through, and a
    /// single transient (TimeoutException) failure is retried once, like the Npgsql
    /// retrying execution strategy (EnableRetryOnFailure) in cluster mode.
    /// </summary>
    private sealed class CountingRetryExecutionStrategy : Microsoft.EntityFrameworkCore.Storage.IExecutionStrategy
    {
        public int InnerAsyncInvocations { get; private set; }
        public int TransientRetries { get; private set; }
        public bool SawNestedOperation { get; private set; }
        private int _activeOperations;
        public Func<DbContext> DbContextAccessor { get; set; } = () => throw new InvalidOperationException("DbContextAccessor not set");

        // Faithful to NpgsqlRetryingExecutionStrategy: this strategy retries failures.
        public bool RetriesOnFailure => true;

        public bool ShouldRetryOn(Exception exception) => exception is TimeoutException;

        public async Task<TResult> ExecuteAsync<TState, TResult>(
            TState state,
            Func<DbContext, TState, CancellationToken, Task<TResult>> operation,
            Func<DbContext, TState, CancellationToken, Task<Microsoft.EntityFrameworkCore.Storage.ExecutionResult<TResult>>>? onCompleted = null,
            CancellationToken cancellationToken = default)
        {
            InnerAsyncInvocations++;
            if (_activeOperations > 0)
            {
                // An operation invoked another strategy operation: proof the caller
                // wrapped a composite unit of work (the transactional cache refresh)
                // in a strategy ExecuteAsync, so transient retries re-run the whole
                // unit including transaction creation.
                SawNestedOperation = true;
            }

            _activeOperations++;
            try
            {
                return await operation(DbContextAccessor(), state, cancellationToken);
            }
            catch (TimeoutException) when (TransientRetries == 0)
            {
                // One transient failure, then a clean retry — mirrors the strategy's
                // retry loop around whatever operation (query or SaveChanges) failed.
                TransientRetries++;
                return await operation(DbContextAccessor(), state, cancellationToken);
            }
            finally
            {
                _activeOperations--;
            }
        }

        public void Execute(Action operation) => operation();

        public TState Execute<TState>(Func<TState> operation, TState state) => operation();

        public TResult Execute<TState, TResult>(
            TState state,
            Func<DbContext, TState, TResult> operation,
            Func<DbContext, TState, Microsoft.EntityFrameworkCore.Storage.ExecutionResult<TResult>>? onCompleted = null)
            => operation(DbContextAccessor(), state);
    }

    /// <summary>
    /// Throws one simulated transient (TimeoutException) on the Nth SaveChanges call —
    /// with the fix in place, call #2 is the stale-cache deletion inside the strategy
    /// operation, so the retry exercises strategy re-entry and tracker cleanup.
    /// </summary>
    private sealed class FlakySaveChangesInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public int SaveChangesCount { get; private set; }
        public int TransientThrows { get; private set; }
        public int ThrowOnCallNumber { get; set; } = 2;

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            SaveChangesCount++;
            if (SaveChangesCount == ThrowOnCallNumber)
            {
                TransientThrows++;
                throw new TimeoutException("simulated transient PostgreSQL failure");
            }

            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task SyncNow_CacheRefreshRunsThroughExecutionStrategy_AndRecoversFromTransientFailure()
    {
        // Regression: the transactional cache refresh called BeginTransactionAsync
        // directly. PostgreSQL runs with EnableRetryOnFailure (a retrying execution
        // strategy), for which EF Core requires transactions and all dependent
        // operations to run through Database.CreateExecutionStrategy().ExecuteAsync —
        // the documented pattern. This test injects a counting strategy + a one-shot
        // transient SaveChanges failure and proves the refresh is routed through the
        // strategy, recovers via retry, and still refreshes the cache correctly.
        var path = Path.Combine(Path.GetTempPath(), $"cp-authentik-strategy-{Guid.NewGuid():N}.db");
        var strategy = new CountingRetryExecutionStrategy();
        var interceptor = new FlakySaveChangesInterceptor();

        // Create/schema-seed with a plain context: EF internal infrastructure
        // (EnsureCreated) routes through the execution strategy's advanced members,
        // which the minimal test strategy does not implement. The strategy-injected
        // context below only runs the sync, whose sole strategy interaction is the
        // cache-refresh ExecuteAsync wrapper under test.
        var plainOptions = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseSqlite($"Data Source={path}")
            .Options;

        await using (var seedDb = new ControlPlaneDbContext(plainOptions))
        {
            seedDb.Database.EnsureCreated();
            seedDb.AuthentikConfigs.Add(SeedConfig());
            seedDb.AuthentikAppsCache.Add(new AuthentikAppCache
            {
                AppSlug = "old-app",
                AppPk = "1",
                Name = "Old App",
                ProviderType = "oauth2"
            });
            seedDb.SaveChanges();
        }

        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseSqlite($"Data Source={path}", sqlite => sqlite.ExecutionStrategy(_ => strategy))
            .AddInterceptors(interceptor)
            .Options;

        await using (var db = new ControlPlaneDbContext(options))
        {
            strategy.DbContextAccessor = () => db;

            var readClient = new StubReadClient
            {
                Applications = [new AuthentikApplicationRaw("2", "New App", "new-app", null, null, null, null)]
            };
            var service = new AuthentikSyncService(
                db,
                readClient,
                new StubEncryption(),
                new StubDriftCorrelation(),
                ConfigWith(),
                NullLogger<AuthentikSyncService>.Instance);

            var snapshot = await service.SyncNowAsync();

            Assert.True(snapshot.Status == "ok",
                $"sync failed: {snapshot.ErrorMessage} | inner={strategy.InnerAsyncInvocations} retries={strategy.TransientRetries} saveChanges={interceptor.SaveChangesCount} throws={interceptor.TransientThrows}");

            // The cache refresh (and all async DB work) routed through the execution
            // strategy, and the one transient failure was retried cleanly.
            Assert.True(strategy.InnerAsyncInvocations > 0, "EF async work should route through the execution strategy");
            Assert.True(strategy.SawNestedOperation,
                "the transactional cache refresh must run inside a strategy ExecuteAsync operation " +
                "(Database.CreateExecutionStrategy().ExecuteAsync wrapper) so retries re-run the whole unit");
            Assert.Equal(1, strategy.TransientRetries);
            Assert.Equal(1, interceptor.TransientThrows);

            var cached = await db.AuthentikAppsCache.AsNoTracking().ToListAsync();
            var row = Assert.Single(cached);
            Assert.Equal("new-app", row.AppSlug);
        }

        if (File.Exists(path)) { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public async Task CreateOidcApp_ApplicationFailure_RollsBackProvider()
    {
        var (db, path) = CreateSqliteDb(d => d.AuthentikConfigs.Add(SeedConfig()));

        try
        {
            var writeClient = new StubWriteClient { ThrowOnAppCreate = new HttpRequestException("application create failed") };
            var service = BuildOnboarding(db, writeClient);

            var result = await service.CreateOidcAppAsync(
                new OidcAppPreviewRequest("My App", null, "https://app.example.com", null, null, ["https://app.example.com/cb"], [], "confidential"),
                "tester");

            Assert.False(result.Success);
            Assert.Equal("application", result.FailedStep);
            Assert.Equal("cleaned_up", result.RollbackStatus);
            Assert.Empty(result.OrphanedResources);
            Assert.Contains(42, writeClient.DeletedProvidersForRollback);
            Assert.Empty(writeClient.DeletedApplicationsForRollback);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task CreateOidcApp_BindingFailure_RollsBackAppAndProvider()
    {
        var (db, path) = CreateSqliteDb(d => d.AuthentikConfigs.Add(SeedConfig()));

        try
        {
            var writeClient = new StubWriteClient { ThrowOnBindingCreate = new HttpRequestException("binding create failed") };
            var service = BuildOnboarding(db, writeClient);

            var result = await service.CreateOidcAppAsync(
                new OidcAppPreviewRequest("My App", null, null, null, null, ["https://app.example.com/cb"], ["group-1"], "confidential"),
                "tester");

            Assert.False(result.Success);
            Assert.Equal("policy_bindings", result.FailedStep);
            Assert.Equal("cleaned_up", result.RollbackStatus);
            Assert.Empty(result.OrphanedResources);
            Assert.Contains("my-app", writeClient.DeletedApplicationsForRollback);
            Assert.Contains(42, writeClient.DeletedProvidersForRollback);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task CreateOidcApp_MissingWriteToken_FailsClosed()
    {
        var (db, path) = CreateSqliteDb(d => d.AuthentikConfigs.Add(SeedConfig(writeToken: null)));

        try
        {
            var writeClient = new StubWriteClient();
            var service = BuildOnboarding(db, writeClient);

            var result = await service.CreateOidcAppAsync(
                new OidcAppPreviewRequest("My App", null, null, null, null, ["https://app.example.com/cb"], []),
                "tester");

            Assert.False(result.Success);
            Assert.Contains("write token", result.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(writeClient.DeletedProvidersForRollback);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task Preview_DuplicateSlug_ReportsConflict()
    {
        var (db, path) = CreateSqliteDb(d =>
        {
            d.AuthentikConfigs.Add(SeedConfig());
            d.AuthentikAppsCache.Add(new AuthentikAppCache { AppSlug = "grafana", AppPk = "5", Name = "Grafana" });
            d.SaveChanges();
        });

        try
        {
            var service = BuildOnboarding(db, new StubWriteClient());
            var preview = await service.PreviewOidcAppAsync(
                new OidcAppPreviewRequest("Grafana", null, null, null, null, ["https://grafana.example.com/cb"], []));

            Assert.False(preview.Valid);
            Assert.Contains(preview.Errors, e => e.StartsWith("CONFLICT:", StringComparison.Ordinal));
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    // ==================================================================
    // 4. Temporal scheduling: reconciler + fallback registration
    // ==================================================================

    [Fact]
    public void AddRecurringJobFallbacks_RegistersOnlyWhenTemporalDisabled()
    {
        static int CountRegistered(params (string Key, string Value)[] configEntries)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            TemporalFallbackRegistration.AddRecurringJobFallbacks(services, ConfigWith(configEntries));
            return services.Count(d => d.ImplementationType == typeof(TemporalFallbackWorker));
        }

        // Explicitly enabled -> Temporal schedules own the jobs; no fallback.
        Assert.Equal(0, CountRegistered(("Temporal:Enabled", "true")));
        // Explicitly disabled -> fallback runner registered.
        Assert.Equal(1, CountRegistered(("Temporal:Enabled", "false")));
        // Missing section -> TemporalOptions default (Enabled=true) -> no fallback.
        Assert.Equal(0, CountRegistered());
    }

    [Fact]
    public async Task Reconciler_EnsuresAllFiveSchedules_IncludingAuthentik_WhenConfigured()
    {
        var (db, path) = CreateSqliteDb(d => d.AuthentikConfigs.Add(SeedConfig(syncIntervalMinutes: 45)));
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ControlPlaneDbContext>(o => o.UseSqlite($"Data Source={path}"));
            var provider = services.BuildServiceProvider();
            var scopeFactory = new RootScopeFactory(provider);
            var schedules = new RecordingScheduleService();

            var reconciler = new TemporalScheduleReconciler(
                scopeFactory,
                schedules,
                Options.Create(new SnapshotRetentionOptions()),
                Options.Create(new AgentBinarySyncOptions()),
                NullLogger<TemporalScheduleReconciler>.Instance);

            await reconciler.StartAsync(CancellationToken.None);

            // Regression: the reconciler omitted AuthentikSync even when Temporal was enabled.
            var authentik = Assert.Single(schedules.Ensured, e => e.ScheduleId == TemporalScheduleIds.AuthentikSync);
            Assert.Equal("AuthentikSyncWorkflow", authentik.WorkflowType);
            Assert.Equal(TimeSpan.FromMinutes(45), authentik.Interval);
            Assert.False(authentik.Paused);

            // All four pre-existing schedules are still reconciled.
            Assert.Contains(schedules.Ensured, e => e.ScheduleId == TemporalScheduleIds.CloudflareSync);
            Assert.Contains(schedules.Ensured, e => e.ScheduleId == TemporalScheduleIds.SecurityAudit);
            Assert.Contains(schedules.Ensured, e => e.ScheduleId == TemporalScheduleIds.SnapshotRetention);
            Assert.Contains(schedules.Ensured, e => e.ScheduleId == TemporalScheduleIds.AgentBinarySync);
            Assert.Empty(schedules.Deleted);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task Reconciler_DeletesAuthentikSchedule_WhenNotConfigured()
    {
        var (db, path) = CreateSqliteDb();
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ControlPlaneDbContext>(o => o.UseSqlite($"Data Source={path}"));
            var provider = services.BuildServiceProvider();
            var scopeFactory = new RootScopeFactory(provider);
            var schedules = new RecordingScheduleService();

            var reconciler = new TemporalScheduleReconciler(
                scopeFactory,
                schedules,
                Options.Create(new SnapshotRetentionOptions()),
                Options.Create(new AgentBinarySyncOptions()),
                NullLogger<TemporalScheduleReconciler>.Instance);

            await reconciler.StartAsync(CancellationToken.None);

            Assert.Contains(TemporalScheduleIds.AuthentikSync, schedules.Deleted);
            Assert.DoesNotContain(schedules.Ensured, e => e.ScheduleId == TemporalScheduleIds.AuthentikSync);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task FallbackWorker_RunDueJobs_PacesJobsByConfiguredIntervals()
    {
        // Regression: with Temporal disabled, all recurring jobs used to stop entirely.
        // The in-process fallback runner must execute and pace each job by its configured
        // interval (Authentik from the DB row, retention/agent-binary from options).
        var (db, path) = CreateSqliteDb(d =>
        {
            d.AuthentikConfigs.Add(SeedConfig(syncIntervalMinutes: 60));
            d.SystemSettings.Add(new SystemSetting { Key = SecurityAuditSettings.SettingKey, ValueJson = """{"Enabled":false}""" });
            d.SaveChanges();
        });

        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ControlPlaneDbContext>(o => o.UseSqlite($"Data Source={path}"));
            var retention = new RecordingRetentionService();
            var agentSync = new RecordingAgentBinarySync();
            var authentikSync = new RecordingAuthentikSyncForFallback();
            services.AddSingleton<ISnapshotRetentionService>(retention);
            services.AddSingleton<IAgentBinarySyncService>(agentSync);
            services.AddSingleton<IAuthentikSyncService>(authentikSync);
            services.AddSingleton<ICloudflareService, ThrowingCloudflareService>();
            services.AddSingleton<ISecurityAuditService, StubSecurityAuditService>();
            var provider = services.BuildServiceProvider();
            var scopeFactory = new RootScopeFactory(provider);

            var worker = new TemporalFallbackWorker(
                scopeFactory,
                Options.Create(new SnapshotRetentionOptions { Enabled = true, ScanIntervalMinutes = 30 }),
                Options.Create(new AgentBinarySyncOptions { Enabled = true, SyncIntervalHours = 2 }),
                new CloudflareSyncWorker(scopeFactory, NullLogger<CloudflareSyncWorker>.Instance),
                new SecurityAuditWorker(scopeFactory, NullLogger<SecurityAuditWorker>.Instance),
                NullLogger<TemporalFallbackWorker>.Instance);

            var t0 = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

            // First tick: every job runs once (cloudflare no-ops without config;
            // security audit is disabled via settings).
            await worker.RunDueJobsAsync(t0, CancellationToken.None);
            Assert.Equal(1, authentikSync.InitiatedByValues.Count);
            Assert.Equal("FallbackWorker", authentikSync.InitiatedByValues[0]);
            Assert.Equal(1, retention.PruneCalls);
            Assert.Equal(1, agentSync.SyncCalls);

            // Not yet due (authentik 60m, retention 30m, agent-binary 2h).
            await worker.RunDueJobsAsync(t0.AddMinutes(29), CancellationToken.None);
            Assert.Equal(1, authentikSync.InitiatedByValues.Count);
            Assert.Equal(1, retention.PruneCalls);
            Assert.Equal(1, agentSync.SyncCalls);

            // Retention due at 30m; authentik/agent-binary still not.
            await worker.RunDueJobsAsync(t0.AddMinutes(31), CancellationToken.None);
            Assert.Equal(1, authentikSync.InitiatedByValues.Count);
            Assert.Equal(2, retention.PruneCalls);
            Assert.Equal(1, agentSync.SyncCalls);

            // Authentik due just past 60m; agent-binary still not (2h).
            await worker.RunDueJobsAsync(t0.AddMinutes(61), CancellationToken.None);
            Assert.Equal(2, authentikSync.InitiatedByValues.Count);

            // Agent-binary due at 2h.
            await worker.RunDueJobsAsync(t0.AddHours(2).AddMinutes(1), CancellationToken.None);
            Assert.Equal(2, agentSync.SyncCalls);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    /// <summary>Adapts a root ServiceProvider to IServiceScopeFactory for host-style services.</summary>
    private sealed class RootScopeFactory : IServiceScopeFactory
    {
        private readonly IServiceProvider _provider;
        public RootScopeFactory(IServiceProvider provider) => _provider = provider;
        public IServiceScope CreateScope() => _provider.CreateScope();
    }

    // ==================================================================
    // 5. MCP: Authentik write gate, tool registration & secret policy
    // ==================================================================

    private static ClaimsPrincipal Principal(params string[] roles) =>
        new(new ClaimsIdentity(
            roles.Select(r => (Claim)new Claim(ClaimTypes.Role, r))
                .Append(new Claim(ClaimTypes.Name, "mcp-tester"))
                .ToArray(),
            "Test"));

    [Fact]
    public void Evaluate_AuthentikWriteGate_Matrix()
    {
        var operatorUser = Principal(AuthConstants.RoleOperator);
        var viewerUser = Principal(AuthConstants.RoleViewer);

        // Write gate closed -> denied with actionable reason, for any role.
        var closed = new McpAuthorizationOptions { AllowAuthentikWrites = false };
        var denied = McpToolAuthorizationFilter.Evaluate(operatorUser, closed, "authentik_create_oidc_app", AuthConstants.RoleOperator, McpWriteGate.Authentik);
        Assert.False(denied.Allowed);
        Assert.Contains("AllowAuthentikWrites", denied.Reason);

        // Write gate open -> Operator allowed.
        var open = new McpAuthorizationOptions { AllowAuthentikWrites = true };
        Assert.True(McpToolAuthorizationFilter.Evaluate(operatorUser, open, "authentik_create_oidc_app", AuthConstants.RoleOperator, McpWriteGate.Authentik).Allowed);

        // Role gate still applies with the write flag open: Viewer cannot write.
        var viewerDenied = McpToolAuthorizationFilter.Evaluate(viewerUser, open, "authentik_update_oidc_redirect_uris", AuthConstants.RoleOperator, McpWriteGate.Authentik);
        Assert.False(viewerDenied.Allowed);
        Assert.Contains("Operator", viewerDenied.Reason);

        // Read tools (no gate) work for Viewer regardless of write flags.
        Assert.True(McpToolAuthorizationFilter.Evaluate(viewerUser, closed, "authentik_list_apps", AuthConstants.RoleViewer, McpWriteGate.None).Allowed);
        Assert.True(McpToolAuthorizationFilter.Evaluate(viewerUser, open, "authentik_get_health_status", AuthConstants.RoleViewer, McpWriteGate.None).Allowed);

        // Authentik flag must NOT unlock Cloudflare writes and vice versa (separate gates).
        var cfDenied = McpToolAuthorizationFilter.Evaluate(operatorUser, open, "cf_purge_cache", AuthConstants.RoleOperator, McpWriteGate.Cloudflare);
        Assert.False(cfDenied.Allowed);
        var cfOpen = new McpAuthorizationOptions { AllowCloudflareWrites = true, AllowAuthentikWrites = false };
        Assert.True(McpToolAuthorizationFilter.Evaluate(operatorUser, cfOpen, "cf_purge_cache", AuthConstants.RoleOperator, McpWriteGate.Cloudflare).Allowed);

        // Unauthenticated callers are always denied.
        Assert.False(McpToolAuthorizationFilter.Evaluate(null, open, "authentik_sync_now", AuthConstants.RoleOperator, McpWriteGate.None).Allowed);

        // Explicit denylist beats everything.
        var denylisted = new McpAuthorizationOptions { AllowAuthentikWrites = true, DeniedTools = ["authentik_sync_now"] };
        Assert.False(McpToolAuthorizationFilter.Evaluate(operatorUser, denylisted, "authentik_sync_now", AuthConstants.RoleOperator, McpWriteGate.None).Allowed);
    }

    [Fact]
    public void AllEightAuthentikMcpTools_AreRegistered_WithExpectedNames()
    {
        var registered = typeof(ControlPlaneMcpTools).GetMethods()
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>())
            .Where(a => a is not null)
            .Select(a => a!.Name)
            .Where(n => n != null && n.StartsWith("authentik_", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("authentik_list_apps", registered);
        Assert.Contains("authentik_list_providers", registered);
        Assert.Contains("authentik_get_health_status", registered);
        Assert.Contains("authentik_get_drift_audit", registered);
        Assert.Contains("authentik_list_groups", registered);
        Assert.Contains("authentik_sync_now", registered);
        Assert.Contains("authentik_create_oidc_app", registered);
        Assert.Contains("authentik_update_oidc_redirect_uris", registered);
        Assert.Equal(8, registered.Count);
    }

    private static ControlPlaneMcpTools BuildMcpTools(
        ControlPlaneDbContext db,
        StubOnboardingService? onboarding = null,
        StubSyncService? sync = null,
        McpToolAuthorizationFilter? filter = null)
    {
        var connMgr = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);
        var hostService = new HostService(db, NullLogger<HostService>.Instance, connMgr);
        return new ControlPlaneMcpTools(
            db,
            hostService,
            null!,
            null!,
            null!,
            connMgr,
            authentikSyncService: sync,
            authentikOnboardingService: onboarding,
            authentikReadClient: new StubReadClient(),
            secretEncryption: new StubEncryption(),
            mcpAuthFilter: filter);
    }

    private static McpToolAuthorizationFilter FilterFor(ClaimsPrincipal? user, McpAuthorizationOptions options)
    {
        var accessor = new HttpContextAccessor();
        if (user != null)
        {
            accessor.HttpContext = new DefaultHttpContext { User = user };
        }
        return new McpToolAuthorizationFilter(Options.Create(options), accessor, NullLogger<McpToolAuthorizationFilter>.Instance);
    }

    [Fact]
    public async Task CreateOidcAppMcpTool_NeverSurfacesClientSecret()
    {
        var (db, path) = CreateSqliteDb();
        try
        {
            var onboarding = new StubOnboardingService
            {
                // Confidential create result carrying a one-time secret.
                CreateResult = new OidcAppCreateResult(
                    true, "my-app", 42, "client-abc", "SUPER-SECRET-VALUE",
                    "https://auth.example.com/application/o/my-app/", null, null, null, [])
            };

            // Gate closed -> forbidden before any mutation.
            var gatedTools = BuildMcpTools(db, onboarding, filter: FilterFor(Principal(AuthConstants.RoleOperator), new McpAuthorizationOptions { AllowAuthentikWrites = false }));
            var gatedJson = JsonSerializer.Serialize(await gatedTools.authentik_create_oidc_app("My App", redirectUris: ["https://app.example.com/cb"]));
            Assert.Contains("forbidden", gatedJson);
            Assert.DoesNotContain("SUPER-SECRET-VALUE", gatedJson);

            // Gate open -> success, but the raw secret must NEVER appear in the MCP response.
            var openTools = BuildMcpTools(db, onboarding, filter: FilterFor(Principal(AuthConstants.RoleOperator), new McpAuthorizationOptions { AllowAuthentikWrites = true }));
            var json = JsonSerializer.Serialize(await openTools.authentik_create_oidc_app("My App", redirectUris: ["https://app.example.com/cb"]));
            Assert.DoesNotContain("SUPER-SECRET-VALUE", json);
            Assert.Contains("client-abc", json);
            Assert.Contains("secretHandoffNote", json);
            Assert.Contains("AI Agent via MCP", json);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task UpdateRedirectUrisMcpTool_ProtectedApp_RequiresExplicitConfirm()
    {
        var (db, path) = CreateSqliteDb();
        try
        {
            var onboarding = new StubOnboardingService
            {
                UpdateResult = new UpdateRedirectUrisResult(
                    false, true, "homelab-manager",
                    "Application 'homelab-manager' is protected. Confirm modification to prevent self-lockout.",
                    [], [])
            };
            var tools = BuildMcpTools(db, onboarding, filter: FilterFor(Principal(AuthConstants.RoleOperator), new McpAuthorizationOptions { AllowAuthentikWrites = true }));

            var json = JsonSerializer.Serialize(await tools.authentik_update_oidc_redirect_uris(42, ["https://manage.example.com/cb"]));
            Assert.Contains("requiresProtectedConfirmation", json);
            Assert.DoesNotContain("\"success\":true", json.Replace(" ", ""));
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task SyncNowMcpTool_RecordsAiAgentAuditActor()
    {
        var (db, path) = CreateSqliteDb();
        try
        {
            var sync = new StubSyncService();
            var tools = BuildMcpTools(db, sync: sync, filter: FilterFor(Principal(AuthConstants.RoleOperator), new McpAuthorizationOptions()));

            var result = await tools.authentik_sync_now();
            var call = Assert.Single(sync.Calls);
            Assert.Equal("manual", call.Trigger);
            Assert.Equal(McpToolAuthorizationFilter.McpAuditActor, call.InitiatedBy);

            var json = JsonSerializer.Serialize(result);
            Assert.Contains(McpToolAuthorizationFilter.McpAuditActor, json);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task ListAppsMcpTool_ReturnsCachedApps_WithProtectedFlag()
    {
        var (db, path) = CreateSqliteDb(d =>
        {
            d.AuthentikAppsCache.Add(new AuthentikAppCache
            {
                AppSlug = "homelab-manager",
                AppPk = "1",
                Name = "Homelab Manager",
                ProviderPk = "10",
                ProviderType = "oauth2",
                ClientId = "client-1",
                ClientType = "confidential",
                RedirectUrisJson = """[{"url":"https://manage.example.com/cb","matching_mode":"strict","redirect_uri_type":"authorization"}]""",
                IsProtected = true
            });
            d.SaveChanges();
        });

        try
        {
            var tools = BuildMcpTools(db, filter: FilterFor(Principal(AuthConstants.RoleViewer), new McpAuthorizationOptions()));
            var result = await tools.authentik_list_apps();
            var json = JsonSerializer.Serialize(result);
            Assert.Contains("homelab-manager", json);
            Assert.Contains("\"isProtected\":true", json.Replace(" ", ""));

            // Even with the write flag open, a Viewer is rejected by the role gate.
            var viewerWriteTools = BuildMcpTools(db, filter: FilterFor(Principal(AuthConstants.RoleViewer), new McpAuthorizationOptions { AllowAuthentikWrites = true }));
            var writeJson = JsonSerializer.Serialize(await viewerWriteTools.authentik_create_oidc_app("X"));
            Assert.Contains("forbidden", writeJson);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }
}