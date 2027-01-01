using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ControlPlane.Api.Features.Adapters.Proxmox;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Discovery;
using ControlPlane.Api.Features.Hosts;
using ControlPlane.Api.Features.Mcp;
using ControlPlane.Api.Features.Orchestration;
using ControlPlane.Api.Features.Orchestration.Pipelines;
using ControlPlane.Api.Hubs;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Coverage for Proxmox VE guest power management:
///  - ProxmoxClient power action HTTP wire format (POST /nodes/{node}/{qemu|lxc}/{vmid}/status/{action}).
///  - ProxmoxPowerService validation, dispatch, cache invalidation, and error mapping.
///  - REST endpoints POST /api/v1/hosts/{id}/proxmox/power and GET /api/v1/hosts/{id}/proxmox/tasks/{upid}.
///  - HostService Proxmox.Status population on list endpoints while preserving vitals:null fallback contract.
///  - MCP tool execute_proxmox_power_action role enforcement and audit actor.
/// Runs on SQLite + TestServer (dual-topology portable, no Docker/Postgres required).
/// </summary>
public class ProxmoxPowerTests : IDisposable
{
    private const string UpidPrefix = "UPID:pve1:";

    // ---------- Fakes ----------

    private sealed class RecordingProxmoxClient : IProxmoxClient
    {
        public List<string> Calls { get; } = new();
        public Dictionary<string, string> ThrowMessages { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ProxmoxTaskStatus TaskStatus { get; set; } = new("running");
        public List<ProxmoxClusterResourceDto> Resources { get; set; } = new();
        public int DiscoverCalls;

        private Task<string> Record(string action, string node, int vmid, bool isLxc)
        {
            Calls.Add($"{action}:{node}:{vmid}:{(isLxc ? "lxc" : "qemu")}");
            if (ThrowMessages.TryGetValue(action, out var msg))
            {
                throw new HttpRequestException(msg);
            }
            return Task.FromResult($"UPID:{node}:00000001:00000001:00000001:{action}:{vmid}:root@pam:");
        }

        public Task<string> StartVmAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) => Record("start", node, vmid, isLxc);
        public Task<string> ShutdownVmAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) => Record("shutdown", node, vmid, isLxc);
        public Task<string> StopVmAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) => Record("stop", node, vmid, isLxc);
        public Task<string> RebootVmAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) => Record("reboot", node, vmid, isLxc);
        public Task<string> ResetVmAsync(string node, int vmid, CancellationToken ct = default) => Record("reset", node, vmid, isLxc: false);

        public Task<ProxmoxTaskStatus> GetTaskStatusAsync(string node, string upid, CancellationToken ct = default)
            => Task.FromResult(TaskStatus);

        public Task<ProxmoxTaskStatus> PollTaskCompletionAsync(string node, string upid, TimeSpan? timeout = null, CancellationToken ct = default)
            => Task.FromResult(TaskStatus);

        public Task<List<ProxmoxClusterResourceDto>> DiscoverClusterResourcesAsync(CancellationToken ct = default)
        {
            DiscoverCalls++;
            return Task.FromResult(Resources);
        }

        public Task<string?> TryGetGuestIpAddressAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default)
            => Task.FromResult<string?>(null);

        public Task<List<ProxmoxSnapshotItem>> ListVmSnapshotsAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default)
            => Task.FromResult(new List<ProxmoxSnapshotItem>());

        public Task<string> CreateVmSnapshotAsync(string node, int vmid, string snapName, string? description = null, bool isLxc = false, CancellationToken ct = default)
            => Task.FromResult("UPID:snapshot");

        public Task<string> RollbackVmSnapshotAsync(string node, int vmid, string snapName, bool isLxc = false, CancellationToken ct = default)
            => Task.FromResult("UPID:rollback");

        public Task<string> DeleteVmSnapshotAsync(string node, int vmid, string snapName, bool isLxc = false, CancellationToken ct = default)
            => Task.FromResult("UPID:delete");

        public Task<List<ProxmoxNodeDto>> ListNodesAsync(CancellationToken ct = default)
            => Task.FromResult(new List<ProxmoxNodeDto>());

        public Task<bool> HasVmAuditPermissionAsync(CancellationToken ct = default) => Task.FromResult(true);

        public Task<bool> HasSnapshotFeatureAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class StubProxmoxFactory : IProxmoxClientFactory
    {
        private readonly IProxmoxClient _client;
        public int CallCount { get; private set; }

        public StubProxmoxFactory(IProxmoxClient client) => _client = client;

        public Task<IProxmoxClient> GetClientAsync(string? instanceId = null, CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(_client);
        }

        public IProxmoxClient CreateClient(ProxmoxOptions options) => _client;
    }

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string?> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":"UPID:pve1:00000002:00000002:00000002:qmstart:109:root@pam:"}""", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class SimpleHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client;
        public SimpleHttpClientFactory(HttpClient client) => _client = client;
        public HttpClient CreateClient(string name) => _client;
    }

    private sealed class RoleAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public RoleAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder) : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Context.Request.Headers["X-Test-Role"].FirstOrDefault() ?? AuthConstants.RoleAdmin;
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "tester"), new Claim(ClaimTypes.Role, role)],
                "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private sealed class StaticHttpContextAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    /// <summary>
    /// Minimal no-op command executor so MapHostEndpoints' reboot route can be constructed
    /// (endpoint metadata inference requires every parameter type to be DI-resolvable).
    /// </summary>
    private sealed class NoopCommandExecutor : IAgentCommandExecutor
    {
        public Task<AgentCommandResult> ExecuteCommandAsync(
            Guid hostId,
            Guid jobId,
            string command,
            string[] args,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new AgentCommandResult(false, -1, "Not supported in power-management tests."));

        public void NotifyFrame(Guid hostId, AgentFrameData frame) { }
    }

    private sealed class NullJobHubContext : IHubContext<JobLogHub, IJobClient>
    {
        public IHubClients<IJobClient> Clients { get; } = null!;
        public IGroupManager Groups { get; } = null!;
    }

    // ---------- Infrastructure ----------

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"cp-proxmox-power-{Guid.NewGuid():N}.db");

    private ControlPlaneDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseSqlite($"Data Source={_dbPath}")
            .Options;
        var db = new ControlPlaneDbContext(options);
        db.Database.EnsureCreated();
        return db;
    }

    private static int _ipCounter;

    private static HostEntity SeedHost(
        ControlPlaneDbContext db,
        string hostname,
        string targetType,
        string? node = null,
        int vmid = 0,
        string? instanceId = null)
    {
        var host = new HostEntity
        {
            Id = Guid.NewGuid(),
            Hostname = hostname,
            IpAddress = $"10.{(_ipCounter++ % 200) / 25}.{_ipCounter % 250}.1",
            OsFamily = "linux_ubuntu",
            TargetType = targetType,
            Agent = new AgentState { Installed = true }
        };
        if (node != null || vmid > 0)
        {
            host.Proxmox = new ProxmoxTarget { Node = node ?? "", Vmid = vmid, InstanceId = instanceId };
        }
        db.Hosts.Add(host);
        db.SaveChanges();
        return host;
    }

    private static ProxmoxPowerService CreatePowerService(
        ControlPlaneDbContext db,
        RecordingProxmoxClient client,
        out StubProxmoxFactory factory,
        out ProxmoxVitalsCache cache)
    {
        factory = new StubProxmoxFactory(client);
        cache = new ProxmoxVitalsCache(NullLogger<ProxmoxVitalsCache>.Instance);
        return new ProxmoxPowerService(db, factory, cache, NullLogger<ProxmoxPowerService>.Instance);
    }

    public void Dispose()
    {
        if (File.Exists(_dbPath))
        {
            try { File.Delete(_dbPath); } catch { }
        }
        GC.SuppressFinalize(this);
    }

    // ---------- ProxmoxClient wire format ----------

    [Theory]
    [InlineData("start", "qemu", false)]
    [InlineData("shutdown", "qemu", false)]
    [InlineData("reboot", "qemu", false)]
    [InlineData("stop", "qemu", false)]
    [InlineData("reset", "qemu", false)]
    [InlineData("start", "lxc", true)]
    [InlineData("shutdown", "lxc", true)]
    [InlineData("reboot", "lxc", true)]
    [InlineData("stop", "lxc", true)]
    public async Task ProxmoxClient_PowerActions_PostCorrectEndpoint_WithBufferedEmptyBody(string action, string vmType, bool isLxc)
    {
        using var handler = new RecordingHttpHandler();
        using var httpClient = new HttpClient(handler);
        var client = new ProxmoxClient(
            new SimpleHttpClientFactory(httpClient),
            Options.Create(new ProxmoxOptions { BaseUrl = "https://pve.local:8006", ApiTokenId = "root@pam!cp", ApiTokenSecret = "secret" }),
            new ProxmoxTaskPoller(NullLogger<ProxmoxTaskPoller>.Instance),
            NullLogger<ProxmoxClient>.Instance);

        var upid = action switch
        {
            "start" => await client.StartVmAsync("pve1", 109, isLxc),
            "shutdown" => await client.ShutdownVmAsync("pve1", 109, isLxc),
            "reboot" => await client.RebootVmAsync("pve1", 109, isLxc),
            "stop" => await client.StopVmAsync("pve1", 109, isLxc),
            _ => await client.ResetVmAsync("pve1", 109)
        };

        Assert.StartsWith(UpidPrefix, upid);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"https://pve.local:8006/api2/json/nodes/pve1/{vmType}/109/status/{action}", request.RequestUri!.ToString());
        Assert.NotNull(request.Content);
        Assert.Equal(0, request.Content.Headers.ContentLength);
        Assert.False(request.Headers.TransferEncodingChunked ?? false);
        Assert.Equal(string.Empty, Assert.Single(handler.Bodies));
    }

    // ---------- ProxmoxPowerService dispatch & validation ----------

    [Fact]
    public async Task ExecuteAsync_StartOnQemuGuest_DispatchesStartAndReturnsAccepted()
    {
        using var db = CreateDb();
        var host = SeedHost(db, "lab-worker", "proxmox_vm", node: "pve1", vmid: 109, instanceId: "pve-1");
        var client = new RecordingProxmoxClient();
        var service = CreatePowerService(db, client, out _, out _);

        var result = await service.ExecuteAsync(host.Id, "start", "operator@test");

        Assert.True(result.Success);
        Assert.Equal(ProxmoxPowerErrorKind.None, result.Kind);
        var response = result.Response!;
        Assert.Equal(host.Id, response.HostId);
        Assert.Equal("lab-worker", response.Hostname);
        Assert.Equal("pve1", response.Node);
        Assert.Equal(109, response.Vmid);
        Assert.Equal("qemu", response.VmType);
        Assert.Equal("start", response.Action);
        Assert.StartsWith("UPID:pve1:", response.Upid);
        Assert.Equal("operator@test", response.InitiatedBy);
        Assert.Equal(new[] { "start:pve1:109:qemu" }, client.Calls);
    }

    [Theory]
    [InlineData("shutdown")]
    [InlineData("reboot")]
    [InlineData("stop")]
    public async Task ExecuteAsync_LxcGuest_DispatchesGracefulActionsWithLxcFlag(string action)
    {
        using var db = CreateDb();
        var host = SeedHost(db, "pihole-dns", "proxmox_lxc", node: "pve1", vmid: 201, instanceId: "pve-1");
        var client = new RecordingProxmoxClient();
        var service = CreatePowerService(db, client, out _, out _);

        var result = await service.ExecuteAsync(host.Id, action, "operator@test");

        Assert.True(result.Success);
        Assert.Equal("lxc", result.Response!.VmType);
        Assert.Equal(new[] { $"{action}:pve1:201:lxc" }, client.Calls);
    }

    [Fact]
    public async Task ExecuteAsync_ResetOnQemuGuest_Succeeds()
    {
        using var db = CreateDb();
        var host = SeedHost(db, "k8s-cp-01", "proxmox_vm", node: "pve1", vmid: 100, instanceId: "pve-1");
        var client = new RecordingProxmoxClient();
        var service = CreatePowerService(db, client, out _, out _);

        var result = await service.ExecuteAsync(host.Id, "reset", "operator@test");

        Assert.True(result.Success);
        Assert.Equal(new[] { "reset:pve1:100:qemu" }, client.Calls);
    }

    [Fact]
    public async Task ExecuteAsync_ResetOnLxcGuest_ReturnsBadRequest()
    {
        using var db = CreateDb();
        var host = SeedHost(db, "pihole-dns", "proxmox_lxc", node: "pve1", vmid: 201, instanceId: "pve-1");
        var client = new RecordingProxmoxClient();
        var service = CreatePowerService(db, client, out _, out _);

        var result = await service.ExecuteAsync(host.Id, "reset", "operator@test");

        Assert.False(result.Success);
        Assert.Equal(ProxmoxPowerErrorKind.BadRequest, result.Kind);
        Assert.Contains("QEMU", result.Error);
        Assert.Empty(client.Calls);
    }

    [Theory]
    [InlineData("poweroff")]
    [InlineData("")]
    [InlineData("suspend")]
    public async Task ExecuteAsync_UnknownAction_ReturnsBadRequest(string action)
    {
        using var db = CreateDb();
        var host = SeedHost(db, "lab-worker", "proxmox_vm", node: "pve1", vmid: 109, instanceId: "pve-1");
        var client = new RecordingProxmoxClient();
        var service = CreatePowerService(db, client, out _, out _);

        var result = await service.ExecuteAsync(host.Id, action, "operator@test");

        Assert.False(result.Success);
        Assert.Equal(ProxmoxPowerErrorKind.BadRequest, result.Kind);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task ExecuteAsync_NonProxmoxHost_ReturnsBadRequest()
    {
        using var db = CreateDb();
        var host = SeedHost(db, "web-server", "linux_generic");
        var client = new RecordingProxmoxClient();
        var service = CreatePowerService(db, client, out _, out _);

        var result = await service.ExecuteAsync(host.Id, "start", "operator@test");

        Assert.False(result.Success);
        Assert.Equal(ProxmoxPowerErrorKind.BadRequest, result.Kind);
        Assert.Empty(client.Calls);
    }

    [Theory]
    [InlineData("proxmox_node")]
    [InlineData("hypervisor")]
    public async Task ExecuteAsync_PhysicalHypervisorNode_ReturnsBadRequest(string targetType)
    {
        using var db = CreateDb();
        var host = SeedHost(db, "pve-host", targetType, node: "pve1", vmid: 0, instanceId: "pve-1");
        var client = new RecordingProxmoxClient();
        var service = CreatePowerService(db, client, out _, out _);

        var result = await service.ExecuteAsync(host.Id, "reboot", "operator@test");

        Assert.False(result.Success);
        Assert.Equal(ProxmoxPowerErrorKind.BadRequest, result.Kind);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task ExecuteAsync_MissingHost_ReturnsNotFound()
    {
        using var db = CreateDb();
        var client = new RecordingProxmoxClient();
        var service = CreatePowerService(db, client, out _, out _);

        var result = await service.ExecuteAsync(Guid.NewGuid(), "start", "operator@test");

        Assert.False(result.Success);
        Assert.Equal(ProxmoxPowerErrorKind.NotFound, result.Kind);
    }

    [Theory]
    [InlineData("Proxmox API request failed with status 400: qemu 109 is already running")]
    [InlineData("Proxmox API request failed with status 400: lxc 201 is not running")]
    [InlineData("Proxmox API request failed with status 409: VM 109 is locked (shadowed)")]
    public async Task ExecuteAsync_UpstreamStateConflict_ReturnsConflict(string upstreamMessage)
    {
        using var db = CreateDb();
        var host = SeedHost(db, "lab-worker", "proxmox_vm", node: "pve1", vmid: 109, instanceId: "pve-1");
        var client = new RecordingProxmoxClient { ThrowMessages = { ["start"] = upstreamMessage } };
        var service = CreatePowerService(db, client, out _, out _);

        var result = await service.ExecuteAsync(host.Id, "start", "operator@test");

        Assert.False(result.Success);
        Assert.Equal(ProxmoxPowerErrorKind.Conflict, result.Kind);
        Assert.Equal(upstreamMessage, result.Error);
    }

    [Theory]
    [InlineData("Proxmox API request failed with status 403: user 'ops' cannot access pool 'data'")]
    [InlineData("Proxmox API request failed with status 500: cannot allocate memory for QMP command")]
    [InlineData("SSL connection to pve1:8006 cannot be established: self-signed certificate")]
    [InlineData("dns error: cannot resolve pve1.homelab.local")]
    public async Task ExecuteAsync_UnrelatedCannotMessages_MapToUpstreamErrorNotConflict(string upstreamMessage)
    {
        using var db = CreateDb();
        var host = SeedHost(db, "lab-worker", "proxmox_vm", node: "pve1", vmid: 109, instanceId: "pve-1");
        var client = new RecordingProxmoxClient { ThrowMessages = { ["start"] = upstreamMessage } };
        var service = CreatePowerService(db, client, out _, out _);

        var result = await service.ExecuteAsync(host.Id, "start", "operator@test");

        Assert.False(result.Success);
        Assert.Equal(ProxmoxPowerErrorKind.UpstreamError, result.Kind);
        Assert.Equal(upstreamMessage, result.Error);
    }

    [Fact]
    public async Task ExecuteAsync_UpstreamUnreachable_ReturnsUpstreamError()
    {
        using var db = CreateDb();
        var host = SeedHost(db, "lab-worker", "proxmox_vm", node: "pve1", vmid: 109, instanceId: "pve-1");
        var client = new RecordingProxmoxClient { ThrowMessages = { ["start"] = "Proxmox API request failed with status 503 (Service Unavailable): pveproxy down" } };
        var service = CreatePowerService(db, client, out _, out _);

        var result = await service.ExecuteAsync(host.Id, "start", "operator@test");

        Assert.False(result.Success);
        Assert.Equal(ProxmoxPowerErrorKind.UpstreamError, result.Kind);
    }

    [Fact]
    public async Task ExecuteAsync_Dispatches_AndInvalidatesVitalsCache()
    {
        using var db = CreateDb();
        var host = SeedHost(db, "lab-worker", "proxmox_vm", node: "pve1", vmid: 109, instanceId: "pve-1");
        var client = new RecordingProxmoxClient
        {
            Resources = new List<ProxmoxClusterResourceDto>
            {
                new("qemu/109", "pve1", "qemu", 109, "lab-worker", "stopped")
            }
        };
        var service = CreatePowerService(db, client, out var factory, out var cache);

        // Prime the cache, then dispatch a power action, then re-read: the second read
        // must re-query Proxmox because ExecuteAsync invalidated the cached snapshot.
        await cache.GetResourcesAsync(factory, "pve-1");
        Assert.Equal(1, client.DiscoverCalls);

        var result = await service.ExecuteAsync(host.Id, "start", "operator@test");
        Assert.True(result.Success);

        await cache.GetResourcesAsync(factory, "pve-1");
        Assert.Equal(2, client.DiscoverCalls);
    }

    [Fact]
    public async Task GetTaskStatusAsync_RunningTask_DoesNotInvalidateCache()
    {
        using var db = CreateDb();
        var host = SeedHost(db, "lab-worker", "proxmox_vm", node: "pve1", vmid: 109, instanceId: "pve-1");
        var client = new RecordingProxmoxClient
        {
            TaskStatus = new ProxmoxTaskStatus("running", null, "50", "pve1", "qmstart", "root@pam", 1735689600),
            Resources = new List<ProxmoxClusterResourceDto> { new("qemu/109", "pve1", "qemu", 109, "lab-worker", "running") }
        };
        var service = CreatePowerService(db, client, out var factory, out var cache);

        await cache.GetResourcesAsync(factory, "pve-1");
        var result = await service.GetTaskStatusAsync(host.Id, "UPID:pve1:00000001:00000001:00000001:qmstart:109:root@pam:");

        Assert.True(result.Success);
        var dto = result.Status!;
        Assert.Equal("running", dto.Status);
        Assert.False(dto.IsStopped);
        Assert.False(dto.IsSuccess);
        Assert.Equal("pve1", dto.Node);

        await cache.GetResourcesAsync(factory, "pve-1");
        Assert.Equal(1, client.DiscoverCalls); // still cached — no invalidation
    }

    [Fact]
    public async Task GetTaskStatusAsync_StoppedTask_InvalidatesCacheAndReportsSuccess()
    {
        using var db = CreateDb();
        var host = SeedHost(db, "lab-worker", "proxmox_vm", node: "pve1", vmid: 109, instanceId: "pve-1");
        var client = new RecordingProxmoxClient
        {
            TaskStatus = new ProxmoxTaskStatus("stopped", "OK", "100", "pve1", "qmstart", "root@pam", 1735689600),
            Resources = new List<ProxmoxClusterResourceDto> { new("qemu/109", "pve1", "qemu", 109, "lab-worker", "running") }
        };
        var service = CreatePowerService(db, client, out var factory, out var cache);

        await cache.GetResourcesAsync(factory, "pve-1");
        var result = await service.GetTaskStatusAsync(host.Id, "UPID:pve1:00000001:00000001:00000001:qmstart:109:root@pam:");

        Assert.True(result.Success);
        Assert.True(result.Status!.IsStopped);
        Assert.True(result.Status.IsSuccess);

        await cache.GetResourcesAsync(factory, "pve-1");
        Assert.Equal(2, client.DiscoverCalls); // invalidated — cache re-queried
    }

    [Fact]
    public async Task GetTaskStatusAsync_InvalidUpid_ReturnsBadRequest()
    {
        using var db = CreateDb();
        var host = SeedHost(db, "lab-worker", "proxmox_vm", node: "pve1", vmid: 109, instanceId: "pve-1");
        var client = new RecordingProxmoxClient();
        var service = CreatePowerService(db, client, out _, out _);

        var result = await service.GetTaskStatusAsync(host.Id, "not-a-upid");

        Assert.False(result.Success);
        Assert.Equal(ProxmoxPowerErrorKind.BadRequest, result.Kind);
    }

    [Fact]
    public async Task GetTaskStatusAsync_MissingHost_ReturnsNotFound()
    {
        using var db = CreateDb();
        var client = new RecordingProxmoxClient();
        var service = CreatePowerService(db, client, out _, out _);

        var result = await service.GetTaskStatusAsync(Guid.NewGuid(), "UPID:pve1:x");

        Assert.False(result.Success);
        Assert.Equal(ProxmoxPowerErrorKind.NotFound, result.Kind);
    }

    [Fact]
    public async Task GetTaskStatusAsync_NonProxmoxGuest_ReturnsBadRequest()
    {
        using var db = CreateDb();
        var host = SeedHost(db, "web-server", "linux_generic");
        var client = new RecordingProxmoxClient();
        var service = CreatePowerService(db, client, out _, out _);

        var result = await service.GetTaskStatusAsync(host.Id, "UPID:pve1:x");

        Assert.False(result.Success);
        Assert.Equal(ProxmoxPowerErrorKind.BadRequest, result.Kind);
    }

    // ---------- HostService status population (vitals contract preserved) ----------

    [Fact]
    public async Task ListHosts_PopulatesProxmoxStatus_WhileKeepingVitalsNullForStoppedGuests()
    {
        using var db = CreateDb();
        var stopped = SeedHost(db, "game-host-linux", "proxmox_vm", node: "pve1", vmid: 109, instanceId: "pve-1");
        var running = SeedHost(db, "k8s-cp-01", "proxmox_vm", node: "pve1", vmid: 100, instanceId: "pve-1");
        var client = new RecordingProxmoxClient
        {
            Resources = new List<ProxmoxClusterResourceDto>
            {
                new("qemu/109", "pve1", "qemu", 109, "game-host-linux", "stopped", MaxMem: 16_000_000_000, Mem: 0, MaxDisk: 120_000_000_000, Disk: 0, Uptime: 0, Cpu: 0, MaxCpu: 8),
                new("qemu/100", "pve1", "qemu", 100, "k8s-cp-01", "running", MaxMem: 8_000_000_000, Mem: 4_000_000_000, MaxDisk: 64_000_000_000, Disk: 20_000_000_000, Uptime: 86400, Cpu: 0.15, MaxCpu: 4)
            }
        };
        var factory = new StubProxmoxFactory(client);
        var cache = new ProxmoxVitalsCache(NullLogger<ProxmoxVitalsCache>.Instance);
        var service = new HostService(db, NullLogger<HostService>.Instance, null, null, factory, cache);

        var hosts = await service.ListHostsAsync(new HostFilterQuery());

        var stoppedDto = hosts.Single(h => h.Id == stopped.Id);
        Assert.Null(stoppedDto.Vitals); // vitals fallback contract preserved
        Assert.Equal("stopped", stoppedDto.Proxmox!.Status);

        var runningDto = hosts.Single(h => h.Id == running.Id);
        Assert.NotNull(runningDto.Vitals);
        Assert.Equal("running", runningDto.Proxmox!.Status);

        var single = await service.GetHostByIdAsync(stopped.Id);
        Assert.NotNull(single);
        Assert.Null(single!.Vitals);
        Assert.Equal("stopped", single.Proxmox!.Status);
    }

    // ---------- REST endpoints ----------

    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private RecordingProxmoxClient _pveClient = null!;

    private async Task InitializeAppAsync()
    {
        _pveClient = new RecordingProxmoxClient();
        var factory = new StubProxmoxFactory(_pveClient);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddLogging();
        builder.Services.AddOptions();
        builder.Services.AddDbContext<ControlPlaneDbContext>(opts => opts.UseSqlite($"Data Source={_dbPath}"));
        builder.Services.AddSingleton<IProxmoxClientFactory>(factory);
        builder.Services.AddSingleton<ProxmoxVitalsCache>(sp => new ProxmoxVitalsCache(sp.GetRequiredService<ILogger<ProxmoxVitalsCache>>()));
        builder.Services.AddScoped<ProxmoxPowerService>();

        // MapHostEndpoints registers many routes whose parameters must all be DI-resolvable
        // (minimal API infers FromServices for registered types). Only the power/task routes
        // are exercised; the rest just need to construct.
        builder.Services.AddSingleton<AgentConnectionManager>(sp =>
            new AgentConnectionManager(sp.GetRequiredService<ILogger<AgentConnectionManager>>()));
        builder.Services.AddSingleton<IAgentCommandExecutor>(new NoopCommandExecutor());
        builder.Services.AddSingleton<IHubContext<JobLogHub, IJobClient>>(new NullJobHubContext());
        builder.Services.AddSingleton<IPipelineCatalog, PipelineCatalog>();
        builder.Services.AddScoped<JobOrchestratorService>();
        builder.Services.AddScoped<HostService>();
        builder.Services.AddScoped<IHostCorrelationService, HostCorrelationService>();
        builder.Services.AddScoped<Features.Hosts.Hardware.IHostHardwareService, Features.Hosts.Hardware.HostHardwareService>();
        builder.Services.AddScoped<Features.Hosts.WindowsLicense.IWindowsLicenseService, Features.Hosts.WindowsLicense.WindowsLicenseService>();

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
            SeedHost(db, "lab-worker", "proxmox_vm", node: "pve1", vmid: 109, instanceId: "pve-1");
            SeedHost(db, "pihole-dns", "proxmox_lxc", node: "pve1", vmid: 201, instanceId: "pve-1");
            SeedHost(db, "pve-host", "proxmox_node", node: "pve1", vmid: 0, instanceId: "pve-1");
            SeedHost(db, "web-server", "linux_generic");
        }

        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapHostEndpoints();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    private async Task<Guid> SeedHostViaApiAsync(string hostname, string targetType, string? node, int vmid, string? instanceId)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var host = SeedHost(db, hostname, targetType, node, vmid, instanceId);
        return host.Id;
    }

    private static HttpRequestMessage AuthedRequest(HttpMethod method, string uri, string role, object? body = null)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Add("X-Test-Role", role);
        if (body != null)
        {
            request.Content = JsonContent.Create(body);
        }
        return request;
    }

    [Fact]
    public async Task PowerEndpoint_Operator_StartsStoppedVm_Returns202WithUpidAndLocation()
    {
        await InitializeAppAsync();
        try
        {
            var hostId = await SeedHostViaApiAsync("api-lab-worker", "proxmox_vm", "pve1", 110, "pve-1");

            var response = await _client.SendAsync(AuthedRequest(
                HttpMethod.Post,
                $"/api/v1/hosts/{hostId}/proxmox/power",
                AuthConstants.RoleOperator,
                new { action = "start" }));

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var location = response.Headers.Location?.ToString();
            Assert.NotNull(location);
            Assert.StartsWith($"/api/v1/hosts/{hostId}/proxmox/tasks/UPID", location);

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("start", doc.RootElement.GetProperty("action").GetString());
            Assert.Equal("qemu", doc.RootElement.GetProperty("vmType").GetString());
            Assert.Equal(110, doc.RootElement.GetProperty("vmid").GetInt32());
            Assert.Equal("api-lab-worker", doc.RootElement.GetProperty("hostname").GetString());
            Assert.StartsWith("UPID:pve1:", doc.RootElement.GetProperty("upid").GetString()!);
            Assert.Contains("start:pve1:110:qemu", _pveClient.Calls);
        }
        finally
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task PowerEndpoint_Viewer_Returns403()
    {
        await InitializeAppAsync();
        try
        {
            var hostId = await SeedHostViaApiAsync("viewer-lab", "proxmox_vm", "pve1", 111, "pve-1");

            var response = await _client.SendAsync(AuthedRequest(
                HttpMethod.Post,
                $"/api/v1/hosts/{hostId}/proxmox/power",
                AuthConstants.RoleViewer,
                new { action = "start" }));

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Empty(_pveClient.Calls);
        }
        finally
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task PowerEndpoint_NonProxmoxHost_Returns400()
    {
        await InitializeAppAsync();
        try
        {
            var hostId = await SeedHostViaApiAsync("api-web", "linux_generic", null, 0, null);

            var response = await _client.SendAsync(AuthedRequest(
                HttpMethod.Post,
                $"/api/v1/hosts/{hostId}/proxmox/power",
                AuthConstants.RoleOperator,
                new { action = "start" }));

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        finally
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task PowerEndpoint_HypervisorNode_Returns400()
    {
        await InitializeAppAsync();
        try
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var nodeHost = db.Hosts.AsNoTracking().Single(h => h.TargetType == "proxmox_node");

            var response = await _client.SendAsync(AuthedRequest(
                HttpMethod.Post,
                $"/api/v1/hosts/{nodeHost.Id}/proxmox/power",
                AuthConstants.RoleOperator,
                new { action = "shutdown" }));

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        finally
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task PowerEndpoint_LxcReset_Returns400()
    {
        await InitializeAppAsync();
        try
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var lxc = db.Hosts.AsNoTracking().Single(h => h.TargetType == "proxmox_lxc");

            var response = await _client.SendAsync(AuthedRequest(
                HttpMethod.Post,
                $"/api/v1/hosts/{lxc.Id}/proxmox/power",
                AuthConstants.RoleOperator,
                new { action = "reset" }));

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        finally
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task PowerEndpoint_UnknownHost_Returns404()
    {
        await InitializeAppAsync();
        try
        {
            var response = await _client.SendAsync(AuthedRequest(
                HttpMethod.Post,
                $"/api/v1/hosts/{Guid.NewGuid()}/proxmox/power",
                AuthConstants.RoleOperator,
                new { action = "start" }));

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        finally
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task PowerEndpoint_UpstreamConflict_Returns409()
    {
        await InitializeAppAsync();
        try
        {
            _pveClient.ThrowMessages["start"] = "Proxmox API request failed with status 400: qemu 109 is already running";
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var host = db.Hosts.AsNoTracking().Single(h => h.Hostname == "lab-worker");

            var response = await _client.SendAsync(AuthedRequest(
                HttpMethod.Post,
                $"/api/v1/hosts/{host.Id}/proxmox/power",
                AuthConstants.RoleOperator,
                new { action = "start" }));

            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        }
        finally
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task TaskEndpoint_Viewer_ValidUpid_Returns200WithTaskStatus()
    {
        await InitializeAppAsync();
        try
        {
            _pveClient.TaskStatus = new ProxmoxTaskStatus("running", null, "50", "pve1", "qmstart", "root@pam", 1735689600);
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var host = db.Hosts.AsNoTracking().Single(h => h.Hostname == "lab-worker");

            var upid = "UPID:pve1:00000001:00000001:00000001:qmstart:109:root@pam:";
            var response = await _client.SendAsync(AuthedRequest(
                HttpMethod.Get,
                $"/api/v1/hosts/{host.Id}/proxmox/tasks/{upid}",
                AuthConstants.RoleViewer));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("running", doc.RootElement.GetProperty("status").GetString());
            Assert.False(doc.RootElement.GetProperty("isStopped").GetBoolean());
        }
        finally
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task TaskEndpoint_InvalidUpid_Returns400()
    {
        await InitializeAppAsync();
        try
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var host = db.Hosts.AsNoTracking().Single(h => h.Hostname == "lab-worker");

            var response = await _client.SendAsync(AuthedRequest(
                HttpMethod.Get,
                $"/api/v1/hosts/{host.Id}/proxmox/tasks/garbage-value",
                AuthConstants.RoleViewer));

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        finally
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }

    // ---------- MCP tool ----------

    private static ControlPlaneMcpTools CreateToolsWith(
        ControlPlaneDbContext db,
        ProxmoxPowerService powerService,
        string role)
    {
        var accessor = new StaticHttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.Name, "ai-agent"), new Claim(ClaimTypes.Role, role)],
                    "Test"))
            }
        };
        var filter = new McpToolAuthorizationFilter(
            Options.Create(new McpAuthorizationOptions()),
            accessor,
            NullLogger<McpToolAuthorizationFilter>.Instance);

        return new ControlPlaneMcpTools(
            db,
            null!, // hostService — unused by execute_proxmox_power_action
            null!, // discoveryService
            null!, // pipelineCatalog
            null!, // jobOrchestrator
            null!, // connectionManager
            mcpAuthFilter: filter,
            proxmoxPowerService: powerService);
    }

    [Fact]
    public async Task McpTool_ExecuteProxmoxPowerAction_OperatorSucceeds_WithAiAgentAuditActor()
    {
        using var db = CreateDb();
        var host = SeedHost(db, "mcp-lab-worker", "proxmox_vm", node: "pve1", vmid: 109, instanceId: "pve-1");
        var pveClient = new RecordingProxmoxClient();
        var powerService = CreatePowerService(db, pveClient, out _, out _);
        var tools = CreateToolsWith(db, powerService, AuthConstants.RoleOperator);

        var result = await tools.ExecuteProxmoxPowerAction(host.Id, "start");
        var json = JsonSerializer.Serialize(result);

        Assert.Contains("\"success\":true", json);
        Assert.Contains("AI Agent via MCP", json);
        Assert.Contains("UPID:pve1", json);
        Assert.Contains("start:pve1:109:qemu", pveClient.Calls);
    }

    [Fact]
    public async Task McpTool_ExecuteProxmoxPowerAction_ViewerDenied()
    {
        using var db = CreateDb();
        var host = SeedHost(db, "mcp-lab-viewer", "proxmox_vm", node: "pve1", vmid: 109, instanceId: "pve-1");
        var pveClient = new RecordingProxmoxClient();
        var powerService = CreatePowerService(db, pveClient, out _, out _);
        var tools = CreateToolsWith(db, powerService, AuthConstants.RoleViewer);

        var result = await tools.ExecuteProxmoxPowerAction(host.Id, "start");
        var json = JsonSerializer.Serialize(result);

        Assert.Contains("\"success\":false", json);
        Assert.Contains("forbidden", json);
        Assert.Empty(pveClient.Calls);
    }

    [Fact]
    public async Task McpTool_ExecuteProxmoxPowerAction_InvalidAction_ReturnsErrorCode()
    {
        using var db = CreateDb();
        var host = SeedHost(db, "mcp-lab-bad", "proxmox_vm", node: "pve1", vmid: 109, instanceId: "pve-1");
        var pveClient = new RecordingProxmoxClient();
        var powerService = CreatePowerService(db, pveClient, out _, out _);
        var tools = CreateToolsWith(db, powerService, AuthConstants.RoleOperator);

        var result = await tools.ExecuteProxmoxPowerAction(host.Id, "suspend");
        var json = JsonSerializer.Serialize(result);

        Assert.Contains("\"success\":false", json);
        Assert.Contains("badrequest", json);
    }
}