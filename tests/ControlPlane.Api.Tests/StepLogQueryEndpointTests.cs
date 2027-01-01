using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Jobs;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Coverage for the debug/job-log endpoints (review #7 / #10):
///  - /api/v1/debug/execute-command is Admin-gated and NORMALIZES the shell
///    (trim + lowercase) before validation and before it hits the wire.
///  - cpat_ tokens / --token arguments are redacted from persisted state.
///  - /api/v1/jobs/{id}/logs is Viewer-gated.
/// Runs on the in-memory TestServer against SQLite (no Docker required).
/// </summary>
public class StepLogQueryEndpointTests : IAsyncLifetime
{
    private sealed class RoleAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public static string[] Roles { get; set; } = [AuthConstants.RoleAdmin];

        public RoleAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder) : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var claims = Roles.Select(r => new Claim(ClaimTypes.Role, r)).ToList();
            claims.Add(new Claim(ClaimTypes.Name, "tester"));
            var identity = new ClaimsIdentity(claims, "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private Guid _seededHostId;

    public async Task InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"cp-steplog-{Guid.NewGuid():N}.db");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddLogging();
        builder.Services.AddOptions();
        builder.Services.AddDbContext<ControlPlaneDbContext>(opts => opts.UseSqlite($"Data Source={_dbPath}"));
        builder.Services.AddSingleton<AgentConnectionManager>(sp =>
            new AgentConnectionManager(sp.GetRequiredService<ILogger<AgentConnectionManager>>()));

        builder.Services.AddAuthentication("Test")
            .AddScheme<AuthenticationSchemeOptions, RoleAuthHandler>("Test", _ => { });
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthConstants.RequireAdmin, p => p.RequireRole(AuthConstants.RoleAdmin));
            options.AddPolicy(AuthConstants.RequireOperator, p => p.RequireRole(AuthConstants.RoleAdmin, AuthConstants.RoleOperator));
            options.AddPolicy(AuthConstants.RequireViewer, p => p.RequireRole(AuthConstants.RoleAdmin, AuthConstants.RoleOperator, AuthConstants.RoleViewer));
        });

        _app = builder.Build();

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Database.EnsureCreated();
            var host = new HostEntity { Hostname = "steplog-target", IpAddress = "10.8.0.1", OsFamily = "linux_ubuntu" };
            host.Agent.Installed = true;
            db.Hosts.Add(host);
            db.SaveChanges();
            _seededHostId = host.Id;
        }

        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapJobLogEndpoints();
        await _app.StartAsync();
        _client = _app.GetTestClient();
        RoleAuthHandler.Roles = [AuthConstants.RoleAdmin];
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        if (File.Exists(_dbPath))
        {
            try { File.Delete(_dbPath); } catch { }
        }
    }

    private async Task<HttpResponseMessage> PostDebugCommandAsync(object body, string[]? roles = null)
    {
        if (roles is not null)
        {
            RoleAuthHandler.Roles = roles;
        }

        try
        {
            return await _client.PostAsync(
                "/api/v1/debug/execute-command",
                new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
        }
        finally
        {
            RoleAuthHandler.Roles = [AuthConstants.RoleAdmin];
        }
    }

    // --- Unit: shell normalization (review #7) ---

    [Fact]
    public void NormalizeShell_TrimsAndLowercases()
    {
        Assert.Null(StepLogQueryEndpoints.NormalizeShell(null));
        Assert.Null(StepLogQueryEndpoints.NormalizeShell(""));
        Assert.Null(StepLogQueryEndpoints.NormalizeShell("   "));
        Assert.Equal("powershell", StepLogQueryEndpoints.NormalizeShell(" PowerShell "));
        Assert.Equal("sh", StepLogQueryEndpoints.NormalizeShell("SH"));
        Assert.Equal("cmd", StepLogQueryEndpoints.NormalizeShell("Cmd"));
    }

    // --- Unit: secret redaction ---

    [Fact]
    public void RedactSensitiveData_HidesTokensAndTokenFlags()
    {
        var redacted = StepLogQueryEndpoints.RedactSensitiveData(
            "controlplane-agent install --token cpat_abcdef0123456789xyz --hub-url wss://hub");

        Assert.DoesNotContain("cpat_abcdef0123456789xyz", redacted);
        Assert.DoesNotContain("--token cpat_", redacted);
        Assert.Contains("[REDACTED", redacted);
        // Non-secret flags survive.
        Assert.Contains("--hub-url", redacted);
    }

    [Fact]
    public void RedactSensitiveData_HidesEqualsFormTokenFlag()
    {
        // The equals form ('--token=<value>') was not matched by the flag
        // pattern, leaking non-cpat_ (legacy) token values echoed in command
        // lines / ActiveStep text.
        var redacted = StepLogQueryEndpoints.RedactSensitiveData(
            "controlplane-agent install --token=legacy-secret-value --insecure");

        Assert.DoesNotContain("legacy-secret-value", redacted);
        Assert.Contains("--token [REDACTED]", redacted);
        // Non-secret flags survive.
        Assert.Contains("--insecure", redacted);
    }

    // --- Endpoint: RBAC + validation ---

    [Fact]
    public async Task ExecuteCommand_ViewerRole_Returns403()
    {
        var response = await PostDebugCommandAsync(
            new { hostId = _seededHostId, command = "uptime" },
            roles: [AuthConstants.RoleViewer]);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ExecuteCommand_EmptyCommand_Returns400()
    {
        var response = await PostDebugCommandAsync(
            new { hostId = _seededHostId, command = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ExecuteCommand_UnknownShell_Returns400()
    {
        var response = await PostDebugCommandAsync(
            new { hostId = _seededHostId, command = "dir", shell = "tcsh" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Invalid shell", body);
    }

    [Fact]
    public async Task ExecuteCommand_MixedCaseShell_IsNormalizedNotRejected()
    {
        // " SH " normalizes to "sh" (valid) — the host is offline, so the
        // response is the OFFLINE 400, proving the shell passed validation.
        var response = await PostDebugCommandAsync(
            new { hostId = _seededHostId, command = "echo hi", shell = " SH " });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("offline", body);
        Assert.DoesNotContain("Invalid shell", body);
    }

    [Fact]
    public async Task GetJobLogs_ViewerRole_Returns200EmptyList()
    {
        RoleAuthHandler.Roles = [AuthConstants.RoleViewer];
        try
        {
            var response = await _client.GetAsync($"/api/v1/jobs/{Guid.NewGuid()}/logs");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal("[]", body.Trim());
        }
        finally
        {
            RoleAuthHandler.Roles = [AuthConstants.RoleAdmin];
        }
    }
}