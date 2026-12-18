using System.Text.RegularExpressions;
using ControlPlane.Api.Features.Adapters.Config;
using ControlPlane.Api.Features.Adapters.Kubernetes;
using ControlPlane.Api.Features.Adapters.Kubernetes.Helm;
using ControlPlane.Api.Features.Workloads.ImageUpdates;

namespace ControlPlane.Api.Features.Workloads;

public interface IWorkloadService
{
    Task<WorkloadAggregationResultDto> GetAggregatedWorkloadsAsync(string? clusterId = null, string? namespaceName = null, CancellationToken ct = default);
    Task<WorkloadAggregationResultDto> GetAggregatedWorkloadsAsync(string? clusterId, string? namespaceName, bool includeAll, CancellationToken ct = default);
    Task<List<K8sPodSummaryDto>> GetWorkloadPodsAsync(string clusterId, string namespaceName, string deploymentName, CancellationToken ct = default);
    Task<bool> RestartWorkloadAsync(string clusterId, string namespaceName, string name, CancellationToken ct = default);
    Task<bool> RestartWorkloadAsync(string clusterId, string namespaceName, string name, string kind, CancellationToken ct = default);
    Task<bool> UpdateWorkloadImageAsync(string clusterId, string namespaceName, string name, string newImage, string? kind = "Deployment", string? containerName = null, CancellationToken ct = default);
    Task<bool> RecreateWorkloadPodsAsync(string clusterId, string namespaceName, string name, string kind = "Deployment", CancellationToken ct = default);
    Task<bool> ScaleWorkloadAsync(string clusterId, string namespaceName, string deploymentName, int replicas, CancellationToken ct = default);
    Task<bool> TriggerCronJobAsync(string clusterId, string namespaceName, string cronJobName, CancellationToken ct = default);
    Task<K8sAppBundleDto?> GetAppBundleAsync(string clusterId, string namespaceName, string appName, CancellationToken ct = default);
    Task<string?> GetResourceYamlAsync(string clusterId, string namespaceName, string name, string? kind = null, CancellationToken ct = default);
    Task<K8sApplyResultDto> ApplyManifestYamlAsync(string clusterId, string yamlContent, bool dryRun = false, CancellationToken ct = default);
    Task<bool> DeleteAppBundleAsync(string clusterId, string namespaceName, string appName, K8sDeleteOptionsDto options, CancellationToken ct = default);
    Task<List<K8sServiceSummaryDto>> ListServicesAsync(string clusterId, string? namespaceName = null, CancellationToken ct = default);
    Task<K8sServiceDetailDto?> GetServiceAsync(string clusterId, string namespaceName, string serviceName, CancellationToken ct = default);
    Task<K8sResourceOperationResultDto> UpdateServiceAsync(string clusterId, string namespaceName, string serviceName, K8sUpdateServiceRequestDto request, CancellationToken ct = default);
    Task<List<K8sIngressSummaryDto>> ListIngressesAsync(string clusterId, string? namespaceName = null, CancellationToken ct = default);
    Task<K8sIngressDetailDto?> GetIngressAsync(string clusterId, string namespaceName, string ingressName, CancellationToken ct = default);
    Task<K8sResourceOperationResultDto> UpdateIngressAsync(string clusterId, string namespaceName, string ingressName, K8sUpdateIngressRequestDto request, CancellationToken ct = default);
    Task<List<K8sCertificateSummaryDto>> ListCertificatesAsync(string clusterId, string? namespaceName = null, CancellationToken ct = default);
    Task<K8sStorageOverviewDto> GetStorageOverviewAsync(string clusterId, string? namespaceName = null, CancellationToken ct = default);
    Task<K8sClusterVitalsDto> GetClusterVitalsAsync(string clusterId, CancellationToken ct = default);
    Task<bool> DeleteNamespaceAsync(string clusterId, string namespaceName, string confirmedName, CancellationToken ct = default);
    Task<bool> CreateNamespaceAsync(string clusterId, string namespaceName, Dictionary<string, string>? labels = null, Dictionary<string, string>? annotations = null, CancellationToken ct = default);

    // Secrets & ConfigMaps
    Task<List<K8sSecretSummaryDto>> ListSecretsAsync(string clusterId, string? namespaceName = null, CancellationToken ct = default);
    Task<K8sSecretDetailDto?> GetSecretAsync(string clusterId, string namespaceName, string secretName, bool maskValues = true, CancellationToken ct = default);
    Task<K8sResourceOperationResultDto> CreateSecretAsync(string clusterId, string namespaceName, K8sCreateSecretRequestDto request, CancellationToken ct = default);
    Task<K8sResourceOperationResultDto> UpdateSecretAsync(string clusterId, string namespaceName, string secretName, K8sCreateSecretRequestDto request, CancellationToken ct = default);
    Task<bool> DeleteSecretAsync(string clusterId, string namespaceName, string secretName, CancellationToken ct = default);
    Task<List<K8sConfigMapSummaryDto>> ListConfigMapsAsync(string clusterId, string? namespaceName = null, CancellationToken ct = default);
    Task<K8sConfigMapDetailDto?> GetConfigMapAsync(string clusterId, string namespaceName, string configMapName, CancellationToken ct = default);
    Task<K8sResourceOperationResultDto> CreateConfigMapAsync(string clusterId, string namespaceName, K8sCreateConfigMapRequestDto request, CancellationToken ct = default);
    Task<K8sResourceOperationResultDto> UpdateConfigMapAsync(string clusterId, string namespaceName, string configMapName, K8sCreateConfigMapRequestDto request, CancellationToken ct = default);
    Task<bool> DeleteConfigMapAsync(string clusterId, string namespaceName, string configMapName, CancellationToken ct = default);

    // Helm operations & Catalog
    Task<List<HelmReleaseSummaryDto>> ListHelmReleasesAsync(string clusterId, string? namespaceName = null, CancellationToken ct = default);
    Task<HelmReleaseDetailDto?> GetHelmReleaseAsync(string clusterId, string namespaceName, string releaseName, CancellationToken ct = default);
    Task<HelmReleaseDetailDto?> GetHelmReleaseAsync(string clusterId, string namespaceName, string releaseName, int? revision, CancellationToken ct = default)
        => GetHelmReleaseAsync(clusterId, namespaceName, releaseName, ct);
    Task<List<HelmReleaseRevisionDto>> GetHelmReleaseHistoryAsync(string clusterId, string namespaceName, string releaseName, CancellationToken ct = default);
    Task<HelmOperationResultDto> InstallOrUpgradeHelmReleaseAsync(string clusterId, InstallHelmReleaseRequestDto request, CancellationToken ct = default);
    Task<HelmOperationResultDto> RollbackHelmReleaseAsync(string clusterId, string namespaceName, string releaseName, int revision, CancellationToken ct = default);
    Task<HelmOperationResultDto> UninstallHelmReleaseAsync(string clusterId, string namespaceName, string releaseName, CancellationToken ct = default);
    Task<SetHelmReleaseRepositoryResultDto> SetHelmReleaseRepositoryAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        string? repoUrl,
        CancellationToken ct = default)
        => Task.FromResult(new SetHelmReleaseRepositoryResultDto(false, "Not supported"));
    Task<Dictionary<string, HelmChartUpdateInfoDto>> CheckHelmUpdatesAsync(string clusterId, bool force = false, IEnumerable<string>? releaseNames = null, CancellationToken ct = default)
        => Task.FromResult(new Dictionary<string, HelmChartUpdateInfoDto>());
    IReadOnlyList<HelmCatalogItemDto> GetHelmCatalog();

    // Pod Logs, Revisions & Rollbacks, Events, Describe
    Task<string> GetPodLogsAsync(string clusterId, string namespaceName, string podName, string? container = null, int? tailLines = 100, CancellationToken ct = default);
    async Task<K8sPodLogsResultDto> GetPodLogsDetailedAsync(string clusterId, string namespaceName, string podName, string? container = null, int? tailLines = 100, bool previous = false, CancellationToken ct = default)
    {
        var logs = await GetPodLogsAsync(clusterId, namespaceName, podName, container, tailLines, ct);
        return new K8sPodLogsResultDto(podName, container, logs, previous);
    }
    Task<K8sResourceDescribeDto?> DescribeResourceAsync(string clusterId, string kind, string name, string? namespaceName = null, string? apiVersion = null, CancellationToken ct = default)
        => Task.FromResult<K8sResourceDescribeDto?>(null);
    Task<List<K8sDeploymentRevisionDto>> GetDeploymentRevisionsAsync(string clusterId, string namespaceName, string deploymentName, CancellationToken ct = default);
    Task<bool> RollbackDeploymentAsync(string clusterId, string namespaceName, string deploymentName, int revision, CancellationToken ct = default);
    Task<List<K8sEventDto>> GetClusterEventsAsync(string? clusterId, string? namespaceName = null, string? type = null, CancellationToken ct = default);
}

public class WorkloadService : IWorkloadService
{
    private readonly IAdapterConfigService _configService;
    private readonly IKubernetesClientFactory _clientFactory;
    private readonly IHelmClient? _helmClient;
    private readonly IHelmCatalogService? _catalogService;
    private readonly IImageUpdateService? _imageUpdateService;
    private readonly IHelmUpdateService? _helmUpdateService;
    private readonly IHelmRepoStore? _helmRepoStore;
    private readonly ILogger<WorkloadService> _logger;

    public WorkloadService(
        IAdapterConfigService configService,
        IKubernetesClientFactory clientFactory,
        ILogger<WorkloadService> logger,
        IHelmClient? helmClient = null,
        IHelmCatalogService? catalogService = null,
        IImageUpdateService? imageUpdateService = null,
        IHelmUpdateService? helmUpdateService = null,
        IHelmRepoStore? helmRepoStore = null)
    {
        _configService = configService;
        _clientFactory = clientFactory;
        _logger = logger;
        _helmClient = helmClient;
        _catalogService = catalogService;
        _imageUpdateService = imageUpdateService;
        _helmUpdateService = helmUpdateService;
        _helmRepoStore = helmRepoStore;
    }

    public Task<WorkloadAggregationResultDto> GetAggregatedWorkloadsAsync(
        string? clusterId = null,
        string? namespaceName = null,
        CancellationToken ct = default)
        => GetAggregatedWorkloadsAsync(clusterId, namespaceName, false, ct);

    public async Task<WorkloadAggregationResultDto> GetAggregatedWorkloadsAsync(
        string? clusterId,
        string? namespaceName,
        bool includeAll,
        CancellationToken ct = default)
    {
        var clusters = await _configService.GetKubernetesClustersAsync(ct);
        if (!string.IsNullOrWhiteSpace(clusterId))
        {
            clusters = clusters.Where(c => c.Id.Equals(clusterId, StringComparison.OrdinalIgnoreCase)
                                        || c.Name.Equals(clusterId, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        var allItems = new List<WorkloadSummaryDto>();
        var allNamespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clusterNames = clusters.Select(c => c.Name).Distinct().ToList();

        foreach (var cluster in clusters)
        {
            try
            {
                var adapter = await _clientFactory.CreateAdapterAsync(cluster.Id, ct);

                // Collect namespaces
                try
                {
                    var nsList = await adapter.ListNamespacesAsync(ct);
                    foreach (var ns in nsList)
                    {
                        allNamespaces.Add(ns);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to list namespaces for cluster {ClusterId}", cluster.Id);
                }

                // Collect workloads and pods in a single pass per cluster (no N+1 calls)
                var workloads = await adapter.ListAllWorkloadsAsync(namespaceName, includeAll, ct);

                List<K8sPodSummaryDto> clusterPods = new();
                try
                {
                    clusterPods = await adapter.ListPodsAsync(namespaceName, ct: ct);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to fetch pods for resource aggregation on cluster {ClusterId}", cluster.Id);
                }

                // Match active (non-terminated) pods to pod-bearing workloads per namespace.
                // Pod items match independently by name, and CronJob/Job hierarchies attribute
                // up to both Job and parent CronJob without stealing from controllers.
                var podsByWorkloadKey = BuildWorkloadPodBuckets(workloads, clusterPods);

                foreach (var w in workloads)
                {
                    allNamespaces.Add(w.Namespace);

                    string status;
                    if (w.Kind == "CronJob")
                    {
                        status = w.Suspend == true ? "ScaledDown" : "Ready";
                    }
                    else if (w.Kind is "Service" or "Ingress" or "ConfigMap" or "Secret")
                    {
                        status = "Ready";
                    }
                    else if (w.Kind == "Job")
                    {
                        status = w.ReadyReplicas > 0 ? "Ready" : w.AvailableReplicas > 0 ? "Progressing" : "Ready";
                    }
                    else if (w.DesiredReplicas == 0)
                    {
                        status = "ScaledDown";
                    }
                    else if (w.ReadyReplicas >= w.DesiredReplicas)
                    {
                        status = "Ready";
                    }
                    else if (w.ReadyReplicas == 0)
                    {
                        status = "Degraded";
                    }
                    else
                    {
                        status = "Progressing";
                    }

                    ImageUpdateInfoDto? imageUpdate = null;
                    var primaryImage = w.Images.FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(primaryImage) && _imageUpdateService != null)
                    {
                        imageUpdate = _imageUpdateService.GetCached(primaryImage);
                    }

                    long? cpuUsageMillis = null;
                    long? memoryUsageBytes = null;
                    long? cpuRequestMillis = null;
                    long? cpuLimitMillis = null;
                    long? memoryRequestBytes = null;
                    long? memoryLimitBytes = null;
                    int? activePodCount = null;
                    // Aggregate limits are only meaningful when EVERY active pod defines them
                    // (e.g. during a rollout an old pod may have limits while a new one does not).
                    bool cpuLimitsComplete = true;
                    bool memLimitsComplete = true;

                    if (podsByWorkloadKey.TryGetValue(GetWorkloadKey(w.Namespace, w.Kind, w.Name), out var matchedPods) && matchedPods.Count > 0)
                    {
                        activePodCount = matchedPods.Count;
                        foreach (var pod in matchedPods)
                        {
                            if (pod.CpuUsageMillis.HasValue) cpuUsageMillis = (cpuUsageMillis ?? 0) + pod.CpuUsageMillis.Value;
                            if (pod.MemoryUsageBytes.HasValue) memoryUsageBytes = (memoryUsageBytes ?? 0) + pod.MemoryUsageBytes.Value;
                            if (pod.CpuRequestMillis.HasValue) cpuRequestMillis = (cpuRequestMillis ?? 0) + pod.CpuRequestMillis.Value;
                            if (pod.CpuLimitMillis.HasValue) cpuLimitMillis = (cpuLimitMillis ?? 0) + pod.CpuLimitMillis.Value;
                            else cpuLimitsComplete = false;
                            if (pod.MemoryRequestBytes.HasValue) memoryRequestBytes = (memoryRequestBytes ?? 0) + pod.MemoryRequestBytes.Value;
                            if (pod.MemoryLimitBytes.HasValue) memoryLimitBytes = (memoryLimitBytes ?? 0) + pod.MemoryLimitBytes.Value;
                            else memLimitsComplete = false;
                        }
                    }

                    allItems.Add(new WorkloadSummaryDto(
                        ClusterId: cluster.Id,
                        ClusterName: cluster.Name,
                        Namespace: w.Namespace,
                        Name: w.Name,
                        DesiredReplicas: w.DesiredReplicas,
                        ReadyReplicas: w.ReadyReplicas,
                        AvailableReplicas: w.AvailableReplicas,
                        Images: w.Images,
                        CreationTimestamp: w.CreationTimestamp,
                        Status: status,
                        Kind: w.Kind,
                        IsProtected: w.IsProtected,
                        Schedule: w.Schedule,
                        LastScheduleTime: w.LastScheduleTime,
                        ImageUpdate: imageUpdate,
                        CpuUsageMillis: cpuUsageMillis,
                        MemoryUsageBytes: memoryUsageBytes,
                        CpuRequestMillis: cpuRequestMillis,
                        CpuLimitMillis: cpuLimitsComplete ? cpuLimitMillis : null,
                        MemoryRequestBytes: memoryRequestBytes,
                        MemoryLimitBytes: memLimitsComplete ? memoryLimitBytes : null,
                        ActivePodCount: activePodCount
                    ));
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to fetch workloads for cluster {ClusterId} ({ClusterName})", cluster.Id, cluster.Name);
            }
        }

        // Fire-and-forget background pre-warm for uncached images
        if (_imageUpdateService != null)
        {
            var uncachedImages = allItems
                .SelectMany(w => w.Images)
                .Where(img => !string.IsNullOrWhiteSpace(img) && _imageUpdateService.GetCached(img) == null)
                .Distinct()
                .ToList();

            if (uncachedImages.Count > 0)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _imageUpdateService.CheckImagesAsync(uncachedImages, false, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Background image update check prewarm failed");
                    }
                });
            }
        }

        int healthy = allItems.Count(w => w.Status == "Ready" || w.Status == "ScaledDown");

        return new WorkloadAggregationResultDto(
            Items: allItems,
            Clusters: clusterNames,
            Namespaces: allNamespaces.OrderBy(n => n).ToList(),
            TotalDeployments: allItems.Count,
            HealthyDeployments: healthy
        );
    }

    private static readonly HashSet<string> ControllerPodBearingKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "Deployment", "StatefulSet", "DaemonSet", "CronJob", "Job"
    };

    private static string GetWorkloadKey(string ns, string kind, string name) => $"{ns}|{kind}|{name}";

    private static void AddPodToBucket(
        Dictionary<string, List<K8sPodSummaryDto>> buckets,
        HashSet<string> addedKeysForPod,
        K8sWorkloadItemDto workload,
        K8sPodSummaryDto pod)
    {
        var key = GetWorkloadKey(workload.Namespace, workload.Kind, workload.Name);
        if (!addedKeysForPod.Add(key)) return;

        if (!buckets.TryGetValue(key, out var list))
        {
            list = new List<K8sPodSummaryDto>();
            buckets[key] = list;
        }
        list.Add(pod);
    }

    private static Dictionary<string, List<K8sPodSummaryDto>> BuildWorkloadPodBuckets(
        List<K8sWorkloadItemDto> workloads,
        List<K8sPodSummaryDto> pods)
    {
        var buckets = new Dictionary<string, List<K8sPodSummaryDto>>(StringComparer.OrdinalIgnoreCase);
        if (workloads.Count == 0 || pods.Count == 0) return buckets;

        var podItemsByNs = workloads
            .Where(w => string.Equals(w.Kind, "Pod", StringComparison.OrdinalIgnoreCase))
            .GroupBy(w => w.Namespace, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.GroupBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
                      .ToDictionary(ng => ng.Key, ng => ng.First(), StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);

        var controllersByNs = workloads
            .Where(w => ControllerPodBearingKinds.Contains(w.Kind))
            .GroupBy(w => w.Namespace, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(w => w.Name.Length).ThenBy(w => w.Kind, StringComparer.OrdinalIgnoreCase).ToList(),
                StringComparer.OrdinalIgnoreCase);

        var cronJobsByNs = workloads
            .Where(w => string.Equals(w.Kind, "CronJob", StringComparison.OrdinalIgnoreCase))
            .GroupBy(w => w.Namespace, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(w => w.Name.Length).ToList(),
                StringComparer.OrdinalIgnoreCase);

        foreach (var pod in pods)
        {
            if (string.Equals(pod.Phase, "Succeeded", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pod.Phase, "Failed", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var addedKeysForPod = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Attribute to standalone/extended Pod workload item independently so it never steals from controllers.
            if (podItemsByNs.TryGetValue(pod.Namespace, out var nsPodItems) &&
                nsPodItems.TryGetValue(pod.Name, out var podItem))
            {
                AddPodToBucket(buckets, addedKeysForPod, podItem, pod);
            }

            if (!controllersByNs.TryGetValue(pod.Namespace, out var nsControllers)) continue;

            // 2. When OwnerReferences are present, attribute directly to the owning controller(s).
            if (pod.OwnerReferences is { Count: > 0 })
            {
                foreach (var owner in pod.OwnerReferences)
                {
                    if (string.Equals(owner.Kind, "StatefulSet", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(owner.Kind, "DaemonSet", StringComparison.OrdinalIgnoreCase))
                    {
                        var ownerWorkload = nsControllers.FirstOrDefault(w =>
                            w.Kind.Equals(owner.Kind, StringComparison.OrdinalIgnoreCase) &&
                            w.Name.Equals(owner.Name, StringComparison.OrdinalIgnoreCase));
                        if (ownerWorkload != null)
                        {
                            AddPodToBucket(buckets, addedKeysForPod, ownerWorkload, pod);
                        }
                    }
                    else if (string.Equals(owner.Kind, "ReplicaSet", StringComparison.OrdinalIgnoreCase))
                    {
                        var ownerDeployment = nsControllers.FirstOrDefault(w =>
                            w.Kind.Equals("Deployment", StringComparison.OrdinalIgnoreCase) &&
                            owner.Name.StartsWith($"{w.Name}-", StringComparison.OrdinalIgnoreCase));
                        if (ownerDeployment != null)
                        {
                            AddPodToBucket(buckets, addedKeysForPod, ownerDeployment, pod);
                        }
                    }
                    else if (string.Equals(owner.Kind, "Job", StringComparison.OrdinalIgnoreCase))
                    {
                        var ownerJob = nsControllers.FirstOrDefault(w =>
                            w.Kind.Equals("Job", StringComparison.OrdinalIgnoreCase) &&
                            w.Name.Equals(owner.Name, StringComparison.OrdinalIgnoreCase));
                        if (ownerJob != null)
                        {
                            AddPodToBucket(buckets, addedKeysForPod, ownerJob, pod);
                        }

                        if (cronJobsByNs.TryGetValue(pod.Namespace, out var nsCronJobsForOwner))
                        {
                            var parentCronJob = nsCronJobsForOwner.FirstOrDefault(cj =>
                                owner.Name.StartsWith($"{cj.Name}-", StringComparison.OrdinalIgnoreCase));
                            if (parentCronJob != null)
                            {
                                AddPodToBucket(buckets, addedKeysForPod, parentCronJob, pod);
                            }
                        }
                    }
                }

                continue;
            }

            // 3. Fallback longest-prefix-first matching across non-Pod controllers when OwnerReferences are absent.
            var matched = nsControllers.FirstOrDefault(w =>
                pod.Name.Equals(w.Name, StringComparison.OrdinalIgnoreCase) ||
                pod.Name.StartsWith($"{w.Name}-", StringComparison.OrdinalIgnoreCase));

            if (matched == null) continue;

            AddPodToBucket(buckets, addedKeysForPod, matched, pod);

            // If matched controller is a Job spawned by a CronJob, also attribute to the parent CronJob.
            if (string.Equals(matched.Kind, "Job", StringComparison.OrdinalIgnoreCase) &&
                cronJobsByNs.TryGetValue(pod.Namespace, out var nsCronJobs))
            {
                var parentCronJob = nsCronJobs.FirstOrDefault(cj =>
                    matched.Name.StartsWith($"{cj.Name}-", StringComparison.OrdinalIgnoreCase));
                if (parentCronJob != null)
                {
                    AddPodToBucket(buckets, addedKeysForPod, parentCronJob, pod);
                }
            }
        }

        return buckets;
    }

    public async Task<List<K8sPodSummaryDto>> GetWorkloadPodsAsync(
        string clusterId,
        string namespaceName,
        string deploymentName,
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            var pods = await adapter.ListPodsAsync(namespaceName, ct: ct);

            // Filter pods matching the workload prefix (name-...)
            var prefix = $"{deploymentName}-";
            return pods.Where(p => p.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                                   p.Name.Equals(deploymentName, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch pods for workload '{Namespace}/{Deployment}' in cluster {ClusterId}",
                namespaceName, deploymentName, clusterId);
            return new List<K8sPodSummaryDto>();
        }
    }

    public Task<bool> RestartWorkloadAsync(
        string clusterId,
        string namespaceName,
        string name,
        CancellationToken ct = default)
    {
        return RestartWorkloadAsync(clusterId, namespaceName, name, "Deployment", ct);
    }

    public async Task<bool> RestartWorkloadAsync(
        string clusterId,
        string namespaceName,
        string name,
        string kind,
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.RestartWorkloadAsync(kind, namespaceName, name, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to restart {Kind} '{Namespace}/{Name}' in cluster {ClusterId}",
                kind, namespaceName, name, clusterId);
            return false;
        }
    }

    public async Task<bool> UpdateWorkloadImageAsync(
        string clusterId,
        string namespaceName,
        string name,
        string newImage,
        string? kind = "Deployment",
        string? containerName = null,
        CancellationToken ct = default)
    {
        try
        {
            var targetKind = !string.IsNullOrWhiteSpace(kind) ? kind : "Deployment";
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.UpdateWorkloadImageAsync(targetKind, namespaceName, name, newImage, containerName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update image for {Kind} '{Namespace}/{Name}' to '{Image}' in cluster {ClusterId}",
                kind, namespaceName, name, newImage, clusterId);
            return false;
        }
    }

    public async Task<bool> RecreateWorkloadPodsAsync(
        string clusterId,
        string namespaceName,
        string name,
        string kind = "Deployment",
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.RecreateWorkloadPodsAsync(kind, namespaceName, name, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to recreate pods for {Kind} '{Namespace}/{Name}' in cluster {ClusterId}",
                kind, namespaceName, name, clusterId);
            return false;
        }
    }

    public async Task<bool> ScaleWorkloadAsync(
        string clusterId,
        string namespaceName,
        string deploymentName,
        int replicas,
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.ScaleDeploymentAsync(namespaceName, deploymentName, replicas, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to scale deployment '{Namespace}/{Deployment}' in cluster {ClusterId}",
                namespaceName, deploymentName, clusterId);
            return false;
        }
    }

    public async Task<bool> TriggerCronJobAsync(
        string clusterId,
        string namespaceName,
        string cronJobName,
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.TriggerCronJobAsync(namespaceName, cronJobName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to trigger CronJob '{Namespace}/{Name}' in cluster {ClusterId}",
                namespaceName, cronJobName, clusterId);
            return false;
        }
    }

    public async Task<K8sAppBundleDto?> GetAppBundleAsync(
        string clusterId,
        string namespaceName,
        string appName,
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.GetAppBundleAsync(namespaceName, appName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get app bundle for '{Namespace}/{Name}' in cluster {ClusterId}",
                namespaceName, appName, clusterId);
            return null;
        }
    }

    public async Task<string?> GetResourceYamlAsync(
        string clusterId,
        string namespaceName,
        string name,
        string? kind = null,
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.GetResourceYamlAsync(namespaceName, name, kind, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get resource YAML for {Kind}/{Name} in namespace '{Namespace}' in cluster {ClusterId}",
                kind, name, namespaceName, clusterId);
            return null;
        }
    }

    public async Task<K8sApplyResultDto> ApplyManifestYamlAsync(
        string clusterId,
        string yamlContent,
        bool dryRun = false,
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.ApplyManifestYamlAsync(yamlContent, dryRun, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to apply manifest YAML in cluster {ClusterId}", clusterId);
            return new K8sApplyResultDto(false, $"Error applying manifest: {ex.Message}", new List<string>());
        }
    }

    public async Task<bool> DeleteAppBundleAsync(
        string clusterId,
        string namespaceName,
        string appName,
        K8sDeleteOptionsDto options,
        CancellationToken ct = default)
    {
        // Guardrail: if protected namespace, require typed confirmation
        if (KubernetesAdapter.ProtectedNamespaces.Contains(namespaceName) &&
            !string.Equals(options.ConfirmedName?.Trim(), appName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Blocked deletion of protected workload '{Namespace}/{Name}': confirmation mismatch ('{Confirmed}')",
                namespaceName, appName, options.ConfirmedName);
            throw new InvalidOperationException($"Deleting protected system workload in '{namespaceName}' requires exact name confirmation.");
        }

        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.DeleteAppBundleAsync(namespaceName, appName, options, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to cascading delete app bundle '{Namespace}/{Name}' in cluster {ClusterId}",
                namespaceName, appName, clusterId);
            return false;
        }
    }

    public async Task<bool> DeleteNamespaceAsync(
        string clusterId,
        string namespaceName,
        string confirmedName,
        CancellationToken ct = default)
    {
        if (KubernetesAdapter.SystemCriticalNamespaces.Contains(namespaceName))
        {
            _logger.LogWarning("Blocked attempt to delete system-critical namespace '{Namespace}' in cluster {ClusterId}",
                namespaceName, clusterId);
            throw new InvalidOperationException($"Namespace '{namespaceName}' is system-critical and cannot be deleted.");
        }

        if (!string.Equals(confirmedName?.Trim(), namespaceName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Blocked namespace deletion of '{Namespace}': confirmation mismatch ('{Confirmed}')",
                namespaceName, confirmedName);
            throw new InvalidOperationException($"Deleting namespace '{namespaceName}' requires typing the exact namespace name to confirm.");
        }

        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.DeleteNamespaceAsync(namespaceName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete namespace '{Namespace}' in cluster {ClusterId}",
                namespaceName, clusterId);
            throw;
        }
    }

    private static readonly Regex NamespaceNameRegex = new(@"^[a-z0-9]([-a-z0-9]*[a-z0-9])?$", RegexOptions.Compiled);

    public async Task<bool> CreateNamespaceAsync(
        string clusterId,
        string namespaceName,
        Dictionary<string, string>? labels = null,
        Dictionary<string, string>? annotations = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(namespaceName) || namespaceName.Length > 63 || !NamespaceNameRegex.IsMatch(namespaceName))
        {
            _logger.LogWarning("Invalid namespace name provided: '{Namespace}'", namespaceName);
            throw new ArgumentException($"Invalid namespace name '{namespaceName}'. Must be 1-63 characters, contain only lowercase letters, numbers, and dashes, and start/end with an alphanumeric character.");
        }

        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            return await adapter.CreateNamespaceAsync(namespaceName, labels, annotations, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create namespace '{Namespace}' in cluster {ClusterId}",
                namespaceName, clusterId);
            throw;
        }
    }

    public async Task<List<K8sServiceSummaryDto>> ListServicesAsync(
        string clusterId,
        string? namespaceName = null,
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.ListServicesAsync(namespaceName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list Services in cluster {ClusterId}", clusterId);
            return new List<K8sServiceSummaryDto>();
        }
    }

    public async Task<K8sServiceDetailDto?> GetServiceAsync(
        string clusterId,
        string namespaceName,
        string serviceName,
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.GetServiceAsync(namespaceName, serviceName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get Service '{Namespace}/{Name}' in cluster {ClusterId}", namespaceName, serviceName, clusterId);
            return null;
        }
    }

    public async Task<K8sResourceOperationResultDto> UpdateServiceAsync(
        string clusterId,
        string namespaceName,
        string serviceName,
        K8sUpdateServiceRequestDto request,
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.UpdateServiceAsync(namespaceName, serviceName, request, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update Service '{Namespace}/{Name}' in cluster {ClusterId}", namespaceName, serviceName, clusterId);
            return new K8sResourceOperationResultDto(false, $"Failed to update Service: {ex.Message}", serviceName);
        }
    }

    public async Task<List<K8sIngressSummaryDto>> ListIngressesAsync(
        string clusterId,
        string? namespaceName = null,
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.ListIngressesAsync(namespaceName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list Ingresses in cluster {ClusterId}", clusterId);
            return new List<K8sIngressSummaryDto>();
        }
    }

    public async Task<K8sIngressDetailDto?> GetIngressAsync(
        string clusterId,
        string namespaceName,
        string ingressName,
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.GetIngressAsync(namespaceName, ingressName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get Ingress '{Namespace}/{Name}' in cluster {ClusterId}", namespaceName, ingressName, clusterId);
            return null;
        }
    }

    public async Task<K8sResourceOperationResultDto> UpdateIngressAsync(
        string clusterId,
        string namespaceName,
        string ingressName,
        K8sUpdateIngressRequestDto request,
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.UpdateIngressAsync(namespaceName, ingressName, request, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update Ingress '{Namespace}/{Name}' in cluster {ClusterId}", namespaceName, ingressName, clusterId);
            return new K8sResourceOperationResultDto(false, $"Failed to update Ingress: {ex.Message}", ingressName);
        }
    }

    public async Task<List<K8sCertificateSummaryDto>> ListCertificatesAsync(
        string clusterId,
        string? namespaceName = null,
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.ListCertificatesAsync(namespaceName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list certificates in cluster {ClusterId}", clusterId);
            return new List<K8sCertificateSummaryDto>();
        }
    }

    public async Task<K8sStorageOverviewDto> GetStorageOverviewAsync(
        string clusterId,
        string? namespaceName = null,
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.GetStorageOverviewAsync(namespaceName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get storage overview in cluster {ClusterId}", clusterId);
            return new K8sStorageOverviewDto(0, 0, 0, new List<K8sPvcSummaryDto>(), new List<K8sStorageClassDto>(), false);
        }
    }

    public async Task<K8sClusterVitalsDto> GetClusterVitalsAsync(
        string clusterId,
        CancellationToken ct = default)
    {
        try
        {
            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.GetClusterVitalsAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get cluster vitals in cluster {ClusterId}", clusterId);
            return new K8sClusterVitalsDto(false, 0, 0, 0, 0, new List<K8sNodeVitalDto>(), new List<K8sPodVitalDto>());
        }
    }

    private async Task<List<HelmReleaseSummaryDto>> ListRawHelmReleasesAsync(
        string clusterId,
        string? namespaceName,
        CancellationToken ct)
    {
        var rawCluster = await _configService.GetRawKubernetesClusterAsync(clusterId, ct);
        var kubeconfig = rawCluster?.EncryptedKubeConfig;
        var url = rawCluster?.ApiServerUrl;
        var token = rawCluster?.EncryptedToken;
        var skipTls = rawCluster?.SkipTlsVerify ?? true;

        if (_helmClient != null)
        {
            return await _helmClient.ListReleasesAsync(kubeconfig, url, token, skipTls, namespaceName, ct);
        }

        var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
        return await adapter.ListHelmReleasesAsync(namespaceName, ct);
    }

    private async Task<Dictionary<string, string>> ResolveHelmRepoHintsAsync(
        string clusterId,
        IEnumerable<HelmReleaseSummaryDto> releases,
        CancellationToken ct)
    {
        var hints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var releaseList = releases.ToList();
        if (releaseList.Count == 0) return hints;

        IReadOnlyDictionary<string, string>? storedMappings = null;
        if (_helmRepoStore != null)
        {
            try
            {
                storedMappings = await _helmRepoStore.GetAllMappingsAsync(ct);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to load saved Helm repo mappings");
            }
        }

        Dictionary<string, string>? localRepos = null;
        if (_helmClient != null)
        {
            try
            {
                var repoList = await _helmClient.ListRepositoriesAsync(ct);
                if (repoList.Count > 0)
                {
                    localRepos = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var repo in repoList)
                    {
                        if (!string.IsNullOrWhiteSpace(repo.Name) && !string.IsNullOrWhiteSpace(repo.Url))
                        {
                            localRepos.TryAdd(repo.Name.Trim(), repo.Url.Trim());
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to read local Helm repositories");
            }
        }

        foreach (var r in releaseList)
        {
            var hintKey = $"{r.Namespace}/{r.Name}";
            string? resolved = null;

            if (storedMappings != null)
            {
                var relKey = HelmRepoStore.BuildReleaseKey(clusterId, r.Namespace, r.Name);
                if (storedMappings.TryGetValue(relKey, out var relUrl) && !string.IsNullOrWhiteSpace(relUrl))
                {
                    resolved = relUrl;
                }
            }

            if (string.IsNullOrWhiteSpace(resolved) && localRepos != null)
            {
                if (!string.IsNullOrWhiteSpace(r.ChartName) && localRepos.TryGetValue(r.ChartName.Trim(), out var repoByChart))
                {
                    resolved = repoByChart;
                }
                else if (!string.IsNullOrWhiteSpace(r.Name) && localRepos.TryGetValue(r.Name.Trim(), out var repoByRel))
                {
                    resolved = repoByRel;
                }
            }

            if (string.IsNullOrWhiteSpace(resolved) && !string.IsNullOrWhiteSpace(r.ChartName))
            {
                var catalogItem = HelmCatalogService.CuratedCatalog.FirstOrDefault(c =>
                    c.ChartName.Equals(r.ChartName.Trim(), StringComparison.OrdinalIgnoreCase) ||
                    c.Id.Equals(r.ChartName.Trim(), StringComparison.OrdinalIgnoreCase));
                if (catalogItem != null)
                {
                    resolved = catalogItem.RepoUrl;
                }
            }

            if (!string.IsNullOrWhiteSpace(resolved))
            {
                hints[hintKey] = resolved;
            }
        }

        return hints;
    }

    private async Task<string?> ResolveSingleReleaseRepoUrlAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        string chartName,
        string? clientRepoUrl,
        CancellationToken ct)
    {
        if (_helmRepoStore != null)
        {
            try
            {
                var storedRepo = await _helmRepoStore.GetReleaseRepoAsync(clusterId, namespaceName, releaseName, ct);
                if (!string.IsNullOrWhiteSpace(storedRepo))
                {
                    return storedRepo;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to read saved Helm repo mapping for {Namespace}/{Release}", namespaceName, releaseName);
            }
        }

        if (_helmClient != null)
        {
            try
            {
                var repoList = await _helmClient.ListRepositoriesAsync(ct);
                var match = repoList.FirstOrDefault(r =>
                    !string.IsNullOrWhiteSpace(r.Url) &&
                    ((!string.IsNullOrWhiteSpace(chartName) && r.Name.Equals(chartName.Trim(), StringComparison.OrdinalIgnoreCase)) ||
                     (!string.IsNullOrWhiteSpace(releaseName) && r.Name.Equals(releaseName.Trim(), StringComparison.OrdinalIgnoreCase))));
                if (match != null)
                {
                    return match.Url.Trim();
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to read local Helm repositories");
            }
        }

        if (!string.IsNullOrWhiteSpace(clientRepoUrl))
        {
            return clientRepoUrl.Trim();
        }

        if (!string.IsNullOrWhiteSpace(chartName))
        {
            var catalogItem = HelmCatalogService.CuratedCatalog.FirstOrDefault(c =>
                c.ChartName.Equals(chartName.Trim(), StringComparison.OrdinalIgnoreCase) ||
                c.Id.Equals(chartName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (catalogItem != null)
            {
                return catalogItem.RepoUrl;
            }
        }

        return null;
    }

    public async Task<List<HelmReleaseSummaryDto>> ListHelmReleasesAsync(
        string clusterId,
        string? namespaceName = null,
        CancellationToken ct = default)
    {
        try
        {
            var releases = await ListRawHelmReleasesAsync(clusterId, namespaceName, ct);

            if (releases.Count == 0)
            {
                return releases;
            }

            var repoHints = await ResolveHelmRepoHintsAsync(clusterId, releases, ct);

            if (_helmUpdateService != null)
            {
                var uncachedReleases = new List<HelmReleaseSummaryDto>();

                foreach (var rel in releases)
                {
                    var repoHint = repoHints.GetValueOrDefault($"{rel.Namespace}/{rel.Name}");
                    var update = _helmUpdateService.GetCached(rel.ChartName, rel.ChartVersion, repoHint);
                    if (update == null)
                    {
                        uncachedReleases.Add(rel);
                    }
                }

                if (uncachedReleases.Count > 0)
                {
                    var checkTask = Task.Run(async () =>
                    {
                        try
                        {
                            await _helmUpdateService.CheckReleasesAsync(uncachedReleases, repoHints, false, CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Background Helm update check prewarm failed");
                        }
                    });

                    // Wait briefly so fast checks return immediately on first load
                    try
                    {
                        await Task.WhenAny(checkTask, Task.Delay(TimeSpan.FromSeconds(3), ct));
                    }
                    catch (OperationCanceledException)
                    {
                        // Caller canceled; return current state gracefully
                    }
                }

                var enriched = new List<HelmReleaseSummaryDto>(releases.Count);
                foreach (var rel in releases)
                {
                    var repoHint = repoHints.GetValueOrDefault($"{rel.Namespace}/{rel.Name}");
                    var update = _helmUpdateService.GetCached(rel.ChartName, rel.ChartVersion, repoHint);
                    enriched.Add(rel with { RepoUrl = repoHint, UpdateInfo = update });
                }

                return enriched;
            }

            return releases
                .Select(rel => rel with { RepoUrl = repoHints.GetValueOrDefault($"{rel.Namespace}/{rel.Name}") })
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list Helm releases in cluster {ClusterId}", clusterId);
            return new List<HelmReleaseSummaryDto>();
        }
    }

    public async Task<Dictionary<string, HelmChartUpdateInfoDto>> CheckHelmUpdatesAsync(
        string clusterId,
        bool force = false,
        IEnumerable<string>? releaseNames = null,
        CancellationToken ct = default)
    {
        if (_helmUpdateService == null)
        {
            return new Dictionary<string, HelmChartUpdateInfoDto>();
        }

        try
        {
            var releases = await ListRawHelmReleasesAsync(clusterId, null, ct);
            if (releaseNames != null)
            {
                var filterSet = new HashSet<string>(releaseNames.Where(n => !string.IsNullOrWhiteSpace(n)), StringComparer.OrdinalIgnoreCase);
                if (filterSet.Count > 0)
                {
                    releases = releases.Where(r => filterSet.Contains(r.Name)).ToList();
                }
            }

            var repoHints = await ResolveHelmRepoHintsAsync(clusterId, releases, ct);
            return await _helmUpdateService.CheckReleasesAsync(releases, repoHints, force, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to check Helm updates in cluster {ClusterId}", clusterId);
            return new Dictionary<string, HelmChartUpdateInfoDto>();
        }
    }

    public Task<HelmReleaseDetailDto?> GetHelmReleaseAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        CancellationToken ct = default)
        => GetHelmReleaseAsync(clusterId, namespaceName, releaseName, null, ct);

    public async Task<HelmReleaseDetailDto?> GetHelmReleaseAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        int? revision,
        CancellationToken ct = default)
    {
        try
        {
            var rawCluster = await _configService.GetRawKubernetesClusterAsync(clusterId, ct);
            var kubeconfig = rawCluster?.EncryptedKubeConfig;
            var url = rawCluster?.ApiServerUrl;
            var token = rawCluster?.EncryptedToken;
            var skipTls = rawCluster?.SkipTlsVerify ?? true;

            HelmReleaseDetailDto? detail;
            if (_helmClient != null)
            {
                detail = await _helmClient.GetReleaseDetailAsync(kubeconfig, url, token, skipTls, namespaceName, releaseName, revision, ct);
            }
            else
            {
                var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
                detail = await adapter.GetHelmReleaseAsync(namespaceName, releaseName, revision, ct);
            }

            if (detail != null)
            {
                var resolvedRepo = await ResolveSingleReleaseRepoUrlAsync(
                    clusterId,
                    namespaceName,
                    releaseName,
                    detail.ChartName,
                    detail.RepoUrl,
                    ct);

                HelmChartUpdateInfoDto? update = null;
                if (_helmUpdateService != null)
                {
                    update = _helmUpdateService.GetCached(detail.ChartName, detail.ChartVersion, resolvedRepo);
                    if (update == null)
                    {
                        update = await _helmUpdateService.CheckChartUpdateAsync(
                            detail.ChartName,
                            detail.ChartVersion,
                            detail.AppVersion,
                            resolvedRepo,
                            false,
                            ct);
                    }
                }

                detail = detail with
                {
                    RepoUrl = resolvedRepo,
                    UpdateInfo = update
                };
            }

            return detail;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get Helm release '{Namespace}/{Release}' (rev: {Revision}) in cluster {ClusterId}",
                namespaceName, releaseName, revision, clusterId);
            return null;
        }
    }

    public async Task<List<HelmReleaseRevisionDto>> GetHelmReleaseHistoryAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        CancellationToken ct = default)
    {
        try
        {
            var rawCluster = await _configService.GetRawKubernetesClusterAsync(clusterId, ct);
            var kubeconfig = rawCluster?.EncryptedKubeConfig;
            var url = rawCluster?.ApiServerUrl;
            var token = rawCluster?.EncryptedToken;
            var skipTls = rawCluster?.SkipTlsVerify ?? true;

            if (_helmClient != null)
            {
                return await _helmClient.GetReleaseHistoryAsync(kubeconfig, url, token, skipTls, namespaceName, releaseName, ct);
            }

            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.GetHelmReleaseHistoryAsync(namespaceName, releaseName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get Helm release history for '{Namespace}/{Release}' in cluster {ClusterId}",
                namespaceName, releaseName, clusterId);
            return new List<HelmReleaseRevisionDto>();
        }
    }

    public async Task<HelmOperationResultDto> InstallOrUpgradeHelmReleaseAsync(
        string clusterId,
        InstallHelmReleaseRequestDto request,
        CancellationToken ct = default)
    {
        try
        {
            var rawCluster = await _configService.GetRawKubernetesClusterAsync(clusterId, ct);
            var kubeconfig = rawCluster?.EncryptedKubeConfig;
            var url = rawCluster?.ApiServerUrl;
            var token = rawCluster?.EncryptedToken;
            var skipTls = rawCluster?.SkipTlsVerify ?? true;

            if (!string.IsNullOrWhiteSpace(request.RegistrySecretName))
            {
                try
                {
                    var k8sAdapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
                    var secret = await k8sAdapter.GetSecretAsync(request.Namespace, request.RegistrySecretName, maskValues: false, ct)
                              ?? await k8sAdapter.GetSecretAsync("default", request.RegistrySecretName, maskValues: false, ct);
                    if (secret != null && secret.Data != null)
                    {
                        string? dcfgJson = null;
                        if (secret.Data.TryGetValue(".dockerconfigjson", out var d1) && !string.IsNullOrWhiteSpace(d1))
                            dcfgJson = d1;
                        else if (secret.Data.TryGetValue("config.json", out var d2) && !string.IsNullOrWhiteSpace(d2))
                            dcfgJson = d2;
                        else if (secret.Data.TryGetValue(".dockercfg", out var d3) && !string.IsNullOrWhiteSpace(d3))
                            dcfgJson = d3;

                        string? u = null, p = null;
                        if (secret.Data.TryGetValue("username", out var u1)) u = u1;
                        if (secret.Data.TryGetValue("password", out var p1)) p = p1;
                        else if (secret.Data.TryGetValue("token", out var p2)) p = p2;
                        else if (secret.Data.TryGetValue("pat", out var p3)) p = p3;

                        request = request with
                        {
                            RegistryConfigJson = request.RegistryConfigJson ?? dcfgJson,
                            RegistryUsername = request.RegistryUsername ?? u,
                            RegistryPassword = request.RegistryPassword ?? p
                        };
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to resolve Kubernetes registry secret '{Secret}' in cluster {ClusterId}",
                        request.RegistrySecretName, clusterId);
                }
            }

            HelmOperationResultDto result;
            if (_helmClient != null)
            {
                result = await _helmClient.InstallOrUpgradeReleaseAsync(kubeconfig, url, token, skipTls, request, ct);
            }
            else
            {
                var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
                result = await adapter.InstallOrUpgradeHelmReleaseAsync(request, ct);
            }

            if (result.Success && _helmRepoStore != null)
            {
                var repoToPersist = !string.IsNullOrWhiteSpace(request.RepoUrl)
                    ? request.RepoUrl.Trim()
                    : request.ChartName.StartsWith("oci://", StringComparison.OrdinalIgnoreCase)
                        ? request.ChartName.Trim()
                        : null;

                if (!string.IsNullOrWhiteSpace(repoToPersist))
                {
                    await _helmRepoStore.SaveReleaseRepoAsync(
                        clusterId,
                        request.Namespace,
                        request.ReleaseName,
                        repoToPersist,
                        ct);
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to install/upgrade Helm release '{Release}' in cluster {ClusterId}",
                request.ReleaseName, clusterId);
            return new HelmOperationResultDto(false, $"Error installing release: {ex.Message}", request.ReleaseName);
        }
    }

    public async Task<HelmOperationResultDto> RollbackHelmReleaseAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        int revision,
        CancellationToken ct = default)
    {
        try
        {
            var rawCluster = await _configService.GetRawKubernetesClusterAsync(clusterId, ct);
            var kubeconfig = rawCluster?.EncryptedKubeConfig;
            var url = rawCluster?.ApiServerUrl;
            var token = rawCluster?.EncryptedToken;
            var skipTls = rawCluster?.SkipTlsVerify ?? true;

            if (_helmClient != null)
            {
                return await _helmClient.RollbackReleaseAsync(kubeconfig, url, token, skipTls, namespaceName, releaseName, revision, ct);
            }

            var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
            return await adapter.RollbackHelmReleaseAsync(namespaceName, releaseName, revision, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to rollback Helm release '{Release}' in cluster {ClusterId}",
                releaseName, clusterId);
            return new HelmOperationResultDto(false, $"Error rolling back release: {ex.Message}", releaseName, revision);
        }
    }

    public async Task<HelmOperationResultDto> UninstallHelmReleaseAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        CancellationToken ct = default)
    {
        try
        {
            var rawCluster = await _configService.GetRawKubernetesClusterAsync(clusterId, ct);
            var kubeconfig = rawCluster?.EncryptedKubeConfig;
            var url = rawCluster?.ApiServerUrl;
            var token = rawCluster?.EncryptedToken;
            var skipTls = rawCluster?.SkipTlsVerify ?? true;

            HelmOperationResultDto result;
            if (_helmClient != null)
            {
                result = await _helmClient.UninstallReleaseAsync(kubeconfig, url, token, skipTls, namespaceName, releaseName, ct);
            }
            else
            {
                var adapter = await _clientFactory.CreateAdapterAsync(clusterId, ct);
                result = await adapter.UninstallHelmReleaseAsync(namespaceName, releaseName, ct);
            }

            if (result.Success && _helmRepoStore != null)
            {
                await _helmRepoStore.RemoveReleaseRepoAsync(clusterId, namespaceName, releaseName, ct);
            }

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to uninstall Helm release '{Release}' in cluster {ClusterId}",
                releaseName, clusterId);
            return new HelmOperationResultDto(false, $"Error uninstalling release: {ex.Message}", releaseName);
        }
    }

    public async Task<SetHelmReleaseRepositoryResultDto> SetHelmReleaseRepositoryAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        string? repoUrl,
        CancellationToken ct = default)
    {
        var trimmed = string.IsNullOrWhiteSpace(repoUrl) ? null : repoUrl.Trim();
        if (trimmed != null)
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
                (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(uri.Scheme, "oci", StringComparison.OrdinalIgnoreCase)) ||
                string.IsNullOrWhiteSpace(uri.Host))
            {
                return new SetHelmReleaseRepositoryResultDto(
                    false,
                    "Invalid repository URL. Must be an absolute http://, https://, or oci:// URL.");
            }

            if (_helmRepoStore != null)
            {
                await _helmRepoStore.SaveReleaseRepoAsync(clusterId, namespaceName, releaseName, trimmed, ct);
            }
        }
        else if (_helmRepoStore != null)
        {
            await _helmRepoStore.RemoveReleaseRepoAsync(clusterId, namespaceName, releaseName, ct);
        }

        string? effectiveRepo = trimmed;
        HelmChartUpdateInfoDto? updateInfo = null;

        try
        {
            var releases = await ListRawHelmReleasesAsync(clusterId, namespaceName, ct);
            var release = releases.FirstOrDefault(r =>
                r.Name.Equals(releaseName, StringComparison.OrdinalIgnoreCase) &&
                r.Namespace.Equals(namespaceName, StringComparison.OrdinalIgnoreCase));

            if (release != null)
            {
                effectiveRepo ??= await ResolveSingleReleaseRepoUrlAsync(
                    clusterId,
                    namespaceName,
                    releaseName,
                    release.ChartName,
                    release.RepoUrl,
                    ct);

                if (_helmUpdateService != null)
                {
                    updateInfo = await _helmUpdateService.CheckChartUpdateAsync(
                        release.ChartName,
                        release.ChartVersion,
                        release.AppVersion,
                        effectiveRepo,
                        forceRefresh: true,
                        ct);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Saved repository URL for '{Namespace}/{Release}', but failed to re-check updates",
                namespaceName, releaseName);
        }

        var message = trimmed != null
            ? $"Repository URL updated to {trimmed}."
            : "Repository URL cleared.";

        return new SetHelmReleaseRepositoryResultDto(true, message, effectiveRepo, updateInfo);
    }

    public IReadOnlyList<HelmCatalogItemDto> GetHelmCatalog()
    {
        return _catalogService?.GetCatalog() ?? new HelmCatalogService().GetCatalog();
    }

    // --- Secrets & ConfigMaps ---

    public async Task<List<K8sSecretSummaryDto>> ListSecretsAsync(string clusterId, string? namespaceName = null, CancellationToken ct = default)
    {
        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            return await adapter.ListSecretsAsync(namespaceName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list secrets in cluster {ClusterId}", clusterId);
            return new List<K8sSecretSummaryDto>();
        }
    }

    public async Task<K8sSecretDetailDto?> GetSecretAsync(string clusterId, string namespaceName, string secretName, bool maskValues = true, CancellationToken ct = default)
    {
        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            return await adapter.GetSecretAsync(namespaceName, secretName, maskValues, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get secret {Namespace}/{Name} in cluster {ClusterId}", namespaceName, secretName, clusterId);
            return null;
        }
    }

    public async Task<K8sResourceOperationResultDto> CreateSecretAsync(string clusterId, string namespaceName, K8sCreateSecretRequestDto request, CancellationToken ct = default)
    {
        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            return await adapter.CreateSecretAsync(namespaceName, request, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create secret {Namespace}/{Name} in cluster {ClusterId}", namespaceName, request.Name, clusterId);
            return new K8sResourceOperationResultDto(false, ex.Message, request.Name);
        }
    }

    public async Task<K8sResourceOperationResultDto> UpdateSecretAsync(string clusterId, string namespaceName, string secretName, K8sCreateSecretRequestDto request, CancellationToken ct = default)
    {
        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            return await adapter.UpdateSecretAsync(namespaceName, secretName, request, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update secret {Namespace}/{Name} in cluster {ClusterId}", namespaceName, secretName, clusterId);
            return new K8sResourceOperationResultDto(false, ex.Message, secretName);
        }
    }

    public async Task<bool> DeleteSecretAsync(string clusterId, string namespaceName, string secretName, CancellationToken ct = default)
    {
        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            return await adapter.DeleteSecretAsync(namespaceName, secretName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete secret {Namespace}/{Name} in cluster {ClusterId}", namespaceName, secretName, clusterId);
            throw;
        }
    }

    public async Task<List<K8sConfigMapSummaryDto>> ListConfigMapsAsync(string clusterId, string? namespaceName = null, CancellationToken ct = default)
    {
        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            return await adapter.ListConfigMapsAsync(namespaceName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list config maps in cluster {ClusterId}", clusterId);
            return new List<K8sConfigMapSummaryDto>();
        }
    }

    public async Task<K8sConfigMapDetailDto?> GetConfigMapAsync(string clusterId, string namespaceName, string configMapName, CancellationToken ct = default)
    {
        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            return await adapter.GetConfigMapAsync(namespaceName, configMapName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get config map {Namespace}/{Name} in cluster {ClusterId}", namespaceName, configMapName, clusterId);
            return null;
        }
    }

    public async Task<K8sResourceOperationResultDto> CreateConfigMapAsync(string clusterId, string namespaceName, K8sCreateConfigMapRequestDto request, CancellationToken ct = default)
    {
        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            return await adapter.CreateConfigMapAsync(namespaceName, request, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create config map {Namespace}/{Name} in cluster {ClusterId}", namespaceName, request.Name, clusterId);
            return new K8sResourceOperationResultDto(false, ex.Message, request.Name);
        }
    }

    public async Task<K8sResourceOperationResultDto> UpdateConfigMapAsync(string clusterId, string namespaceName, string configMapName, K8sCreateConfigMapRequestDto request, CancellationToken ct = default)
    {
        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            return await adapter.UpdateConfigMapAsync(namespaceName, configMapName, request, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update config map {Namespace}/{Name} in cluster {ClusterId}", namespaceName, configMapName, clusterId);
            return new K8sResourceOperationResultDto(false, ex.Message, configMapName);
        }
    }

    public async Task<bool> DeleteConfigMapAsync(string clusterId, string namespaceName, string configMapName, CancellationToken ct = default)
    {
        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            return await adapter.DeleteConfigMapAsync(namespaceName, configMapName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete config map {Namespace}/{Name} in cluster {ClusterId}", namespaceName, configMapName, clusterId);
            throw;
        }
    }

    public async Task<string> GetPodLogsAsync(string clusterId, string namespaceName, string podName, string? container = null, int? tailLines = 100, CancellationToken ct = default)
    {
        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            return await adapter.GetPodLogsAsync(namespaceName, podName, container, tailLines, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get logs for pod {Namespace}/{Pod} in cluster {ClusterId}", namespaceName, podName, clusterId);
            return $"[ControlPlane] Error retrieving pod logs: {ex.Message}";
        }
    }

    public async Task<K8sPodLogsResultDto> GetPodLogsDetailedAsync(string clusterId, string namespaceName, string podName, string? container = null, int? tailLines = 100, bool previous = false, CancellationToken ct = default)
    {
        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            return await adapter.GetPodLogsDetailedAsync(namespaceName, podName, container, tailLines, previous, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get detailed logs for pod {Namespace}/{Pod} in cluster {ClusterId}", namespaceName, podName, clusterId);
            return new K8sPodLogsResultDto(podName, container, string.Empty, previous, true, "LogError", ex.Message);
        }
    }

    public async Task<K8sResourceDescribeDto?> DescribeResourceAsync(string clusterId, string kind, string name, string? namespaceName = null, string? apiVersion = null, CancellationToken ct = default)
    {
        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            var dto = await adapter.DescribeResourceAsync(kind, name, namespaceName, apiVersion, ct);
            if (dto == null) return null;
            return dto with { ClusterId = effectiveClusterId ?? dto.ClusterId };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to describe resource {Kind} {Namespace}/{Name} in cluster {ClusterId}", kind, namespaceName, name, clusterId);
            return null;
        }
    }

    public async Task<List<K8sDeploymentRevisionDto>> GetDeploymentRevisionsAsync(string clusterId, string namespaceName, string deploymentName, CancellationToken ct = default)
    {
        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            return await adapter.GetDeploymentRevisionsAsync(namespaceName, deploymentName, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get deployment revisions for {Namespace}/{Deployment} in cluster {ClusterId}", namespaceName, deploymentName, clusterId);
            return new List<K8sDeploymentRevisionDto> { new(1, DateTime.UtcNow, new List<string>(), 1, 1, true) };
        }
    }

    public async Task<bool> RollbackDeploymentAsync(string clusterId, string namespaceName, string deploymentName, int revision, CancellationToken ct = default)
    {
        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            return await adapter.RollbackDeploymentAsync(namespaceName, deploymentName, revision, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to rollback deployment {Namespace}/{Deployment} to revision {Revision} in cluster {ClusterId}", namespaceName, deploymentName, revision, clusterId);
            return false;
        }
    }

    public async Task<List<K8sEventDto>> GetClusterEventsAsync(string? clusterId, string? namespaceName = null, string? type = null, CancellationToken ct = default)
    {
        try
        {
            var effectiveClusterId = string.IsNullOrWhiteSpace(clusterId) ? null : clusterId.Trim();
            var adapter = await _clientFactory.CreateAdapterAsync(effectiveClusterId, ct);
            return await adapter.ListEventsAsync(namespaceName, type, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get cluster events for cluster {ClusterId}", clusterId);
            return new List<K8sEventDto>();
        }
    }
}
