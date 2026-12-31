using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.SecurityAudit;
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
/// Regression coverage for the SBOM collection cancellation endpoints:
///  - POST /api/v1/security/sboms/{hostId}/cancel  (Operator)
///  - POST /api/v1/security/sboms/cancel-all       (Operator)
///
/// Runs on the in-memory TestServer against SQLite (dual-topology portable, no
/// Docker/Postgres required). The dispatcher runs for real; only the agent
/// command transport is faked.
/// </summary>
public class SbomCancelEndpointTests : IAsyncLifetime
{
    private sealed class AdminAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public AdminAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder) : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "operator"), new Claim(ClaimTypes.Role, AuthConstants.RoleAdmin)],
                "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    /// <summary>
    /// Fake agent command transport: 'collect_sbom' commands block until the
    /// dispatcher's linked cancellation token fires or the gate is released.
    /// </summary>
    private sealed class BlockingCommandExecutor : IAgentCommandExecutor
    {
        private readonly TaskCompletionSource<bool> _gate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly object _lock = new();
        private readonly List<Guid> _startedHosts = new();

        public IReadOnlyList<Guid> StartedHosts
        {
            get { lock (_lock) return _startedHosts.ToArray(); }
        }

        public Task<AgentCommandResult> ExecuteCommandAsync(
            Guid hostId, Guid jobId, string command, string[] args, CancellationToken cancellationToken = default)
        {
            lock (_lock) { _startedHosts.Add(hostId); }

            var tcs = new TaskCompletionSource<AgentCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            _ = tcs.Task.ContinueWith(
                _ => registration.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            _ = _gate.Task.ContinueWith(
                _ => tcs.TrySetResult(new AgentCommandResult(true, 0, null)),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return tcs.Task;
        }

        public void Release() => _gate.TrySetResult(true);

        public void NotifyFrame(Guid hostId, AgentFrameData frame) { }
    }

    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private BlockingCommandExecutor _executor = null!;

    public async Task InitializeAsync()
    {
        _executor = new BlockingCommandExecutor();
        _dbPath = Path.Combine(Path.GetTempPath(), $"cp-sbom-cancel-{Guid.NewGuid():N}.db");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddLogging();
        builder.Services.AddOptions();
        builder.Services.AddDbContext<ControlPlaneDbContext>(opts => opts.UseSqlite($"Data Source={_dbPath}"));
        builder.Services.AddSingleton<IAgentCommandExecutor>(_executor);
        builder.Services.AddSingleton<AgentConnectionManager>(sp =>
            new AgentConnectionManager(sp.GetRequiredService<ILogger<AgentConnectionManager>>()));
        builder.Services.AddSingleton<ISbomCollectionDispatcher, SbomCollectionDispatcher>();
        // Unified agent auth (Option A): endpoint dependency of the SBOM upload
        // routes; default-constructed (no ApiKey configured) keeps the keyless
        // host-GUID path working for this fixture.
        builder.Services.AddSingleton<AgentAuthenticationService>();

        builder.Services.AddAuthentication("Test")
            .AddScheme<AuthenticationSchemeOptions, AdminAuthHandler>("Test", _ => { });
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthConstants.RequireAdmin, p => p.RequireRole(AuthConstants.RoleAdmin));
            options.AddPolicy(AuthConstants.RequireOperator, p => p.RequireRole(AuthConstants.RoleAdmin, AuthConstants.RoleOperator));
            options.AddPolicy(AuthConstants.RequireViewer, p => p.RequireRole(AuthConstants.RoleAdmin, AuthConstants.RoleOperator, AuthConstants.RoleViewer));
        });

        _app = builder.Build();

        // Seed hosts: one idle, one 'Collecting' (running on this pod), one
        // 'Collecting' only in the DB (peer-pod scenario).
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Database.EnsureCreated();

            var idle = new HostEntity { Hostname = "sbom-idle", IpAddress = "10.9.9.1", OsFamily = "linux_ubuntu" };
            idle.Agent.Installed = true;
            var running = new HostEntity { Hostname = "sbom-running", IpAddress = "10.9.9.2", OsFamily = "linux_ubuntu" };
            running.Agent.Installed = true;
            running.Agent.LastSbomCollectStatus = SbomCollectStatuses.Collecting;
            var peer = new HostEntity { Hostname = "sbom-peer", IpAddress = "10.9.9.3", OsFamily = "linux_ubuntu" };
            peer.Agent.Installed = true;
            peer.Agent.LastSbomCollectStatus = SbomCollectStatuses.Collecting;
            db.Hosts.AddRange(idle, running, peer);
            db.SaveChanges();
        }

        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapHostSbomEndpoints();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _executor.Release();
        _client.Dispose();
        await _app.DisposeAsync();
        if (File.Exists(_dbPath))
        {
            try { File.Delete(_dbPath); } catch { }
        }
    }

    private async Task<string?> ReadStatusAsync(Guid hostId)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        return await db.Hosts.AsNoTracking()
            .Where(h => h.Id == hostId)
            .Select(h => h.Agent.LastSbomCollectStatus)
            .FirstOrDefaultAsync();
    }

    private async Task<Guid> SeedHostAsync(string hostname)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var host = new HostEntity { Hostname = hostname, IpAddress = "10.9.9.9", OsFamily = "linux_ubuntu" };
        host.Agent.Installed = true;
        db.Hosts.Add(host);
        await db.SaveChangesAsync();
        return host.Id;
    }

    [Fact]
    public async Task CancelEndpoint_UnknownHost_Returns404()
    {
        var response = await _client.PostAsync($"/api/v1/security/sboms/{Guid.NewGuid()}/cancel", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task CancelEndpoint_IdleHost_Returns200WithCancelledFalse()
    {
        var idleId = await SeedHostAsync("sbom-idle-2");

        var response = await _client.PostAsync($"/api/v1/security/sboms/{idleId}/cancel", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("cancelled").GetBoolean());
        Assert.Contains("No SBOM collection is currently in progress", doc.RootElement.GetProperty("message").GetString()!, StringComparison.Ordinal);

        // An idle host is never flipped to 'Cancelled' (no fabricated cancel).
        Assert.Null(await ReadStatusAsync(idleId));
    }

    [Fact]
    public async Task CancelEndpoint_CollectingHost_PersistsCancelledAndReturnsTrue()
    {
        // 'sbom-running' is Collecting in the DB (peer-pod simulation: no local
        // dispatcher entry, so the cancel converges purely through the DB status).
        Guid hostId;
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            hostId = await db.Hosts.AsNoTracking()
                .Where(h => h.Hostname == "sbom-running")
                .Select(h => h.Id)
                .FirstAsync();
        }

        var response = await _client.PostAsync($"/api/v1/security/sboms/{hostId}/cancel", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("cancelled").GetBoolean());
        Assert.Contains("sbom-running", doc.RootElement.GetProperty("message").GetString()!, StringComparison.Ordinal);

        Assert.Equal(SbomCollectStatuses.Cancelled, await ReadStatusAsync(hostId));
    }

    [Fact]
    public async Task CancelAllEndpoint_CancelsEveryCollectingHost()
    {
        var response = await _client.PostAsync("/api/v1/security/sboms/cancel-all", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        // Seeded exactly two 'Collecting' hosts.
        Assert.Equal(2, doc.RootElement.GetProperty("cancelled").GetInt32());
        Assert.Contains("Cancelled 2 in-progress SBOM collection(s).", doc.RootElement.GetProperty("message").GetString()!, StringComparison.Ordinal);

        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var collecting = await db.Hosts.AsNoTracking()
            .CountAsync(h => h.Agent.LastSbomCollectStatus == SbomCollectStatuses.Collecting);
        Assert.Equal(0, collecting);
    }
}