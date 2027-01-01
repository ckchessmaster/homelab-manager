using ControlPlane.Api.Features.Adapters.Config;
using ControlPlane.Api.Features.Adapters.Kubernetes;
using ControlPlane.Api.Features.Adapters.Kubernetes.Helm;
using ControlPlane.Api.Features.Adapters.Proxmox;
using ControlPlane.Api.Features.Workloads;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ControlPlane.Api.Tests;

public class WorkloadServiceTests
{
    private class FakeKubernetesAdapter : IKubernetesAdapter
    {
        public List<K8sDeploymentSummaryDto> Deployments { get; set; } = new();
        public List<K8sWorkloadItemDto>? Workloads { get; set; }
        public List<string> Namespaces { get; set; } = new();
        public List<K8sPodSummaryDto> Pods { get; set; } = new();
        public bool RestartResult { get; set; } = true;
        public bool ScaleResult { get; set; } = true;
        public Dictionary<(string Namespace, string Name), K8sSecretDetailDto> Secrets { get; } = new();

        public Task<K8sSecretDetailDto?> GetSecretAsync(string namespaceName, string secretName, bool maskValues = true, CancellationToken ct = default)
            => Task.FromResult(Secrets.TryGetValue((namespaceName, secretName), out var s) ? s : null);

        public Task<bool> CordonNodeAsync(string nodeName, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> UncordonNodeAsync(string nodeName, CancellationToken ct = default) => Task.FromResult(true);
        public Task<K8sDrainResult> DrainNodeAsync(string nodeName, TimeSpan timeout, bool ignoreDaemonSets = true, bool deleteEmptyDirData = true, CancellationToken ct = default, Func<string, Task>? onProgress = null)
            => Task.FromResult(new K8sDrainResult(nodeName, true, 0, 0, null));
        public Task<K8sNodeStatus?> GetNodeStatusAsync(string nodeName, CancellationToken ct = default) => Task.FromResult<K8sNodeStatus?>(null);
        public Task<List<K8sDiscoveredNodeDto>> ListNodesAsync(CancellationToken ct = default) => Task.FromResult(new List<K8sDiscoveredNodeDto>());
        public Task<List<string>> ListNamespacesAsync(CancellationToken ct = default) => Task.FromResult(Namespaces);
        public Task<List<K8sDeploymentSummaryDto>> ListDeploymentsAsync(string? namespaceName = null, CancellationToken ct = default)
        {
            var res = Deployments;
            if (!string.IsNullOrWhiteSpace(namespaceName))
            {
                res = res.Where(d => d.Namespace == namespaceName).ToList();
            }
            return Task.FromResult(res);
        }
        public Task<bool> RestartDeploymentAsync(string namespaceName, string deploymentName, CancellationToken ct = default) => Task.FromResult(RestartResult);
        public Task<bool> ScaleDeploymentAsync(string namespaceName, string deploymentName, int replicas, CancellationToken ct = default) => Task.FromResult(ScaleResult);
        public Task<List<K8sPodSummaryDto>> ListPodsAsync(string? namespaceName = null, string? nodeName = null, CancellationToken ct = default)
        {
            var res = Pods;
            if (!string.IsNullOrWhiteSpace(namespaceName))
            {
                res = res.Where(p => p.Namespace == namespaceName).ToList();
            }
            return Task.FromResult(res);
        }

        public Task<List<K8sWorkloadItemDto>> ListAllWorkloadsAsync(string? namespaceName = null, CancellationToken ct = default)
            => ListAllWorkloadsAsync(namespaceName, false, ct);

        public Task<List<K8sWorkloadItemDto>> ListAllWorkloadsAsync(string? namespaceName, bool includeAllResources, CancellationToken ct = default)
        {
            if (Workloads == null)
            {
                var deps = string.IsNullOrWhiteSpace(namespaceName)
                    ? Deployments
                    : Deployments.Where(d => d.Namespace == namespaceName).ToList();

                return Task.FromResult(deps.Select(d => new K8sWorkloadItemDto(
                    Name: d.Name,
                    Namespace: d.Namespace,
                    Kind: "Deployment",
                    DesiredReplicas: d.DesiredReplicas,
                    ReadyReplicas: d.ReadyReplicas,
                    AvailableReplicas: d.AvailableReplicas,
                    Images: d.Images,
                    CreationTimestamp: d.CreationTimestamp,
                    IsProtected: false
                )).ToList());
            }

            var items = Workloads.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(namespaceName))
            {
                items = items.Where(w => w.Namespace == namespaceName);
            }
            if (!includeAllResources)
            {
                items = items.Where(w => w.Kind is "Deployment" or "StatefulSet" or "DaemonSet" or "CronJob" or "Job");
            }
            return Task.FromResult(items.ToList());
        }
    }

    private class FakeKubernetesClientFactory : IKubernetesClientFactory
    {
        public Dictionary<string, FakeKubernetesAdapter> Adapters { get; } = new();

        public Task<k8s.IKubernetes> CreateClientAsync(string? clusterId = null, CancellationToken ct = default)
            => throw new NotImplementedException();

        public Task<IKubernetesAdapter> CreateAdapterAsync(string? clusterId = null, CancellationToken ct = default)
        {
            var id = clusterId ?? "default";
            if (!Adapters.TryGetValue(id, out var adapter))
            {
                adapter = new FakeKubernetesAdapter();
                Adapters[id] = adapter;
            }
            return Task.FromResult<IKubernetesAdapter>(adapter);
        }
    }

    private class FakeAdapterConfigService : IAdapterConfigService
    {
        public List<KubernetesClusterDto> Clusters { get; set; } = new();

        public Task<ProxmoxConfigDto> GetProxmoxConfigAsync(CancellationToken ct = default) => Task.FromResult(new ProxmoxConfigDto("", "", "", false, false, 300, 1000, null));
        public Task<ProxmoxConfigDto> SaveProxmoxConfigAsync(SaveProxmoxConfigRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ProxmoxOptions> GetActiveProxmoxOptionsAsync(CancellationToken ct = default) => Task.FromResult(new ProxmoxOptions());
        public Task<ProxmoxOptions> GetActiveProxmoxOptionsAsync(string? instanceId, CancellationToken ct = default) => Task.FromResult(new ProxmoxOptions());

        public Task<List<ProxmoxInstanceDto>> GetProxmoxInstancesAsync(CancellationToken ct = default) => Task.FromResult(new List<ProxmoxInstanceDto>());
        public Task<ProxmoxInstanceDto?> GetProxmoxInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<ProxmoxInstanceDto?>(null);
        public Task<ProxmoxStoredInstance?> GetRawProxmoxInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<ProxmoxStoredInstance?>(null);
        public Task<ProxmoxInstanceDto> SaveProxmoxInstanceAsync(SaveProxmoxInstanceRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteProxmoxInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult(true);

        public Task<List<KubernetesClusterDto>> GetKubernetesClustersAsync(CancellationToken ct = default) => Task.FromResult(Clusters);
        public Task<KubernetesClusterDto?> GetKubernetesClusterAsync(string id, CancellationToken ct = default) => Task.FromResult(Clusters.FirstOrDefault(c => c.Id == id));
        public Task<KubernetesStoredCluster?> GetRawKubernetesClusterAsync(string id, CancellationToken ct = default) => Task.FromResult<KubernetesStoredCluster?>(null);
        public Task<KubernetesClusterDto> SaveKubernetesClusterAsync(SaveKubernetesClusterRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteKubernetesClusterAsync(string id, CancellationToken ct = default) => Task.FromResult(true);

        public Task<List<UniFiInstanceDto>> GetUniFiInstancesAsync(CancellationToken ct = default) => Task.FromResult(new List<UniFiInstanceDto>());
        public Task<UniFiInstanceDto?> GetUniFiInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<UniFiInstanceDto?>(null);
        public Task<UniFiStoredInstance?> GetRawUniFiInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<UniFiStoredInstance?>(null);
        public Task<UniFiInstanceDto> SaveUniFiInstanceAsync(SaveUniFiInstanceRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteUniFiInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult(true);

        public Task<List<OPNsenseInstanceDto>> GetOPNsenseInstancesAsync(CancellationToken ct = default) => Task.FromResult(new List<OPNsenseInstanceDto>());
        public Task<OPNsenseInstanceDto?> GetOPNsenseInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<OPNsenseInstanceDto?>(null);
        public Task<OPNsenseStoredInstance?> GetRawOPNsenseInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<OPNsenseStoredInstance?>(null);
        public Task<OPNsenseInstanceDto> SaveOPNsenseInstanceAsync(SaveOPNsenseInstanceRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteOPNsenseInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult(true);

        public Task<List<IdracInstanceDto>> GetIdracInstancesAsync(CancellationToken ct = default) => Task.FromResult(new List<IdracInstanceDto>());
        public Task<IdracInstanceDto?> GetIdracInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<IdracInstanceDto?>(null);
        public Task<IdracStoredInstance?> GetRawIdracInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<IdracStoredInstance?>(null);
        public Task<IdracInstanceDto> SaveIdracInstanceAsync(SaveIdracInstanceRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteIdracInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult(true);

        public Task<List<HomeAssistantInstanceDto>> GetHomeAssistantInstancesAsync(CancellationToken ct = default) => Task.FromResult(new List<HomeAssistantInstanceDto>());
        public Task<HomeAssistantInstanceDto?> GetHomeAssistantInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<HomeAssistantInstanceDto?>(null);
        public Task<HomeAssistantStoredInstance?> GetRawHomeAssistantInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult<HomeAssistantStoredInstance?>(null);
        public Task<HomeAssistantInstanceDto> SaveHomeAssistantInstanceAsync(SaveHomeAssistantInstanceRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteHomeAssistantInstanceAsync(string id, CancellationToken ct = default) => Task.FromResult(true);
    }

    [Fact]
    public async Task GetAggregatedWorkloadsAsync_AggregatesAcrossClustersAndComputesStatus()
    {
        var configService = new FakeAdapterConfigService
        {
            Clusters = new List<KubernetesClusterDto>
            {
                new("cluster-1", "Prod Cluster", "https://10.0.0.1:6443", "default", true, false, true, DateTimeOffset.UtcNow),
                new("cluster-2", "Staging Cluster", "https://10.0.0.2:6443", "default", true, false, true, DateTimeOffset.UtcNow)
            }
        };

        var factory = new FakeKubernetesClientFactory();
        var adapter1 = new FakeKubernetesAdapter
        {
            Namespaces = new List<string> { "default", "monitoring" },
            Deployments = new List<K8sDeploymentSummaryDto>
            {
                new("web-app", "default", 3, 3, 3, new List<string> { "nginx:alpine" }, DateTime.UtcNow),
                new("grafana", "monitoring", 1, 0, 0, new List<string> { "grafana/grafana:latest" }, DateTime.UtcNow)
            }
        };
        var adapter2 = new FakeKubernetesAdapter
        {
            Namespaces = new List<string> { "default", "staging" },
            Deployments = new List<K8sDeploymentSummaryDto>
            {
                new("worker", "staging", 2, 1, 1, new List<string> { "redis:alpine" }, DateTime.UtcNow),
                new("stopped-svc", "staging", 0, 0, 0, new List<string> { "busybox" }, DateTime.UtcNow)
            }
        };
        factory.Adapters["cluster-1"] = adapter1;
        factory.Adapters["cluster-2"] = adapter2;

        var service = new WorkloadService(configService, factory, NullLogger<WorkloadService>.Instance);

        var result = await service.GetAggregatedWorkloadsAsync();

        Assert.Equal(4, result.TotalDeployments);
        Assert.Equal(2, result.HealthyDeployments); // web-app (Ready) and stopped-svc (ScaledDown)
        Assert.Equal(4, result.Items.Count);

        var web = result.Items.Single(w => w.Name == "web-app");
        Assert.Equal("Ready", web.Status);
        Assert.Equal("Prod Cluster", web.ClusterName);

        var grafana = result.Items.Single(w => w.Name == "grafana");
        Assert.Equal("Degraded", grafana.Status);

        var worker = result.Items.Single(w => w.Name == "worker");
        Assert.Equal("Progressing", worker.Status);

        var stopped = result.Items.Single(w => w.Name == "stopped-svc");
        Assert.Equal("ScaledDown", stopped.Status);

        Assert.Contains("default", result.Namespaces);
        Assert.Contains("monitoring", result.Namespaces);
        Assert.Contains("staging", result.Namespaces);
    }

    [Fact]
    public async Task GetWorkloadPodsAsync_ReturnsPodsMatchingDeploymentPrefix()
    {
        var configService = new FakeAdapterConfigService();
        var factory = new FakeKubernetesClientFactory();
        var adapter = new FakeKubernetesAdapter
        {
            Pods = new List<K8sPodSummaryDto>
            {
                new("web-app-6d8b9-1111", "default", "Running", "node-1", "10.244.0.5", 0, true, DateTime.UtcNow),
                new("web-app-6d8b9-2222", "default", "Running", "node-2", "10.244.1.5", 0, true, DateTime.UtcNow),
                new("other-pod-abc", "default", "Running", "node-1", "10.244.0.6", 0, true, DateTime.UtcNow),
            }
        };
        factory.Adapters["cluster-1"] = adapter;

        var service = new WorkloadService(configService, factory, NullLogger<WorkloadService>.Instance);

        var pods = await service.GetWorkloadPodsAsync("cluster-1", "default", "web-app");

        Assert.Equal(2, pods.Count);
        Assert.All(pods, p => Assert.StartsWith("web-app-", p.Name));
    }

    [Fact]
    public async Task ScaleAndRestartWorkload_InvokesAdapterMethods()
    {
        var configService = new FakeAdapterConfigService();
        var factory = new FakeKubernetesClientFactory();
        var adapter = new FakeKubernetesAdapter();
        factory.Adapters["cluster-1"] = adapter;

        var service = new WorkloadService(configService, factory, NullLogger<WorkloadService>.Instance);

        var restartSuccess = await service.RestartWorkloadAsync("cluster-1", "default", "web-app");
        Assert.True(restartSuccess);

        var scaleSuccess = await service.ScaleWorkloadAsync("cluster-1", "default", "web-app", 5);
        Assert.True(scaleSuccess);
    }

    private class InMemoryHelmRepoStore : IHelmRepoStore
    {
        private readonly Dictionary<string, string> _store = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HelmReleaseAuthBinding> _authStore = new(StringComparer.OrdinalIgnoreCase);
        private const string TestCipherPrefix = "enc-test:";

        public Task SaveReleaseRepoAsync(string clusterId, string namespaceName, string releaseName, string repoUrl, CancellationToken ct = default)
        {
            _store[HelmRepoStore.BuildReleaseKey(clusterId, namespaceName, releaseName)] = repoUrl;
            return Task.CompletedTask;
        }

        public Task<string?> GetReleaseRepoAsync(string clusterId, string namespaceName, string releaseName, CancellationToken ct = default)
        {
            if (_store.TryGetValue(HelmRepoStore.BuildReleaseKey(clusterId, namespaceName, releaseName), out var r))
                return Task.FromResult<string?>(r);
            return Task.FromResult<string?>(null);
        }

        public Task RemoveReleaseRepoAsync(string clusterId, string namespaceName, string releaseName, CancellationToken ct = default)
        {
            _store.Remove(HelmRepoStore.BuildReleaseKey(clusterId, namespaceName, releaseName));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyDictionary<string, string>> GetAllMappingsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<string, string>>(_store);

        /// <summary>When true, SaveReleaseAuthAsync refuses to persist (simulates encryption/storage failure).</summary>
        public bool FailAuthSaves { get; set; }

        /// <summary>When true, RemoveReleaseAuthAsync refuses to commit (simulates DB write failure).</summary>
        public bool FailAuthRemoves { get; set; }

        public Task<bool> SaveReleaseAuthAsync(string clusterId, string namespaceName, string releaseName, HelmReleaseAuthBinding binding, CancellationToken ct = default)
        {
            if (FailAuthSaves) return Task.FromResult(false);
            if (binding == null || string.IsNullOrWhiteSpace(binding.AuthType)) return Task.FromResult(false);

            var authType = binding.AuthType.Trim().ToLowerInvariant();
            if (authType is not ("secret" or "credentials")) return Task.FromResult(false);
            if (authType == "credentials"
                && string.IsNullOrWhiteSpace(binding.Password)
                && string.IsNullOrWhiteSpace(binding.EncryptedPassword))
            {
                return Task.FromResult(false);
            }

            var key = HelmRepoStore.BuildReleaseKey(clusterId, namespaceName, releaseName);
            // Simulate the real store's encrypt-at-rest behavior with a reversible test prefix so
            // tests can assert plaintext passwords are never stored as-is.
            var stored = binding with
            {
                Password = null,
                EncryptedPassword = string.IsNullOrWhiteSpace(binding.Password)
                    ? binding.EncryptedPassword
                    : TestCipherPrefix + binding.Password,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            _authStore[key] = stored;
            return Task.FromResult(true);
        }

        public Task<HelmReleaseAuthBinding?> GetReleaseAuthAsync(string clusterId, string namespaceName, string releaseName, CancellationToken ct = default)
            => Task.FromResult(_authStore.TryGetValue(HelmRepoStore.BuildReleaseKey(clusterId, namespaceName, releaseName), out var b) ? b : null);

        public Task<bool> RemoveReleaseAuthAsync(string clusterId, string namespaceName, string releaseName, CancellationToken ct = default)
        {
            if (FailAuthRemoves) return Task.FromResult(false);
            _authStore.Remove(HelmRepoStore.BuildReleaseKey(clusterId, namespaceName, releaseName));
            return Task.FromResult(true);
        }

        public Task<IReadOnlyDictionary<string, HelmReleaseAuthBinding>> GetAllAuthBindingsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<string, HelmReleaseAuthBinding>>(_authStore);

        public string? DecryptPassword(HelmReleaseAuthBinding? binding)
        {
            if (binding == null || string.IsNullOrWhiteSpace(binding.EncryptedPassword)) return null;
            return binding.EncryptedPassword.StartsWith(TestCipherPrefix, StringComparison.Ordinal)
                ? binding.EncryptedPassword[TestCipherPrefix.Length..]
                : binding.EncryptedPassword;
        }
    }

    private class FakeHelmClient : IHelmClient
    {
        public List<HelmReleaseSummaryDto> Releases { get; set; } = new();
        public List<HelmRepositoryDto> Repositories { get; set; } = new();
        public InstallHelmReleaseRequestDto? LastRequest { get; private set; }
        public bool InstallResult { get; set; } = true;

        public Task<List<HelmReleaseSummaryDto>> ListReleasesAsync(string? kubeconfigYaml, string? apiServerUrl, string? token, bool skipTlsVerify, string? namespaceName = null, CancellationToken ct = default)
            => Task.FromResult(Releases);

        public Task<HelmReleaseDetailDto?> GetReleaseDetailAsync(string? kubeconfigYaml, string? apiServerUrl, string? token, bool skipTlsVerify, string namespaceName, string releaseName, CancellationToken ct = default)
            => Task.FromResult<HelmReleaseDetailDto?>(null);

        public Task<List<HelmReleaseRevisionDto>> GetReleaseHistoryAsync(string? kubeconfigYaml, string? apiServerUrl, string? token, bool skipTlsVerify, string namespaceName, string releaseName, CancellationToken ct = default)
            => Task.FromResult(new List<HelmReleaseRevisionDto>());

        public Task<HelmOperationResultDto> InstallOrUpgradeReleaseAsync(string? kubeconfigYaml, string? apiServerUrl, string? token, bool skipTlsVerify, InstallHelmReleaseRequestDto request, CancellationToken ct = default)
        {
            LastRequest = request;
            return Task.FromResult(new HelmOperationResultDto(InstallResult, InstallResult ? "ok" : "helm failed", request.ReleaseName, 1));
        }

        public Task<HelmOperationResultDto> RollbackReleaseAsync(string? kubeconfigYaml, string? apiServerUrl, string? token, bool skipTlsVerify, string namespaceName, string releaseName, int revision, CancellationToken ct = default)
            => Task.FromResult(new HelmOperationResultDto(true, "ok", releaseName, revision));

        public Task<HelmOperationResultDto> UninstallReleaseAsync(string? kubeconfigYaml, string? apiServerUrl, string? token, bool skipTlsVerify, string namespaceName, string releaseName, CancellationToken ct = default)
            => Task.FromResult(new HelmOperationResultDto(true, "ok", releaseName));

        public Task<List<HelmRepositoryDto>> ListRepositoriesAsync(CancellationToken ct = default)
            => Task.FromResult(Repositories);
    }

    private class FakeHelmUpdateService : IHelmUpdateService
    {
        public IReadOnlyDictionary<string, string>? LastRepoHints { get; private set; }
        public IReadOnlyDictionary<string, HelmRegistryAuthContext>? LastAuthContexts { get; private set; }
        public List<(string ChartName, string? RepoUrl)> Invalidated { get; } = new();
        private readonly Dictionary<string, HelmChartUpdateInfoDto> _cache = new(StringComparer.OrdinalIgnoreCase);

        public Task<HelmChartUpdateInfoDto> CheckChartUpdateAsync(string chartName, string currentVersion, string? currentAppVersion = null, string? repoUrl = null, bool forceRefresh = false, HelmRegistryAuthContext? auth = null, CancellationToken ct = default)
            => Task.FromResult(new HelmChartUpdateInfoDto(chartName, currentVersion, "2.0.0", currentAppVersion, "2.0.0", true, "major", repoUrl, "Major update available"));

        public Task<Dictionary<string, HelmChartUpdateInfoDto>> CheckReleasesAsync(IEnumerable<HelmReleaseSummaryDto> releases, bool forceRefresh = false, CancellationToken ct = default)
            => CheckReleasesAsync(releases, null, null, forceRefresh, ct);

        public Task<Dictionary<string, HelmChartUpdateInfoDto>> CheckReleasesAsync(IEnumerable<HelmReleaseSummaryDto> releases, IReadOnlyDictionary<string, string>? repoHints, bool forceRefresh = false, CancellationToken ct = default)
            => CheckReleasesAsync(releases, repoHints, null, forceRefresh, ct);

        public Task<Dictionary<string, HelmChartUpdateInfoDto>> CheckReleasesAsync(
            IEnumerable<HelmReleaseSummaryDto> releases,
            IReadOnlyDictionary<string, string>? repoHints,
            IReadOnlyDictionary<string, HelmRegistryAuthContext>? authContexts,
            bool forceRefresh = false,
            CancellationToken ct = default)
        {
            LastRepoHints = repoHints;
            LastAuthContexts = authContexts;
            var dict = new Dictionary<string, HelmChartUpdateInfoDto>();
            foreach (var r in releases)
            {
                string? hint = null;
                repoHints?.TryGetValue($"{r.Namespace}/{r.Name}", out hint);
                var dto = new HelmChartUpdateInfoDto(r.ChartName, r.ChartVersion, "2.0.0", r.AppVersion, "2.0.0", true, "major", hint, "Major update available");
                _cache[$"{r.ChartName}:{r.ChartVersion}:{hint ?? ""}"] = dto;
                dict[$"{r.Namespace}/{r.Name}"] = dto;
            }
            return Task.FromResult(dict);
        }

        public HelmChartUpdateInfoDto? GetCached(string chartName, string currentVersion, string? repoUrl = null, HelmRegistryAuthContext? auth = null)
            => _cache.TryGetValue($"{chartName}:{currentVersion}:{repoUrl ?? ""}", out var dto) ? dto : null;

        public IReadOnlyDictionary<string, HelmChartUpdateInfoDto> GetAllCached() => _cache;

        public Task<List<string>> GetChartVersionsAsync(string chartName, string? repoUrl = null, CancellationToken ct = default)
            => Task.FromResult(new List<string> { "2.0.0", "1.0.0" });

        public void Invalidate(string chartName, string? repoUrl = null)
            => Invalidated.Add((chartName, repoUrl));
    }

    [Fact]
    public async Task InstallAndListHelmReleases_PersistsRepoUrlAndReturnsPromptUpdateInfo()
    {
        var configService = new FakeAdapterConfigService();
        var factory = new FakeKubernetesClientFactory();
        var repoStore = new InMemoryHelmRepoStore();
        var helmClient = new FakeHelmClient
        {
            Releases = new List<HelmReleaseSummaryDto>
            {
                new("my-custom", "apps", 1, DateTimeOffset.UtcNow, "deployed", "custom-chart-1.0.0", "custom-chart", "1.0.0", "1.0.0")
            }
        };
        var updateService = new FakeHelmUpdateService();

        var service = new WorkloadService(
            configService,
            factory,
            NullLogger<WorkloadService>.Instance,
            helmClient: helmClient,
            helmUpdateService: updateService,
            helmRepoStore: repoStore);

        var installRes = await service.InstallOrUpgradeHelmReleaseAsync(
            "cluster-1",
            new InstallHelmReleaseRequestDto("my-custom", "apps", "custom-chart", "https://charts.myhomelab.local", "1.0.0"));
        Assert.True(installRes.Success);

        var releases = await service.ListHelmReleasesAsync("cluster-1");

        Assert.Single(releases);
        Assert.NotNull(releases[0].UpdateInfo);
        Assert.True(releases[0].UpdateInfo!.IsOutdated);
        Assert.Equal("https://charts.myhomelab.local", releases[0].UpdateInfo!.RepoUrl);
        Assert.NotNull(updateService.LastRepoHints);
        Assert.Equal("https://charts.myhomelab.local", updateService.LastRepoHints!["apps/my-custom"]);
    }

    [Fact]
    public async Task GetAggregatedWorkloadsAsync_AggregatesPodResourceUsageWithoutPrefixCollision()
    {
        var configService = new FakeAdapterConfigService
        {
            Clusters = new List<KubernetesClusterDto>
            {
                new("cluster-1", "Prod Cluster", "https://10.0.0.1:6443", "default", true, false, true, DateTimeOffset.UtcNow)
            }
        };

        var factory = new FakeKubernetesClientFactory();
        factory.Adapters["cluster-1"] = new FakeKubernetesAdapter
        {
            Namespaces = new List<string> { "apps" },
            Deployments = new List<K8sDeploymentSummaryDto>
            {
                new("api", "apps", 2, 2, 2, new List<string> { "api:1.0" }, DateTime.UtcNow),
                new("api-worker", "apps", 1, 1, 1, new List<string> { "api-worker:1.0" }, DateTime.UtcNow)
            },
            Pods = new List<K8sPodSummaryDto>
            {
                new("api-7d9c8-aaa", "apps", "Running", "node-1", "10.0.0.10", 0, true, DateTime.UtcNow, new List<string> { "api" },
                    CpuUsageMillis: 120, MemoryUsageBytes: 100_000_000, CpuRequestMillis: 100, CpuLimitMillis: 500, MemoryRequestBytes: 128_000_000, MemoryLimitBytes: 512_000_000),
                new("api-7d9c8-bbb", "apps", "Running", "node-2", "10.0.0.11", 0, true, DateTime.UtcNow, new List<string> { "api" },
                    CpuUsageMillis: 80, MemoryUsageBytes: 150_000_000, CpuRequestMillis: 100, CpuLimitMillis: 500, MemoryRequestBytes: 128_000_000, MemoryLimitBytes: 512_000_000),
                new("api-worker-5f4c3-ccc", "apps", "Running", "node-1", "10.0.0.12", 0, true, DateTime.UtcNow, new List<string> { "worker" },
                    CpuUsageMillis: 350, MemoryUsageBytes: 400_000_000, CpuRequestMillis: 200, CpuLimitMillis: 1000, MemoryRequestBytes: 256_000_000, MemoryLimitBytes: 1_024_000_000),
                // Terminated pod should be ignored
                new("api-7d9c8-old", "apps", "Succeeded", "node-1", "10.0.0.13", 0, false, DateTime.UtcNow, new List<string> { "api" },
                    CpuUsageMillis: 999, MemoryUsageBytes: 999_000_000)
            }
        };

        var service = new WorkloadService(configService, factory, NullLogger<WorkloadService>.Instance);
        var result = await service.GetAggregatedWorkloadsAsync();

        var api = result.Items.Single(w => w.Name == "api");
        Assert.Equal(200, api.CpuUsageMillis);
        Assert.Equal(250_000_000, api.MemoryUsageBytes);
        Assert.Equal(200, api.CpuRequestMillis);
        Assert.Equal(1000, api.CpuLimitMillis);
        Assert.Equal(256_000_000, api.MemoryRequestBytes);
        Assert.Equal(1_024_000_000, api.MemoryLimitBytes);
        Assert.Equal(2, api.ActivePodCount);

        var worker = result.Items.Single(w => w.Name == "api-worker");
        Assert.Equal(350, worker.CpuUsageMillis);
        Assert.Equal(400_000_000, worker.MemoryUsageBytes);
        Assert.Equal(1, worker.ActivePodCount);
    }

    [Fact]
    public async Task GetAggregatedWorkloadsAsync_LeavesUsageNullWhenMetricsServerUnavailable()
    {
        var configService = new FakeAdapterConfigService
        {
            Clusters = new List<KubernetesClusterDto>
            {
                new("cluster-1", "Prod Cluster", "https://10.0.0.1:6443", "default", true, false, true, DateTimeOffset.UtcNow)
            }
        };

        var factory = new FakeKubernetesClientFactory();
        factory.Adapters["cluster-1"] = new FakeKubernetesAdapter
        {
            Namespaces = new List<string> { "default" },
            Deployments = new List<K8sDeploymentSummaryDto>
            {
                new("web", "default", 1, 1, 1, new List<string> { "nginx:alpine" }, DateTime.UtcNow)
            },
            Pods = new List<K8sPodSummaryDto>
            {
                new("web-abc-123", "default", "Running", "node-1", "10.0.0.20", 0, true, DateTime.UtcNow, new List<string> { "nginx" },
                    CpuUsageMillis: null, MemoryUsageBytes: null, CpuRequestMillis: 100, CpuLimitMillis: 500, MemoryRequestBytes: 64_000_000, MemoryLimitBytes: 256_000_000)
            }
        };

        var service = new WorkloadService(configService, factory, NullLogger<WorkloadService>.Instance);
        var result = await service.GetAggregatedWorkloadsAsync();

        var web = result.Items.Single(w => w.Name == "web");
        Assert.Null(web.CpuUsageMillis);
        Assert.Null(web.MemoryUsageBytes);
        Assert.Equal(100, web.CpuRequestMillis);
        Assert.Equal(500, web.CpuLimitMillis);
        Assert.Equal(64_000_000, web.MemoryRequestBytes);
        Assert.Equal(256_000_000, web.MemoryLimitBytes);
        Assert.Equal(1, web.ActivePodCount);
    }

    [Fact]
    public async Task GetAggregatedWorkloadsAsync_LimitsAreNull_WhenAnyActivePodIsUnbounded()
    {
        var configService = new FakeAdapterConfigService
        {
            Clusters = new List<KubernetesClusterDto>
            {
                new("cluster-1", "Prod Cluster", "https://10.0.0.1:6443", "default", true, false, true, DateTimeOffset.UtcNow)
            }
        };

        var factory = new FakeKubernetesClientFactory();
        factory.Adapters["cluster-1"] = new FakeKubernetesAdapter
        {
            Namespaces = new List<string> { "monitoring", "apps" },
            Deployments = new List<K8sDeploymentSummaryDto>
            {
                new("prometheus-k8s", "monitoring", 2, 2, 2, new List<string> { "prom:v2" }, DateTime.UtcNow),
                new("api", "apps", 1, 1, 1, new List<string> { "api:1.0" }, DateTime.UtcNow)
            },
            Pods = new List<K8sPodSummaryDto>
            {
                // prometheus-k8s: one fully bounded pod + one unbounded pod (rollout or
                // mixed container limits) → aggregate limits must be null.
                new("prometheus-k8s-0", "monitoring", "Running", "node-1", "10.0.0.30", 0, true, DateTime.UtcNow, new List<string> { "prometheus" },
                    CpuUsageMillis: 238, MemoryUsageBytes: 1_280_000_000, CpuRequestMillis: 400, CpuLimitMillis: 500, MemoryRequestBytes: 400_000_000, MemoryLimitBytes: 512_000_000),
                new("prometheus-k8s-1", "monitoring", "Running", "node-2", "10.0.0.31", 0, true, DateTime.UtcNow, new List<string> { "prometheus" },
                    CpuUsageMillis: 120, MemoryUsageBytes: 900_000_000, CpuRequestMillis: 400, CpuLimitMillis: null, MemoryRequestBytes: 400_000_000, MemoryLimitBytes: null),
                // api: all pods bounded → sums unchanged.
                new("api-7d9c8-aaa", "apps", "Running", "node-1", "10.0.0.32", 0, true, DateTime.UtcNow, new List<string> { "api" },
                    CpuUsageMillis: 50, MemoryUsageBytes: 64_000_000, CpuRequestMillis: 100, CpuLimitMillis: 500, MemoryRequestBytes: 128_000_000, MemoryLimitBytes: 512_000_000)
            }
        };

        var service = new WorkloadService(configService, factory, NullLogger<WorkloadService>.Instance);
        var result = await service.GetAggregatedWorkloadsAsync();

        var prom = result.Items.Single(w => w.Name == "prometheus-k8s");
        Assert.Null(prom.CpuLimitMillis);
        Assert.Null(prom.MemoryLimitBytes);
        // Usage and requests remain additive.
        Assert.Equal(358, prom.CpuUsageMillis);
        Assert.Equal(2_180_000_000, prom.MemoryUsageBytes);
        Assert.Equal(800, prom.CpuRequestMillis);
        Assert.Equal(800_000_000, prom.MemoryRequestBytes);
        Assert.Equal(2, prom.ActivePodCount);

        var api = result.Items.Single(w => w.Name == "api");
        Assert.Equal(500, api.CpuLimitMillis);
        Assert.Equal(512_000_000, api.MemoryLimitBytes);
    }

    [Theory]
    [InlineData("250m", 250)]
    [InlineData("15000000n", 15)]
    [InlineData("42000u", 42)]
    [InlineData("1.5", 1500)]
    [InlineData("2", 2000)]
    [InlineData("", 0)]
    [InlineData(null, 0)]
    public void KubernetesAdapter_ParseCpuToMillis_HandlesStandardUnits(string? input, long expectedMillis)
    {
        Assert.Equal(expectedMillis, KubernetesAdapter.ParseCpuToMillis(input));
    }

    [Theory]
    [InlineData("1024Ki", 1024L * 1024L)]
    [InlineData("128Mi", 128L * 1024L * 1024L)]
    [InlineData("2Gi", 2L * 1024L * 1024L * 1024L)]
    [InlineData("500M", 500_000_000L)]
    [InlineData("", 0L)]
    [InlineData(null, 0L)]
    public void KubernetesAdapter_ParseQuantityToBytes_HandlesStandardUnits(string? input, long expectedBytes)
    {
        Assert.Equal(expectedBytes, KubernetesAdapter.ParseQuantityToBytes(input));
    }

    [Fact]
    public async Task GetAggregatedWorkloadsAsync_IncludeAll_DoesNotStealControllerMetricsForPodsOrJobs()
    {
        var configService = new FakeAdapterConfigService
        {
            Clusters = new List<KubernetesClusterDto>
            {
                new("cluster-1", "Prod Cluster", "https://10.0.0.1:6443", "default", true, false, true, DateTimeOffset.UtcNow)
            }
        };

        var factory = new FakeKubernetesClientFactory();
        factory.Adapters["cluster-1"] = new FakeKubernetesAdapter
        {
            Namespaces = new List<string> { "apps" },
            Workloads = new List<K8sWorkloadItemDto>
            {
                new("api", "apps", "Deployment", 2, 2, 2, new List<string> { "api:1.0" }, DateTime.UtcNow),
                new("backup", "apps", "CronJob", 0, 1, 0, new List<string> { "backup:1.0" }, DateTime.UtcNow, Schedule: "0 * * * *"),
                new("backup-28901234", "apps", "Job", 1, 0, 1, new List<string> { "backup:1.0" }, DateTime.UtcNow),
                new("api-7d9c8-aaa", "apps", "Pod", 1, 1, 1, new List<string> { "api:1.0" }, DateTime.UtcNow),
                new("api-7d9c8-bbb", "apps", "Pod", 1, 1, 1, new List<string> { "api:1.0" }, DateTime.UtcNow),
                new("backup-28901234-xyz", "apps", "Pod", 1, 1, 1, new List<string> { "backup:1.0" }, DateTime.UtcNow),
                new("debug-shell", "apps", "Pod", 1, 1, 1, new List<string> { "busybox" }, DateTime.UtcNow)
            },
            Pods = new List<K8sPodSummaryDto>
            {
                new("api-7d9c8-aaa", "apps", "Running", "node-1", "10.0.0.10", 0, true, DateTime.UtcNow, new List<string> { "api" },
                    CpuUsageMillis: 120, MemoryUsageBytes: 100_000_000, CpuRequestMillis: 100, CpuLimitMillis: 500, MemoryRequestBytes: 128_000_000, MemoryLimitBytes: 512_000_000),
                new("api-7d9c8-bbb", "apps", "Running", "node-2", "10.0.0.11", 0, true, DateTime.UtcNow, new List<string> { "api" },
                    CpuUsageMillis: 80, MemoryUsageBytes: 150_000_000, CpuRequestMillis: 100, CpuLimitMillis: 500, MemoryRequestBytes: 128_000_000, MemoryLimitBytes: 512_000_000),
                new("backup-28901234-xyz", "apps", "Running", "node-1", "10.0.0.12", 0, true, DateTime.UtcNow, new List<string> { "backup" },
                    CpuUsageMillis: 250, MemoryUsageBytes: 200_000_000, CpuRequestMillis: 100, CpuLimitMillis: 1000, MemoryRequestBytes: 128_000_000, MemoryLimitBytes: 512_000_000),
                new("debug-shell", "apps", "Running", "node-2", "10.0.0.13", 0, true, DateTime.UtcNow, new List<string> { "shell" },
                    CpuUsageMillis: 15, MemoryUsageBytes: 32_000_000)
            }
        };

        var service = new WorkloadService(configService, factory, NullLogger<WorkloadService>.Instance);
        var result = await service.GetAggregatedWorkloadsAsync(clusterId: null, namespaceName: null, includeAll: true);

        var apiDeployment = result.Items.Single(w => w.Kind == "Deployment" && w.Name == "api");
        Assert.Equal(200, apiDeployment.CpuUsageMillis);
        Assert.Equal(250_000_000, apiDeployment.MemoryUsageBytes);
        Assert.Equal(2, apiDeployment.ActivePodCount);

        var backupCronJob = result.Items.Single(w => w.Kind == "CronJob" && w.Name == "backup");
        Assert.Equal(250, backupCronJob.CpuUsageMillis);
        Assert.Equal(200_000_000, backupCronJob.MemoryUsageBytes);
        Assert.Equal(1, backupCronJob.ActivePodCount);

        var backupJob = result.Items.Single(w => w.Kind == "Job" && w.Name == "backup-28901234");
        Assert.Equal(250, backupJob.CpuUsageMillis);
        Assert.Equal(200_000_000, backupJob.MemoryUsageBytes);
        Assert.Equal(1, backupJob.ActivePodCount);

        var podA = result.Items.Single(w => w.Kind == "Pod" && w.Name == "api-7d9c8-aaa");
        Assert.Equal(120, podA.CpuUsageMillis);
        Assert.Equal(1, podA.ActivePodCount);

        var debugPod = result.Items.Single(w => w.Kind == "Pod" && w.Name == "debug-shell");
        Assert.Equal(15, debugPod.CpuUsageMillis);
        Assert.Equal(32_000_000, debugPod.MemoryUsageBytes);
        Assert.Equal(1, debugPod.ActivePodCount);
    }

    [Fact]
    public async Task GetAggregatedWorkloadsAsync_WithOwnerReferences_AttributesExactControllersWithoutCrossKindStealing()
    {
        var configService = new FakeAdapterConfigService
        {
            Clusters = new List<KubernetesClusterDto>
            {
                new("cluster-1", "Prod Cluster", "https://10.0.0.1:6443", "default", true, false, true, DateTimeOffset.UtcNow)
            }
        };

        var factory = new FakeKubernetesClientFactory();
        factory.Adapters["cluster-1"] = new FakeKubernetesAdapter
        {
            Namespaces = new List<string> { "apps" },
            Workloads = new List<K8sWorkloadItemDto>
            {
                new("app", "apps", "Deployment", 1, 1, 1, new List<string> { "app:1.0" }, DateTime.UtcNow),
                new("app", "apps", "StatefulSet", 1, 1, 1, new List<string> { "db:1.0" }, DateTime.UtcNow),
                new("api", "apps", "Deployment", 1, 1, 1, new List<string> { "api:1.0" }, DateTime.UtcNow),
                new("api-migrate", "apps", "Job", 1, 0, 1, new List<string> { "migrate:1.0" }, DateTime.UtcNow),
                new("nightly", "apps", "CronJob", 0, 1, 0, new List<string> { "nightly:1.0" }, DateTime.UtcNow, Schedule: "0 2 * * *"),
                new("nightly-28901234", "apps", "Job", 1, 0, 1, new List<string> { "nightly:1.0" }, DateTime.UtcNow),
                new("nightly-28901234-xyz", "apps", "Pod", 1, 1, 1, new List<string> { "nightly:1.0" }, DateTime.UtcNow)
            },
            Pods = new List<K8sPodSummaryDto>
            {
                new("app-7d9c8-111", "apps", "Running", "node-1", "10.0.0.10", 0, true, DateTime.UtcNow, new List<string> { "app" },
                    CpuUsageMillis: 110, MemoryUsageBytes: 100_000_000,
                    OwnerReferences: new List<K8sOwnerReferenceDto> { new("ReplicaSet", "app-7d9c8") }),
                new("app-0", "apps", "Running", "node-1", "10.0.0.11", 0, true, DateTime.UtcNow, new List<string> { "db" },
                    CpuUsageMillis: 450, MemoryUsageBytes: 800_000_000,
                    OwnerReferences: new List<K8sOwnerReferenceDto> { new("StatefulSet", "app") }),
                new("api-8f4c1-222", "apps", "Running", "node-1", "10.0.0.12", 0, true, DateTime.UtcNow, new List<string> { "api" },
                    CpuUsageMillis: 90, MemoryUsageBytes: 64_000_000,
                    OwnerReferences: new List<K8sOwnerReferenceDto> { new("ReplicaSet", "api-8f4c1") }),
                new("api-migrate-abc", "apps", "Running", "node-2", "10.0.0.13", 0, true, DateTime.UtcNow, new List<string> { "migrate" },
                    CpuUsageMillis: 300, MemoryUsageBytes: 256_000_000,
                    OwnerReferences: new List<K8sOwnerReferenceDto> { new("Job", "api-migrate") }),
                new("nightly-28901234-xyz", "apps", "Running", "node-2", "10.0.0.14", 0, true, DateTime.UtcNow, new List<string> { "nightly" },
                    CpuUsageMillis: 175, MemoryUsageBytes: 128_000_000,
                    OwnerReferences: new List<K8sOwnerReferenceDto> { new("Job", "nightly-28901234") })
            }
        };

        var service = new WorkloadService(configService, factory, NullLogger<WorkloadService>.Instance);
        var result = await service.GetAggregatedWorkloadsAsync(clusterId: null, namespaceName: null, includeAll: true);

        var appDep = result.Items.Single(w => w.Kind == "Deployment" && w.Name == "app");
        Assert.Equal(110, appDep.CpuUsageMillis);
        Assert.Equal(100_000_000, appDep.MemoryUsageBytes);
        Assert.Equal(1, appDep.ActivePodCount);

        var appSts = result.Items.Single(w => w.Kind == "StatefulSet" && w.Name == "app");
        Assert.Equal(450, appSts.CpuUsageMillis);
        Assert.Equal(800_000_000, appSts.MemoryUsageBytes);
        Assert.Equal(1, appSts.ActivePodCount);

        var apiDep = result.Items.Single(w => w.Kind == "Deployment" && w.Name == "api");
        Assert.Equal(90, apiDep.CpuUsageMillis);
        Assert.Equal(64_000_000, apiDep.MemoryUsageBytes);
        Assert.Equal(1, apiDep.ActivePodCount);

        var migrateJob = result.Items.Single(w => w.Kind == "Job" && w.Name == "api-migrate");
        Assert.Equal(300, migrateJob.CpuUsageMillis);
        Assert.Equal(256_000_000, migrateJob.MemoryUsageBytes);
        Assert.Equal(1, migrateJob.ActivePodCount);

        var nightlyCron = result.Items.Single(w => w.Kind == "CronJob" && w.Name == "nightly");
        Assert.Equal(175, nightlyCron.CpuUsageMillis);
        Assert.Equal(128_000_000, nightlyCron.MemoryUsageBytes);
        Assert.Equal(1, nightlyCron.ActivePodCount);

        var nightlyJob = result.Items.Single(w => w.Kind == "Job" && w.Name == "nightly-28901234");
        Assert.Equal(175, nightlyJob.CpuUsageMillis);
        Assert.Equal(1, nightlyJob.ActivePodCount);

        var nightlyPod = result.Items.Single(w => w.Kind == "Pod" && w.Name == "nightly-28901234-xyz");
        Assert.Equal(175, nightlyPod.CpuUsageMillis);
        Assert.Equal(1, nightlyPod.ActivePodCount);
    }

    [Fact]
    public async Task DescribeResourceAsync_SetsClusterIdOnReturnedDto()
    {
        var configService = new FakeAdapterConfigService
        {
            Clusters = new List<KubernetesClusterDto>
            {
                new("k8s-main", "Main Cluster", "https://k8s.local:6443", "default", true, false, true, DateTimeOffset.UtcNow)
            }
        };

        var factory = new FakeKubernetesClientFactory();
        factory.Adapters["k8s-main"] = new FakeDescribeAdapter();

        var service = new WorkloadService(configService, factory, NullLogger<WorkloadService>.Instance);
        var result = await service.DescribeResourceAsync("k8s-main", "Pod", "web-1", "default");

        Assert.NotNull(result);
        Assert.Equal("k8s-main", result!.ClusterId);
        Assert.Equal("web-1", result.Name);
    }

    private sealed class FakeDescribeAdapter : FakeKubernetesAdapter, IKubernetesAdapter
    {
        public Task<K8sResourceDescribeDto?> DescribeResourceAsync(string kind, string name, string? namespaceName = null, string? apiVersion = null, CancellationToken ct = default)
        {
            return Task.FromResult<K8sResourceDescribeDto?>(new K8sResourceDescribeDto(
                ClusterId: "",
                Kind: kind,
                ApiVersion: apiVersion ?? "v1",
                Name: name,
                Namespace: namespaceName,
                IsClusterScoped: string.IsNullOrWhiteSpace(namespaceName),
                Uid: "uid-1",
                CreationTimestamp: DateTime.UtcNow,
                StatusSummary: "Running",
                StatusSeverity: "Healthy",
                Labels: new Dictionary<string, string>(),
                Annotations: new Dictionary<string, string>(),
                OwnerReferences: new List<K8sOwnerReferenceDto>(),
                Conditions: new List<K8sResourceConditionDto>(),
                Sections: new List<K8sResourceSectionDto>(),
                ContainerStatuses: null,
                InitContainerStatuses: null,
                RelatedPods: null,
                Events: new List<K8sEventDto>(),
                LiveYaml: "kind: Pod"
            ));
        }
    }

    [Fact]
    public async Task SetHelmReleaseRepositoryAsync_ValidatesPersistsClearsAndRechecks()
    {
        var configService = new FakeAdapterConfigService();
        var factory = new FakeKubernetesClientFactory();
        var repoStore = new InMemoryHelmRepoStore();
        var helmClient = new FakeHelmClient
        {
            Releases = new List<HelmReleaseSummaryDto>
            {
                new("promtail", "monitoring", 1, DateTimeOffset.UtcNow, "deployed", "promtail-6.16.6", "promtail", "6.16.6", "2.9.3")
            }
        };
        var updateService = new FakeHelmUpdateService();

        var service = new WorkloadService(
            configService,
            factory,
            NullLogger<WorkloadService>.Instance,
            helmClient: helmClient,
            helmUpdateService: updateService,
            helmRepoStore: repoStore);

        var invalid = await service.SetHelmReleaseRepositoryAsync("cluster-1", "monitoring", "promtail", "not-a-url");
        Assert.False(invalid.Success);

        var saved = await service.SetHelmReleaseRepositoryAsync("cluster-1", "monitoring", "promtail", "https://grafana.github.io/helm-charts");
        Assert.True(saved.Success);
        Assert.Equal("https://grafana.github.io/helm-charts", saved.RepoUrl);
        Assert.NotNull(saved.UpdateInfo);
        Assert.Equal("https://grafana.github.io/helm-charts", await repoStore.GetReleaseRepoAsync("cluster-1", "monitoring", "promtail"));

        var cleared = await service.SetHelmReleaseRepositoryAsync("cluster-1", "monitoring", "promtail", null);
        Assert.True(cleared.Success);
        Assert.Null(cleared.RepoUrl);
        Assert.Null(await repoStore.GetReleaseRepoAsync("cluster-1", "monitoring", "promtail"));
    }

    [Fact]
    public async Task UninstallHelmReleaseAsync_RemovesPinnedRepositoryMapping()
    {
        var configService = new FakeAdapterConfigService();
        var factory = new FakeKubernetesClientFactory();
        var repoStore = new InMemoryHelmRepoStore();
        await repoStore.SaveReleaseRepoAsync("cluster-1", "monitoring", "promtail", "https://grafana.github.io/helm-charts");

        var helmClient = new FakeHelmClient();
        var service = new WorkloadService(
            configService,
            factory,
            NullLogger<WorkloadService>.Instance,
            helmClient: helmClient,
            helmRepoStore: repoStore);

        var result = await service.UninstallHelmReleaseAsync("cluster-1", "monitoring", "promtail");

        Assert.True(result.Success);
        Assert.Null(await repoStore.GetReleaseRepoAsync("cluster-1", "monitoring", "promtail"));
    }

    // --- Per-release registry authentication persistence ---

    private static K8sSecretDetailDto DockerConfigSecret(string ns, string name, string host, string user, string pass) =>
        new(name, ns, "kubernetes.io/dockerconfigjson",
            new Dictionary<string, string>
            {
                [".dockerconfigjson"] = System.Text.Json.JsonSerializer.Serialize(new
                {
                    auths = new Dictionary<string, object>
                    {
                        [host] = new { username = user, password = pass }
                    }
                })
            },
            null, null, null);

    private static (WorkloadService Service, InMemoryHelmRepoStore RepoStore, FakeHelmClient HelmClient, FakeKubernetesClientFactory Factory, FakeKubernetesAdapter Adapter, FakeHelmUpdateService UpdateService)
        CreateHelmAuthTestService(List<HelmReleaseSummaryDto>? releases = null, bool withSecret = true)
    {
        var configService = new FakeAdapterConfigService();
        var factory = new FakeKubernetesClientFactory();
        var adapter = new FakeKubernetesAdapter();
        if (withSecret)
        {
            adapter.Secrets[("apps", "ghcr-pull-secret")] =
                DockerConfigSecret("apps", "ghcr-pull-secret", "ghcr.io", "ckchessmaster", "ghp_token123");
        }
        factory.Adapters["cluster-1"] = adapter;

        var repoStore = new InMemoryHelmRepoStore();
        var helmClient = new FakeHelmClient { Releases = releases ?? new List<HelmReleaseSummaryDto>() };
        var updateService = new FakeHelmUpdateService();

        var service = new WorkloadService(
            configService,
            factory,
            NullLogger<WorkloadService>.Instance,
            helmClient: helmClient,
            helmUpdateService: updateService,
            helmRepoStore: repoStore);

        return (service, repoStore, helmClient, factory, adapter, updateService);
    }

    [Fact]
    public async Task InstallOrUpgradeHelmReleaseAsync_ExplicitSecret_ResolvesLiveAndPersistsBinding()
    {
        var (service, repoStore, helmClient, _, _, _) = CreateHelmAuthTestService();

        var res = await service.InstallOrUpgradeHelmReleaseAsync("cluster-1", new InstallHelmReleaseRequestDto(
            "resilience-reset", "apps", "resilience-reset", "oci://ghcr.io/ckchessmaster/charts/resilience-reset", "1.2.0",
            RegistrySecretName: "ghcr-pull-secret"));

        Assert.True(res.Success);

        // Binding persisted after success.
        var binding = await repoStore.GetReleaseAuthAsync("cluster-1", "apps", "resilience-reset");
        Assert.NotNull(binding);
        Assert.Equal("secret", binding!.AuthType);
        Assert.Equal("ghcr-pull-secret", binding.SecretName);
        Assert.Equal("apps", binding.SecretNamespace);

        // Secret credentials were resolved live and merged into the Helm request.
        Assert.NotNull(helmClient.LastRequest);
        Assert.Contains("ghp_token123", helmClient.LastRequest!.RegistryConfigJson ?? "");
    }

    [Fact]
    public async Task InstallOrUpgradeHelmReleaseAsync_MissingSecret_FailsWithClearError_AndPersistsNothing()
    {
        var (service, repoStore, _, _, _, _) = CreateHelmAuthTestService();

        var res = await service.InstallOrUpgradeHelmReleaseAsync("cluster-1", new InstallHelmReleaseRequestDto(
            "resilience-reset", "apps", "resilience-reset", "oci://ghcr.io/ckchessmaster/charts/resilience-reset", "1.2.0",
            RegistrySecretName: "no-such-secret"));

        Assert.False(res.Success);
        Assert.Contains("was not found", res.Message);
        Assert.Null(await repoStore.GetReleaseAuthAsync("cluster-1", "apps", "resilience-reset"));
    }

    [Fact]
    public async Task InstallOrUpgradeHelmReleaseAsync_FailedOperation_DoesNotPersistBinding()
    {
        var (service, repoStore, helmClient, _, _, _) = CreateHelmAuthTestService();
        helmClient.InstallResult = false;

        var res = await service.InstallOrUpgradeHelmReleaseAsync("cluster-1", new InstallHelmReleaseRequestDto(
            "resilience-reset", "apps", "resilience-reset", "oci://ghcr.io/ckchessmaster/charts/resilience-reset", "1.2.0",
            RegistryUsername: "user", RegistryPassword: "token-abc"));

        Assert.False(res.Success);
        Assert.Null(await repoStore.GetReleaseAuthAsync("cluster-1", "apps", "resilience-reset"));
    }

    [Fact]
    public async Task InstallOrUpgradeHelmReleaseAsync_ReusesSavedSecretBinding_WithoutExplicitAuth()
    {
        var (service, repoStore, helmClient, _, _, updateService) = CreateHelmAuthTestService();
        await repoStore.SaveReleaseAuthAsync("cluster-1", "apps", "rr", new HelmReleaseAuthBinding(
            AuthType: "secret", SecretName: "ghcr-pull-secret", SecretNamespace: "apps"));

        // Simulate a CLI/MCP version bump: no auth fields at all in the request.
        var res = await service.InstallOrUpgradeHelmReleaseAsync("cluster-1", new InstallHelmReleaseRequestDto(
            "rr", "apps", "rr-chart", "oci://ghcr.io/ckchessmaster/charts/rr", "1.0.0"));

        Assert.True(res.Success);

        // The saved binding was applied to the outgoing Helm request (secret resolved live).
        Assert.NotNull(helmClient.LastRequest);
        Assert.Contains("ghp_token123", helmClient.LastRequest!.RegistryConfigJson ?? "");

        // Binding still persisted (idempotent re-save) and update cache invalidated.
        Assert.NotNull(await repoStore.GetReleaseAuthAsync("cluster-1", "apps", "rr"));
        Assert.Contains(updateService.Invalidated, i => i.ChartName == "rr-chart");
    }

    [Fact]
    public async Task InstallOrUpgradeHelmReleaseAsync_SavedSecretBindingMissing_FailsWithClearError()
    {
        var (service, repoStore, _, _, _, _) = CreateHelmAuthTestService(withSecret: false);
        await repoStore.SaveReleaseAuthAsync("cluster-1", "apps", "rr", new HelmReleaseAuthBinding(
            AuthType: "secret", SecretName: "deleted-secret", SecretNamespace: "apps"));

        var res = await service.InstallOrUpgradeHelmReleaseAsync("cluster-1", new InstallHelmReleaseRequestDto(
            "rr", "apps", "rr-chart", "oci://ghcr.io/ckchessmaster/charts/rr", "1.0.0"));

        Assert.False(res.Success);
        Assert.Contains("deleted-secret", res.Message);
    }

    [Fact]
    public async Task InstallOrUpgradeHelmReleaseAsync_Credentials_PersistsEncryptedAndReusesSavedPasswordWhenBlank()
    {
        var (service, repoStore, helmClient, _, _, _) = CreateHelmAuthTestService();

        var res = await service.InstallOrUpgradeHelmReleaseAsync("cluster-1", new InstallHelmReleaseRequestDto(
            "rr", "apps", "rr-chart", "oci://ghcr.io/ckchessmaster/charts/rr", "1.0.0",
            RegistryUsername: "user", RegistryPassword: "token-abc"));
        Assert.True(res.Success);

        var binding = await repoStore.GetReleaseAuthAsync("cluster-1", "apps", "rr");
        Assert.NotNull(binding);
        Assert.Equal("credentials", binding!.AuthType);
        Assert.Equal("user", binding.Username);
        // The fake store simulates encrypt-at-rest: plaintext never stored as-is.
        Assert.Null(binding.Password);
        Assert.Equal("enc-test:token-abc", binding.EncryptedPassword);

        // Second upgrade with username only (blank password): saved token is reused.
        var res2 = await service.InstallOrUpgradeHelmReleaseAsync("cluster-1", new InstallHelmReleaseRequestDto(
            "rr", "apps", "rr-chart", "oci://ghcr.io/ckchessmaster/charts/rr", "1.1.0",
            RegistryUsername: "user"));
        Assert.True(res2.Success);
        Assert.Equal("token-abc", helmClient.LastRequest!.RegistryPassword);
    }

    [Fact]
    public async Task InstallOrUpgradeHelmReleaseAsync_ClearRegistryAuth_RemovesBindingAndIgnoresSaved()
    {
        var (service, repoStore, helmClient, _, _, _) = CreateHelmAuthTestService();
        await repoStore.SaveReleaseAuthAsync("cluster-1", "apps", "rr", new HelmReleaseAuthBinding(
            AuthType: "secret", SecretName: "ghcr-pull-secret", SecretNamespace: "apps"));

        var res = await service.InstallOrUpgradeHelmReleaseAsync("cluster-1", new InstallHelmReleaseRequestDto(
            "rr", "apps", "rr-chart", "oci://ghcr.io/ckchessmaster/charts/rr", "1.0.0",
            ClearRegistryAuth: true));

        Assert.True(res.Success);
        Assert.Null(await repoStore.GetReleaseAuthAsync("cluster-1", "apps", "rr"));

        // Saved auth must NOT have been applied to the outgoing request.
        Assert.Null(helmClient.LastRequest!.RegistryConfigJson);
        Assert.Null(helmClient.LastRequest.RegistryUsername);
        Assert.Null(helmClient.LastRequest.RegistryPassword);
    }

    [Fact]
    public async Task UninstallHelmReleaseAsync_RemovesAuthBindingAlongsideRepoMapping()
    {
        var (service, repoStore, _, _, _, _) = CreateHelmAuthTestService();
        await repoStore.SaveReleaseRepoAsync("cluster-1", "apps", "rr", "oci://ghcr.io/ckchessmaster/charts/rr");
        await repoStore.SaveReleaseAuthAsync("cluster-1", "apps", "rr", new HelmReleaseAuthBinding(
            AuthType: "secret", SecretName: "ghcr-pull-secret"));

        var result = await service.UninstallHelmReleaseAsync("cluster-1", "apps", "rr");

        Assert.True(result.Success);
        Assert.Null(await repoStore.GetReleaseRepoAsync("cluster-1", "apps", "rr"));
        Assert.Null(await repoStore.GetReleaseAuthAsync("cluster-1", "apps", "rr"));
    }

    [Fact]
    public async Task ListHelmReleasesAsync_ReturnsMaskedRegistryAuth()
    {
        var releases = new List<HelmReleaseSummaryDto>
        {
            new("rr", "apps", 1, DateTimeOffset.UtcNow, "deployed", "rr-chart-1.0.0", "rr-chart", "1.0.0", "1.0.0")
        };
        var (service, repoStore, _, _, _, _) = CreateHelmAuthTestService(releases);
        await repoStore.SaveReleaseAuthAsync("cluster-1", "apps", "rr", new HelmReleaseAuthBinding(
            AuthType: "credentials", Username: "ckchessmaster", Password: "ghp_token123"));

        var listed = await service.ListHelmReleasesAsync("cluster-1");

        Assert.Single(listed);
        var dto = listed[0].RegistryAuth;
        Assert.NotNull(dto);
        Assert.Equal("credentials", dto!.AuthType);
        Assert.Equal("ckchessmaster", dto.RegistryUsername);
        Assert.True(dto.HasRegistryCredentials);
        // Masked DTO never carries secret material.
        var json = System.Text.Json.JsonSerializer.Serialize(dto);
        Assert.DoesNotContain("ghp_token123", json);
        Assert.DoesNotContain("enc-test:", json);
    }

    [Fact]
    public async Task SetHelmReleaseAuthAsync_Secret_ValidatesPersistsAndRechecks()
    {
        var releases = new List<HelmReleaseSummaryDto>
        {
            new("rr", "apps", 1, DateTimeOffset.UtcNow, "deployed", "rr-chart-1.0.0", "rr-chart", "1.0.0", "1.0.0")
        };
        var (service, repoStore, _, _, _, updateService) = CreateHelmAuthTestService(releases);
        await repoStore.SaveReleaseRepoAsync("cluster-1", "apps", "rr", "oci://ghcr.io/ckchessmaster/charts/rr");

        var res = await service.SetHelmReleaseAuthAsync("cluster-1", "apps", "rr",
            new SetHelmReleaseAuthRequestDto("secret", RegistrySecretName: "ghcr-pull-secret"));

        Assert.True(res.Success);
        Assert.NotNull(res.RegistryAuth);
        Assert.Equal("secret", res.RegistryAuth!.AuthType);
        Assert.Equal("ghcr-pull-secret", res.RegistryAuth.RegistrySecretName);
        Assert.False(res.RegistryAuth.HasRegistryCredentials);

        var binding = await repoStore.GetReleaseAuthAsync("cluster-1", "apps", "rr");
        Assert.NotNull(binding);
        Assert.Equal("ghcr-pull-secret", binding!.SecretName);

        // Update cache invalidated and an immediate re-check ran through the update service.
        Assert.Contains(updateService.Invalidated, i => i.ChartName == "rr-chart");
        Assert.NotNull(res.UpdateInfo);
    }

    [Fact]
    public async Task SetHelmReleaseAuthAsync_MissingSecret_ReturnsFailure()
    {
        var (service, _, _, _, _, _) = CreateHelmAuthTestService();

        var res = await service.SetHelmReleaseAuthAsync("cluster-1", "apps", "rr",
            new SetHelmReleaseAuthRequestDto("secret", RegistrySecretName: "no-such-secret"));

        Assert.False(res.Success);
        Assert.Contains("was not found", res.Message);
    }

    [Fact]
    public async Task SetHelmReleaseAuthAsync_Credentials_EncryptsUsernameOnlyUpdateKeepsToken()
    {
        var releases = new List<HelmReleaseSummaryDto>
        {
            new("rr", "apps", 1, DateTimeOffset.UtcNow, "deployed", "rr-chart-1.0.0", "rr-chart", "1.0.0", "1.0.0")
        };
        var (service, repoStore, _, _, _, _) = CreateHelmAuthTestService(releases);

        var res = await service.SetHelmReleaseAuthAsync("cluster-1", "apps", "rr",
            new SetHelmReleaseAuthRequestDto("credentials", RegistryUsername: "user", RegistryPassword: "tok-1"));
        Assert.True(res.Success);
        Assert.True(res.RegistryAuth!.HasRegistryCredentials);
        Assert.Equal("user", res.RegistryAuth.RegistryUsername);

        var binding = await repoStore.GetReleaseAuthAsync("cluster-1", "apps", "rr");
        Assert.Equal("enc-test:tok-1", binding!.EncryptedPassword);

        // Username-only update (blank password) keeps the saved token.
        var res2 = await service.SetHelmReleaseAuthAsync("cluster-1", "apps", "rr",
            new SetHelmReleaseAuthRequestDto("credentials", RegistryUsername: "newuser"));
        Assert.True(res2.Success);
        Assert.Equal("newuser", res2.RegistryAuth!.RegistryUsername);
        Assert.True(res2.RegistryAuth.HasRegistryCredentials);
        Assert.Equal("enc-test:tok-1", (await repoStore.GetReleaseAuthAsync("cluster-1", "apps", "rr"))!.EncryptedPassword);

        // Blank password with nothing saved yet -> validation failure.
        var res3 = await service.SetHelmReleaseAuthAsync("cluster-1", "apps", "other-release",
            new SetHelmReleaseAuthRequestDto("credentials", RegistryUsername: "u"));
        Assert.False(res3.Success);
        Assert.Contains("token or password is required", res3.Message);
    }

    [Fact]
    public async Task SetHelmReleaseAuthAsync_None_ClearsBindingAndInvalidatesCache()
    {
        var releases = new List<HelmReleaseSummaryDto>
        {
            new("rr", "apps", 1, DateTimeOffset.UtcNow, "deployed", "rr-chart-1.0.0", "rr-chart", "1.0.0", "1.0.0")
        };
        var (service, repoStore, _, _, _, updateService) = CreateHelmAuthTestService(releases);
        await repoStore.SaveReleaseAuthAsync("cluster-1", "apps", "rr", new HelmReleaseAuthBinding(
            AuthType: "secret", SecretName: "ghcr-pull-secret", SecretNamespace: "apps"));
        updateService.Invalidated.Clear();

        var res = await service.SetHelmReleaseAuthAsync("cluster-1", "apps", "rr",
            new SetHelmReleaseAuthRequestDto("none"));

        Assert.True(res.Success);
        Assert.Null(res.RegistryAuth);
        Assert.Null(await repoStore.GetReleaseAuthAsync("cluster-1", "apps", "rr"));
        Assert.Contains(updateService.Invalidated, i => i.ChartName == "rr-chart");
    }

    [Fact]
    public async Task SetHelmReleaseAuthAsync_InvalidType_ReturnsValidationError()
    {
        var (service, _, _, _, _, _) = CreateHelmAuthTestService();

        var res = await service.SetHelmReleaseAuthAsync("cluster-1", "apps", "rr",
            new SetHelmReleaseAuthRequestDto("bogus"));

        Assert.False(res.Success);
        Assert.Contains("Unsupported registry authentication type", res.Message);
    }

    [Fact]
    public async Task SetHelmReleaseAuthAsync_CredentialsWhenSaveFails_ReturnsFailureNotSuccess()
    {
        // Regression: when the store refuses to persist (encryption/storage failure), the API must
        // NOT report Success=true with HasRegistryCredentials=true from an unsaved plaintext binding.
        var releases = new List<HelmReleaseSummaryDto>
        {
            new("rr", "apps", 1, DateTimeOffset.UtcNow, "deployed", "rr-chart-1.0.0", "rr-chart", "1.0.0", "1.0.0")
        };
        var (service, repoStore, _, _, _, _) = CreateHelmAuthTestService(releases);
        repoStore.FailAuthSaves = true;

        var res = await service.SetHelmReleaseAuthAsync("cluster-1", "apps", "rr",
            new SetHelmReleaseAuthRequestDto("credentials", RegistryUsername: "user", RegistryPassword: "tok"));

        Assert.False(res.Success);
        Assert.Contains("Failed to save registry credentials", res.Message);
        Assert.Null(res.RegistryAuth);
        Assert.Null(await repoStore.GetReleaseAuthAsync("cluster-1", "apps", "rr"));
    }

    [Fact]
    public async Task SetHelmReleaseAuthAsync_SecretWhenSaveFails_ReturnsFailure()
    {
        var (service, repoStore, _, _, _, _) = CreateHelmAuthTestService();
        repoStore.FailAuthSaves = true;

        var res = await service.SetHelmReleaseAuthAsync("cluster-1", "apps", "rr",
            new SetHelmReleaseAuthRequestDto("secret", RegistrySecretName: "ghcr-pull-secret"));

        Assert.False(res.Success);
        Assert.Contains("Failed to persist the Cluster Secret binding", res.Message);
        Assert.Null(await repoStore.GetReleaseAuthAsync("cluster-1", "apps", "rr"));
    }

    [Fact]
    public async Task SetHelmReleaseAuthAsync_NoneWhenRemoveFails_ReturnsFailureAndKeepsBinding()
    {
        // Regression: when the removal cannot be committed, the API must not report the auth as cleared.
        var (service, repoStore, _, _, _, _) = CreateHelmAuthTestService();
        await repoStore.SaveReleaseAuthAsync("cluster-1", "apps", "rr", new HelmReleaseAuthBinding(
            AuthType: "secret", SecretName: "ghcr-pull-secret", SecretNamespace: "apps"));
        repoStore.FailAuthRemoves = true;

        var res = await service.SetHelmReleaseAuthAsync("cluster-1", "apps", "rr",
            new SetHelmReleaseAuthRequestDto("none"));

        Assert.False(res.Success);
        Assert.Contains("Failed to clear registry authentication", res.Message);
        Assert.NotNull(await repoStore.GetReleaseAuthAsync("cluster-1", "apps", "rr"));
    }

    [Fact]
    public async Task InstallOrUpgradeHelmReleaseAsync_AuthSaveFailure_StillSucceedsInstall()
    {
        // The Helm operation already succeeded — a failed binding persistence is a degradation
        // (logged loudly), not an install failure. The binding must simply not be reported as saved.
        var (service, repoStore, _, _, _, _) = CreateHelmAuthTestService();
        repoStore.FailAuthSaves = true;

        var res = await service.InstallOrUpgradeHelmReleaseAsync("cluster-1", new InstallHelmReleaseRequestDto(
            "rr", "apps", "rr-chart", "oci://ghcr.io/ckchessmaster/charts/rr", "1.0.0",
            RegistryUsername: "user", RegistryPassword: "tok"));

        Assert.True(res.Success);
        Assert.Null(await repoStore.GetReleaseAuthAsync("cluster-1", "apps", "rr"));
    }
}
