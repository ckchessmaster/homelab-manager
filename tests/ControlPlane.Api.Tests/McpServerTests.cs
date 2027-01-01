using System.Net;
using System.Text.Json;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Discovery;
using ControlPlane.Api.Features.Hosts;
using ControlPlane.Api.Features.Jobs;
using ControlPlane.Api.Features.Mcp;
using ControlPlane.Api.Features.Orchestration;
using ControlPlane.Api.Features.Orchestration.Pipelines;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using EFCore.NamingConventions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using ControlPlane.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

public class McpServerTests
{
    private (ControlPlaneDbContext Db, SharedTestPostgres.TestPostgresDatabase Conn, IServiceProvider Sp) CreateTestServiceProvider(
        bool registerWorkloadService = false,
        Features.Adapters.Config.IAdapterConfigService? adapterConfigService = null)
    {
        var conn = SharedTestPostgres.CreateDatabase();
        conn.Open();
        var services = new ServiceCollection();
        services.AddDbContext<ControlPlaneDbContext>(options =>
        {
            options.UseNpgsql(conn.ConnectionString).UseSnakeCaseNamingConvention();
        });
        services.AddLogging();
        services.AddSignalR();
        services.AddSingleton<IPipelineCatalog, PipelineCatalog>();
        services.AddSingleton<IAgentCommandExecutor, AgentCommandExecutor>();
        services.AddSingleton<AgentConnectionManager>();
        services.AddSingleton<IStepLogConsumer, StepLogStreamConsumer>();
        services.AddSingleton<JobOrchestratorService>();
        services.AddScoped<HostService>();
        services.AddScoped<IDiscoveryService, DiscoveryService>();
        services.AddScoped<Features.Adapters.Proxmox.IProxmoxClient, FakeProxmoxClient>();
        services.AddScoped<Features.Adapters.Kubernetes.IKubernetesAdapter, FakeKubernetesAdapter>();
        if (registerWorkloadService)
        {
            services.AddScoped<Features.Workloads.IWorkloadService, FakeWorkloadService>();
        }
        if (adapterConfigService != null)
        {
            services.AddSingleton(adapterConfigService);
        }
        services.Configure<Features.Adapters.Proxmox.ProxmoxOptions>(_ => { });
        services.AddScoped<ControlPlaneMcpTools>();

        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<ControlPlaneDbContext>();
        db.Database.EnsureCreated();
        return (db, conn, sp);
    }

    [Fact]
    public void IsMcpServerEnabled_ReturnsExpectedStatus()
    {
        var trueConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ENABLE_MCP_SERVER"] = "true" })
            .Build();
        Assert.True(McpServiceCollectionExtensions.IsMcpServerEnabled(trueConfig));

        var falseConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ENABLE_MCP_SERVER"] = "false" })
            .Build();
        Assert.False(McpServiceCollectionExtensions.IsMcpServerEnabled(falseConfig));

        var emptyConfig = new ConfigurationBuilder().Build();
        Assert.False(McpServiceCollectionExtensions.IsMcpServerEnabled(emptyConfig));
    }

    [Fact]
    public async Task QueryJobLogs_ReturnsSequenceOrderedLogs()
    {
        var (db, conn, sp) = CreateTestServiceProvider();
        using var _ = conn;
        using var __ = db;

        var jobId = Guid.NewGuid();
        var hostId = Guid.NewGuid();

        db.Hosts.Add(new HostEntity
        {
            Id = hostId,
            Hostname = "mcp-test-host",
            IpAddress = "192.168.1.10",
            OsFamily = "linux_debian",
            TargetType = "baremetal"
        });

        db.UpdateJobs.Add(new UpdateJob
        {
            Id = jobId,
            TargetHostId = hostId,
            InitiatedBy = "Tester",
            Status = "Running",
            ActiveStep = "apt update",
            StartedAt = DateTimeOffset.UtcNow
        });

        for (int i = 0; i < 5; i++)
        {
            db.StepLogs.Add(new StepLog
            {
                JobId = jobId,
                SequenceId = i,
                StreamType = "stdout",
                LogLine = $"Log line {i}",
                Timestamp = DateTimeOffset.UtcNow.AddSeconds(i)
            });
        }
        await db.SaveChangesAsync();

        using var scope = sp.CreateScope();
        var tools = scope.ServiceProvider.GetRequiredService<ControlPlaneMcpTools>();

        var resultObj = await tools.QueryJobLogs(jobId, fromSequenceId: 1, limit: 3);
        var json = JsonSerializer.Serialize(resultObj);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(3, root.GetProperty("count").GetInt32());
        Assert.Equal(5, root.GetProperty("totalAvailable").GetInt32());
        var logs = root.GetProperty("logs");
        Assert.Equal(3, logs.GetArrayLength());
        Assert.Equal(1, logs[0].GetProperty("sequenceId").GetInt64());
        Assert.Equal("Log line 1", logs[0].GetProperty("line").GetString());
    }

    [Fact]
    public async Task ListHosts_ReturnsHostInventory()
    {
        var (db, conn, sp) = CreateTestServiceProvider();
        using var _ = conn;
        using var __ = db;

        var hostId = Guid.NewGuid();
        db.Hosts.Add(new HostEntity
        {
            Id = hostId,
            Hostname = "worker-01",
            FriendlyName = "Primary Worker",
            IpAddress = "192.168.1.50",
            OsFamily = "linux_debian",
            TargetType = "baremetal"
        });
        await db.SaveChangesAsync();

        using var scope = sp.CreateScope();
        var tools = scope.ServiceProvider.GetRequiredService<ControlPlaneMcpTools>();

        var result = await tools.ListHosts();
        var json = JsonSerializer.Serialize(result);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("count").GetInt32() >= 1);
        var hosts = root.GetProperty("hosts");
        Assert.True(hosts.GetArrayLength() >= 1);
        Assert.Equal("worker-01", hosts[0].GetProperty("hostname").GetString());
    }

    [Fact]
    public void ListPipelines_ReturnsCatalogProfiles()
    {
        var (db, conn, sp) = CreateTestServiceProvider();
        using var _ = conn;
        using var __ = db;

        using var scope = sp.CreateScope();
        var tools = scope.ServiceProvider.GetRequiredService<ControlPlaneMcpTools>();
        var result = tools.ListPipelines();
        var json = JsonSerializer.Serialize(result);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var pipelines = root.GetProperty("pipelines");
        Assert.True(pipelines.GetArrayLength() > 0);
    }

    [Fact]
    public async Task ListAdapters_WithoutConfigService_ReturnsError()
    {
        var (db, conn, sp) = CreateTestServiceProvider();
        using var _ = conn;
        using var __ = db;

        using var scope = sp.CreateScope();
        var tools = scope.ServiceProvider.GetRequiredService<ControlPlaneMcpTools>();
        var result = await tools.ListAdapters();
        var json = JsonSerializer.Serialize(result);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.TryGetProperty("error", out var err));
        Assert.Contains("not available", err.GetString());
    }

    [Fact]
    public async Task ListWorkloads_WithoutWorkloadService_ReturnsError()
    {
        var (db, conn, sp) = CreateTestServiceProvider();
        using var _ = conn;
        using var __ = db;

        using var scope = sp.CreateScope();
        var tools = scope.ServiceProvider.GetRequiredService<ControlPlaneMcpTools>();
        var result = await tools.ListWorkloads();
        var json = JsonSerializer.Serialize(result);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.TryGetProperty("error", out var err));
        Assert.Contains("not available", err.GetString());
    }

    [Fact]
    public async Task TestAdapterConnection_UnknownType_ReturnsError()
    {
        var (db, conn, sp) = CreateTestServiceProvider();
        using var _ = conn;
        using var __ = db;

        using var scope = sp.CreateScope();
        var tools = scope.ServiceProvider.GetRequiredService<ControlPlaneMcpTools>();
        var result = await tools.TestAdapterConnection("invalid_type");
        var json = JsonSerializer.Serialize(result);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Contains("Unknown adapter type", root.GetProperty("error").GetString());
    }

    [Fact]
    public async Task RebootHost_WhenAgentOffline_ReturnsError()
    {
        var (db, conn, sp) = CreateTestServiceProvider();
        using var _ = conn;
        using var __ = db;

        var hostId = Guid.NewGuid();
        db.Hosts.Add(new HostEntity
        {
            Id = hostId,
            Hostname = "mcp-offline-host",
            IpAddress = "192.168.1.50",
            OsFamily = "linux_debian",
            TargetType = "baremetal"
        });
        await db.SaveChangesAsync();

        using var scope = sp.CreateScope();
        var tools = scope.ServiceProvider.GetRequiredService<ControlPlaneMcpTools>();
        var result = await tools.RebootHost(hostId);
        var json = JsonSerializer.Serialize(result);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.False(root.GetProperty("success").GetBoolean());
        Assert.Contains("offline", root.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetHostVitals_ReturnsHostVitalsJson()
    {
        var (db, conn, sp) = CreateTestServiceProvider();
        using var _ = conn;
        using var __ = db;

        var hostId = Guid.NewGuid();
        db.Hosts.Add(new HostEntity
        {
            Id = hostId,
            Hostname = "mcp-vitals-host",
            IpAddress = "192.168.1.55",
            OsFamily = "linux_debian",
            TargetType = "baremetal"
        });
        await db.SaveChangesAsync();

        using var scope = sp.CreateScope();
        var tools = scope.ServiceProvider.GetRequiredService<ControlPlaneMcpTools>();
        var result = await tools.GetHostVitals(hostId);
        var json = JsonSerializer.Serialize(result);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(hostId.ToString(), root.GetProperty("hostId").GetString());
        Assert.Equal("mcp-vitals-host", root.GetProperty("hostname").GetString());
        Assert.True(root.TryGetProperty("vitals", out var vitalsProp));
    }

    [Fact]
    public async Task ListHelmReleases_ResolvesFirstClusterWhenClusterIdOmitted()
    {
        var configService = new FakeAdapterConfigService
        {
            Clusters =
            [
                new Features.Adapters.Config.KubernetesClusterDto("cluster-1", "Prod", "https://k1", "default", true, false, true, DateTimeOffset.UtcNow),
                new Features.Adapters.Config.KubernetesClusterDto("cluster-2", "Staging", "https://k2", "default", true, false, true, DateTimeOffset.UtcNow)
            ]
        };
        var (db, conn, sp) = CreateTestServiceProvider(registerWorkloadService: true, adapterConfigService: configService);
        using var _ = conn;
        using var __ = db;

        using var scope = sp.CreateScope();
        var tools = scope.ServiceProvider.GetRequiredService<ControlPlaneMcpTools>();

        await tools.list_helm_releases();                       // omitted -> first configured cluster
        await tools.list_helm_releases(clusterId: "   ");        // whitespace -> first configured cluster
        await tools.list_helm_releases(clusterId: "cluster-2");  // explicit -> preserved as-is

        var workloadService = (FakeWorkloadService)scope.ServiceProvider.GetRequiredService<Features.Workloads.IWorkloadService>();
        Assert.Equal(new[] { "cluster-1", "cluster-1", "cluster-2" }, workloadService.HelmReleaseClusterIds);
    }

    [Fact]
    public async Task DescribeKubernetesResource_ResolvesFirstClusterWhenClusterIdOmitted()
    {
        var configService = new FakeAdapterConfigService
        {
            Clusters =
            [
                new Features.Adapters.Config.KubernetesClusterDto("cluster-1", "Prod", "https://k1", "default", true, false, true, DateTimeOffset.UtcNow)
            ]
        };
        var (db, conn, sp) = CreateTestServiceProvider(registerWorkloadService: true, adapterConfigService: configService);
        using var _ = conn;
        using var __ = db;

        using var scope = sp.CreateScope();
        var tools = scope.ServiceProvider.GetRequiredService<ControlPlaneMcpTools>();

        await tools.describe_kubernetes_resource("Deployment", "web");

        var workloadService = (FakeWorkloadService)scope.ServiceProvider.GetRequiredService<Features.Workloads.IWorkloadService>();
        Assert.Equal("cluster-1", Assert.Single(workloadService.DescribeClusterIds));
    }

    private sealed class FakeAdapterConfigService : Features.Adapters.Config.IAdapterConfigService
    {
        public List<Features.Adapters.Config.KubernetesClusterDto> Clusters { get; set; } = new();

        public Task<Features.Adapters.Config.ProxmoxConfigDto> GetProxmoxConfigAsync(CancellationToken ct = default)
            => Task.FromResult(new Features.Adapters.Config.ProxmoxConfigDto("", "", "", false, false, 300, 1000, null));
        public Task<Features.Adapters.Config.ProxmoxConfigDto> SaveProxmoxConfigAsync(Features.Adapters.Config.SaveProxmoxConfigRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Features.Adapters.Proxmox.ProxmoxOptions> GetActiveProxmoxOptionsAsync(CancellationToken ct = default) => Task.FromResult(new Features.Adapters.Proxmox.ProxmoxOptions());
        public Task<Features.Adapters.Proxmox.ProxmoxOptions> GetActiveProxmoxOptionsAsync(string? instanceId, CancellationToken ct = default) => Task.FromResult(new Features.Adapters.Proxmox.ProxmoxOptions());

        public Task<List<Features.Adapters.Config.ProxmoxInstanceDto>> GetProxmoxInstancesAsync(CancellationToken ct = default) => Task.FromResult(new List<Features.Adapters.Config.ProxmoxInstanceDto>());
        public Task<Features.Adapters.Config.ProxmoxInstanceDto?> GetProxmoxInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<Features.Adapters.Config.ProxmoxInstanceDto?>(null);
        public Task<Features.Adapters.Config.ProxmoxInstanceDto> SaveProxmoxInstanceAsync(Features.Adapters.Config.SaveProxmoxInstanceRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteProxmoxInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult(true);

        public Task<List<Features.Adapters.Config.KubernetesClusterDto>> GetKubernetesClustersAsync(CancellationToken ct = default) => Task.FromResult(Clusters);
        public Task<Features.Adapters.Config.KubernetesClusterDto?> GetKubernetesClusterAsync(string id, CancellationToken ct = default) => Task.FromResult(Clusters.FirstOrDefault(c => c.Id == id));
        public Task<Features.Adapters.Config.KubernetesStoredCluster?> GetRawKubernetesClusterAsync(string id, CancellationToken ct = default) => Task.FromResult<Features.Adapters.Config.KubernetesStoredCluster?>(null);
        public Task<Features.Adapters.Config.KubernetesClusterDto> SaveKubernetesClusterAsync(Features.Adapters.Config.SaveKubernetesClusterRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteKubernetesClusterAsync(string id, CancellationToken ct = default) => Task.FromResult(true);

        public Task<List<Features.Adapters.Config.UniFiInstanceDto>> GetUniFiInstancesAsync(CancellationToken ct = default) => Task.FromResult(new List<Features.Adapters.Config.UniFiInstanceDto>());
        public Task<Features.Adapters.Config.UniFiInstanceDto?> GetUniFiInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<Features.Adapters.Config.UniFiInstanceDto?>(null);
        public Task<Features.Adapters.Config.UniFiStoredInstance?> GetRawUniFiInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<Features.Adapters.Config.UniFiStoredInstance?>(null);
        public Task<Features.Adapters.Config.UniFiInstanceDto> SaveUniFiInstanceAsync(Features.Adapters.Config.SaveUniFiInstanceRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteUniFiInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult(true);

        public Task<List<Features.Adapters.Config.OPNsenseInstanceDto>> GetOPNsenseInstancesAsync(CancellationToken ct = default) => Task.FromResult(new List<Features.Adapters.Config.OPNsenseInstanceDto>());
        public Task<Features.Adapters.Config.OPNsenseInstanceDto?> GetOPNsenseInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<Features.Adapters.Config.OPNsenseInstanceDto?>(null);
        public Task<Features.Adapters.Config.OPNsenseStoredInstance?> GetRawOPNsenseInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<Features.Adapters.Config.OPNsenseStoredInstance?>(null);
        public Task<Features.Adapters.Config.OPNsenseInstanceDto> SaveOPNsenseInstanceAsync(Features.Adapters.Config.SaveOPNsenseInstanceRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteOPNsenseInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult(true);

        public Task<List<Features.Adapters.Config.IdracInstanceDto>> GetIdracInstancesAsync(CancellationToken ct = default) => Task.FromResult(new List<Features.Adapters.Config.IdracInstanceDto>());
        public Task<Features.Adapters.Config.IdracInstanceDto?> GetIdracInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<Features.Adapters.Config.IdracInstanceDto?>(null);
        public Task<Features.Adapters.Config.IdracStoredInstance?> GetRawIdracInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<Features.Adapters.Config.IdracStoredInstance?>(null);
        public Task<Features.Adapters.Config.IdracInstanceDto> SaveIdracInstanceAsync(Features.Adapters.Config.SaveIdracInstanceRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteIdracInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult(true);

        public Task<List<Features.Adapters.Config.HomeAssistantInstanceDto>> GetHomeAssistantInstancesAsync(CancellationToken ct = default) => Task.FromResult(new List<Features.Adapters.Config.HomeAssistantInstanceDto>());
        public Task<Features.Adapters.Config.HomeAssistantInstanceDto?> GetHomeAssistantInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<Features.Adapters.Config.HomeAssistantInstanceDto?>(null);
        public Task<Features.Adapters.Config.HomeAssistantStoredInstance?> GetRawHomeAssistantInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<Features.Adapters.Config.HomeAssistantStoredInstance?>(null);
        public Task<Features.Adapters.Config.HomeAssistantInstanceDto> SaveHomeAssistantInstanceAsync(Features.Adapters.Config.SaveHomeAssistantInstanceRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteHomeAssistantInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult(true);
    }

    [Fact]
    public async Task DescribeKubernetesResource_RespectsIncludeLiveYamlAndSecretRedaction()
    {
        var (db, conn, sp) = CreateTestServiceProvider(registerWorkloadService: true);
        using var _ = conn;
        using var __ = db;

        using var scope = sp.CreateScope();
        var tools = scope.ServiceProvider.GetRequiredService<ControlPlaneMcpTools>();

        var compact = await tools.describe_kubernetes_resource("Secret", "db-creds", "apps");
        var compactJson = JsonSerializer.Serialize(compact);
        Assert.DoesNotContain("LiveYaml", compactJson);
        Assert.Contains("SecretsMasked", compactJson);

        var full = await tools.describe_kubernetes_resource("Secret", "db-creds", "apps", includeLiveYaml: true);
        var fullJson = JsonSerializer.Serialize(full);
        Assert.Contains("LiveYaml", fullJson);
        Assert.Contains("REDACTED", fullJson);
    }



    private class FakeProxmoxClient : Features.Adapters.Proxmox.IProxmoxClient
    {
        public Task<List<Features.Adapters.Proxmox.ProxmoxClusterResourceDto>> DiscoverClusterResourcesAsync(CancellationToken ct = default) => Task.FromResult(new List<Features.Adapters.Proxmox.ProxmoxClusterResourceDto>());
        public Task<List<Features.Adapters.Proxmox.ProxmoxNodeDto>> ListNodesAsync(CancellationToken ct = default) => Task.FromResult(new List<Features.Adapters.Proxmox.ProxmoxNodeDto>());
        public Task<string?> TryGetGuestIpAddressAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string> CreateVmSnapshotAsync(string node, int vmid, string snapName, string? description = null, bool isLxc = false, CancellationToken ct = default) => Task.FromResult("UPID:1");
        public Task<string> RollbackVmSnapshotAsync(string node, int vmid, string snapName, bool isLxc = false, CancellationToken ct = default) => Task.FromResult("UPID:2");
        public Task<string> DeleteVmSnapshotAsync(string node, int vmid, string snapName, bool isLxc = false, CancellationToken ct = default) => Task.FromResult("UPID:3");
        public Task<List<Features.Adapters.Proxmox.ProxmoxSnapshotItem>> ListVmSnapshotsAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) => Task.FromResult(new List<Features.Adapters.Proxmox.ProxmoxSnapshotItem>());
        public Task<string> ShutdownVmAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) =>
            Task.FromResult($"UPID:{node}:00000000:00000000:00000000:qmshutdown:{vmid}:root@pam:");
        
        public Task<string> StopVmAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) =>
            Task.FromResult($"UPID:{node}:00000000:00000000:00000000:qmstop:{vmid}:root@pam:");
        
        public Task<string> RebootVmAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) =>
            Task.FromResult($"UPID:{node}:00000000:00000000:00000000:qmreboot:{vmid}:root@pam:");
        
        public Task<string> ResetVmAsync(string node, int vmid, CancellationToken ct = default) =>
            Task.FromResult($"UPID:{node}:00000000:00000000:00000000:qmreset:{vmid}:root@pam:");
        
        public Task<Features.Adapters.Proxmox.ProxmoxTaskStatus> GetTaskStatusAsync(string node, string upid, CancellationToken ct = default) => Task.FromResult(new Features.Adapters.Proxmox.ProxmoxTaskStatus("stopped", "OK"));
        public Task<Features.Adapters.Proxmox.ProxmoxTaskStatus> PollTaskCompletionAsync(string node, string upid, TimeSpan? timeout = null, CancellationToken ct = default) => Task.FromResult(new Features.Adapters.Proxmox.ProxmoxTaskStatus("stopped", "OK"));
        public Task<bool> HasSnapshotFeatureAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> HasVmAuditPermissionAsync(CancellationToken ct = default) => Task.FromResult(true);
    }

    private class FakeKubernetesAdapter : Features.Adapters.Kubernetes.IKubernetesAdapter
    {
        public Task<List<Features.Adapters.Kubernetes.K8sDiscoveredNodeDto>> ListNodesAsync(CancellationToken ct = default) => Task.FromResult(new List<Features.Adapters.Kubernetes.K8sDiscoveredNodeDto>());
        public Task<bool> CordonNodeAsync(string nodeName, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> UncordonNodeAsync(string nodeName, CancellationToken ct = default) => Task.FromResult(true);
        public Task<Features.Adapters.Kubernetes.K8sDrainResult> DrainNodeAsync(string nodeName, TimeSpan timeout, bool ignoreDaemonSets = true, bool deleteEmptyDirData = true, CancellationToken ct = default, Func<string, Task>? onProgress = null) => Task.FromResult(new Features.Adapters.Kubernetes.K8sDrainResult(nodeName, true, 0, 0, null));
        public Task<Features.Adapters.Kubernetes.K8sNodeStatus?> GetNodeStatusAsync(string nodeName, CancellationToken ct = default) => Task.FromResult<Features.Adapters.Kubernetes.K8sNodeStatus?>(null);

        public Task<Features.Adapters.Kubernetes.K8sResourceDescribeDto?> DescribeResourceAsync(string kind, string name, string? namespaceName = null, string? apiVersion = null, CancellationToken ct = default)
        {
            return Task.FromResult<Features.Adapters.Kubernetes.K8sResourceDescribeDto?>(new Features.Adapters.Kubernetes.K8sResourceDescribeDto(
                ClusterId: "k8s-1",
                Kind: kind,
                ApiVersion: apiVersion ?? "v1",
                Name: name,
                Namespace: namespaceName,
                IsClusterScoped: false,
                Uid: "uid-secret",
                CreationTimestamp: DateTime.UtcNow,
                StatusSummary: "Opaque",
                StatusSeverity: "Healthy",
                Labels: new Dictionary<string, string>(),
                Annotations: new Dictionary<string, string>(),
                OwnerReferences: new List<Features.Adapters.Kubernetes.K8sOwnerReferenceDto>(),
                Conditions: new List<Features.Adapters.Kubernetes.K8sResourceConditionDto>(),
                Sections: new List<Features.Adapters.Kubernetes.K8sResourceSectionDto>(),
                ContainerStatuses: null,
                InitContainerStatuses: null,
                RelatedPods: null,
                Events: new List<Features.Adapters.Kubernetes.K8sEventDto>(),
                LiveYaml: "kind: Secret\ndata:\n  password: <REDACTED: 12 bytes>",
                SecretsMasked: true
            ));
        }
    }

    private sealed class FakeWorkloadService : Features.Workloads.IWorkloadService
    {
        /// <summary>Cluster ids received by ListHelmReleasesAsync, in call order.</summary>
        public List<string> HelmReleaseClusterIds { get; } = new();

        /// <summary>Cluster ids received by DescribeResourceAsync, in call order.</summary>
        public List<string> DescribeClusterIds { get; } = new();
        public Task<Features.Workloads.WorkloadAggregationResultDto> GetAggregatedWorkloadsAsync(string? clusterId = null, string? namespaceName = null, CancellationToken ct = default)
            => Task.FromResult(new Features.Workloads.WorkloadAggregationResultDto(new List<Features.Workloads.WorkloadSummaryDto>(), new List<string>(), new List<string>(), 0, 0));
        public Task<Features.Workloads.WorkloadAggregationResultDto> GetAggregatedWorkloadsAsync(string? clusterId, string? namespaceName, bool includeAll, CancellationToken ct = default)
            => Task.FromResult(new Features.Workloads.WorkloadAggregationResultDto(new List<Features.Workloads.WorkloadSummaryDto>(), new List<string>(), new List<string>(), 0, 0));
        public Task<Features.Adapters.Kubernetes.K8sAppBundleDto?> GetAppBundleAsync(string clusterId, string namespaceName, string appName, CancellationToken ct = default)
            => Task.FromResult<Features.Adapters.Kubernetes.K8sAppBundleDto?>(null);
        public Task<string?> GetResourceYamlAsync(string clusterId, string namespaceName, string name, string? kind = null, CancellationToken ct = default)
            => Task.FromResult<string?>(null);
        public Task<Features.Adapters.Kubernetes.K8sApplyResultDto> ApplyManifestYamlAsync(string clusterId, string yamlContent, bool dryRun = false, CancellationToken ct = default)
            => Task.FromResult(new Features.Adapters.Kubernetes.K8sApplyResultDto(true, "ok", new List<string>()));
        public Task<bool> DeleteAppBundleAsync(string clusterId, string namespaceName, string appName, Features.Adapters.Kubernetes.K8sDeleteOptionsDto options, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<List<Features.Adapters.Kubernetes.K8sPodSummaryDto>> GetWorkloadPodsAsync(string clusterId, string namespaceName, string workloadName, CancellationToken ct = default)
            => Task.FromResult(new List<Features.Adapters.Kubernetes.K8sPodSummaryDto>());
        public Task<bool> RestartWorkloadAsync(string clusterId, string namespaceName, string name, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> RestartWorkloadAsync(string clusterId, string namespaceName, string name, string kind, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> RecreateWorkloadPodsAsync(string clusterId, string namespaceName, string name, string kind = "Deployment", CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> ScaleWorkloadAsync(string clusterId, string namespaceName, string name, int replicas, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> TriggerCronJobAsync(string clusterId, string namespaceName, string cronJobName, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> UpdateWorkloadImageAsync(string clusterId, string namespaceName, string name, string newImage, string? kind = "Deployment", string? containerName = null, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<List<Features.Adapters.Kubernetes.K8sServiceSummaryDto>> ListServicesAsync(string clusterId, string? namespaceName = null, CancellationToken ct = default)
            => Task.FromResult(new List<Features.Adapters.Kubernetes.K8sServiceSummaryDto>());
        public Task<Features.Adapters.Kubernetes.K8sServiceDetailDto?> GetServiceAsync(string clusterId, string namespaceName, string serviceName, CancellationToken ct = default)
            => Task.FromResult<Features.Adapters.Kubernetes.K8sServiceDetailDto?>(null);
        public Task<Features.Adapters.Kubernetes.K8sResourceOperationResultDto> UpdateServiceAsync(string clusterId, string namespaceName, string serviceName, Features.Adapters.Kubernetes.K8sUpdateServiceRequestDto request, CancellationToken ct = default)
            => Task.FromResult(new Features.Adapters.Kubernetes.K8sResourceOperationResultDto(true, "ok", serviceName));
        public Task<List<Features.Adapters.Kubernetes.K8sIngressSummaryDto>> ListIngressesAsync(string clusterId, string? namespaceName = null, CancellationToken ct = default)
            => Task.FromResult(new List<Features.Adapters.Kubernetes.K8sIngressSummaryDto>());
        public Task<Features.Adapters.Kubernetes.K8sIngressDetailDto?> GetIngressAsync(string clusterId, string namespaceName, string ingressName, CancellationToken ct = default)
            => Task.FromResult<Features.Adapters.Kubernetes.K8sIngressDetailDto?>(null);
        public Task<Features.Adapters.Kubernetes.K8sResourceOperationResultDto> UpdateIngressAsync(string clusterId, string namespaceName, string ingressName, Features.Adapters.Kubernetes.K8sUpdateIngressRequestDto request, CancellationToken ct = default)
            => Task.FromResult(new Features.Adapters.Kubernetes.K8sResourceOperationResultDto(true, "ok", ingressName));
        public Task<List<Features.Adapters.Kubernetes.K8sCertificateSummaryDto>> ListCertificatesAsync(string clusterId, string? namespaceName = null, CancellationToken ct = default)
            => Task.FromResult(new List<Features.Adapters.Kubernetes.K8sCertificateSummaryDto>());
        public Task<Features.Adapters.Kubernetes.K8sStorageOverviewDto> GetStorageOverviewAsync(string clusterId, string? namespaceName = null, CancellationToken ct = default)
            => Task.FromResult(new Features.Adapters.Kubernetes.K8sStorageOverviewDto(0, 0, 0, new List<Features.Adapters.Kubernetes.K8sPvcSummaryDto>(), new List<Features.Adapters.Kubernetes.K8sStorageClassDto>(), false));
        public Task<Features.Adapters.Kubernetes.K8sClusterVitalsDto> GetClusterVitalsAsync(string clusterId, CancellationToken ct = default)
            => Task.FromResult(new Features.Adapters.Kubernetes.K8sClusterVitalsDto(false, 0, 0, 0, 0, new List<Features.Adapters.Kubernetes.K8sNodeVitalDto>(), new List<Features.Adapters.Kubernetes.K8sPodVitalDto>()));
        public Task<bool> DeleteNamespaceAsync(string clusterId, string namespaceName, string confirmedName, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<bool> CreateNamespaceAsync(string clusterId, string namespaceName, Dictionary<string, string>? labels = null, Dictionary<string, string>? annotations = null, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<List<Features.Adapters.Kubernetes.K8sSecretSummaryDto>> ListSecretsAsync(string clusterId, string? namespaceName = null, CancellationToken ct = default)
            => Task.FromResult(new List<Features.Adapters.Kubernetes.K8sSecretSummaryDto>());
        public Task<Features.Adapters.Kubernetes.K8sSecretDetailDto?> GetSecretAsync(string clusterId, string namespaceName, string secretName, bool maskValues = true, CancellationToken ct = default)
            => Task.FromResult<Features.Adapters.Kubernetes.K8sSecretDetailDto?>(null);
        public Task<Features.Adapters.Kubernetes.K8sResourceOperationResultDto> CreateSecretAsync(string clusterId, string namespaceName, Features.Adapters.Kubernetes.K8sCreateSecretRequestDto request, CancellationToken ct = default)
            => Task.FromResult(new Features.Adapters.Kubernetes.K8sResourceOperationResultDto(true, "ok", request.Name));
        public Task<Features.Adapters.Kubernetes.K8sResourceOperationResultDto> UpdateSecretAsync(string clusterId, string namespaceName, string secretName, Features.Adapters.Kubernetes.K8sCreateSecretRequestDto request, CancellationToken ct = default)
            => Task.FromResult(new Features.Adapters.Kubernetes.K8sResourceOperationResultDto(true, "ok", secretName));
        public Task<bool> DeleteSecretAsync(string clusterId, string namespaceName, string secretName, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<List<Features.Adapters.Kubernetes.K8sConfigMapSummaryDto>> ListConfigMapsAsync(string clusterId, string? namespaceName = null, CancellationToken ct = default)
            => Task.FromResult(new List<Features.Adapters.Kubernetes.K8sConfigMapSummaryDto>());
        public Task<Features.Adapters.Kubernetes.K8sConfigMapDetailDto?> GetConfigMapAsync(string clusterId, string namespaceName, string configMapName, CancellationToken ct = default)
            => Task.FromResult<Features.Adapters.Kubernetes.K8sConfigMapDetailDto?>(null);
        public Task<Features.Adapters.Kubernetes.K8sResourceOperationResultDto> CreateConfigMapAsync(string clusterId, string namespaceName, Features.Adapters.Kubernetes.K8sCreateConfigMapRequestDto request, CancellationToken ct = default)
            => Task.FromResult(new Features.Adapters.Kubernetes.K8sResourceOperationResultDto(true, "ok", request.Name));
        public Task<Features.Adapters.Kubernetes.K8sResourceOperationResultDto> UpdateConfigMapAsync(string clusterId, string namespaceName, string configMapName, Features.Adapters.Kubernetes.K8sCreateConfigMapRequestDto request, CancellationToken ct = default)
            => Task.FromResult(new Features.Adapters.Kubernetes.K8sResourceOperationResultDto(true, "ok", configMapName));
        public Task<bool> DeleteConfigMapAsync(string clusterId, string namespaceName, string configMapName, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<List<Features.Adapters.Kubernetes.Helm.HelmReleaseSummaryDto>> ListHelmReleasesAsync(string clusterId, string? namespaceName = null, CancellationToken ct = default)
        {
            HelmReleaseClusterIds.Add(clusterId);
            return Task.FromResult(new List<Features.Adapters.Kubernetes.Helm.HelmReleaseSummaryDto>());
        }
        public Task<Features.Adapters.Kubernetes.Helm.HelmReleaseDetailDto?> GetHelmReleaseAsync(string clusterId, string namespaceName, string releaseName, CancellationToken ct = default)
            => Task.FromResult<Features.Adapters.Kubernetes.Helm.HelmReleaseDetailDto?>(null);
        public Task<List<Features.Adapters.Kubernetes.Helm.HelmReleaseRevisionDto>> GetHelmReleaseHistoryAsync(string clusterId, string namespaceName, string releaseName, CancellationToken ct = default)
            => Task.FromResult(new List<Features.Adapters.Kubernetes.Helm.HelmReleaseRevisionDto>());
        public Task<Features.Adapters.Kubernetes.Helm.HelmOperationResultDto> InstallOrUpgradeHelmReleaseAsync(string clusterId, Features.Adapters.Kubernetes.Helm.InstallHelmReleaseRequestDto request, CancellationToken ct = default)
            => Task.FromResult(new Features.Adapters.Kubernetes.Helm.HelmOperationResultDto(true, "ok"));
        public Task<Features.Adapters.Kubernetes.Helm.HelmOperationResultDto> RollbackHelmReleaseAsync(string clusterId, string namespaceName, string releaseName, int revision, CancellationToken ct = default)
            => Task.FromResult(new Features.Adapters.Kubernetes.Helm.HelmOperationResultDto(true, "ok"));
        public Task<Features.Adapters.Kubernetes.Helm.HelmOperationResultDto> UninstallHelmReleaseAsync(string clusterId, string namespaceName, string releaseName, CancellationToken ct = default)
            => Task.FromResult(new Features.Adapters.Kubernetes.Helm.HelmOperationResultDto(true, "ok"));
        public IReadOnlyList<Features.Adapters.Kubernetes.Helm.HelmCatalogItemDto> GetHelmCatalog()
            => Array.Empty<Features.Adapters.Kubernetes.Helm.HelmCatalogItemDto>();
        public Task<string> GetPodLogsAsync(string clusterId, string namespaceName, string podName, string? container = null, int? tailLines = 100, CancellationToken ct = default)
            => Task.FromResult(string.Empty);
        public Task<Features.Adapters.Kubernetes.K8sResourceDescribeDto?> DescribeResourceAsync(string clusterId, string kind, string name, string? namespaceName = null, string? apiVersion = null, CancellationToken ct = default)
        {
            DescribeClusterIds.Add(clusterId);
            return new FakeKubernetesAdapter().DescribeResourceAsync(kind, name, namespaceName, apiVersion, ct);
        }
        public Task<List<Features.Adapters.Kubernetes.K8sDeploymentRevisionDto>> GetDeploymentRevisionsAsync(string clusterId, string namespaceName, string deploymentName, CancellationToken ct = default)
            => Task.FromResult(new List<Features.Adapters.Kubernetes.K8sDeploymentRevisionDto>());
        public Task<bool> RollbackDeploymentAsync(string clusterId, string namespaceName, string deploymentName, int revision, CancellationToken ct = default)
            => Task.FromResult(true);
        public Task<List<Features.Adapters.Kubernetes.K8sEventDto>> GetClusterEventsAsync(string? clusterId, string? namespaceName = null, string? type = null, CancellationToken ct = default)
            => Task.FromResult(new List<Features.Adapters.Kubernetes.K8sEventDto>());
    }
}
