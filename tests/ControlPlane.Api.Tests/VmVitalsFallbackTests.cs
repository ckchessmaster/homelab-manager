using System.Net;
using System.Text;
using ControlPlane.Api.Features.Adapters.Proxmox;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Hosts;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using EFCore.NamingConventions;
using ControlPlane.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

public class VmVitalsFallbackTests
{
    private sealed class StubProxmoxClient : IProxmoxClient
    {
        private readonly List<ProxmoxClusterResourceDto> _resources;

        public StubProxmoxClient(List<ProxmoxClusterResourceDto> resources)
        {
            _resources = resources;
        }

        public Task<List<ProxmoxClusterResourceDto>> DiscoverClusterResourcesAsync(CancellationToken ct = default)
            => Task.FromResult(_resources);

        public Task<string> CreateVmSnapshotAsync(string node, int vmid, string snapName, string? description = null, bool isLxc = false, CancellationToken ct = default)
            => Task.FromResult(string.Empty);

        public Task<string> RollbackVmSnapshotAsync(string node, int vmid, string snapName, bool isLxc = false, CancellationToken ct = default)
            => Task.FromResult(string.Empty);

        public Task<string> DeleteVmSnapshotAsync(string node, int vmid, string snapName, bool isLxc = false, CancellationToken ct = default)
            => Task.FromResult(string.Empty);

        public Task<string> ShutdownVmAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) =>
            Task.FromResult($"UPID:{node}:00000000:00000000:00000000:qmshutdown:{vmid}:root@pam:");
        
        public Task<string> StopVmAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) =>
            Task.FromResult($"UPID:{node}:00000000:00000000:00000000:qmstop:{vmid}:root@pam:");
        
        public Task<string> RebootVmAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) =>
            Task.FromResult($"UPID:{node}:00000000:00000000:00000000:qmreboot:{vmid}:root@pam:");
        
        public Task<string> ResetVmAsync(string node, int vmid, CancellationToken ct = default) =>
            Task.FromResult($"UPID:{node}:00000000:00000000:00000000:qmreset:{vmid}:root@pam:");
        
        public Task<ProxmoxTaskStatus> GetTaskStatusAsync(string node, string upid, CancellationToken ct = default)
            => Task.FromResult(new ProxmoxTaskStatus("stopped", "OK"));

        public Task<ProxmoxTaskStatus> PollTaskCompletionAsync(string node, string upid, TimeSpan? timeout = null, CancellationToken ct = default)
            => Task.FromResult(new ProxmoxTaskStatus("stopped", "OK"));

        public Task<string?> TryGetGuestIpAddressAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default)
            => Task.FromResult<string?>(null);

        public Task<List<ProxmoxSnapshotItem>> ListVmSnapshotsAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default)
            => Task.FromResult(new List<ProxmoxSnapshotItem>());

        public Task<List<ProxmoxNodeDto>> ListNodesAsync(CancellationToken ct = default)
            => Task.FromResult(new List<ProxmoxNodeDto>());

        public Task<bool> HasVmAuditPermissionAsync(CancellationToken ct = default)
            => Task.FromResult(true);

        public Task<bool> HasSnapshotFeatureAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default)
            => Task.FromResult(true);
    }

    private sealed class StubProxmoxFactory : IProxmoxClientFactory
    {
        private readonly IProxmoxClient _client;
        public int CallCount { get; private set; }

        public StubProxmoxFactory(IProxmoxClient client)
        {
            _client = client;
        }

        public Task<IProxmoxClient> GetClientAsync(string? instanceId = null, CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(_client);
        }

        public IProxmoxClient CreateClient(ProxmoxOptions options) => _client;
    }

    private sealed class StaticJsonHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StaticJsonHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }

    private sealed class SimpleHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client;
        public SimpleHttpClientFactory(HttpClient client) => _client = client;
        public HttpClient CreateClient(string name) => _client;
    }

    private static (ControlPlaneDbContext Db, SharedTestPostgres.TestPostgresDatabase Conn) CreateInMemoryDb()
    {
        var conn = SharedTestPostgres.CreateDatabase();
        conn.Open();
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseNpgsql(conn.ConnectionString)
            .UseSnakeCaseNamingConvention()
            .Options;
        var db = new ControlPlaneDbContext(options);
        db.Database.EnsureCreated();
        return (db, conn);
    }

    [Fact]
    public async Task ListHosts_And_GetHostVitals_FallbackToProxmox_WhenAgentMetricsMissing_AndKeepGpuFromAgent()
    {
        var (db, conn) = CreateInMemoryDb();
        using var _conn = conn;
        using var _db = db;
        var connMgr = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);

        var pveHost = new HostEntity
        {
            Id = Guid.NewGuid(),
            Hostname = "proxmox",
            IpAddress = "192.168.1.30",
            OsFamily = "linux_debian",
            TargetType = "proxmox_node",
            Proxmox = new ProxmoxTarget { InstanceId = "pve-1", Node = "proxmox", Vmid = 0 },
            Agent = new AgentState { Installed = true }
        };

        var haosVm = new HostEntity
        {
            Id = Guid.NewGuid(),
            Hostname = "HomeAssistant",
            IpAddress = "192.168.20.123",
            OsFamily = "haos",
            TargetType = "proxmox_vm",
            Proxmox = new ProxmoxTarget { InstanceId = "pve-1", Node = "proxmox", Vmid = 100 },
            Agent = new AgentState { Installed = false }
        };

        var mediaVm = new HostEntity
        {
            Id = Guid.NewGuid(),
            Hostname = "media-host",
            IpAddress = "192.168.70.190",
            OsFamily = "linux_ubuntu",
            TargetType = "proxmox_vm",
            Proxmox = new ProxmoxTarget { InstanceId = "pve-1", Node = "proxmox", Vmid = 103 },
            Agent = new AgentState { Installed = true }
        };

        var stoppedVm = new HostEntity
        {
            Id = Guid.NewGuid(),
            Hostname = "game-host-linux",
            IpAddress = "192.168.20.99",
            OsFamily = "linux_ubuntu",
            TargetType = "proxmox_vm",
            Proxmox = new ProxmoxTarget { InstanceId = "pve-1", Node = "proxmox", Vmid = 109 },
            Agent = new AgentState { Installed = true }
        };

        db.Hosts.AddRange(pveHost, haosVm, mediaVm, stoppedVm);
        await db.SaveChangesAsync();

        // media-host has live agent metrics including GPU
        connMgr.RegisterSimulated(mediaVm.Id, "media-host");
        connMgr.UpdateMetrics(mediaVm.Id, new AgentMetrics
        {
            CpuUsagePct = 12.4,
            MemoryUsagePct = 30.2,
            DiskFreePct = 44.0,
            GpuUsagePct = 28.0,
            GpuMemoryUsagePct = 50.0,
            GpuTemperatureCelsius = 52.0,
            Gpus = new List<AgentGpuMetrics>
            {
                new()
                {
                    Index = 0,
                    Name = "GRID T4-2Q",
                    Vendor = "NVIDIA",
                    UtilizationPct = 28.0,
                    MemoryUsedMB = 1856,
                    MemoryTotalMB = 3712,
                    TemperatureCelsius = 52.0
                }
            }
        });

        var pveClient = new StubProxmoxClient(new List<ProxmoxClusterResourceDto>
        {
            new("qemu/100", "proxmox", "qemu", 100, "HomeAssistant", "running",
                MaxMem: 4_000_000_000, Mem: 2_500_000_000, MaxDisk: 32_000_000_000, Disk: 0, Uptime: 86400, Cpu: 0.145, MaxCpu: 2),
            new("qemu/103", "proxmox", "qemu", 103, "media-host", "running",
                MaxMem: 8_000_000_000, Mem: 1_000_000_000, MaxDisk: 64_000_000_000, Disk: 0, Uptime: 86400, Cpu: 0.05, MaxCpu: 4),
            new("qemu/109", "proxmox", "qemu", 109, "game-host-linux", "stopped",
                MaxMem: 16_000_000_000, Mem: 0, MaxDisk: 120_000_000_000, Disk: 0, Uptime: 0, Cpu: 0, MaxCpu: 8)
        });
        var factory = new StubProxmoxFactory(pveClient);
        var cache = new ProxmoxVitalsCache(NullLogger<ProxmoxVitalsCache>.Instance);
        var service = new HostService(db, NullLogger<HostService>.Instance, connMgr, null, factory, cache);

        var hosts = await service.ListHostsAsync(new HostFilterQuery());

        var haosDto = hosts.Single(h => h.Hostname == "HomeAssistant");
        Assert.NotNull(haosDto.Vitals);
        Assert.Equal("proxmox", haosDto.Vitals!.Source);
        Assert.Equal(14.5, haosDto.Vitals.CpuUsagePct);
        Assert.Equal(62.5, haosDto.Vitals.MemoryUsagePct);
        Assert.Null(haosDto.Vitals.DiskFreePct); // Disk == 0 on QEMU should not claim 100% free
        Assert.Equal(86400, haosDto.Vitals.UptimeSeconds);

        var mediaDto = hosts.Single(h => h.Hostname == "media-host");
        Assert.NotNull(mediaDto.Vitals);
        Assert.Equal("agent", mediaDto.Vitals!.Source);
        Assert.Equal(28.0, mediaDto.Vitals.GpuUsagePct);
        Assert.Single(mediaDto.Vitals.Gpus!);

        var stoppedDto = hosts.Single(h => h.Hostname == "game-host-linux");
        Assert.Null(stoppedDto.Vitals);

        // Hypervisor hosted VMs also receive vitals + GPU usage
        var pveDto = hosts.Single(h => h.Hostname == "proxmox");
        Assert.NotNull(pveDto.HostedVms);
        var hostedMedia = pveDto.HostedVms!.Single(v => v.Hostname == "media-host");
        Assert.NotNull(hostedMedia.Vitals);
        Assert.Equal(28.0, hostedMedia.Vitals!.GpuUsagePct);
        var hostedHaos = pveDto.HostedVms.Single(v => v.Hostname == "HomeAssistant");
        Assert.NotNull(hostedHaos.Vitals);
        Assert.Equal(14.5, hostedHaos.Vitals!.CpuUsagePct);

        // GetHostVitalsAsync falls back to Proxmox for agentless running VM and reports Off for stopped VM
        var haosVitals = await service.GetHostVitalsAsync(haosVm.Id);
        Assert.NotNull(haosVitals);
        Assert.Equal("proxmox", haosVitals!.Source);
        Assert.Equal(14.5, haosVitals.CpuUsagePct);
        Assert.Equal("On", haosVitals.PowerState);

        var stoppedVitals = await service.GetHostVitalsAsync(stoppedVm.Id);
        Assert.NotNull(stoppedVitals);
        Assert.Equal("proxmox", stoppedVitals!.Source);
        Assert.Equal("Off", stoppedVitals.PowerState);
        Assert.Null(stoppedVitals.CpuUsagePct);

        // ProxmoxVitalsCache avoids duplicate Proxmox calls within TTL
        Assert.Equal(1, factory.CallCount);
    }

    [Fact]
    public async Task ProxmoxClient_DiscoverClusterResources_ParsesCpuAndMaxCpu()
    {
        const string json = """
        {
          "data": [
            {
              "id": "qemu/100",
              "type": "qemu",
              "node": "proxmox",
              "vmid": 100,
              "name": "HomeAssistant",
              "status": "running",
              "cpu": 0.234,
              "maxcpu": 4,
              "mem": 2147483648,
              "maxmem": 4294967296,
              "disk": 0,
              "maxdisk": 34359738368,
              "uptime": 12345
            }
          ]
        }
        """;

        using var handler = new StaticJsonHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        using var httpClient = new HttpClient(handler);
        var httpFactory = new SimpleHttpClientFactory(httpClient);
        var opts = Options.Create(new ProxmoxOptions
        {
            BaseUrl = "https://pve.local:8006",
            ApiTokenId = "root@pam!cp",
            ApiTokenSecret = "secret"
        });
        var poller = new ProxmoxTaskPoller(NullLogger<ProxmoxTaskPoller>.Instance);
        var client = new ProxmoxClient(httpFactory, opts, poller, NullLogger<ProxmoxClient>.Instance);

        var resources = await client.DiscoverClusterResourcesAsync();
        Assert.Single(resources);
        Assert.Equal(0.234, resources[0].Cpu);
        Assert.Equal(4, resources[0].MaxCpu);
        Assert.Equal(12345, resources[0].Uptime);
    }
}
