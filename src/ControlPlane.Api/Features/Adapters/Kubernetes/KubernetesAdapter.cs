using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ControlPlane.Api.Features.Adapters.Config;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.Extensions.Logging;

namespace ControlPlane.Api.Features.Adapters.Kubernetes;

public class KubernetesAdapter : IKubernetesAdapter
{
    public static readonly HashSet<string> ProtectedNamespaces = new(StringComparer.OrdinalIgnoreCase)
    {
        "kube-system",
        "ingress-nginx",
        "cilium",
        "cert-manager",
        "longhorn-system",
        "controlplane",
        "monitoring"
    };

    public static readonly HashSet<string> SystemCriticalNamespaces = new(ProtectedNamespaces, StringComparer.OrdinalIgnoreCase)
    {
        "default",
        "kube-public",
        "kube-node-lease"
    };

    private readonly IKubernetes _client;
    private readonly ILogger<KubernetesAdapter> _logger;
    private static readonly HttpClient K8sReleaseHttpClient = new() { Timeout = TimeSpan.FromSeconds(3) };
    private static (string Version, DateTimeOffset CheckedAt)? _cachedK8sLatestStable;

    private static async Task<string?> GetLatestK8sStableVersionAsync(CancellationToken ct)
    {
        if (_cachedK8sLatestStable.HasValue && DateTimeOffset.UtcNow - _cachedK8sLatestStable.Value.CheckedAt < TimeSpan.FromHours(6))
        {
            return _cachedK8sLatestStable.Value.Version;
        }

        try
        {
            var res = await K8sReleaseHttpClient.GetStringAsync("https://dl.k8s.io/release/stable.txt", ct);
            if (!string.IsNullOrWhiteSpace(res))
            {
                var clean = res.Trim();
                _cachedK8sLatestStable = (clean, DateTimeOffset.UtcNow);
                return clean;
            }
        }
        catch
        {
            // Fallback gracefully
        }
        return _cachedK8sLatestStable?.Version;
    }

    public KubernetesAdapter(IKubernetes client, ILogger<KubernetesAdapter> logger)
    {
        _client = client;
        _logger = logger;
    }

    public static readonly string[] DefaultCriticalWorkloadPatterns =
    {
        "ingress-nginx",
        "temporal",
        "redis",
        "controlplane-api",
        "controlplane-postgres",
        "cnpg",
        "postgres",
        "coredns"
    };

    private static readonly HashSet<string> CriticalNamespaces = new(StringComparer.OrdinalIgnoreCase)
    {
        "temporal",
        "ingress-nginx"
    };

    public async Task<bool> CordonNodeAsync(string nodeName, CancellationToken ct = default)
    {
        _logger.LogInformation("Cordoning Kubernetes node '{Node}' (setting unschedulable = true)...", nodeName);
        try
        {
            var patch = new V1Patch("{\"spec\": {\"unschedulable\": true}}", V1Patch.PatchType.MergePatch);
            await _client.CoreV1.PatchNodeAsync(patch, nodeName, cancellationToken: ct);
            _logger.LogInformation("Node '{Node}' cordoned successfully.", nodeName);
            return true;
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogWarning("Cannot cordon node '{Node}': node not found (404).", nodeName);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to cordon node '{Node}' due to Kubernetes API error.", nodeName);
            throw;
        }
    }

    public async Task<bool> UncordonNodeAsync(string nodeName, CancellationToken ct = default)
    {
        _logger.LogInformation("Uncordoning Kubernetes node '{Node}' (setting unschedulable = false)...", nodeName);
        try
        {
            var patch = new V1Patch("{\"spec\": {\"unschedulable\": false}}", V1Patch.PatchType.MergePatch);
            await _client.CoreV1.PatchNodeAsync(patch, nodeName, cancellationToken: ct);
            _logger.LogInformation("Node '{Node}' uncordoned successfully.", nodeName);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to uncordon node '{Node}'", nodeName);
            return false;
        }
    }

    public async Task<K8sDrainResult> DrainNodeAsync(
        string nodeName,
        TimeSpan timeout,
        bool ignoreDaemonSets = true,
        bool deleteEmptyDirData = true,
        CancellationToken ct = default,
        Func<string, Task>? onProgress = null)
    {
        _logger.LogInformation("Initiating drain on Kubernetes node '{Node}' (timeout: {Timeout}s)...", nodeName, timeout.TotalSeconds);

        try
        {
            // 1. Cordon first
            var cordoned = await CordonNodeAsync(nodeName, ct);
            if (!cordoned)
            {
                return new K8sDrainResult(nodeName, false, 0, 0, "Failed to cordon node before eviction.");
            }

            // 2. Query pods scheduled on the node
            var podsResponse = await _client.CoreV1.ListPodForAllNamespacesAsync(
                fieldSelector: $"spec.nodeName={nodeName}",
                cancellationToken: ct);

            var allPods = podsResponse.Items ?? new List<V1Pod>();
            var evictablePods = allPods.Where(pod => IsEvictable(pod, ignoreDaemonSets, includeControlPlaneApi: true)).ToList();

            var evictedCriticalWorkloads = evictablePods
                .Select(pod => ClassifyCriticalWorkload(pod))
                .Where(w => w != null)
                .Select(w => w!)
                .GroupBy(w => (w.Namespace.ToLowerInvariant(), w.Kind.ToLowerInvariant(), w.Name.ToLowerInvariant()))
                .Select(g => g.First())
                .ToList();

            _logger.LogInformation("Node '{Node}' has {TotalPods} total pods, {EvictableCount} evictable ({CriticalCount} critical workload(s)).",
                nodeName, allPods.Count, evictablePods.Count, evictedCriticalWorkloads.Count);

            if (evictablePods.Count == 0)
            {
                if (onProgress != null)
                {
                    await onProgress($"[K8S] No evictable workloads found on node '{nodeName}'.");
                }
                return new K8sDrainResult(nodeName, true, 0, 0, null, evictedCriticalWorkloads);
            }

            var regularPods = evictablePods.Where(p => !IsControlPlaneApiPod(p)).ToList();
            var controlPlanePods = evictablePods.Where(IsControlPlaneApiPod).ToList();

            var evictedCount = 0;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);

            // 3. Phase 1: Evict regular (non-ControlPlane API) pods concurrently and wait for termination
            if (regularPods.Count > 0)
            {
                var regularPodNames = string.Join(", ", regularPods.Select(p => $"{p.Metadata?.NamespaceProperty}/{p.Metadata?.Name}"));
                if (onProgress != null)
                {
                    await onProgress($"[K8S] Evicting {regularPods.Count} workload(s): {regularPodNames}");
                }

                var regularEvictionTasks = regularPods.Select(async pod =>
                {
                    var podName = pod.Metadata?.Name ?? "unknown";
                    var podNamespace = pod.Metadata?.NamespaceProperty ?? "default";
                    return await EvictPodWithRetryAsync(podName, podNamespace, cts.Token, ct, onProgress);
                });

                var regularResults = await Task.WhenAll(regularEvictionTasks);
                evictedCount += regularResults.Count(r => r);

                var remainingRegularPods = await WaitForPodsTerminationAsync(
                    nodeName,
                    ignoreDaemonSets,
                    includeControlPlaneApi: false,
                    cts.Token,
                    ct);

                if (remainingRegularPods.Count > 0)
                {
                    var remainingSummary = string.Join(", ", remainingRegularPods.Select(p => $"{p.Metadata?.NamespaceProperty}/{p.Metadata?.Name}"));
                    var timeoutMsg = $"Drain timed out waiting for {remainingRegularPods.Count} pod(s) to terminate after {timeout.TotalSeconds}s (Pods: {remainingSummary})";
                    _logger.LogWarning("{TimeoutMsg}", timeoutMsg);

                    return new K8sDrainResult(
                        nodeName,
                        false,
                        evictedCount,
                        remainingRegularPods.Count + controlPlanePods.Count,
                        timeoutMsg,
                        evictedCriticalWorkloads
                    );
                }
            }

            // 4. Phase 2: Evict ControlPlane API pods LAST (non-self first, then self pod last)
            if (controlPlanePods.Count > 0)
            {
                var selfPodName = Environment.GetEnvironmentVariable("POD_NAME")
                                  ?? Environment.GetEnvironmentVariable("HOSTNAME");

                var orderedControlPlanePods = controlPlanePods
                    .OrderBy(p => !string.IsNullOrWhiteSpace(selfPodName) &&
                                  string.Equals(p.Metadata?.Name, selfPodName, StringComparison.OrdinalIgnoreCase)
                        ? 1
                        : 0)
                    .ToList();

                foreach (var pod in orderedControlPlanePods)
                {
                    var podName = pod.Metadata?.Name ?? "unknown";
                    var podNamespace = pod.Metadata?.NamespaceProperty ?? "default";
                    var handoffMsg = $"[K8S] Evicting ControlPlane API pod '{podNamespace}/{podName}' last for clean handoff to surviving replica...";
                    _logger.LogInformation("Evicting ControlPlane API pod '{Namespace}/{Pod}' last for clean handoff to surviving replica...", podNamespace, podName);
                    if (onProgress != null)
                    {
                        await onProgress(handoffMsg);
                    }

                    var evicted = await EvictPodWithRetryAsync(podName, podNamespace, cts.Token, ct, onProgress);
                    if (evicted)
                    {
                        evictedCount++;
                    }
                }

                var remainingPods = await WaitForPodsTerminationAsync(
                    nodeName,
                    ignoreDaemonSets,
                    includeControlPlaneApi: true,
                    cts.Token,
                    ct);

                if (remainingPods.Count > 0)
                {
                    var remainingSummary = string.Join(", ", remainingPods.Select(p => $"{p.Metadata?.NamespaceProperty}/{p.Metadata?.Name}"));
                    var timeoutMsg = $"Drain timed out waiting for {remainingPods.Count} pod(s) to terminate after {timeout.TotalSeconds}s (Pods: {remainingSummary})";
                    _logger.LogWarning("{TimeoutMsg}", timeoutMsg);

                    return new K8sDrainResult(
                        nodeName,
                        false,
                        evictedCount,
                        remainingPods.Count,
                        timeoutMsg,
                        evictedCriticalWorkloads
                    );
                }
            }

            _logger.LogInformation("All evictable pods cleanly terminated on node '{Node}'.", nodeName);
            return new K8sDrainResult(nodeName, true, evictedCount, 0, null, evictedCriticalWorkloads);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            throw;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpOperationException ex) when ((int)ex.Response.StatusCode >= 500)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to drain node '{Node}'", nodeName);
            return new K8sDrainResult(
                nodeName,
                false,
                0,
                0,
                $"Failed to drain node '{nodeName}': {ex.Message}"
            );
        }
    }

    private async Task<List<V1Pod>> WaitForPodsTerminationAsync(
        string nodeName,
        bool ignoreDaemonSets,
        bool includeControlPlaneApi,
        CancellationToken drainTimeoutToken,
        CancellationToken outerCt)
    {
        var remainingPods = new List<V1Pod>();
        while (!drainTimeoutToken.IsCancellationRequested)
        {
            try
            {
                var remainingPodsResp = await _client.CoreV1.ListPodForAllNamespacesAsync(
                    fieldSelector: $"spec.nodeName={nodeName}",
                    cancellationToken: drainTimeoutToken);

                remainingPods = (remainingPodsResp.Items ?? new List<V1Pod>())
                    .Where(p => IsEvictable(p, ignoreDaemonSets, includeControlPlaneApi))
                    .ToList();

                if (remainingPods.Count == 0)
                {
                    return remainingPods;
                }

                _logger.LogDebug("Waiting for {Remaining} pods to terminate on node '{Node}'...", remainingPods.Count, nodeName);
                await Task.Delay(2000, drainTimeoutToken);
            }
            catch (OperationCanceledException) when (drainTimeoutToken.IsCancellationRequested && !outerCt.IsCancellationRequested)
            {
                break;
            }
        }

        return remainingPods;
    }

    public async Task<K8sNodeLookupResult> LookupNodeStatusAsync(string nodeName, CancellationToken ct = default)
    {
        try
        {
            var node = await _client.CoreV1.ReadNodeAsync(nodeName, cancellationToken: ct);
            if (node == null)
            {
                return new K8sNodeLookupResult(false, null);
            }

            var isReady = node.Status?.Conditions?.Any(c => c.Type == "Ready" && c.Status == "True") ?? false;
            var unschedulable = node.Spec?.Unschedulable ?? false;

            var internalIp = node.Status?.Addresses?
                .FirstOrDefault(a => a.Type == "InternalIP")?.Address;

            var podCount = 0;
            try
            {
                var podsResp = await _client.CoreV1.ListPodForAllNamespacesAsync(
                    fieldSelector: $"spec.nodeName={nodeName}",
                    cancellationToken: ct);
                podCount = podsResp.Items?.Count ?? 0;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not list pods for node '{Node}' status query", nodeName);
            }

            return new K8sNodeLookupResult(true, new K8sNodeStatus(nodeName, isReady, unschedulable, internalIp, podCount));
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return new K8sNodeLookupResult(false, null);
        }
    }

    public async Task<K8sNodeStatus?> GetNodeStatusAsync(string nodeName, CancellationToken ct = default)
    {
        try
        {
            var lookup = await LookupNodeStatusAsync(nodeName, ct);
            return lookup.Status;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get node status for '{Node}'", nodeName);
            return null;
        }
    }

    public async Task<List<K8sNodeTopologyInfo>> InspectClusterTopologyAsync(CancellationToken ct = default)
    {
        var nodesResp = await _client.CoreV1.ListNodeAsync(cancellationToken: ct);
        var podsResp = await _client.CoreV1.ListPodForAllNamespacesAsync(cancellationToken: ct);

        var podsByNode = (podsResp.Items ?? new List<V1Pod>())
            .Where(p => !string.IsNullOrWhiteSpace(p.Spec?.NodeName))
            .GroupBy(p => p.Spec!.NodeName!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var result = new List<K8sNodeTopologyInfo>();

        foreach (var node in nodesResp.Items ?? new List<V1Node>())
        {
            var nodeName = node.Metadata?.Name;
            if (string.IsNullOrWhiteSpace(nodeName))
            {
                continue;
            }

            var labels = node.Metadata?.Labels;
            var hasControlPlaneLabel = labels != null &&
                (labels.ContainsKey("node-role.kubernetes.io/control-plane") ||
                 labels.ContainsKey("node-role.kubernetes.io/master") ||
                 labels.ContainsKey("node-role.kubernetes.io/etcd"));

            podsByNode.TryGetValue(nodeName, out var nodePods);
            nodePods ??= new List<V1Pod>();

            var hasControlPlaneStaticPod = nodePods.Any(p =>
            {
                var pName = p.Metadata?.Name ?? string.Empty;
                var isStaticOrKubeSystem = (p.Metadata?.Annotations?.ContainsKey("kubernetes.io/config.mirror") == true) ||
                                           string.Equals(p.Metadata?.NamespaceProperty, "kube-system", StringComparison.OrdinalIgnoreCase);
                return isStaticOrKubeSystem &&
                       (pName.StartsWith("etcd-", StringComparison.OrdinalIgnoreCase) ||
                        pName.StartsWith("kube-apiserver-", StringComparison.OrdinalIgnoreCase));
            });

            var isControlPlane = hasControlPlaneLabel || hasControlPlaneStaticPod;

            var isReady = node.Status?.Conditions?.Any(c =>
                string.Equals(c.Type, "Ready", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.Status, "True", StringComparison.OrdinalIgnoreCase)) ?? false;

            var unschedulable = node.Spec?.Unschedulable ?? false;

            var criticalWorkloads = nodePods
                .Where(p => IsEvictable(p, ignoreDaemonSets: true, includeControlPlaneApi: true))
                .Select(p => ClassifyCriticalWorkload(p))
                .Where(w => w != null)
                .Select(w => w!)
                .GroupBy(w => (w.Namespace.ToLowerInvariant(), w.Kind.ToLowerInvariant(), w.Name.ToLowerInvariant()))
                .Select(g => g.First())
                .ToList();

            result.Add(new K8sNodeTopologyInfo(
                NodeName: nodeName,
                IsControlPlane: isControlPlane,
                IsReady: isReady,
                Unschedulable: unschedulable,
                CriticalWorkloads: criticalWorkloads
            ));
        }

        return result;
    }

    public async Task<K8sWorkloadsReadyCheckResult> CheckCriticalWorkloadsReadyAsync(
        IReadOnlyList<K8sCriticalWorkloadRef> workloads,
        string excludedNodeName,
        CancellationToken ct = default)
    {
        var ready = new List<string>();
        var pending = new List<string>();

        if (workloads == null || workloads.Count == 0)
        {
            return new K8sWorkloadsReadyCheckResult(true, ready, pending);
        }

        var distinctWorkloads = workloads
            .GroupBy(w => (w.Namespace.ToLowerInvariant(), w.Kind.ToLowerInvariant(), w.Name.ToLowerInvariant()))
            .Select(g => g.First())
            .ToList();

        var podsResp = await _client.CoreV1.ListPodForAllNamespacesAsync(cancellationToken: ct);
        var allPods = podsResp.Items ?? new List<V1Pod>();

        foreach (var workload in distinctWorkloads)
        {
            var label = $"{workload.Namespace}/{workload.Kind}/{workload.Name}";
            var nsPods = allPods
                .Where(p => string.Equals(p.Metadata?.NamespaceProperty ?? "default", workload.Namespace, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (string.Equals(workload.Kind, "Deployment", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var dep = await _client.AppsV1.ReadNamespacedDeploymentAsync(workload.Name, workload.Namespace, cancellationToken: ct);
                    var desired = dep.Spec?.Replicas ?? 1;
                    if (desired == 0)
                    {
                        ready.Add(label);
                        continue;
                    }

                    var readyReplicas = dep.Status?.ReadyReplicas ?? 0;
                    var hasReadyPodOffNode = nsPods.Any(p =>
                        IsReadyPodOffNode(p, excludedNodeName) &&
                        MatchesController(p, "Deployment", workload.Name, dep.Spec?.Selector?.MatchLabels));

                    if (readyReplicas >= 1 && hasReadyPodOffNode)
                    {
                        ready.Add(label);
                    }
                    else
                    {
                        pending.Add(label);
                    }
                }
                catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
                {
                    ready.Add(label);
                }
            }
            else if (string.Equals(workload.Kind, "StatefulSet", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var sts = await _client.AppsV1.ReadNamespacedStatefulSetAsync(workload.Name, workload.Namespace, cancellationToken: ct);
                    var desired = sts.Spec?.Replicas ?? 1;
                    if (desired == 0)
                    {
                        ready.Add(label);
                        continue;
                    }

                    var readyReplicas = sts.Status?.ReadyReplicas ?? 0;
                    var hasReadyPodOffNode = nsPods.Any(p =>
                        IsReadyPodOffNode(p, excludedNodeName) &&
                        MatchesController(p, "StatefulSet", workload.Name, sts.Spec?.Selector?.MatchLabels));

                    if (readyReplicas >= 1 && hasReadyPodOffNode)
                    {
                        ready.Add(label);
                    }
                    else
                    {
                        pending.Add(label);
                    }
                }
                catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
                {
                    ready.Add(label);
                }
            }
            else
            {
                var hasReadyPodOffNode = nsPods.Any(p =>
                    IsReadyPodOffNode(p, excludedNodeName) &&
                    MatchesStandaloneWorkload(p, workload));

                if (hasReadyPodOffNode)
                {
                    ready.Add(label);
                }
                else
                {
                    pending.Add(label);
                }
            }
        }

        return new K8sWorkloadsReadyCheckResult(pending.Count == 0, ready, pending);
    }

    private static bool IsReadyPodOffNode(V1Pod pod, string excludedNodeName)
    {
        if (pod.Metadata?.DeletionTimestamp != null)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(pod.Spec?.NodeName) ||
            string.Equals(pod.Spec.NodeName, excludedNodeName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(pod.Status?.Phase, "Running", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return pod.Status?.Conditions?.Any(c =>
            string.Equals(c.Type, "Ready", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.Status, "True", StringComparison.OrdinalIgnoreCase)) ?? false;
    }

    private static bool MatchesController(V1Pod pod, string kind, string controllerName, IDictionary<string, string>? selectorLabels)
    {
        var podName = pod.Metadata?.Name ?? string.Empty;
        var (resolvedKind, resolvedName) = ResolveOwnerController(pod, podName);
        if (string.Equals(resolvedKind, kind, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(resolvedName, controllerName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (selectorLabels != null && selectorLabels.Count > 0 && pod.Metadata?.Labels != null)
        {
            if (selectorLabels.All(kv =>
                pod.Metadata.Labels.TryGetValue(kv.Key, out var val) &&
                string.Equals(val, kv.Value, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return podName.StartsWith(controllerName + "-", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesStandaloneWorkload(V1Pod pod, K8sCriticalWorkloadRef workload)
    {
        var podName = pod.Metadata?.Name ?? string.Empty;
        if (string.Equals(podName, workload.Name, StringComparison.OrdinalIgnoreCase) ||
            podName.StartsWith(workload.Name + "-", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (pod.Metadata?.OwnerReferences?.Any(o =>
                string.Equals(o.Name, workload.Name, StringComparison.OrdinalIgnoreCase)) == true)
        {
            return true;
        }

        if (pod.Metadata?.Labels != null)
        {
            if ((pod.Metadata.Labels.TryGetValue("app.kubernetes.io/name", out var k8sName) &&
                 string.Equals(k8sName, workload.Name, StringComparison.OrdinalIgnoreCase)) ||
                (pod.Metadata.Labels.TryGetValue("app", out var app) &&
                 string.Equals(app, workload.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        var lastDash = workload.Name.LastIndexOf('-');
        if (lastDash > 0 && podName.StartsWith(workload.Name[..lastDash] + "-", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public async Task<bool> WaitForNodeReadyAsync(string nodeName, TimeSpan timeout, CancellationToken ct = default)
    {
        _logger.LogInformation("Waiting up to {Timeout}s for node '{Node}' to reach Ready condition...", timeout.TotalSeconds, nodeName);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        while (stopwatch.Elapsed < timeout && !ct.IsCancellationRequested)
        {
            var status = await GetNodeStatusAsync(nodeName, ct);
            if (status != null && status.IsReady)
            {
                _logger.LogInformation("Node '{Node}' reached Ready condition in {Elapsed:F1}s.", nodeName, stopwatch.Elapsed.TotalSeconds);
                return true;
            }

            try
            {
                await Task.Delay(3000, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _logger.LogWarning("Timed out waiting for node '{Node}' to reach Ready condition after {Elapsed:F1}s.", nodeName, stopwatch.Elapsed.TotalSeconds);
        return false;
    }

    public static bool IsControlPlaneApiPod(V1Pod pod)
    {
        if (pod.Metadata?.Labels != null)
        {
            var isControlPlane = pod.Metadata.Labels.TryGetValue("app.kubernetes.io/part-of", out var partOf) &&
                                 string.Equals(partOf, "controlplane", StringComparison.OrdinalIgnoreCase);
            var isApi = pod.Metadata.Labels.TryGetValue("app.kubernetes.io/component", out var comp) &&
                        string.Equals(comp, "api", StringComparison.OrdinalIgnoreCase);

            if (isControlPlane && isApi)
            {
                return true;
            }

            if (pod.Metadata.Labels.TryGetValue("app", out var app) &&
                (string.Equals(app, "controlplane-api", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(app, "controlplane", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (pod.Metadata.Labels.TryGetValue("app.kubernetes.io/name", out var k8sName) &&
                string.Equals(k8sName, "controlplane-api", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (pod.Metadata?.Name != null &&
            (pod.Metadata.Name.StartsWith("controlplane-api-", StringComparison.OrdinalIgnoreCase) ||
             pod.Metadata.Name.StartsWith("controlplane-backend-", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    public static K8sCriticalWorkloadRef? ClassifyCriticalWorkload(V1Pod pod, IEnumerable<string>? customPatterns = null)
    {
        var podName = pod.Metadata?.Name ?? string.Empty;
        var ns = pod.Metadata?.NamespaceProperty ?? "default";
        if (string.IsNullOrWhiteSpace(podName))
        {
            return null;
        }

        var patterns = customPatterns != null
            ? DefaultCriticalWorkloadPatterns.Concat(customPatterns.Where(p => !string.IsNullOrWhiteSpace(p))).ToArray()
            : DefaultCriticalWorkloadPatterns;

        bool MatchesPattern(string? value) =>
            !string.IsNullOrWhiteSpace(value) &&
            patterns.Any(p => value.Contains(p, StringComparison.OrdinalIgnoreCase));

        var isCritical = IsControlPlaneApiPod(pod) ||
                         CriticalNamespaces.Contains(ns) ||
                         MatchesPattern(podName);

        if (!isCritical && pod.Metadata?.Labels != null)
        {
            string[] labelKeys = ["app.kubernetes.io/name", "app.kubernetes.io/component", "app"];
            foreach (var key in labelKeys)
            {
                if (pod.Metadata.Labels.TryGetValue(key, out var val) && MatchesPattern(val))
                {
                    isCritical = true;
                    break;
                }
            }
        }

        if (!isCritical)
        {
            return null;
        }

        var (kind, ownerName) = ResolveOwnerController(pod, podName);
        return new K8sCriticalWorkloadRef(ns, kind, ownerName, podName);
    }

    private static (string Kind, string Name) ResolveOwnerController(V1Pod pod, string podName)
    {
        var owner = pod.Metadata?.OwnerReferences?.FirstOrDefault(o => o.Controller == true)
                    ?? pod.Metadata?.OwnerReferences?.FirstOrDefault();

        if (owner != null && !string.IsNullOrWhiteSpace(owner.Kind) && !string.IsNullOrWhiteSpace(owner.Name))
        {
            if (string.Equals(owner.Kind, "ReplicaSet", StringComparison.OrdinalIgnoreCase))
            {
                var lastDash = owner.Name.LastIndexOf('-');
                if (lastDash > 0 && lastDash < owner.Name.Length - 1)
                {
                    return ("Deployment", owner.Name[..lastDash]);
                }

                return ("ReplicaSet", owner.Name);
            }

            if (string.Equals(owner.Kind, "StatefulSet", StringComparison.OrdinalIgnoreCase))
            {
                return ("StatefulSet", owner.Name);
            }
        }

        return ("Pod", podName);
    }

    public static bool IsEvictable(V1Pod pod, bool ignoreDaemonSets, bool includeControlPlaneApi = true)
    {
        // Ignore static / mirror pods (kubelet created)
        if (pod.Metadata?.Annotations != null && pod.Metadata.Annotations.ContainsKey("kubernetes.io/config.mirror"))
        {
            return false;
        }

        // Ignore DaemonSets and node-level storage daemons if specified
        if (ignoreDaemonSets)
        {
            if (pod.Metadata?.OwnerReferences != null &&
                pod.Metadata.OwnerReferences.Any(o => string.Equals(o.Kind, "DaemonSet", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            // Node-level storage daemons managed by custom CRD controllers (not standard DaemonSets)
            // that must stay alive to service unmounts during workload eviction.
            var ns = pod.Metadata?.NamespaceProperty ?? "";
            var name = pod.Metadata?.Name ?? "";
            if (ns.Equals("longhorn-system", StringComparison.OrdinalIgnoreCase) &&
                (name.StartsWith("instance-manager-", StringComparison.OrdinalIgnoreCase) ||
                 name.StartsWith("share-manager-", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            if (ns.Equals("rook-ceph", StringComparison.OrdinalIgnoreCase) &&
                name.StartsWith("rook-ceph-osd-", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (!includeControlPlaneApi && IsControlPlaneApiPod(pod))
        {
            return false;
        }

        // Ignore already succeeded or failed pods
        if (pod.Status?.Phase == "Succeeded" || pod.Status?.Phase == "Failed")
        {
            return false;
        }

        return true;
    }

    private async Task<bool> EvictPodWithRetryAsync(
        string podName,
        string podNamespace,
        CancellationToken ct,
        CancellationToken outerCt,
        Func<string, Task>? onProgress = null)
    {
        var eviction = new V1Eviction
        {
            Metadata = new V1ObjectMeta
            {
                Name = podName,
                NamespaceProperty = podNamespace
            },
            DeleteOptions = new V1DeleteOptions
            {
                GracePeriodSeconds = 30
            }
        };

        var backoffMs = 500;
        var maxBackoffMs = 5000;
        var pdbWarned = false;
        var pdbStartTime = DateTimeOffset.UtcNow;
        var maxPdbWait = TimeSpan.FromSeconds(30);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                _logger.LogInformation("Evicting pod '{Namespace}/{Pod}'...", podNamespace, podName);
                await _client.CoreV1.CreateNamespacedPodEvictionAsync(eviction, podName, podNamespace, cancellationToken: ct);
                return true;
            }
            catch (HttpOperationException ex) when ((int)ex.Response.StatusCode == 429)
            {
                // HTTP 429: Too Many Requests (PDB violation)
                _logger.LogWarning("Eviction of '{Namespace}/{Pod}' rejected by PDB (429 Too Many Requests). Retrying in {Backoff}ms...",
                    podNamespace, podName, backoffMs);

                if (!pdbWarned && onProgress != null)
                {
                    pdbWarned = true;
                    await onProgress($"[K8S] Eviction of '{podNamespace}/{podName}' delayed by PodDisruptionBudget (HTTP 429); waiting for replica headroom...");
                }

                if (DateTimeOffset.UtcNow - pdbStartTime > maxPdbWait)
                {
                    _logger.LogWarning("PDB for '{Namespace}/{Pod}' continuously blocking eviction for {Wait}s. Falling back to graceful pod deletion.",
                        podNamespace, podName, maxPdbWait.TotalSeconds);

                    if (onProgress != null)
                    {
                        await onProgress($"[K8S] Notice: '{podNamespace}/{podName}' continuously blocked by PDB (Allowed disruptions: 0). Proceeding with graceful termination...");
                    }

                    try
                    {
                        await _client.CoreV1.DeleteNamespacedPodAsync(podName, podNamespace, cancellationToken: ct);
                        return true;
                    }
                    catch (HttpOperationException deleteEx) when (deleteEx.Response.StatusCode == HttpStatusCode.NotFound)
                    {
                        return true;
                    }
                    catch (OperationCanceledException) when (outerCt.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (HttpRequestException)
                    {
                        throw;
                    }
                    catch (Exception deleteEx)
                    {
                        _logger.LogError(deleteEx, "Failed to gracefully delete pod '{Namespace}/{Pod}'", podNamespace, podName);
                        return false;
                    }
                }

                try
                {
                    await Task.Delay(backoffMs, ct);
                }
                catch (OperationCanceledException)
                {
                    if (outerCt.IsCancellationRequested)
                    {
                        throw;
                    }
                    return false;
                }
                backoffMs = Math.Min(backoffMs * 2, maxBackoffMs);
            }
            catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
            {
                // Already deleted
                return true;
            }
            catch (OperationCanceledException)
            {
                if (outerCt.IsCancellationRequested || !ct.IsCancellationRequested)
                {
                    throw;
                }
                return false;
            }
            catch (HttpRequestException)
            {
                throw;
            }
            catch (HttpOperationException ex) when ((int)ex.Response.StatusCode >= 500)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error evicting pod '{Namespace}/{Pod}'", podNamespace, podName);
                if (onProgress != null)
                {
                    await onProgress($"[K8S] Warning: Failed to evict '{podNamespace}/{podName}': {ex.Message}");
                }
                return false;
            }
        }

        return false;
    }

    public async Task<List<K8sDiscoveredNodeDto>> ListNodesAsync(CancellationToken ct = default)
    {
        _logger.LogInformation("Listing Kubernetes cluster nodes for discovery...");
        var discovered = new List<K8sDiscoveredNodeDto>();

        try
        {
            var nodes = await _client.CoreV1.ListNodeAsync(cancellationToken: ct);
            if (nodes?.Items == null) return discovered;

            foreach (var node in nodes.Items)
            {
                var name = node.Metadata?.Name ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name)) continue;

                var internalIp = node.Status?.Addresses?
                    .FirstOrDefault(a => string.Equals(a.Type, "InternalIP", StringComparison.OrdinalIgnoreCase))?
                    .Address;

                var roles = new List<string>();
                if (node.Metadata?.Labels != null)
                {
                    foreach (var (k, v) in node.Metadata.Labels)
                    {
                        if (k.StartsWith("node-role.kubernetes.io/"))
                        {
                            var role = k["node-role.kubernetes.io/".Length..];
                            if (!string.IsNullOrWhiteSpace(role)) roles.Add(role);
                        }
                    }
                }
                if (roles.Count == 0) roles.Add("worker");

                var isReady = node.Status?.Conditions?
                    .Any(c => string.Equals(c.Type, "Ready", StringComparison.OrdinalIgnoreCase) && string.Equals(c.Status, "True", StringComparison.OrdinalIgnoreCase)) ?? false;

                var unschedulable = node.Spec?.Unschedulable ?? false;
                var osImage = node.Status?.NodeInfo?.OsImage;
                var kernelVersion = node.Status?.NodeInfo?.KernelVersion;
                var containerRuntime = node.Status?.NodeInfo?.ContainerRuntimeVersion;
                var labels = node.Metadata?.Labels != null
                    ? new Dictionary<string, string>(node.Metadata.Labels)
                    : new Dictionary<string, string>();

                discovered.Add(new K8sDiscoveredNodeDto(
                    Name: name,
                    InternalIp: internalIp,
                    Roles: roles,
                    IsReady: isReady,
                    Unschedulable: unschedulable,
                    OsImage: osImage,
                    KernelVersion: kernelVersion,
                    ContainerRuntimeVersion: containerRuntime,
                    Labels: labels
                ));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogWarning("Kubernetes node discovery operation was canceled.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            _logger.LogWarning("Kubernetes cluster is unreachable or timed out ({Message}). Skipping Kubernetes node discovery.", ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list Kubernetes nodes for discovery");
        }

        return discovered;
    }

    public async Task<KubernetesClusterTestResultDto> TestConnectionAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var version = await _client.Version.GetCodeAsync(cancellationToken: ct);
            var nodes = await _client.CoreV1.ListNodeAsync(limit: 100, cancellationToken: ct);
            sw.Stop();

            var nodeCount = nodes?.Items?.Count ?? 0;
            var gitVersion = version?.GitVersion ?? "Unknown";

            return new KubernetesClusterTestResultDto(
                Success: true,
                ServerVersion: gitVersion,
                NodeCount: nodeCount,
                LatencyMs: sw.ElapsedMilliseconds,
                Message: $"Connected successfully to Kubernetes {gitVersion} ({nodeCount} nodes detected)."
            );
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogWarning("Failed to connect to Kubernetes cluster during test-connection: {Message}", ex.Message);
            return new KubernetesClusterTestResultDto(
                Success: false,
                ServerVersion: null,
                NodeCount: 0,
                LatencyMs: sw.ElapsedMilliseconds,
                Message: $"Connection failed: {ex.Message}"
            );
        }
    }

    public async Task<List<string>> ListNamespacesAsync(CancellationToken ct = default)
    {
        try
        {
            var namespaces = await _client.CoreV1.ListNamespaceAsync(cancellationToken: ct);
            return namespaces.Items?
                .Select(n => n.Metadata?.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!)
                .ToList() ?? new List<string>();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogWarning("Kubernetes list namespaces operation was canceled.");
            return new List<string>();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            _logger.LogWarning("Kubernetes cluster is unreachable or timed out while listing namespaces: {Message}", ex.Message);
            return new List<string>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list Kubernetes namespaces");
            return new List<string>();
        }
    }

    public async Task<bool> DeleteNamespaceAsync(string namespaceName, CancellationToken ct = default)
    {
        _logger.LogWarning("Deleting Kubernetes namespace '{Namespace}'...", namespaceName);
        await _client.CoreV1.DeleteNamespaceAsync(namespaceName, cancellationToken: ct);
        _logger.LogInformation("Namespace '{Namespace}' deletion initiated successfully.", namespaceName);
        return true;
    }

    public async Task<bool> CreateNamespaceAsync(
        string namespaceName,
        Dictionary<string, string>? labels = null,
        Dictionary<string, string>? annotations = null,
        CancellationToken ct = default)
    {
        _logger.LogInformation("Creating Kubernetes namespace '{Namespace}'...", namespaceName);
        var ns = new V1Namespace
        {
            Metadata = new V1ObjectMeta
            {
                Name = namespaceName,
                Labels = labels,
                Annotations = annotations
            }
        };
        try
        {
            await _client.CoreV1.CreateNamespaceAsync(ns, cancellationToken: ct);
            _logger.LogInformation("Namespace '{Namespace}' created successfully.", namespaceName);
            return true;
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
        {
            _logger.LogWarning("Namespace '{Namespace}' already exists.", namespaceName);
            throw new InvalidOperationException($"Namespace '{namespaceName}' already exists.");
        }
    }

    public async Task<List<K8sDeploymentSummaryDto>> ListDeploymentsAsync(string? namespaceName = null, CancellationToken ct = default)
    {
        try
        {
            var deployments = string.IsNullOrWhiteSpace(namespaceName)
                ? await _client.AppsV1.ListDeploymentForAllNamespacesAsync(cancellationToken: ct)
                : await _client.AppsV1.ListNamespacedDeploymentAsync(namespaceName, cancellationToken: ct);

            if (deployments?.Items == null) return new List<K8sDeploymentSummaryDto>();

            return deployments.Items.Select(d =>
            {
                var images = d.Spec?.Template?.Spec?.Containers?
                    .Select(c => c.Image)
                    .Where(img => !string.IsNullOrWhiteSpace(img))
                    .Select(img => img!)
                    .ToList() ?? new List<string>();

                return new K8sDeploymentSummaryDto(
                    Name: d.Metadata?.Name ?? string.Empty,
                    Namespace: d.Metadata?.NamespaceProperty ?? "default",
                    DesiredReplicas: d.Spec?.Replicas ?? 0,
                    ReadyReplicas: d.Status?.ReadyReplicas ?? 0,
                    AvailableReplicas: d.Status?.AvailableReplicas ?? 0,
                    Images: images,
                    CreationTimestamp: d.Metadata?.CreationTimestamp
                );
            }).ToList();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogWarning("Kubernetes list deployments operation was canceled.");
            return new List<K8sDeploymentSummaryDto>();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            _logger.LogWarning("Kubernetes cluster is unreachable or timed out while listing deployments: {Message}", ex.Message);
            return new List<K8sDeploymentSummaryDto>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list Kubernetes deployments");
            return new List<K8sDeploymentSummaryDto>();
        }
    }

    public async Task<bool> RestartDeploymentAsync(string namespaceName, string deploymentName, CancellationToken ct = default)
    {
        _logger.LogInformation("Triggering rollout restart for deployment '{Namespace}/{Name}'...", namespaceName, deploymentName);
        try
        {
            var nowIso = DateTime.UtcNow.ToString("o");
            var patchStr = $"{{\"spec\":{{\"template\":{{\"metadata\":{{\"annotations\":{{\"kubectl.kubernetes.io/restartedAt\":\"{nowIso}\"}}}}}}}}}}";
            var patch = new V1Patch(patchStr, V1Patch.PatchType.MergePatch);
            await _client.AppsV1.PatchNamespacedDeploymentAsync(patch, deploymentName, namespaceName, cancellationToken: ct);
            _logger.LogInformation("Rollout restart successfully initiated for deployment '{Namespace}/{Name}'.", namespaceName, deploymentName);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to restart deployment '{Namespace}/{Name}'", namespaceName, deploymentName);
            return false;
        }
    }

    public async Task<bool> ScaleDeploymentAsync(string namespaceName, string deploymentName, int replicas, CancellationToken ct = default)
    {
        _logger.LogInformation("Scaling deployment '{Namespace}/{Name}' to {Replicas} replicas...", namespaceName, deploymentName, replicas);
        try
        {
            var patchStr = $"{{\"spec\":{{\"replicas\":{replicas}}}}}";
            var patch = new V1Patch(patchStr, V1Patch.PatchType.MergePatch);
            await _client.AppsV1.PatchNamespacedDeploymentAsync(patch, deploymentName, namespaceName, cancellationToken: ct);
            _logger.LogInformation("Deployment '{Namespace}/{Name}' scaled to {Replicas} replicas.", namespaceName, deploymentName, replicas);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to scale deployment '{Namespace}/{Name}'", namespaceName, deploymentName);
            return false;
        }
    }

    public async Task<List<K8sPodMetricsDto>> ListPodMetricsAsync(string? namespaceName = null, CancellationToken ct = default)
    {
        var result = new List<K8sPodMetricsDto>();
        try
        {
            var rawMetrics = string.IsNullOrWhiteSpace(namespaceName)
                ? await _client.CustomObjects.ListClusterCustomObjectAsync("metrics.k8s.io", "v1beta1", "pods", cancellationToken: ct)
                : await _client.CustomObjects.ListNamespacedCustomObjectAsync("metrics.k8s.io", "v1beta1", namespaceName, "pods", cancellationToken: ct);

            if (rawMetrics is JsonElement pmElem &&
                pmElem.TryGetProperty("items", out var pitems) &&
                pitems.ValueKind == JsonValueKind.Array)
            {
                foreach (var pitem in pitems.EnumerateArray())
                {
                    if (!pitem.TryGetProperty("metadata", out var meta) || meta.ValueKind != JsonValueKind.Object) continue;
                    var podName = meta.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                        ? nameProp.GetString() ?? string.Empty
                        : string.Empty;
                    var podNs = meta.TryGetProperty("namespace", out var nsProp) && nsProp.ValueKind == JsonValueKind.String
                        ? nsProp.GetString() ?? "default"
                        : "default";
                    if (string.IsNullOrWhiteSpace(podName)) continue;

                    long podCpu = 0;
                    long podMem = 0;
                    var containerMetrics = new List<K8sContainerMetricsDto>();

                    if (pitem.TryGetProperty("containers", out var containers) && containers.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var c in containers.EnumerateArray())
                        {
                            var cName = c.TryGetProperty("name", out var cnProp) && cnProp.ValueKind == JsonValueKind.String
                                ? cnProp.GetString() ?? string.Empty
                                : string.Empty;
                            long cCpu = 0;
                            long cMem = 0;
                            if (c.TryGetProperty("usage", out var cusage) && cusage.ValueKind == JsonValueKind.Object)
                            {
                                if (cusage.TryGetProperty("cpu", out var ccpu) && ccpu.ValueKind == JsonValueKind.String)
                                    cCpu = ParseCpuToMillis(ccpu.GetString());
                                if (cusage.TryGetProperty("memory", out var cmem) && cmem.ValueKind == JsonValueKind.String)
                                    cMem = ParseQuantityToBytes(cmem.GetString());
                            }
                            podCpu += cCpu;
                            podMem += cMem;
                            if (!string.IsNullOrWhiteSpace(cName))
                            {
                                containerMetrics.Add(new K8sContainerMetricsDto(cName, cCpu, cMem));
                            }
                        }
                    }

                    result.Add(new K8sPodMetricsDto(podName, podNs, podCpu, podMem, containerMetrics));
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogDebug("Pod metrics query canceled.");
        }
        catch (Exception ex)
        {
            _logger.LogDebug("metrics.k8s.io pod metrics unavailable: {Message}", ex.Message);
        }

        return result;
    }

    public async Task<List<K8sPodSummaryDto>> ListPodsAsync(string? namespaceName = null, string? nodeName = null, CancellationToken ct = default)
    {
        try
        {
            string? fieldSelector = !string.IsNullOrWhiteSpace(nodeName) ? $"spec.nodeName={nodeName}" : null;

            var podsTask = string.IsNullOrWhiteSpace(namespaceName)
                ? _client.CoreV1.ListPodForAllNamespacesAsync(fieldSelector: fieldSelector, cancellationToken: ct)
                : _client.CoreV1.ListNamespacedPodAsync(namespaceName, fieldSelector: fieldSelector, cancellationToken: ct);
            var metricsTask = ListPodMetricsAsync(namespaceName, ct);

            await Task.WhenAll(podsTask, metricsTask);

            var pods = await podsTask;
            if (pods?.Items == null) return new List<K8sPodSummaryDto>();

            var metricsByPod = (await metricsTask)
                .GroupBy(m => $"{m.Namespace}/{m.PodName}", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            return pods.Items.Select(p =>
            {
                var podName = p.Metadata?.Name ?? string.Empty;
                var podNs = p.Metadata?.NamespaceProperty ?? "default";
                metricsByPod.TryGetValue($"{podNs}/{podName}", out var podMetrics);
                return MapPodSummary(p, podMetrics);
            }).ToList();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogWarning("Kubernetes list pods operation was canceled.");
            return new List<K8sPodSummaryDto>();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            _logger.LogWarning("Kubernetes cluster is unreachable or timed out while listing pods: {Message}", ex.Message);
            return new List<K8sPodSummaryDto>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list Kubernetes pods");
            return new List<K8sPodSummaryDto>();
        }
    }

    private static K8sPodSummaryDto MapPodSummary(V1Pod p, K8sPodMetricsDto? podMetrics = null)
    {
        var podName = p.Metadata?.Name ?? string.Empty;
        var podNs = p.Metadata?.NamespaceProperty ?? "default";
        var isReady = p.Status?.Conditions?
            .Any(c => string.Equals(c.Type, "Ready", StringComparison.OrdinalIgnoreCase) && string.Equals(c.Status, "True", StringComparison.OrdinalIgnoreCase)) ?? false;

        var specContainers = p.Spec?.Containers ?? new List<V1Container>();
        var containers = specContainers
            .Where(c => !string.IsNullOrEmpty(c.Name))
            .Select(c => c.Name)
            .ToList();

        var containerMetricsMap = podMetrics?.Containers
            .GroupBy(cm => cm.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var containerResources = new List<K8sContainerResourceUsageDto>();
        long? totalCpuReq = null;
        long? totalCpuLim = null;
        long? totalMemReq = null;
        long? totalMemLim = null;
        // An aggregate limit is only meaningful when EVERY container defines it;
        // a container without a limit is unbounded, not zero.
        bool allCpuLimited = true;
        bool allMemLimited = true;

        foreach (var c in specContainers)
        {
            long? cpuReq = c.Resources?.Requests != null && c.Resources.Requests.TryGetValue("cpu", out var cr)
                ? ParseCpuToMillis(cr.Value)
                : null;
            long? cpuLim = c.Resources?.Limits != null && c.Resources.Limits.TryGetValue("cpu", out var cl)
                ? ParseCpuToMillis(cl.Value)
                : null;
            long? memReq = c.Resources?.Requests != null && c.Resources.Requests.TryGetValue("memory", out var mr)
                ? ParseQuantityToBytes(mr.Value)
                : null;
            long? memLim = c.Resources?.Limits != null && c.Resources.Limits.TryGetValue("memory", out var ml)
                ? ParseQuantityToBytes(ml.Value)
                : null;

            if (cpuReq.HasValue) totalCpuReq = (totalCpuReq ?? 0) + cpuReq.Value;
            if (cpuLim.HasValue) totalCpuLim = (totalCpuLim ?? 0) + cpuLim.Value;
            else allCpuLimited = false;
            if (memReq.HasValue) totalMemReq = (totalMemReq ?? 0) + memReq.Value;
            if (memLim.HasValue) totalMemLim = (totalMemLim ?? 0) + memLim.Value;
            else allMemLimited = false;

            long? cCpuUsage = null;
            long? cMemUsage = null;
            if (containerMetricsMap != null && !string.IsNullOrEmpty(c.Name) && containerMetricsMap.TryGetValue(c.Name, out var cm))
            {
                cCpuUsage = cm.CpuUsageMillis;
                cMemUsage = cm.MemoryUsageBytes;
            }

            containerResources.Add(new K8sContainerResourceUsageDto(
                Name: c.Name ?? string.Empty,
                CpuUsageMillis: cCpuUsage,
                MemoryUsageBytes: cMemUsage,
                CpuRequestMillis: cpuReq,
                CpuLimitMillis: cpuLim,
                MemoryRequestBytes: memReq,
                MemoryLimitBytes: memLim
            ));
        }

        var ownerRefs = p.Metadata?.OwnerReferences?
            .Where(o => !string.IsNullOrWhiteSpace(o.Kind) && !string.IsNullOrWhiteSpace(o.Name))
            .Select(o => new K8sOwnerReferenceDto(o.Kind, o.Name))
            .ToList();

        var containerStatuses = MapContainerStatuses(p.Status?.ContainerStatuses, p.Spec?.Containers, isInit: false);
        var initContainerStatuses = MapContainerStatuses(p.Status?.InitContainerStatuses, p.Spec?.InitContainers, isInit: true);
        var conditions = p.Status?.Conditions?
            .Select(c => new K8sPodConditionDto(
                Type: c.Type ?? "Unknown",
                Status: c.Status ?? "Unknown",
                Reason: c.Reason,
                Message: c.Message,
                LastTransitionTime: c.LastTransitionTime))
            .ToList();

        var restartCount = (p.Status?.ContainerStatuses?.Sum(cs => cs.RestartCount) ?? 0)
            + (p.Status?.InitContainerStatuses?.Sum(cs => cs.RestartCount) ?? 0);
        var isTerminating = p.Metadata?.DeletionTimestamp != null;

        var (effectiveStatus, statusReason, statusMessage) = ComputeEffectivePodStatus(
            p, containerStatuses, initContainerStatuses, conditions, isTerminating);

        return new K8sPodSummaryDto(
            Name: podName,
            Namespace: podNs,
            Phase: p.Status?.Phase ?? "Unknown",
            NodeName: p.Spec?.NodeName,
            PodIp: p.Status?.PodIP,
            RestartCount: restartCount,
            IsReady: isReady,
            StartTime: p.Status?.StartTime,
            Containers: containers,
            CpuUsageMillis: podMetrics?.CpuUsageMillis,
            MemoryUsageBytes: podMetrics?.MemoryUsageBytes,
            CpuRequestMillis: totalCpuReq,
            CpuLimitMillis: allCpuLimited ? totalCpuLim : null,
            MemoryRequestBytes: totalMemReq,
            MemoryLimitBytes: allMemLimited ? totalMemLim : null,
            ContainerResources: containerResources.Count > 0 ? containerResources : null,
            OwnerReferences: ownerRefs is { Count: > 0 } ? ownerRefs : null,
            EffectiveStatus: effectiveStatus,
            StatusReason: statusReason,
            StatusMessage: statusMessage,
            ContainerStatuses: containerStatuses is { Count: > 0 } ? containerStatuses : null,
            InitContainerStatuses: initContainerStatuses is { Count: > 0 } ? initContainerStatuses : null,
            Conditions: conditions is { Count: > 0 } ? conditions : null,
            IsTerminating: isTerminating
        );
    }

    private static List<K8sContainerStateDto> MapContainerStatuses(
        IList<V1ContainerStatus>? statuses,
        IList<V1Container>? specContainers,
        bool isInit)
    {
        var result = new List<K8sContainerStateDto>();
        if (statuses == null || statuses.Count == 0)
        {
            return result;
        }

        var specImages = specContainers?
            .Where(c => !string.IsNullOrWhiteSpace(c.Name))
            .GroupBy(c => c.Name)
            .ToDictionary(g => g.Key, g => g.First().Image, StringComparer.OrdinalIgnoreCase);

        foreach (var cs in statuses)
        {
            var name = cs.Name ?? string.Empty;
            var image = !string.IsNullOrWhiteSpace(cs.Image)
                ? cs.Image
                : (specImages != null && specImages.TryGetValue(name, out var si) ? si : null);

            string state = "Unknown";
            string? reason = null;
            string? message = null;
            int? exitCode = null;
            DateTime? startedAt = null;
            DateTime? finishedAt = null;

            if (cs.State?.Waiting != null)
            {
                state = "Waiting";
                reason = cs.State.Waiting.Reason;
                message = cs.State.Waiting.Message;
            }
            else if (cs.State?.Terminated != null)
            {
                state = "Terminated";
                reason = cs.State.Terminated.Reason;
                message = cs.State.Terminated.Message;
                exitCode = cs.State.Terminated.ExitCode;
                startedAt = cs.State.Terminated.StartedAt;
                finishedAt = cs.State.Terminated.FinishedAt;
            }
            else if (cs.State?.Running != null)
            {
                state = "Running";
                startedAt = cs.State.Running.StartedAt;
            }

            string? lastReason = cs.LastState?.Terminated?.Reason ?? cs.LastState?.Waiting?.Reason;
            string? lastMessage = cs.LastState?.Terminated?.Message ?? cs.LastState?.Waiting?.Message;
            int? lastExitCode = cs.LastState?.Terminated?.ExitCode;
            DateTime? lastFinishedAt = cs.LastState?.Terminated?.FinishedAt;

            result.Add(new K8sContainerStateDto(
                Name: name,
                Image: image,
                IsInitContainer: isInit,
                Ready: cs.Ready,
                Started: cs.Started ?? false,
                RestartCount: cs.RestartCount,
                State: state,
                Reason: reason,
                Message: message,
                ExitCode: exitCode,
                StartedAt: startedAt,
                FinishedAt: finishedAt,
                LastStateReason: lastReason,
                LastStateMessage: lastMessage,
                LastExitCode: lastExitCode,
                LastFinishedAt: lastFinishedAt
            ));
        }

        return result;
    }

    private static (string EffectiveStatus, string? Reason, string? Message) ComputeEffectivePodStatus(
        V1Pod pod,
        List<K8sContainerStateDto> containerStatuses,
        List<K8sContainerStateDto> initContainerStatuses,
        List<K8sPodConditionDto>? conditions,
        bool isTerminating)
    {
        var phase = pod.Status?.Phase ?? "Unknown";

        if (isTerminating)
        {
            return ("Terminating", "Terminating", pod.Metadata?.DeletionTimestamp != null
                ? $"Pod is terminating (deleted at {pod.Metadata.DeletionTimestamp.Value:u})"
                : "Pod is terminating");
        }

        // 2. Init containers
        if (initContainerStatuses.Count > 0)
        {
            var doneCount = 0;
            for (var i = 0; i < initContainerStatuses.Count; i++)
            {
                var init = initContainerStatuses[i];
                if (init.State == "Terminated" && init.ExitCode == 0)
                {
                    doneCount++;
                    continue;
                }

                if (init.State == "Waiting")
                {
                    var r = !string.IsNullOrWhiteSpace(init.Reason) ? init.Reason : "PodInitializing";
                    var statusStr = string.Equals(r, "PodInitializing", StringComparison.OrdinalIgnoreCase)
                        ? $"Init:{doneCount}/{initContainerStatuses.Count}"
                        : $"Init:{r}";
                    var msg = !string.IsNullOrWhiteSpace(init.Message) ? init.Message : init.LastStateMessage;
                    return (statusStr, r, msg);
                }

                if (init.State == "Terminated" && init.ExitCode != 0)
                {
                    var r = !string.IsNullOrWhiteSpace(init.Reason) ? init.Reason : $"ExitCode:{init.ExitCode}";
                    return ($"Init:{r}", r, init.Message);
                }

                if (init.State == "Running")
                {
                    return ($"Init:{doneCount}/{initContainerStatuses.Count}", "InitRunning", $"Init container '{init.Name}' is running");
                }
            }
        }

        // 3. Waiting app containers
        var waiting = containerStatuses.FirstOrDefault(c => c.State == "Waiting");
        if (waiting != null)
        {
            var r = !string.IsNullOrWhiteSpace(waiting.Reason) ? waiting.Reason : "Waiting";
            var msg = !string.IsNullOrWhiteSpace(waiting.Message) ? waiting.Message : waiting.LastStateMessage;
            if (string.Equals(r, "CrashLoopBackOff", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(waiting.LastStateMessage))
            {
                msg = waiting.LastStateMessage;
            }
            return (r, r, msg);
        }

        // 4. Terminated app containers
        var failedTerminated = containerStatuses.FirstOrDefault(c => c.State == "Terminated" && c.ExitCode != 0);
        if (failedTerminated != null)
        {
            var r = !string.IsNullOrWhiteSpace(failedTerminated.Reason) ? failedTerminated.Reason : $"ExitCode:{failedTerminated.ExitCode}";
            return (r, r, failedTerminated.Message);
        }

        if (containerStatuses.Count > 0 && containerStatuses.All(c => c.State == "Terminated" && c.ExitCode == 0))
        {
            return ("Completed", "Completed", null);
        }

        // 5. Pod status reason (e.g. Evicted) or PodScheduled=False (Unschedulable) or other False conditions
        if (!string.IsNullOrWhiteSpace(pod.Status?.Reason))
        {
            return (pod.Status.Reason, pod.Status.Reason, pod.Status.Message);
        }

        var unschedulable = conditions?.FirstOrDefault(c =>
            string.Equals(c.Type, "PodScheduled", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.Status, "False", StringComparison.OrdinalIgnoreCase));
        if (unschedulable != null)
        {
            var r = !string.IsNullOrWhiteSpace(unschedulable.Reason) ? unschedulable.Reason : "Unschedulable";
            return (r, r, unschedulable.Message);
        }

        var failingCondition = conditions?.FirstOrDefault(c =>
            string.Equals(c.Status, "False", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(c.Message));
        if (failingCondition != null && !string.Equals(phase, "Succeeded", StringComparison.OrdinalIgnoreCase))
        {
            return (phase, failingCondition.Reason, failingCondition.Message);
        }

        return (phase, null, null);
    }

    public Task<List<K8sWorkloadItemDto>> ListAllWorkloadsAsync(string? namespaceName = null, CancellationToken ct = default)
        => ListAllWorkloadsAsync(namespaceName, false, ct);

    public async Task<List<K8sWorkloadItemDto>> ListAllWorkloadsAsync(string? namespaceName, bool includeAllResources, CancellationToken ct = default)
    {
        var result = new List<K8sWorkloadItemDto>();
        try
        {
            // 1. Deployments
            var deployments = string.IsNullOrWhiteSpace(namespaceName)
                ? await _client.AppsV1.ListDeploymentForAllNamespacesAsync(cancellationToken: ct)
                : await _client.AppsV1.ListNamespacedDeploymentAsync(namespaceName, cancellationToken: ct);

            if (deployments?.Items != null)
            {
                foreach (var d in deployments.Items)
                {
                    var ns = d.Metadata?.NamespaceProperty ?? "default";
                    var images = d.Spec?.Template?.Spec?.Containers?.Select(c => c.Image).Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i!).ToList() ?? new();
                    var isProtected = ProtectedNamespaces.Contains(ns) || d.Metadata?.Annotations?.ContainsKey("controlplane.io/protected") == true;
                    result.Add(new K8sWorkloadItemDto(
                        Name: d.Metadata?.Name ?? string.Empty,
                        Namespace: ns,
                        Kind: "Deployment",
                        DesiredReplicas: d.Spec?.Replicas ?? 0,
                        ReadyReplicas: d.Status?.ReadyReplicas ?? 0,
                        AvailableReplicas: d.Status?.AvailableReplicas ?? 0,
                        Images: images,
                        CreationTimestamp: d.Metadata?.CreationTimestamp,
                        IsProtected: isProtected
                    ));
                }
            }

            // 2. StatefulSets
            var statefulSets = string.IsNullOrWhiteSpace(namespaceName)
                ? await _client.AppsV1.ListStatefulSetForAllNamespacesAsync(cancellationToken: ct)
                : await _client.AppsV1.ListNamespacedStatefulSetAsync(namespaceName, cancellationToken: ct);

            if (statefulSets?.Items != null)
            {
                foreach (var s in statefulSets.Items)
                {
                    var ns = s.Metadata?.NamespaceProperty ?? "default";
                    var images = s.Spec?.Template?.Spec?.Containers?.Select(c => c.Image).Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i!).ToList() ?? new();
                    var isProtected = ProtectedNamespaces.Contains(ns) || s.Metadata?.Annotations?.ContainsKey("controlplane.io/protected") == true;
                    result.Add(new K8sWorkloadItemDto(
                        Name: s.Metadata?.Name ?? string.Empty,
                        Namespace: ns,
                        Kind: "StatefulSet",
                        DesiredReplicas: s.Spec?.Replicas ?? 0,
                        ReadyReplicas: s.Status?.ReadyReplicas ?? 0,
                        AvailableReplicas: s.Status?.CurrentReplicas ?? 0,
                        Images: images,
                        CreationTimestamp: s.Metadata?.CreationTimestamp,
                        IsProtected: isProtected
                    ));
                }
            }

            // 3. DaemonSets
            var daemonSets = string.IsNullOrWhiteSpace(namespaceName)
                ? await _client.AppsV1.ListDaemonSetForAllNamespacesAsync(cancellationToken: ct)
                : await _client.AppsV1.ListNamespacedDaemonSetAsync(namespaceName, cancellationToken: ct);

            if (daemonSets?.Items != null)
            {
                foreach (var ds in daemonSets.Items)
                {
                    var ns = ds.Metadata?.NamespaceProperty ?? "default";
                    var images = ds.Spec?.Template?.Spec?.Containers?.Select(c => c.Image).Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i!).ToList() ?? new();
                    var isProtected = ProtectedNamespaces.Contains(ns) || ds.Metadata?.Annotations?.ContainsKey("controlplane.io/protected") == true;
                    result.Add(new K8sWorkloadItemDto(
                        Name: ds.Metadata?.Name ?? string.Empty,
                        Namespace: ns,
                        Kind: "DaemonSet",
                        DesiredReplicas: ds.Status?.DesiredNumberScheduled ?? 0,
                        ReadyReplicas: ds.Status?.NumberReady ?? 0,
                        AvailableReplicas: ds.Status?.NumberAvailable ?? 0,
                        Images: images,
                        CreationTimestamp: ds.Metadata?.CreationTimestamp,
                        IsProtected: isProtected
                    ));
                }
            }

            // 4. CronJobs
            var cronJobs = string.IsNullOrWhiteSpace(namespaceName)
                ? await _client.BatchV1.ListCronJobForAllNamespacesAsync(cancellationToken: ct)
                : await _client.BatchV1.ListNamespacedCronJobAsync(namespaceName, cancellationToken: ct);

            if (cronJobs?.Items != null)
            {
                foreach (var cj in cronJobs.Items)
                {
                    var ns = cj.Metadata?.NamespaceProperty ?? "default";
                    var images = cj.Spec?.JobTemplate?.Spec?.Template?.Spec?.Containers?.Select(c => c.Image).Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i!).ToList() ?? new();
                    var isProtected = ProtectedNamespaces.Contains(ns) || cj.Metadata?.Annotations?.ContainsKey("controlplane.io/protected") == true;
                    result.Add(new K8sWorkloadItemDto(
                        Name: cj.Metadata?.Name ?? string.Empty,
                        Namespace: ns,
                        Kind: "CronJob",
                        DesiredReplicas: 0,
                        ReadyReplicas: cj.Status?.Active?.Count ?? 0,
                        AvailableReplicas: 0,
                        Images: images,
                        CreationTimestamp: cj.Metadata?.CreationTimestamp,
                        Schedule: cj.Spec?.Schedule,
                        Suspend: cj.Spec?.Suspend,
                        LastScheduleTime: cj.Status?.LastScheduleTime,
                        IsProtected: isProtected
                    ));
                }
            }

            // 5. Jobs
            try
            {
                var jobs = string.IsNullOrWhiteSpace(namespaceName)
                    ? await _client.BatchV1.ListJobForAllNamespacesAsync(cancellationToken: ct)
                    : await _client.BatchV1.ListNamespacedJobAsync(namespaceName, cancellationToken: ct);

                if (jobs?.Items != null)
                {
                    foreach (var j in jobs.Items)
                    {
                        var ns = j.Metadata?.NamespaceProperty ?? "default";
                        var images = j.Spec?.Template?.Spec?.Containers?.Select(c => c.Image).Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i!).ToList() ?? new();
                        var isProtected = ProtectedNamespaces.Contains(ns) || j.Metadata?.Annotations?.ContainsKey("controlplane.io/protected") == true;
                        result.Add(new K8sWorkloadItemDto(
                            Name: j.Metadata?.Name ?? string.Empty,
                            Namespace: ns,
                            Kind: "Job",
                            DesiredReplicas: j.Spec?.Completions ?? 1,
                            ReadyReplicas: j.Status?.Succeeded ?? 0,
                            AvailableReplicas: j.Status?.Active ?? 0,
                            Images: images,
                            CreationTimestamp: j.Metadata?.CreationTimestamp,
                            IsProtected: isProtected
                        ));
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to list Kubernetes Jobs");
            }

            // Extended resources (Pods, Services, Ingresses, ConfigMaps, Secrets, PVCs, CRDs)
            if (includeAllResources)
            {
                // 6. Pods
                try
                {
                    var pods = string.IsNullOrWhiteSpace(namespaceName)
                        ? await _client.CoreV1.ListPodForAllNamespacesAsync(cancellationToken: ct)
                        : await _client.CoreV1.ListNamespacedPodAsync(namespaceName, cancellationToken: ct);

                    if (pods?.Items != null)
                    {
                        foreach (var p in pods.Items)
                        {
                            var ns = p.Metadata?.NamespaceProperty ?? "default";
                            var images = p.Spec?.Containers?.Select(c => c.Image).Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i!).ToList() ?? new();
                            var isReady = p.Status?.ContainerStatuses?.All(cs => cs.Ready) ?? false;
                            result.Add(new K8sWorkloadItemDto(
                                Name: p.Metadata?.Name ?? string.Empty,
                                Namespace: ns,
                                Kind: "Pod",
                                DesiredReplicas: 1,
                                ReadyReplicas: isReady ? 1 : 0,
                                AvailableReplicas: isReady ? 1 : 0,
                                Images: images,
                                CreationTimestamp: p.Metadata?.CreationTimestamp,
                                IsProtected: ProtectedNamespaces.Contains(ns)
                            ));
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to list Kubernetes Pods");
                }

                // 7. Services
                try
                {
                    var services = string.IsNullOrWhiteSpace(namespaceName)
                        ? await _client.CoreV1.ListServiceForAllNamespacesAsync(cancellationToken: ct)
                        : await _client.CoreV1.ListNamespacedServiceAsync(namespaceName, cancellationToken: ct);

                    if (services?.Items != null)
                    {
                        foreach (var svc in services.Items)
                        {
                            var ns = svc.Metadata?.NamespaceProperty ?? "default";
                            var ports = svc.Spec?.Ports?.Select(pt => $"{pt.Port}/{pt.Protocol}").ToList() ?? new();
                            result.Add(new K8sWorkloadItemDto(
                                Name: svc.Metadata?.Name ?? string.Empty,
                                Namespace: ns,
                                Kind: "Service",
                                DesiredReplicas: 1,
                                ReadyReplicas: 1,
                                AvailableReplicas: 1,
                                Images: ports,
                                CreationTimestamp: svc.Metadata?.CreationTimestamp,
                                IsProtected: ProtectedNamespaces.Contains(ns)
                            ));
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to list Kubernetes Services");
                }

                // 8. Ingresses
                try
                {
                    var ingresses = string.IsNullOrWhiteSpace(namespaceName)
                        ? await _client.NetworkingV1.ListIngressForAllNamespacesAsync(cancellationToken: ct)
                        : await _client.NetworkingV1.ListNamespacedIngressAsync(namespaceName, cancellationToken: ct);

                    if (ingresses?.Items != null)
                    {
                        foreach (var ing in ingresses.Items)
                        {
                            var ns = ing.Metadata?.NamespaceProperty ?? "default";
                            var hosts = ing.Spec?.Rules?.Select(r => r.Host).Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h!).ToList() ?? new();
                            result.Add(new K8sWorkloadItemDto(
                                Name: ing.Metadata?.Name ?? string.Empty,
                                Namespace: ns,
                                Kind: "Ingress",
                                DesiredReplicas: 1,
                                ReadyReplicas: 1,
                                AvailableReplicas: 1,
                                Images: hosts,
                                CreationTimestamp: ing.Metadata?.CreationTimestamp,
                                IsProtected: ProtectedNamespaces.Contains(ns)
                            ));
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to list Kubernetes Ingresses");
                }

                // 9. ConfigMaps
                try
                {
                    var configMaps = string.IsNullOrWhiteSpace(namespaceName)
                        ? await _client.CoreV1.ListConfigMapForAllNamespacesAsync(cancellationToken: ct)
                        : await _client.CoreV1.ListNamespacedConfigMapAsync(namespaceName, cancellationToken: ct);

                    if (configMaps?.Items != null)
                    {
                        foreach (var cm in configMaps.Items)
                        {
                            var ns = cm.Metadata?.NamespaceProperty ?? "default";
                            var keys = cm.Data?.Keys.ToList() ?? new();
                            result.Add(new K8sWorkloadItemDto(
                                Name: cm.Metadata?.Name ?? string.Empty,
                                Namespace: ns,
                                Kind: "ConfigMap",
                                DesiredReplicas: 1,
                                ReadyReplicas: 1,
                                AvailableReplicas: 1,
                                Images: keys,
                                CreationTimestamp: cm.Metadata?.CreationTimestamp,
                                IsProtected: ProtectedNamespaces.Contains(ns)
                            ));
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to list Kubernetes ConfigMaps");
                }

                // 10. Secrets
                try
                {
                    var secrets = string.IsNullOrWhiteSpace(namespaceName)
                        ? await _client.CoreV1.ListSecretForAllNamespacesAsync(cancellationToken: ct)
                        : await _client.CoreV1.ListNamespacedSecretAsync(namespaceName, cancellationToken: ct);

                    if (secrets?.Items != null)
                    {
                        foreach (var s in secrets.Items)
                        {
                            var ns = s.Metadata?.NamespaceProperty ?? "default";
                            var keys = s.Data?.Keys.ToList() ?? new();
                            result.Add(new K8sWorkloadItemDto(
                                Name: s.Metadata?.Name ?? string.Empty,
                                Namespace: ns,
                                Kind: "Secret",
                                DesiredReplicas: 1,
                                ReadyReplicas: 1,
                                AvailableReplicas: 1,
                                Images: keys,
                                CreationTimestamp: s.Metadata?.CreationTimestamp,
                                IsProtected: ProtectedNamespaces.Contains(ns)
                            ));
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to list Kubernetes Secrets");
                }

                // 11. PersistentVolumeClaims
                try
                {
                    var pvcs = string.IsNullOrWhiteSpace(namespaceName)
                        ? await _client.CoreV1.ListPersistentVolumeClaimForAllNamespacesAsync(cancellationToken: ct)
                        : await _client.CoreV1.ListNamespacedPersistentVolumeClaimAsync(namespaceName, cancellationToken: ct);

                    if (pvcs?.Items != null)
                    {
                        foreach (var pvc in pvcs.Items)
                        {
                            var ns = pvc.Metadata?.NamespaceProperty ?? "default";
                            var bound = pvc.Status?.Phase == "Bound";
                            result.Add(new K8sWorkloadItemDto(
                                Name: pvc.Metadata?.Name ?? string.Empty,
                                Namespace: ns,
                                Kind: "PersistentVolumeClaim",
                                DesiredReplicas: 1,
                                ReadyReplicas: bound ? 1 : 0,
                                AvailableReplicas: bound ? 1 : 0,
                                Images: new List<string> { pvc.Spec?.StorageClassName ?? "default" },
                                CreationTimestamp: pvc.Metadata?.CreationTimestamp,
                                IsProtected: ProtectedNamespaces.Contains(ns)
                            ));
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to list Kubernetes PersistentVolumeClaims");
                }

                // 12. Custom Resources (CRDs)
                try
                {
                    var crds = await _client.ApiextensionsV1.ListCustomResourceDefinitionAsync(cancellationToken: ct);
                    if (crds?.Items != null)
                    {
                        var targetCrds = crds.Items
                            .Where(c => c.Spec != null && !string.IsNullOrWhiteSpace(c.Spec.Group) && !string.IsNullOrWhiteSpace(c.Spec.Names?.Plural))
                            .Where(c => string.IsNullOrWhiteSpace(namespaceName) || c.Spec.Scope == "Namespaced")
                            .Take(250)
                            .ToList();

                        await Parallel.ForEachAsync(targetCrds, new ParallelOptions { MaxDegreeOfParallelism = 10, CancellationToken = ct }, async (crd, token) =>
                        {
                            try
                            {
                                var group = crd.Spec.Group;
                                var version = crd.Spec.Versions?.FirstOrDefault(v => v.Served)?.Name 
                                    ?? crd.Spec.Versions?.FirstOrDefault()?.Name 
                                    ?? "v1";
                                var plural = crd.Spec.Names.Plural;
                                var kindName = crd.Spec.Names.Kind ?? "CustomResource";
                                var isClusterScoped = crd.Spec.Scope == "Cluster";

                                object? customObj = string.IsNullOrWhiteSpace(namespaceName) || isClusterScoped
                                    ? await _client.CustomObjects.ListClusterCustomObjectAsync(group, version, plural, cancellationToken: token)
                                    : await _client.CustomObjects.ListNamespacedCustomObjectAsync(group, version, namespaceName, plural, cancellationToken: token);

                                if (customObj is JsonElement root && root.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var item in itemsEl.EnumerateArray())
                                    {
                                        var meta = item.TryGetProperty("metadata", out var m) ? m : default;
                                        var objName = meta.TryGetProperty("name", out var n) ? n.GetString() : null;
                                        var objNs = meta.TryGetProperty("namespace", out var ns) ? ns.GetString() : (isClusterScoped ? "cluster-wide" : (namespaceName ?? "default"));

                                        if (string.IsNullOrWhiteSpace(objName)) continue;

                                        DateTime? created = null;
                                        if (meta.TryGetProperty("creationTimestamp", out var ctEl) && ctEl.TryGetDateTime(out var dt))
                                        {
                                            created = dt;
                                        }

                                        lock (result)
                                        {
                                            result.Add(new K8sWorkloadItemDto(
                                                Name: objName,
                                                Namespace: objNs ?? "default",
                                                Kind: kindName,
                                                DesiredReplicas: 1,
                                                ReadyReplicas: 1,
                                                AvailableReplicas: 1,
                                                Images: new List<string>(),
                                                CreationTimestamp: created,
                                                IsProtected: ProtectedNamespaces.Contains(objNs ?? "default")
                                            ));
                                        }
                                    }
                                }
                            }
                            catch
                            {
                                // Ignore individual CRD query failure
                            }
                        });
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed or skipped querying CRD definitions");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list all Kubernetes workloads");
        }

        return result;
    }

    public async Task<bool> RestartWorkloadAsync(string kind, string namespaceName, string name, CancellationToken ct = default)
    {
        _logger.LogInformation("Triggering rollout restart for {Kind} '{Namespace}/{Name}'...", kind, namespaceName, name);
        try
        {
            var nowIso = DateTime.UtcNow.ToString("o");
            var patchStr = $"{{\"spec\":{{\"template\":{{\"metadata\":{{\"annotations\":{{\"kubectl.kubernetes.io/restartedAt\":\"{nowIso}\"}}}}}}}}}}";
            var patch = new V1Patch(patchStr, V1Patch.PatchType.MergePatch);

            switch (kind.ToLowerInvariant())
            {
                case "deployment":
                    await _client.AppsV1.PatchNamespacedDeploymentAsync(patch, name, namespaceName, cancellationToken: ct);
                    break;
                case "statefulset":
                    await _client.AppsV1.PatchNamespacedStatefulSetAsync(patch, name, namespaceName, cancellationToken: ct);
                    break;
                case "daemonset":
                    await _client.AppsV1.PatchNamespacedDaemonSetAsync(patch, name, namespaceName, cancellationToken: ct);
                    break;
                default:
                    _logger.LogWarning("Unsupported workload kind '{Kind}' for rollout restart", kind);
                    return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to restart {Kind} '{Namespace}/{Name}'", kind, namespaceName, name);
            return false;
        }
    }

    public async Task<bool> UpdateWorkloadImageAsync(
        string kind,
        string namespaceName,
        string name,
        string newImage,
        string? containerName = null,
        CancellationToken ct = default)
    {
        _logger.LogInformation("Updating container image for {Kind} '{Namespace}/{Name}' to '{Image}'...",
            kind, namespaceName, name, newImage);
        try
        {
            string? targetContainer = containerName;

            switch (kind.ToLowerInvariant())
            {
                case "deployment":
                {
                    if (string.IsNullOrWhiteSpace(targetContainer))
                    {
                        var dep = await _client.AppsV1.ReadNamespacedDeploymentAsync(name, namespaceName, cancellationToken: ct);
                        targetContainer = dep.Spec?.Template?.Spec?.Containers?.FirstOrDefault()?.Name ?? name;
                    }
                    var patchJson = $"{{\"spec\":{{\"template\":{{\"spec\":{{\"containers\":[{{\"name\":\"{targetContainer}\",\"image\":\"{newImage}\"}}]}}}}}}}}";
                    var patch = new V1Patch(patchJson, V1Patch.PatchType.StrategicMergePatch);
                    await _client.AppsV1.PatchNamespacedDeploymentAsync(patch, name, namespaceName, cancellationToken: ct);
                    break;
                }
                case "statefulset":
                {
                    if (string.IsNullOrWhiteSpace(targetContainer))
                    {
                        var sts = await _client.AppsV1.ReadNamespacedStatefulSetAsync(name, namespaceName, cancellationToken: ct);
                        targetContainer = sts.Spec?.Template?.Spec?.Containers?.FirstOrDefault()?.Name ?? name;
                    }
                    var patchJson = $"{{\"spec\":{{\"template\":{{\"spec\":{{\"containers\":[{{\"name\":\"{targetContainer}\",\"image\":\"{newImage}\"}}]}}}}}}}}";
                    var patch = new V1Patch(patchJson, V1Patch.PatchType.StrategicMergePatch);
                    await _client.AppsV1.PatchNamespacedStatefulSetAsync(patch, name, namespaceName, cancellationToken: ct);
                    break;
                }
                case "daemonset":
                {
                    if (string.IsNullOrWhiteSpace(targetContainer))
                    {
                        var ds = await _client.AppsV1.ReadNamespacedDaemonSetAsync(name, namespaceName, cancellationToken: ct);
                        targetContainer = ds.Spec?.Template?.Spec?.Containers?.FirstOrDefault()?.Name ?? name;
                    }
                    var patchJson = $"{{\"spec\":{{\"template\":{{\"spec\":{{\"containers\":[{{\"name\":\"{targetContainer}\",\"image\":\"{newImage}\"}}]}}}}}}}}";
                    var patch = new V1Patch(patchJson, V1Patch.PatchType.StrategicMergePatch);
                    await _client.AppsV1.PatchNamespacedDaemonSetAsync(patch, name, namespaceName, cancellationToken: ct);
                    break;
                }
                default:
                    _logger.LogWarning("Unsupported workload kind '{Kind}' for image update", kind);
                    return false;
            }

            _logger.LogInformation("Successfully updated container image for {Kind} '{Namespace}/{Name}' to '{Image}'.",
                kind, namespaceName, name, newImage);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update image for {Kind} '{Namespace}/{Name}'", kind, namespaceName, name);
            return false;
        }
    }

    public async Task<bool> RecreateWorkloadPodsAsync(string kind, string namespaceName, string name, CancellationToken ct = default)
    {
        _logger.LogInformation("Hard recreating pods for {Kind} '{Namespace}/{Name}'...", kind, namespaceName, name);
        try
        {
            var pods = await _client.CoreV1.ListNamespacedPodAsync(namespaceName, cancellationToken: ct);
            var prefix = $"{name}-";
            var matchingPods = pods.Items.Where(p => (p.Metadata?.Name?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ?? false) ||
                                                     string.Equals(p.Metadata?.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();

            foreach (var pod in matchingPods)
            {
                if (pod.Metadata?.Name != null)
                {
                    await _client.CoreV1.DeleteNamespacedPodAsync(pod.Metadata.Name, namespaceName, cancellationToken: ct);
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to recreate pods for {Kind} '{Namespace}/{Name}'", kind, namespaceName, name);
            return false;
        }
    }

    public async Task<bool> TriggerCronJobAsync(string namespaceName, string cronJobName, CancellationToken ct = default)
    {
        _logger.LogInformation("Manually triggering ad-hoc run for CronJob '{Namespace}/{Name}'...", namespaceName, cronJobName);
        try
        {
            var cronJob = await _client.BatchV1.ReadNamespacedCronJobAsync(cronJobName, namespaceName, cancellationToken: ct);
            var suffix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var jobName = $"{cronJobName}-manual-{suffix}";
            if (jobName.Length > 63)
            {
                jobName = jobName.Substring(0, 63).TrimEnd('-');
            }

            var job = new V1Job
            {
                Metadata = new V1ObjectMeta
                {
                    Name = jobName,
                    NamespaceProperty = namespaceName,
                    Labels = new Dictionary<string, string>
                    {
                        ["app.kubernetes.io/managed-by"] = "controlplane",
                        ["job-name"] = jobName
                    },
                    Annotations = new Dictionary<string, string>
                    {
                        ["controlplane.io/triggered-from"] = cronJobName
                    }
                },
                Spec = cronJob.Spec?.JobTemplate?.Spec
            };

            await _client.BatchV1.CreateNamespacedJobAsync(job, namespaceName, cancellationToken: ct);
            _logger.LogInformation("Created ad-hoc Job '{JobName}' from CronJob '{CronJobName}'.", jobName, cronJobName);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to trigger CronJob '{Namespace}/{Name}'", namespaceName, cronJobName);
            return false;
        }
    }

    public async Task<K8sAppBundleDto?> GetAppBundleAsync(string namespaceName, string appName, CancellationToken ct = default)
    {
        try
        {
            V1Deployment? deployment = null;
            V1StatefulSet? statefulSet = null;
            V1DaemonSet? daemonSet = null;
            V1CronJob? cronJob = null;
            V1Job? job = null;
            V1Pod? pod = null;

            try
            {
                deployment = await _client.AppsV1.ReadNamespacedDeploymentAsync(appName, namespaceName, cancellationToken: ct);
            }
            catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
            {
                try
                {
                    statefulSet = await _client.AppsV1.ReadNamespacedStatefulSetAsync(appName, namespaceName, cancellationToken: ct);
                }
                catch (HttpOperationException) { }
            }

            if (deployment == null && statefulSet == null)
            {
                try
                {
                    daemonSet = await _client.AppsV1.ReadNamespacedDaemonSetAsync(appName, namespaceName, cancellationToken: ct);
                }
                catch (HttpOperationException) { }
            }

            if (deployment == null && statefulSet == null && daemonSet == null)
            {
                try
                {
                    cronJob = await _client.BatchV1.ReadNamespacedCronJobAsync(appName, namespaceName, cancellationToken: ct);
                }
                catch (HttpOperationException) { }
            }

            if (deployment == null && statefulSet == null && daemonSet == null && cronJob == null)
            {
                try
                {
                    job = await _client.BatchV1.ReadNamespacedJobAsync(appName, namespaceName, cancellationToken: ct);
                }
                catch (HttpOperationException) { }
            }

            if (deployment == null && statefulSet == null && daemonSet == null && cronJob == null && job == null)
            {
                try
                {
                    pod = await _client.CoreV1.ReadNamespacedPodAsync(appName, namespaceName, cancellationToken: ct);
                }
                catch (HttpOperationException) { }
            }

            if (deployment == null && statefulSet == null && daemonSet == null && cronJob == null && job == null && pod == null)
            {
                return null;
            }

            var kind = deployment != null ? "Deployment"
                : statefulSet != null ? "StatefulSet"
                : daemonSet != null ? "DaemonSet"
                : cronJob != null ? "CronJob"
                : job != null ? "Job"
                : "Pod";

            var replicas = deployment?.Spec?.Replicas
                ?? statefulSet?.Spec?.Replicas
                ?? daemonSet?.Status?.DesiredNumberScheduled
                ?? job?.Spec?.Parallelism
                ?? 1;

            var podSpec = deployment?.Spec?.Template?.Spec
                ?? statefulSet?.Spec?.Template?.Spec
                ?? daemonSet?.Spec?.Template?.Spec
                ?? cronJob?.Spec?.JobTemplate?.Spec?.Template?.Spec
                ?? job?.Spec?.Template?.Spec
                ?? pod?.Spec;

            var mainContainer = podSpec?.Containers?.FirstOrDefault();
            var image = mainContainer?.Image ?? "unknown";

            var ports = new List<K8sAppPortMapping>();
            if (mainContainer?.Ports != null)
            {
                foreach (var p in mainContainer.Ports)
                {
                    ports.Add(new K8sAppPortMapping(
                        Name: p.Name ?? "http",
                        ContainerPort: p.ContainerPort,
                        ServicePort: p.ContainerPort,
                        Protocol: p.Protocol ?? "TCP"
                    ));
                }
            }

            // Look up service
            V1Service? service = null;
            try
            {
                service = await _client.CoreV1.ReadNamespacedServiceAsync(appName, namespaceName, cancellationToken: ct);
            }
            catch (HttpOperationException) { }

            if (service?.Spec?.Ports != null)
            {
                for (int i = 0; i < service.Spec.Ports.Count; i++)
                {
                    var sp = service.Spec.Ports[i];
                    if (i < ports.Count)
                    {
                        ports[i] = ports[i] with { ServicePort = sp.Port };
                    }
                    else
                    {
                        ports.Add(new K8sAppPortMapping(sp.Name ?? "port", sp.TargetPort?.Value != null && int.TryParse(sp.TargetPort.Value, out var tp) ? tp : sp.Port, sp.Port, sp.Protocol ?? "TCP"));
                    }
                }
            }

            // Look up ingress
            V1Ingress? ingress = null;
            try
            {
                ingress = await _client.NetworkingV1.ReadNamespacedIngressAsync(appName, namespaceName, cancellationToken: ct);
            }
            catch (HttpOperationException) { }

            string? ingressHost = ingress?.Spec?.Rules?.FirstOrDefault()?.Host;
            string? ingressPath = ingress?.Spec?.Rules?.FirstOrDefault()?.Http?.Paths?.FirstOrDefault()?.Path;
            bool tlsEnabled = ingress?.Spec?.Tls?.Any() ?? false;

            // Env vars and EnvFrom sources
            var envVars = new List<K8sAppEnvVar>();
            var envFromList = new List<K8sAppEnvFromSource>();

            var allContainers = podSpec?.Containers ?? new List<V1Container>();
            foreach (var container in allContainers)
            {
                if (container.Env != null)
                {
                    foreach (var env in container.Env)
                    {
                        var isSecret = env.ValueFrom?.SecretKeyRef != null;
                        var secretName = env.ValueFrom?.SecretKeyRef?.Name;
                        var secretKey = env.ValueFrom?.SecretKeyRef?.Key;
                        var configMapName = env.ValueFrom?.ConfigMapKeyRef?.Name;
                        var configMapKey = env.ValueFrom?.ConfigMapKeyRef?.Key;

                        envVars.Add(new K8sAppEnvVar(
                            Key: env.Name,
                            Value: env.Value ?? string.Empty,
                            IsSecret: isSecret,
                            SecretName: secretName,
                            SecretKey: secretKey,
                            ConfigMapName: configMapName,
                            ConfigMapKey: configMapKey,
                            ContainerName: container.Name
                        ));
                    }
                }

                if (container.EnvFrom != null)
                {
                    foreach (var ef in container.EnvFrom)
                    {
                        envFromList.Add(new K8sAppEnvFromSource(
                            SecretRef: ef.SecretRef?.Name,
                            ConfigMapRef: ef.ConfigMapRef?.Name,
                            Prefix: ef.Prefix,
                            ContainerName: container.Name
                        ));
                    }
                }
            }

            // Volumes & PVCs
            var volumeMounts = new List<K8sAppVolumeMount>();
            if (mainContainer?.VolumeMounts != null && podSpec?.Volumes != null)
            {
                foreach (var vm in mainContainer.VolumeMounts)
                {
                    var vol = podSpec.Volumes.FirstOrDefault(v => v.Name == vm.Name);
                    if (vol?.PersistentVolumeClaim != null)
                    {
                        volumeMounts.Add(new K8sAppVolumeMount(
                            Name: vm.Name,
                            MountPath: vm.MountPath,
                            PvcName: vol.PersistentVolumeClaim.ClaimName
                        ));
                    }
                }
            }

            var cpuReq = mainContainer?.Resources?.Requests?.TryGetValue("cpu", out var cr) == true ? cr.Value : null;
            var cpuLim = mainContainer?.Resources?.Limits?.TryGetValue("cpu", out var cl) == true ? cl.Value : null;
            var memReq = mainContainer?.Resources?.Requests?.TryGetValue("memory", out var mr) == true ? mr.Value : null;
            var memLim = mainContainer?.Resources?.Limits?.TryGetValue("memory", out var ml) == true ? ml.Value : null;

            // Raw YAML
            var yamlParts = new List<string>();
            if (deployment != null) yamlParts.Add(k8s.KubernetesYaml.Serialize(deployment));
            if (statefulSet != null) yamlParts.Add(k8s.KubernetesYaml.Serialize(statefulSet));
            if (daemonSet != null) yamlParts.Add(k8s.KubernetesYaml.Serialize(daemonSet));
            if (cronJob != null) yamlParts.Add(k8s.KubernetesYaml.Serialize(cronJob));
            if (job != null) yamlParts.Add(k8s.KubernetesYaml.Serialize(job));
            if (pod != null) yamlParts.Add(k8s.KubernetesYaml.Serialize(pod));
            if (service != null) yamlParts.Add(k8s.KubernetesYaml.Serialize(service));
            if (ingress != null) yamlParts.Add(k8s.KubernetesYaml.Serialize(ingress));
            var rawYaml = string.Join("---\n", yamlParts);

            return new K8sAppBundleDto(
                Name: appName,
                Namespace: namespaceName,
                Kind: kind,
                Replicas: replicas,
                Image: image,
                Ports: ports,
                IngressHost: ingressHost,
                IngressPath: ingressPath,
                TlsEnabled: tlsEnabled,
                EnvironmentVariables: envVars,
                VolumeMounts: volumeMounts,
                CpuRequest: cpuReq,
                CpuLimit: cpuLim,
                MemoryRequest: memReq,
                MemoryLimit: memLim,
                RawYaml: rawYaml,
                EnvFrom: envFromList.Count > 0 ? envFromList : null
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get app bundle for '{Namespace}/{Name}'", namespaceName, appName);
            return null;
        }
    }
    
    private static void CleanMetadataForExport(V1ObjectMeta? metadata)
    {
        if (metadata == null) return;
        metadata.ManagedFields = null;
        metadata.ResourceVersion = null;
        metadata.Uid = null;
        metadata.Generation = null;
        metadata.CreationTimestamp = null;
    }

    private static (string name, string ns) ResolveResourceIdentity(V1ObjectMeta? meta, string fallbackName, string fallbackNs)
    {
        var name = !string.IsNullOrWhiteSpace(meta?.Name) ? meta.Name : fallbackName;
        var ns = !string.IsNullOrWhiteSpace(meta?.NamespaceProperty) ? meta.NamespaceProperty : fallbackNs;
        return (name, ns);
    }

    public async Task<string?> GetResourceYamlAsync(string namespaceName, string name, string? kind = null, CancellationToken ct = default)
    {
        var k = kind?.Trim().ToLowerInvariant();

        try
        {
            switch (k)
            {
                case "deployment":
                {
                    var obj = await _client.AppsV1.ReadNamespacedDeploymentAsync(name, namespaceName, cancellationToken: ct);
                    CleanMetadataForExport(obj?.Metadata);
                    if (obj != null) obj.Status = null;
                    return k8s.KubernetesYaml.Serialize(obj);
                }
                case "statefulset":
                {
                    var obj = await _client.AppsV1.ReadNamespacedStatefulSetAsync(name, namespaceName, cancellationToken: ct);
                    CleanMetadataForExport(obj?.Metadata);
                    if (obj != null) obj.Status = null;
                    return k8s.KubernetesYaml.Serialize(obj);
                }
                case "daemonset":
                {
                    var obj = await _client.AppsV1.ReadNamespacedDaemonSetAsync(name, namespaceName, cancellationToken: ct);
                    CleanMetadataForExport(obj?.Metadata);
                    if (obj != null) obj.Status = null;
                    return k8s.KubernetesYaml.Serialize(obj);
                }
                case "cronjob":
                {
                    var obj = await _client.BatchV1.ReadNamespacedCronJobAsync(name, namespaceName, cancellationToken: ct);
                    CleanMetadataForExport(obj?.Metadata);
                    if (obj != null) obj.Status = null;
                    return k8s.KubernetesYaml.Serialize(obj);
                }
                case "job":
                {
                    var obj = await _client.BatchV1.ReadNamespacedJobAsync(name, namespaceName, cancellationToken: ct);
                    CleanMetadataForExport(obj?.Metadata);
                    if (obj != null) obj.Status = null;
                    return k8s.KubernetesYaml.Serialize(obj);
                }
                case "pod":
                {
                    var obj = await _client.CoreV1.ReadNamespacedPodAsync(name, namespaceName, cancellationToken: ct);
                    CleanMetadataForExport(obj?.Metadata);
                    if (obj != null) obj.Status = null;
                    return k8s.KubernetesYaml.Serialize(obj);
                }
                case "service":
                {
                    var obj = await _client.CoreV1.ReadNamespacedServiceAsync(name, namespaceName, cancellationToken: ct);
                    CleanMetadataForExport(obj?.Metadata);
                    if (obj != null) obj.Status = null;
                    return k8s.KubernetesYaml.Serialize(obj);
                }
                case "ingress":
                {
                    var obj = await _client.NetworkingV1.ReadNamespacedIngressAsync(name, namespaceName, cancellationToken: ct);
                    CleanMetadataForExport(obj?.Metadata);
                    if (obj != null) obj.Status = null;
                    return k8s.KubernetesYaml.Serialize(obj);
                }
                case "configmap":
                {
                    var obj = await _client.CoreV1.ReadNamespacedConfigMapAsync(name, namespaceName, cancellationToken: ct);
                    CleanMetadataForExport(obj?.Metadata);
                    return k8s.KubernetesYaml.Serialize(obj);
                }
                case "secret":
                {
                    var obj = await _client.CoreV1.ReadNamespacedSecretAsync(name, namespaceName, cancellationToken: ct);
                    CleanMetadataForExport(obj?.Metadata);
                    return k8s.KubernetesYaml.Serialize(obj);
                }
                case "persistentvolumeclaim" or "pvc":
                {
                    var obj = await _client.CoreV1.ReadNamespacedPersistentVolumeClaimAsync(name, namespaceName, cancellationToken: ct);
                    CleanMetadataForExport(obj?.Metadata);
                    if (obj != null) obj.Status = null;
                    return k8s.KubernetesYaml.Serialize(obj);
                }
                case "serviceaccount":
                {
                    var obj = await _client.CoreV1.ReadNamespacedServiceAccountAsync(name, namespaceName, cancellationToken: ct);
                    CleanMetadataForExport(obj?.Metadata);
                    return k8s.KubernetesYaml.Serialize(obj);
                }
                default:
                {
                    if (string.IsNullOrEmpty(k))
                    {
                        try
                        {
                            var dep = await _client.AppsV1.ReadNamespacedDeploymentAsync(name, namespaceName, cancellationToken: ct);
                            CleanMetadataForExport(dep?.Metadata);
                            if (dep != null) dep.Status = null;
                            return k8s.KubernetesYaml.Serialize(dep);
                        }
                        catch (HttpOperationException) { }

                        try
                        {
                            var sts = await _client.AppsV1.ReadNamespacedStatefulSetAsync(name, namespaceName, cancellationToken: ct);
                            CleanMetadataForExport(sts?.Metadata);
                            if (sts != null) sts.Status = null;
                            return k8s.KubernetesYaml.Serialize(sts);
                        }
                        catch (HttpOperationException) { }

                        try
                        {
                            var ds = await _client.AppsV1.ReadNamespacedDaemonSetAsync(name, namespaceName, cancellationToken: ct);
                            CleanMetadataForExport(ds?.Metadata);
                            if (ds != null) ds.Status = null;
                            return k8s.KubernetesYaml.Serialize(ds);
                        }
                        catch (HttpOperationException) { }

                        try
                        {
                            var cj = await _client.BatchV1.ReadNamespacedCronJobAsync(name, namespaceName, cancellationToken: ct);
                            CleanMetadataForExport(cj?.Metadata);
                            if (cj != null) cj.Status = null;
                            return k8s.KubernetesYaml.Serialize(cj);
                        }
                        catch (HttpOperationException) { }

                        try
                        {
                            var job = await _client.BatchV1.ReadNamespacedJobAsync(name, namespaceName, cancellationToken: ct);
                            CleanMetadataForExport(job?.Metadata);
                            if (job != null) job.Status = null;
                            return k8s.KubernetesYaml.Serialize(job);
                        }
                        catch (HttpOperationException) { }

                        try
                        {
                            var svc = await _client.CoreV1.ReadNamespacedServiceAsync(name, namespaceName, cancellationToken: ct);
                            CleanMetadataForExport(svc?.Metadata);
                            if (svc != null) svc.Status = null;
                            return k8s.KubernetesYaml.Serialize(svc);
                        }
                        catch (HttpOperationException) { }
                    }
                    else
                    {
                        try
                        {
                            var crds = await _client.ApiextensionsV1.ListCustomResourceDefinitionAsync(cancellationToken: ct);
                            var crd = crds?.Items.FirstOrDefault(c =>
                                c.Spec?.Names?.Kind?.Equals(kind, StringComparison.OrdinalIgnoreCase) == true ||
                                c.Spec?.Names?.Singular?.Equals(kind, StringComparison.OrdinalIgnoreCase) == true ||
                                c.Spec?.Names?.Plural?.Equals(kind, StringComparison.OrdinalIgnoreCase) == true ||
                                c.Spec?.Names?.ShortNames?.Any(s => s.Equals(kind, StringComparison.OrdinalIgnoreCase)) == true);

                            if (crd?.Spec != null)
                            {
                                var group = crd.Spec.Group;
                                var version = crd.Spec.Versions?.FirstOrDefault(v => v.Served)?.Name 
                                    ?? crd.Spec.Versions?.FirstOrDefault()?.Name 
                                    ?? "v1";
                                var plural = crd.Spec.Names.Plural;

                                object? customObj = crd.Spec.Scope == "Cluster"
                                    ? await _client.CustomObjects.GetClusterCustomObjectAsync(group, version, plural, name, cancellationToken: ct)
                                    : await _client.CustomObjects.GetNamespacedCustomObjectAsync(group, version, namespaceName, plural, name, cancellationToken: ct);

                                if (customObj != null)
                                {
                                    var json = System.Text.Json.JsonSerializer.Serialize(customObj);
                                    var jsonNode = System.Text.Json.Nodes.JsonNode.Parse(json);
                                    if (jsonNode is System.Text.Json.Nodes.JsonObject rootObj)
                                    {
                                        if (rootObj["metadata"] is System.Text.Json.Nodes.JsonObject meta)
                                        {
                                            meta.Remove("managedFields");
                                            meta.Remove("resourceVersion");
                                            meta.Remove("uid");
                                            meta.Remove("generation");
                                            meta.Remove("creationTimestamp");
                                        }
                                        rootObj.Remove("status");
                                        var cleanJson = rootObj.ToJsonString();
                                        var yamlObj = k8s.KubernetesYaml.Deserialize<object>(cleanJson);
                                        return k8s.KubernetesYaml.Serialize(yamlObj);
                                    }
                                    using var jsonDoc = System.Text.Json.JsonDocument.Parse(json);
                                    return k8s.KubernetesYaml.Serialize(jsonDoc.RootElement);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Failed custom resource lookup for {Kind}/{Name}", kind, name);
                        }
                    }
                    return null;
                }
            }
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get resource YAML for {Kind}/{Name} in {Namespace}", kind, name, namespaceName);
            return null;
        }
    }

    public async Task<K8sApplyResultDto> ApplyManifestYamlAsync(string yamlContent, bool dryRun = false, CancellationToken ct = default)
    {
        var affected = new List<string>();
        var warnings = new List<string>();
        try
        {
            var docs = Regex.Split(yamlContent.Replace("\r\n", "\n"), @"^---\s*$", RegexOptions.Multiline)
                .Select(d => d.Trim())
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .ToList();

            var dryRunOption = dryRun ? "All" : null;

            foreach (var doc in docs)
            {
                var kindMatch = Regex.Match(doc, @"(?<![a-zA-Z0-9\-_./])kind:\s*['""]?([A-Za-z0-9]+)['""]?");
                if (!kindMatch.Success) continue;
                var kind = kindMatch.Groups[1].Value;

                var apiVersionMatch = Regex.Match(doc, @"(?<![a-zA-Z0-9\-_./])apiVersion:\s*['""]?([A-Za-z0-9\-./]+)['""]?");
                string? specifiedGroup = null;
                string? specifiedVersion = null;
                if (apiVersionMatch.Success)
                {
                    var rawApi = apiVersionMatch.Groups[1].Value.Trim();
                    var slashIdx = rawApi.IndexOf('/');
                    if (slashIdx > 0)
                    {
                        specifiedGroup = rawApi[..slashIdx];
                        specifiedVersion = rawApi[(slashIdx + 1)..];
                    }
                    else
                    {
                        specifiedVersion = rawApi;
                    }
                }

                var metadataMatch = Regex.Match(doc, @"metadata:\s*\n((?:[ \t]+[^\n]*\n?)+)", RegexOptions.Multiline);
                var fallbackName = "unknown";
                var fallbackNs = "default";
                if (metadataMatch.Success)
                {
                    var metaBlock = metadataMatch.Groups[1].Value;
                    var nameField = Regex.Match(metaBlock, @"^[ \t]+name:\s*['""]?([A-Za-z0-9\-.]+)['""]?", RegexOptions.Multiline);
                    if (nameField.Success) fallbackName = nameField.Groups[1].Value;
                    var nsField = Regex.Match(metaBlock, @"^[ \t]+namespace:\s*['""]?([A-Za-z0-9\-.]+)['""]?", RegexOptions.Multiline);
                    if (nsField.Success) fallbackNs = nsField.Groups[1].Value;
                }
                else
                {
                    var nameMatch = Regex.Match(doc, @"(?<![a-zA-Z0-9\-_./])name:\s*['""]?([A-Za-z0-9\-.]+)['""]?");
                    if (nameMatch.Success) fallbackName = nameMatch.Groups[1].Value;
                    var nsMatch = Regex.Match(doc, @"(?<![a-zA-Z0-9\-_./])namespace:\s*['""]?([A-Za-z0-9\-.]+)['""]?");
                    if (nsMatch.Success) fallbackNs = nsMatch.Groups[1].Value;
                }

                switch (kind.ToLowerInvariant())
                {
                    case "deployment":
                        var dep = k8s.KubernetesYaml.Deserialize<V1Deployment>(doc);
                        if (dep == null) continue;
                        var (depName, depNs) = ResolveResourceIdentity(dep.Metadata, fallbackName, fallbackNs);
                        dep.Metadata ??= new V1ObjectMeta();
                        dep.Metadata.Name = depName;
                        dep.Metadata.NamespaceProperty = depNs;
                        try
                        {
                            await _client.AppsV1.CreateNamespacedDeploymentAsync(dep, depNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"Deployment/{depName} (created)");
                        }
                        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
                        {
                            var existing = await _client.AppsV1.ReadNamespacedDeploymentAsync(depName, depNs, cancellationToken: ct);
                            dep.Metadata.ResourceVersion = existing?.Metadata?.ResourceVersion;
                            dep.Status = null;
                            await _client.AppsV1.ReplaceNamespacedDeploymentAsync(dep, depName, depNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"Deployment/{depName} (updated)");
                        }
                        break;

                    case "statefulset":
                        var ss = k8s.KubernetesYaml.Deserialize<V1StatefulSet>(doc);
                        if (ss == null) continue;
                        var (ssName, ssNs) = ResolveResourceIdentity(ss.Metadata, fallbackName, fallbackNs);
                        ss.Metadata ??= new V1ObjectMeta();
                        ss.Metadata.Name = ssName;
                        ss.Metadata.NamespaceProperty = ssNs;
                        try
                        {
                            await _client.AppsV1.CreateNamespacedStatefulSetAsync(ss, ssNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"StatefulSet/{ssName} (created)");
                        }
                        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
                        {
                            var existing = await _client.AppsV1.ReadNamespacedStatefulSetAsync(ssName, ssNs, cancellationToken: ct);
                            ss.Metadata.ResourceVersion = existing?.Metadata?.ResourceVersion;
                            ss.Status = null;
                            await _client.AppsV1.ReplaceNamespacedStatefulSetAsync(ss, ssName, ssNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"StatefulSet/{ssName} (updated)");
                        }
                        break;

                    case "service":
                        var svc = k8s.KubernetesYaml.Deserialize<V1Service>(doc);
                        if (svc == null) continue;
                        var (svcName, svcNs) = ResolveResourceIdentity(svc.Metadata, fallbackName, fallbackNs);
                        svc.Metadata ??= new V1ObjectMeta();
                        svc.Metadata.Name = svcName;
                        svc.Metadata.NamespaceProperty = svcNs;
                        try
                        {
                            await _client.CoreV1.CreateNamespacedServiceAsync(svc, svcNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"Service/{svcName} (created)");
                        }
                        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
                        {
                            var existing = await _client.CoreV1.ReadNamespacedServiceAsync(svcName, svcNs, cancellationToken: ct);
                            svc.Metadata.ResourceVersion = existing?.Metadata?.ResourceVersion;
                            if (svc.Spec != null && existing?.Spec != null)
                            {
                                svc.Spec.ClusterIP = existing.Spec.ClusterIP;
                                if (existing.Spec.ClusterIPs != null && existing.Spec.ClusterIPs.Count > 0)
                                {
                                    svc.Spec.ClusterIPs = existing.Spec.ClusterIPs;
                                }
                            }
                            svc.Status = null;
                            try
                            {
                                var patch = new V1Patch(k8s.KubernetesJson.Serialize(svc), V1Patch.PatchType.MergePatch);
                                await _client.CoreV1.PatchNamespacedServiceAsync(patch, svcName, svcNs, dryRun: dryRunOption, cancellationToken: ct);
                                affected.Add($"Service/{svcName} (patched)");
                            }
                            catch (Exception)
                            {
                                await _client.CoreV1.ReplaceNamespacedServiceAsync(svc, svcName, svcNs, dryRun: dryRunOption, cancellationToken: ct);
                                affected.Add($"Service/{svcName} (updated)");
                            }
                        }
                        break;

                    case "ingress":
                        var ing = k8s.KubernetesYaml.Deserialize<V1Ingress>(doc);
                        if (ing == null) continue;
                        var (ingName, ingNs) = ResolveResourceIdentity(ing.Metadata, fallbackName, fallbackNs);
                        ing.Metadata ??= new V1ObjectMeta();
                        ing.Metadata.Name = ingName;
                        ing.Metadata.NamespaceProperty = ingNs;
                        try
                        {
                            await _client.NetworkingV1.CreateNamespacedIngressAsync(ing, ingNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"Ingress/{ingName} (created)");
                        }
                        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
                        {
                            var existing = await _client.NetworkingV1.ReadNamespacedIngressAsync(ingName, ingNs, cancellationToken: ct);
                            ing.Metadata.ResourceVersion = existing?.Metadata?.ResourceVersion;
                            ing.Status = null;
                            await _client.NetworkingV1.ReplaceNamespacedIngressAsync(ing, ingName, ingNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"Ingress/{ingName} (updated)");
                        }
                        break;

                    case "persistentvolumeclaim":
                        var pvc = k8s.KubernetesYaml.Deserialize<V1PersistentVolumeClaim>(doc);
                        if (pvc == null) continue;
                        var (pvcName, pvcNs) = ResolveResourceIdentity(pvc.Metadata, fallbackName, fallbackNs);
                        pvc.Metadata ??= new V1ObjectMeta();
                        pvc.Metadata.Name = pvcName;
                        pvc.Metadata.NamespaceProperty = pvcNs;
                        try
                        {
                            await _client.CoreV1.CreateNamespacedPersistentVolumeClaimAsync(pvc, pvcNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"PersistentVolumeClaim/{pvcName} (created)");
                        }
                        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
                        {
                            affected.Add($"PersistentVolumeClaim/{pvcName} (unchanged)");
                        }
                        break;

                    case "secret":
                        var sec = k8s.KubernetesYaml.Deserialize<V1Secret>(doc);
                        if (sec == null) continue;
                        var (secName, secNs) = ResolveResourceIdentity(sec.Metadata, fallbackName, fallbackNs);
                        sec.Metadata ??= new V1ObjectMeta();
                        sec.Metadata.Name = secName;
                        sec.Metadata.NamespaceProperty = secNs;
                        try
                        {
                            await _client.CoreV1.CreateNamespacedSecretAsync(sec, secNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"Secret/{secName} (created)");
                        }
                        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
                        {
                            var existing = await _client.CoreV1.ReadNamespacedSecretAsync(secName, secNs, cancellationToken: ct);
                            sec.Metadata.ResourceVersion = existing?.Metadata?.ResourceVersion;
                            await _client.CoreV1.ReplaceNamespacedSecretAsync(sec, secName, secNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"Secret/{secName} (updated)");
                        }
                        break;

                    case "configmap":
                        var cm = k8s.KubernetesYaml.Deserialize<V1ConfigMap>(doc);
                        if (cm == null) continue;
                        var (cmName, cmNs) = ResolveResourceIdentity(cm.Metadata, fallbackName, fallbackNs);
                        cm.Metadata ??= new V1ObjectMeta();
                        cm.Metadata.Name = cmName;
                        cm.Metadata.NamespaceProperty = cmNs;
                        try
                        {
                            await _client.CoreV1.CreateNamespacedConfigMapAsync(cm, cmNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"ConfigMap/{cmName} (created)");
                        }
                        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
                        {
                            var existing = await _client.CoreV1.ReadNamespacedConfigMapAsync(cmName, cmNs, cancellationToken: ct);
                            cm.Metadata.ResourceVersion = existing?.Metadata?.ResourceVersion;
                            await _client.CoreV1.ReplaceNamespacedConfigMapAsync(cm, cmName, cmNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"ConfigMap/{cmName} (updated)");
                        }
                        break;

                    case "daemonset":
                        var ds = k8s.KubernetesYaml.Deserialize<V1DaemonSet>(doc);
                        if (ds == null) continue;
                        var (dsName, dsNs) = ResolveResourceIdentity(ds.Metadata, fallbackName, fallbackNs);
                        ds.Metadata ??= new V1ObjectMeta();
                        ds.Metadata.Name = dsName;
                        ds.Metadata.NamespaceProperty = dsNs;
                        try
                        {
                            await _client.AppsV1.CreateNamespacedDaemonSetAsync(ds, dsNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"DaemonSet/{dsName} (created)");
                        }
                        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
                        {
                            var existing = await _client.AppsV1.ReadNamespacedDaemonSetAsync(dsName, dsNs, cancellationToken: ct);
                            ds.Metadata.ResourceVersion = existing?.Metadata?.ResourceVersion;
                            ds.Status = null;
                            await _client.AppsV1.ReplaceNamespacedDaemonSetAsync(ds, dsName, dsNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"DaemonSet/{dsName} (updated)");
                        }
                        break;

                    case "serviceaccount":
                        var sa = k8s.KubernetesYaml.Deserialize<V1ServiceAccount>(doc);
                        if (sa == null) continue;
                        var (saName, saNs) = ResolveResourceIdentity(sa.Metadata, fallbackName, fallbackNs);
                        sa.Metadata ??= new V1ObjectMeta();
                        sa.Metadata.Name = saName;
                        sa.Metadata.NamespaceProperty = saNs;
                        try
                        {
                            await _client.CoreV1.CreateNamespacedServiceAccountAsync(sa, saNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"ServiceAccount/{saName} (created)");
                        }
                        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
                        {
                            var existing = await _client.CoreV1.ReadNamespacedServiceAccountAsync(saName, saNs, cancellationToken: ct);
                            sa.Metadata.ResourceVersion = existing?.Metadata?.ResourceVersion;
                            await _client.CoreV1.ReplaceNamespacedServiceAccountAsync(sa, saName, saNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"ServiceAccount/{saName} (updated)");
                        }
                        break;

                    case "job":
                        var job = k8s.KubernetesYaml.Deserialize<V1Job>(doc);
                        if (job == null) continue;
                        var (jobName, jobNs) = ResolveResourceIdentity(job.Metadata, fallbackName, fallbackNs);
                        job.Metadata ??= new V1ObjectMeta();
                        job.Metadata.Name = jobName;
                        job.Metadata.NamespaceProperty = jobNs;
                        try
                        {
                            await _client.BatchV1.CreateNamespacedJobAsync(job, jobNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"Job/{jobName} (created)");
                        }
                        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
                        {
                            affected.Add($"Job/{jobName} (already exists)");
                        }
                        break;

                    case "cronjob":
                        var cj = k8s.KubernetesYaml.Deserialize<V1CronJob>(doc);
                        if (cj == null) continue;
                        var (cjName, cjNs) = ResolveResourceIdentity(cj.Metadata, fallbackName, fallbackNs);
                        cj.Metadata ??= new V1ObjectMeta();
                        cj.Metadata.Name = cjName;
                        cj.Metadata.NamespaceProperty = cjNs;
                        try
                        {
                            await _client.BatchV1.CreateNamespacedCronJobAsync(cj, cjNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"CronJob/{cjName} (created)");
                        }
                        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
                        {
                            var existing = await _client.BatchV1.ReadNamespacedCronJobAsync(cjName, cjNs, cancellationToken: ct);
                            cj.Metadata.ResourceVersion = existing?.Metadata?.ResourceVersion;
                            cj.Status = null;
                            await _client.BatchV1.ReplaceNamespacedCronJobAsync(cj, cjName, cjNs, dryRun: dryRunOption, cancellationToken: ct);
                            affected.Add($"CronJob/{cjName} (updated)");
                        }
                        break;

                    default:
                        try
                        {
                            var crds = await _client.ApiextensionsV1.ListCustomResourceDefinitionAsync(cancellationToken: ct);
                            var crd = crds?.Items.FirstOrDefault(c =>
                                (specifiedGroup == null || c.Spec?.Group?.Equals(specifiedGroup, StringComparison.OrdinalIgnoreCase) == true) &&
                                (c.Spec?.Names?.Kind?.Equals(kind, StringComparison.OrdinalIgnoreCase) == true ||
                                 c.Spec?.Names?.Singular?.Equals(kind, StringComparison.OrdinalIgnoreCase) == true ||
                                 c.Spec?.Names?.Plural?.Equals(kind, StringComparison.OrdinalIgnoreCase) == true))
                                ?? crds?.Items.FirstOrDefault(c =>
                                c.Spec?.Names?.Kind?.Equals(kind, StringComparison.OrdinalIgnoreCase) == true ||
                                c.Spec?.Names?.Singular?.Equals(kind, StringComparison.OrdinalIgnoreCase) == true ||
                                c.Spec?.Names?.Plural?.Equals(kind, StringComparison.OrdinalIgnoreCase) == true ||
                                c.Spec?.Names?.ShortNames?.Any(s => s.Equals(kind, StringComparison.OrdinalIgnoreCase)) == true);

                            if (crd?.Spec != null)
                            {
                                var group = crd.Spec.Group;
                                var version = (specifiedVersion != null && crd.Spec.Versions?.Any(v => v.Name.Equals(specifiedVersion, StringComparison.OrdinalIgnoreCase)) == true)
                                    ? specifiedVersion
                                    : (crd.Spec.Versions?.FirstOrDefault(v => v.Served)?.Name ?? crd.Spec.Versions?.FirstOrDefault()?.Name ?? "v1");
                                var plural = crd.Spec.Names.Plural;
                                var isClusterScoped = crd.Spec.Scope == "Cluster";

                                var parsedObj = k8s.KubernetesYaml.Deserialize<object>(doc);
                                var rawJson = System.Text.Json.JsonSerializer.Serialize(parsedObj);

                                try
                                {
                                    if (isClusterScoped)
                                    {
                                        await _client.CustomObjects.CreateClusterCustomObjectAsync(parsedObj, group, version, plural, dryRun: dryRunOption, cancellationToken: ct);
                                    }
                                    else
                                    {
                                        await _client.CustomObjects.CreateNamespacedCustomObjectAsync(parsedObj, group, version, fallbackNs, plural, dryRun: dryRunOption, cancellationToken: ct);
                                    }
                                    affected.Add($"{kind}/{fallbackName} (created)");
                                }
                                catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
                                {
                                    // Fetch existing resource to extract its resourceVersion
                                    string? existingRv = null;
                                    try
                                    {
                                        var existingObj = isClusterScoped
                                            ? await _client.CustomObjects.GetClusterCustomObjectAsync(group, version, plural, fallbackName, cancellationToken: ct)
                                            : await _client.CustomObjects.GetNamespacedCustomObjectAsync(group, version, fallbackNs, plural, fallbackName, cancellationToken: ct);

                                        if (existingObj is JsonElement existingJson &&
                                            existingJson.TryGetProperty("metadata", out var metaProp) &&
                                            metaProp.TryGetProperty("resourceVersion", out var rvProp))
                                        {
                                            existingRv = rvProp.GetString();
                                        }
                                    }
                                    catch (Exception getEx)
                                    {
                                        _logger.LogDebug(getEx, "Could not fetch existing {Kind}/{Name} on conflict", kind, fallbackName);
                                    }

                                    bool updated = false;
                                    try
                                    {
                                        var patch = new V1Patch(rawJson, V1Patch.PatchType.MergePatch);
                                        if (isClusterScoped)
                                        {
                                            await _client.CustomObjects.PatchClusterCustomObjectAsync(patch, group, version, plural, fallbackName, dryRun: dryRunOption, cancellationToken: ct);
                                        }
                                        else
                                        {
                                            await _client.CustomObjects.PatchNamespacedCustomObjectAsync(patch, group, version, fallbackNs, plural, fallbackName, dryRun: dryRunOption, cancellationToken: ct);
                                        }
                                        affected.Add($"{kind}/{fallbackName} (patched)");
                                        updated = true;
                                    }
                                    catch (Exception patchEx)
                                    {
                                        _logger.LogDebug(patchEx, "MergePatch failed for {Kind}/{Name}, attempting Replace", kind, fallbackName);
                                    }

                                    if (!updated)
                                    {
                                        var jsonNode = System.Text.Json.Nodes.JsonNode.Parse(rawJson);
                                        if (jsonNode is System.Text.Json.Nodes.JsonObject rootObj)
                                        {
                                            var metaNode = rootObj["metadata"] as System.Text.Json.Nodes.JsonObject;
                                            if (metaNode == null)
                                            {
                                                metaNode = new System.Text.Json.Nodes.JsonObject();
                                                rootObj["metadata"] = metaNode;
                                            }
                                            if (!string.IsNullOrWhiteSpace(existingRv))
                                            {
                                                metaNode["resourceVersion"] = existingRv;
                                            }
                                            rootObj.Remove("status");

                                            if (isClusterScoped)
                                            {
                                                await _client.CustomObjects.ReplaceClusterCustomObjectAsync(rootObj, group, version, plural, fallbackName, dryRun: dryRunOption, cancellationToken: ct);
                                            }
                                            else
                                            {
                                                await _client.CustomObjects.ReplaceNamespacedCustomObjectAsync(rootObj, group, version, fallbackNs, plural, fallbackName, dryRun: dryRunOption, cancellationToken: ct);
                                            }
                                            affected.Add($"{kind}/{fallbackName} (updated)");
                                        }
                                    }
                                }
                            }
                            else
                            {
                                warnings.Add($"Resource kind '{kind}' (apiVersion: '{apiVersionMatch.Groups[1].Value}') skipped: CRD not found on cluster.");
                            }
                        }
                        catch (Exception crdEx)
                        {
                            warnings.Add($"Failed to apply custom resource {kind}/{fallbackName}: {crdEx.Message}");
                        }
                        break;
                }
            }

            var isSuccess = affected.Count > 0 || (docs.Count == 0 && warnings.Count == 0);
            var msg = dryRun
                ? (affected.Count > 0
                    ? $"Dry run completed successfully for {affected.Count} resource(s)."
                    : (warnings.Count > 0
                        ? $"Dry run failed: 0 resource(s) matched. {string.Join("; ", warnings)}"
                        : "Dry run completed: no resources found in manifest."))
                : (affected.Count > 0
                    ? $"Applied successfully: {affected.Count} resource(s) processed."
                    : (warnings.Count > 0
                        ? $"Apply failed: 0 resource(s) processed. {string.Join("; ", warnings)}"
                        : "No resources found in manifest."));

            return new K8sApplyResultDto(isSuccess, msg, affected, warnings);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to apply manifest YAML");
            return new K8sApplyResultDto(false, $"Failed to apply manifest: {ex.Message}", affected, warnings);
        }
    }

    public async Task<bool> DeleteAppBundleAsync(string namespaceName, string appName, K8sDeleteOptionsDto options, CancellationToken ct = default)
    {
        _logger.LogInformation("Cascading deleting app bundle '{Namespace}/{Name}' with options {@Options}", namespaceName, appName, options);
        try
        {
            if (options.DeleteWorkload)
            {
                try { await _client.AppsV1.DeleteNamespacedDeploymentAsync(appName, namespaceName, cancellationToken: ct); } catch (HttpOperationException) { }
                try { await _client.AppsV1.DeleteNamespacedStatefulSetAsync(appName, namespaceName, cancellationToken: ct); } catch (HttpOperationException) { }
                try { await _client.AppsV1.DeleteNamespacedDaemonSetAsync(appName, namespaceName, cancellationToken: ct); } catch (HttpOperationException) { }
            }

            if (options.DeleteService)
            {
                try { await _client.CoreV1.DeleteNamespacedServiceAsync(appName, namespaceName, cancellationToken: ct); } catch (HttpOperationException) { }
            }

            if (options.DeleteIngress)
            {
                try { await _client.NetworkingV1.DeleteNamespacedIngressAsync(appName, namespaceName, cancellationToken: ct); } catch (HttpOperationException) { }
            }

            if (options.DeletePvc)
            {
                var pvcs = await _client.CoreV1.ListNamespacedPersistentVolumeClaimAsync(namespaceName, cancellationToken: ct);
                var prefix = $"{appName}-";
                var matchingPvcs = pvcs.Items.Where(p => (p.Metadata?.Name?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ?? false) ||
                                                         string.Equals(p.Metadata?.Name, appName, StringComparison.OrdinalIgnoreCase)).ToList();

                foreach (var pvc in matchingPvcs)
                {
                    if (pvc.Metadata?.Name != null)
                    {
                        try { await _client.CoreV1.DeleteNamespacedPersistentVolumeClaimAsync(pvc.Metadata.Name, namespaceName, cancellationToken: ct); } catch (HttpOperationException) { }
                    }
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to cascading delete app bundle '{Namespace}/{Name}'", namespaceName, appName);
            return false;
        }
    }

    public async Task<List<K8sServiceSummaryDto>> ListServicesAsync(string? namespaceName = null, CancellationToken ct = default)
    {
        var result = new List<K8sServiceSummaryDto>();
        try
        {
            var services = string.IsNullOrWhiteSpace(namespaceName)
                ? await _client.CoreV1.ListServiceForAllNamespacesAsync(cancellationToken: ct)
                : await _client.CoreV1.ListNamespacedServiceAsync(namespaceName, cancellationToken: ct);

            if (services?.Items == null) return result;

            var endpointsMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var endpoints = string.IsNullOrWhiteSpace(namespaceName)
                    ? await _client.CoreV1.ListEndpointsForAllNamespacesAsync(cancellationToken: ct)
                    : await _client.CoreV1.ListNamespacedEndpointsAsync(namespaceName, cancellationToken: ct);

                if (endpoints?.Items != null)
                {
                    foreach (var ep in endpoints.Items)
                    {
                        var key = $"{ep.Metadata?.NamespaceProperty ?? "default"}/{ep.Metadata?.Name ?? ""}";
                        var readyCount = ep.Subsets?.Sum(s => s.Addresses?.Count ?? 0) ?? 0;
                        endpointsMap[key] = readyCount;
                    }
                }
            }
            catch
            {
                // Graceful fallback if endpoints query is restricted
            }

            foreach (var svc in services.Items)
            {
                var ns = svc.Metadata?.NamespaceProperty ?? "default";
                var svcName = svc.Metadata?.Name ?? string.Empty;
                var svcKey = $"{ns}/{svcName}";
                var epCount = endpointsMap.TryGetValue(svcKey, out var ec) ? ec : 0;

                var ports = svc.Spec?.Ports?.Select(p => new K8sServicePortDto(
                    Name: p.Name,
                    Port: p.Port,
                    TargetPort: p.TargetPort?.Value,
                    Protocol: p.Protocol ?? "TCP",
                    NodePort: p.NodePort
                )).ToList() ?? new List<K8sServicePortDto>();

                var externalIps = new List<string>();
                if (svc.Spec?.ExternalIPs != null)
                {
                    externalIps.AddRange(svc.Spec.ExternalIPs);
                }
                if (svc.Status?.LoadBalancer?.Ingress != null)
                {
                    foreach (var ing in svc.Status.LoadBalancer.Ingress)
                    {
                        if (!string.IsNullOrWhiteSpace(ing.Ip)) externalIps.Add(ing.Ip);
                        else if (!string.IsNullOrWhiteSpace(ing.Hostname)) externalIps.Add(ing.Hostname);
                    }
                }

                var selector = svc.Spec?.Selector != null
                    ? new Dictionary<string, string>(svc.Spec.Selector)
                    : null;

                result.Add(new K8sServiceSummaryDto(
                    Name: svcName,
                    Namespace: ns,
                    Type: svc.Spec?.Type ?? "ClusterIP",
                    ClusterIp: svc.Spec?.ClusterIP,
                    ExternalIps: externalIps.Count > 0 ? externalIps.Distinct().ToList() : null,
                    Ports: ports,
                    Selector: selector,
                    EndpointsCount: epCount,
                    CreationTimestamp: svc.Metadata?.CreationTimestamp
                ));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list Kubernetes services for namespace '{Namespace}'", namespaceName ?? "all");
        }

        return result;
    }

    public async Task<K8sServiceDetailDto?> GetServiceAsync(string namespaceName, string serviceName, CancellationToken ct = default)
    {
        try
        {
            var svc = await _client.CoreV1.ReadNamespacedServiceAsync(serviceName, namespaceName, cancellationToken: ct);
            if (svc == null) return null;

            int epCount = 0;
            try
            {
                var ep = await _client.CoreV1.ReadNamespacedEndpointsAsync(serviceName, namespaceName, cancellationToken: ct);
                epCount = ep?.Subsets?.Sum(s => s.Addresses?.Count ?? 0) ?? 0;
            }
            catch
            {
                // Graceful fallback if endpoints cannot be queried
            }

            var ports = svc.Spec?.Ports?.Select(p => new K8sServicePortDto(
                Name: p.Name,
                Port: p.Port,
                TargetPort: p.TargetPort?.Value,
                Protocol: p.Protocol ?? "TCP",
                NodePort: p.NodePort
            )).ToList() ?? new List<K8sServicePortDto>();

            var externalIps = new List<string>();
            if (svc.Spec?.ExternalIPs != null)
            {
                externalIps.AddRange(svc.Spec.ExternalIPs);
            }
            if (svc.Status?.LoadBalancer?.Ingress != null)
            {
                foreach (var ing in svc.Status.LoadBalancer.Ingress)
                {
                    if (!string.IsNullOrWhiteSpace(ing.Ip)) externalIps.Add(ing.Ip);
                    else if (!string.IsNullOrWhiteSpace(ing.Hostname)) externalIps.Add(ing.Hostname);
                }
            }

            var selector = svc.Spec?.Selector != null ? new Dictionary<string, string>(svc.Spec.Selector) : null;
            var annotations = svc.Metadata?.Annotations != null ? new Dictionary<string, string>(svc.Metadata.Annotations) : null;
            var labels = svc.Metadata?.Labels != null ? new Dictionary<string, string>(svc.Metadata.Labels) : null;

            var exportSvc = k8s.KubernetesYaml.Deserialize<V1Service>(k8s.KubernetesYaml.Serialize(svc));
            CleanMetadataForExport(exportSvc?.Metadata);
            if (exportSvc != null) exportSvc.Status = null;
            var rawYaml = k8s.KubernetesYaml.Serialize(exportSvc);

            return new K8sServiceDetailDto(
                Name: svc.Metadata?.Name ?? serviceName,
                Namespace: svc.Metadata?.NamespaceProperty ?? namespaceName,
                Type: svc.Spec?.Type ?? "ClusterIP",
                ClusterIp: svc.Spec?.ClusterIP,
                ClusterIps: svc.Spec?.ClusterIPs?.ToList(),
                ExternalIps: externalIps.Count > 0 ? externalIps.Distinct().ToList() : null,
                Ports: ports,
                Selector: selector,
                Annotations: annotations,
                Labels: labels,
                EndpointsCount: epCount,
                CreationTimestamp: svc.Metadata?.CreationTimestamp,
                RawYaml: rawYaml
            );
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read Service '{Namespace}/{Name}'", namespaceName, serviceName);
            return null;
        }
    }

    public async Task<K8sResourceOperationResultDto> UpdateServiceAsync(string namespaceName, string serviceName, K8sUpdateServiceRequestDto request, CancellationToken ct = default)
    {
        try
        {
            var existing = await _client.CoreV1.ReadNamespacedServiceAsync(serviceName, namespaceName, cancellationToken: ct);
            if (existing == null)
            {
                return new K8sResourceOperationResultDto(false, $"Service '{serviceName}' not found in namespace '{namespaceName}'.", serviceName);
            }

            if (!string.IsNullOrWhiteSpace(request.RawYaml))
            {
                var updated = k8s.KubernetesYaml.Deserialize<V1Service>(request.RawYaml);
                updated.Metadata ??= new V1ObjectMeta();
                updated.Metadata.Name = serviceName;
                updated.Metadata.NamespaceProperty = namespaceName;
                updated.Metadata.ResourceVersion = existing.Metadata?.ResourceVersion;

                if (updated.Spec != null && existing.Spec != null)
                {
                    updated.Spec.ClusterIP = existing.Spec.ClusterIP;
                    if (existing.Spec.ClusterIPs != null && existing.Spec.ClusterIPs.Count > 0)
                    {
                        updated.Spec.ClusterIPs = existing.Spec.ClusterIPs;
                    }
                }
                updated.Status = null;

                try
                {
                    await _client.CoreV1.ReplaceNamespacedServiceAsync(updated, serviceName, namespaceName, cancellationToken: ct);
                }
                catch (Exception)
                {
                    var patch = new V1Patch(k8s.KubernetesJson.Serialize(updated), V1Patch.PatchType.MergePatch);
                    await _client.CoreV1.PatchNamespacedServiceAsync(patch, serviceName, namespaceName, cancellationToken: ct);
                }

                return new K8sResourceOperationResultDto(true, $"Service '{serviceName}' updated successfully.", serviceName);
            }
            else
            {
                existing.Spec ??= new V1ServiceSpec();

                if (!string.IsNullOrWhiteSpace(request.Type))
                {
                    existing.Spec.Type = request.Type;
                }

                if (request.Ports != null)
                {
                    existing.Spec.Ports = request.Ports.Select(p => new V1ServicePort
                    {
                        Name = p.Name,
                        Port = p.Port,
                        TargetPort = !string.IsNullOrWhiteSpace(p.TargetPort) ? new IntstrIntOrString(p.TargetPort) : null,
                        Protocol = p.Protocol ?? "TCP",
                        NodePort = p.NodePort
                    }).ToList();
                }

                if (request.Selector != null)
                {
                    existing.Spec.Selector = request.Selector;
                }

                if (request.Annotations != null)
                {
                    existing.Metadata ??= new V1ObjectMeta();
                    existing.Metadata.Annotations = request.Annotations;
                }

                if (request.Labels != null)
                {
                    existing.Metadata ??= new V1ObjectMeta();
                    existing.Metadata.Labels = request.Labels;
                }

                existing.Status = null;

                try
                {
                    await _client.CoreV1.ReplaceNamespacedServiceAsync(existing, serviceName, namespaceName, cancellationToken: ct);
                }
                catch (Exception)
                {
                    var patch = new V1Patch(k8s.KubernetesJson.Serialize(existing), V1Patch.PatchType.MergePatch);
                    await _client.CoreV1.PatchNamespacedServiceAsync(patch, serviceName, namespaceName, cancellationToken: ct);
                }

                return new K8sResourceOperationResultDto(true, $"Service '{serviceName}' updated successfully.", serviceName);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update Service '{Namespace}/{Name}'", namespaceName, serviceName);
            return new K8sResourceOperationResultDto(false, $"Failed to update Service: {ex.Message}", serviceName);
        }
    }

    public async Task<List<K8sIngressSummaryDto>> ListIngressesAsync(string? namespaceName = null, CancellationToken ct = default)
    {
        var result = new List<K8sIngressSummaryDto>();
        try
        {
            var ingresses = string.IsNullOrWhiteSpace(namespaceName)
                ? await _client.NetworkingV1.ListIngressForAllNamespacesAsync(cancellationToken: ct)
                : await _client.NetworkingV1.ListNamespacedIngressAsync(namespaceName, cancellationToken: ct);

            if (ingresses?.Items == null) return result;

            var endpointsMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var endpoints = string.IsNullOrWhiteSpace(namespaceName)
                    ? await _client.CoreV1.ListEndpointsForAllNamespacesAsync(cancellationToken: ct)
                    : await _client.CoreV1.ListNamespacedEndpointsAsync(namespaceName, cancellationToken: ct);

                if (endpoints?.Items != null)
                {
                    foreach (var ep in endpoints.Items)
                    {
                        var key = $"{ep.Metadata?.NamespaceProperty ?? "default"}/{ep.Metadata?.Name ?? ""}";
                        var readyCount = ep.Subsets?.Sum(s => s.Addresses?.Count ?? 0) ?? 0;
                        endpointsMap[key] = readyCount;
                    }
                }
            }
            catch
            {
                // Graceful fallback if endpoints query is restricted
            }

            foreach (var ing in ingresses.Items)
            {
                var hosts = new List<string>();
                var paths = new List<K8sIngressRulePathDto>();
                var ingNs = ing.Metadata?.NamespaceProperty ?? "default";
                if (ing.Spec?.Rules != null)
                {
                    foreach (var rule in ing.Spec.Rules)
                    {
                        if (!string.IsNullOrWhiteSpace(rule.Host)) hosts.Add(rule.Host);
                        if (rule.Http?.Paths != null)
                        {
                            foreach (var p in rule.Http.Paths)
                            {
                                var svcName = p.Backend?.Service?.Name ?? "unknown";
                                var svcKey = $"{ingNs}/{svcName}";
                                var epCount = endpointsMap.TryGetValue(svcKey, out var ec) ? ec : 0;

                                paths.Add(new K8sIngressRulePathDto(
                                    Path: p.Path ?? "/",
                                    PathType: p.PathType ?? "Prefix",
                                    ServiceName: svcName,
                                    ServicePort: p.Backend?.Service?.Port?.Number ?? 80,
                                    EndpointsCount: epCount
                                ));
                            }
                        }
                    }
                }

                var tlsHosts = ing.Spec?.Tls?.SelectMany(t => t.Hosts ?? new List<string>()).Distinct().ToList() ?? new List<string>();
                var annotations = ing.Metadata?.Annotations != null ? new Dictionary<string, string>(ing.Metadata.Annotations) : new Dictionary<string, string>();

                result.Add(new K8sIngressSummaryDto(
                    Name: ing.Metadata?.Name ?? string.Empty,
                    Namespace: ing.Metadata?.NamespaceProperty ?? "default",
                    IngressClass: ing.Spec?.IngressClassName ?? annotations.GetValueOrDefault("kubernetes.io/ingress.class"),
                    Hosts: hosts,
                    Paths: paths,
                    TlsHosts: tlsHosts,
                    Annotations: annotations,
                    CreationTimestamp: ing.Metadata?.CreationTimestamp
                ));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list Ingresses");
        }

        return result;
    }

    public async Task<K8sIngressDetailDto?> GetIngressAsync(string namespaceName, string ingressName, CancellationToken ct = default)
    {
        try
        {
            var ing = await _client.NetworkingV1.ReadNamespacedIngressAsync(ingressName, namespaceName, cancellationToken: ct);
            if (ing == null) return null;

            var hosts = new List<string>();
            var paths = new List<K8sIngressRulePathDto>();
            if (ing.Spec?.Rules != null)
            {
                foreach (var rule in ing.Spec.Rules)
                {
                    if (!string.IsNullOrWhiteSpace(rule.Host)) hosts.Add(rule.Host);
                    if (rule.Http?.Paths != null)
                    {
                        foreach (var p in rule.Http.Paths)
                        {
                            paths.Add(new K8sIngressRulePathDto(
                                Path: p.Path ?? "/",
                                PathType: p.PathType ?? "Prefix",
                                ServiceName: p.Backend?.Service?.Name ?? "unknown",
                                ServicePort: p.Backend?.Service?.Port?.Number ?? 80
                            ));
                        }
                    }
                }
            }

            var tlsHosts = ing.Spec?.Tls?.SelectMany(t => t.Hosts ?? new List<string>()).Distinct().ToList() ?? new List<string>();
            var tlsSecretName = ing.Spec?.Tls?.FirstOrDefault()?.SecretName;
            var annotations = ing.Metadata?.Annotations != null ? new Dictionary<string, string>(ing.Metadata.Annotations) : new Dictionary<string, string>();
            var labels = ing.Metadata?.Labels != null ? new Dictionary<string, string>(ing.Metadata.Labels) : new Dictionary<string, string>();
            var exportIng = k8s.KubernetesYaml.Deserialize<V1Ingress>(k8s.KubernetesYaml.Serialize(ing));
            CleanMetadataForExport(exportIng?.Metadata);
            if (exportIng != null) exportIng.Status = null;
            var rawYaml = k8s.KubernetesYaml.Serialize(exportIng);

            return new K8sIngressDetailDto(
                Name: ing.Metadata?.Name ?? ingressName,
                Namespace: ing.Metadata?.NamespaceProperty ?? namespaceName,
                IngressClass: ing.Spec?.IngressClassName ?? annotations.GetValueOrDefault("kubernetes.io/ingress.class"),
                Hosts: hosts,
                Paths: paths,
                TlsHosts: tlsHosts,
                TlsSecretName: tlsSecretName,
                Annotations: annotations,
                Labels: labels,
                CreationTimestamp: ing.Metadata?.CreationTimestamp,
                RawYaml: rawYaml
            );
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read Ingress '{Namespace}/{Name}'", namespaceName, ingressName);
            return null;
        }
    }

    public async Task<K8sResourceOperationResultDto> UpdateIngressAsync(string namespaceName, string ingressName, K8sUpdateIngressRequestDto request, CancellationToken ct = default)
    {
        try
        {
            var existing = await _client.NetworkingV1.ReadNamespacedIngressAsync(ingressName, namespaceName, cancellationToken: ct);
            if (existing == null)
                return new K8sResourceOperationResultDto(false, $"Ingress '{ingressName}' not found.", ingressName);

            if (!string.IsNullOrWhiteSpace(request.RawYaml))
            {
                var updated = k8s.KubernetesYaml.Deserialize<V1Ingress>(request.RawYaml);
                updated.Metadata ??= new V1ObjectMeta();
                updated.Metadata.Name = ingressName;
                updated.Metadata.NamespaceProperty = namespaceName;
                updated.Metadata.ResourceVersion = existing.Metadata?.ResourceVersion;
                updated.Status = null;

                await _client.NetworkingV1.ReplaceNamespacedIngressAsync(updated, ingressName, namespaceName, cancellationToken: ct);
                return new K8sResourceOperationResultDto(true, $"Ingress '{ingressName}' updated successfully.", ingressName);
            }
            else
            {

                existing.Spec ??= new V1IngressSpec();
                if (request.IngressClass != null)
                {
                    existing.Spec.IngressClassName = string.IsNullOrWhiteSpace(request.IngressClass) ? null : request.IngressClass;
                }
                if (request.Annotations != null)
                {
                    existing.Metadata ??= new V1ObjectMeta();
                    existing.Metadata.Annotations = request.Annotations;
                }
                if (request.Hosts != null && request.Paths != null)
                {
                    existing.Spec.Rules = request.Hosts.Select(h => new V1IngressRule
                    {
                        Host = h,
                        Http = new V1HTTPIngressRuleValue
                        {
                            Paths = request.Paths.Select(p => new V1HTTPIngressPath
                            {
                                Path = p.Path,
                                PathType = p.PathType,
                                Backend = new V1IngressBackend
                                {
                                    Service = new V1IngressServiceBackend
                                    {
                                        Name = p.ServiceName,
                                        Port = new V1ServiceBackendPort { Number = p.ServicePort }
                                    }
                                }
                            }).ToList()
                        }
                    }).ToList();
                }
                if (request.TlsEnabled.HasValue)
                {
                    if (request.TlsEnabled.Value && !string.IsNullOrWhiteSpace(request.TlsSecretName))
                    {
                        existing.Spec.Tls = new List<V1IngressTLS>
                        {
                            new V1IngressTLS
                            {
                                Hosts = request.Hosts ?? new List<string>(),
                                SecretName = request.TlsSecretName
                            }
                        };
                    }
                    else if (!request.TlsEnabled.Value)
                    {
                        existing.Spec.Tls = null;
                    }
                }

                await _client.NetworkingV1.ReplaceNamespacedIngressAsync(existing, ingressName, namespaceName, cancellationToken: ct);
                return new K8sResourceOperationResultDto(true, $"Ingress '{ingressName}' updated successfully.", ingressName);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update Ingress '{Namespace}/{Name}'", namespaceName, ingressName);
            return new K8sResourceOperationResultDto(false, $"Failed to update Ingress: {ex.Message}", ingressName);
        }
    }

    public async Task<List<K8sCertificateSummaryDto>> ListCertificatesAsync(string? namespaceName = null, CancellationToken ct = default)
    {
        var result = new List<K8sCertificateSummaryDto>();
        try
        {
            try
            {
                var certsObj = string.IsNullOrWhiteSpace(namespaceName)
                    ? await _client.CustomObjects.ListClusterCustomObjectAsync("cert-manager.io", "v1", "certificates", cancellationToken: ct)
                    : await _client.CustomObjects.ListNamespacedCustomObjectAsync("cert-manager.io", "v1", namespaceName, "certificates", cancellationToken: ct);

                if (certsObj is JsonElement element && element.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var cert in items.EnumerateArray())
                    {
                        var name = cert.GetProperty("metadata").GetProperty("name").GetString() ?? string.Empty;
                        var ns = cert.GetProperty("metadata").GetProperty("namespace").GetString() ?? "default";
                        string? issuer = cert.TryGetProperty("spec", out var spec) && spec.TryGetProperty("issuerRef", out var ir) && ir.TryGetProperty("name", out var iname) ? iname.GetString() : null;
                        string? secretName = spec.TryGetProperty("secretName", out var sn) ? sn.GetString() : null;

                        var dnsNames = new List<string>();
                        if (spec.TryGetProperty("dnsNames", out var dnsArray) && dnsArray.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var dns in dnsArray.EnumerateArray())
                            {
                                var h = dns.GetString();
                                if (!string.IsNullOrWhiteSpace(h) && !dnsNames.Contains(h, StringComparer.OrdinalIgnoreCase))
                                {
                                    dnsNames.Add(h);
                                }
                            }
                        }

                        if (spec.TryGetProperty("commonName", out var cnProp))
                        {
                            var cn = cnProp.GetString();
                            if (!string.IsNullOrWhiteSpace(cn) && !dnsNames.Contains(cn, StringComparer.OrdinalIgnoreCase))
                            {
                                dnsNames.Insert(0, cn);
                            }
                        }

                        bool isReady = false;
                        DateTime? notAfter = null;
                        DateTime? renewalTime = null;
                        var conditions = new List<string>();

                        if (cert.TryGetProperty("status", out var status))
                        {
                            if (status.TryGetProperty("notAfter", out var na) && na.TryGetDateTime(out var nadt)) notAfter = nadt;
                            if (status.TryGetProperty("renewalTime", out var rt) && rt.TryGetDateTime(out var rtdt)) renewalTime = rtdt;
                            if (status.TryGetProperty("conditions", out var conds) && conds.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var c in conds.EnumerateArray())
                                {
                                    var type = c.TryGetProperty("type", out var ctProp) ? ctProp.GetString() : "";
                                    var cstatus = c.TryGetProperty("status", out var csProp) ? csProp.GetString() : "";
                                    conditions.Add($"{type}:{cstatus}");
                                    if (type == "Ready" && cstatus == "True") isReady = true;
                                }
                            }
                        }

                        result.Add(new K8sCertificateSummaryDto(
                            Name: name,
                            Namespace: ns,
                            Issuer: issuer,
                            SecretName: secretName,
                            IsReady: isReady,
                            RenewalTime: renewalTime,
                            NotAfter: notAfter,
                            Conditions: conditions,
                            DnsNames: dnsNames
                        ));
                    }
                }
            }
            catch
            {
                var secrets = string.IsNullOrWhiteSpace(namespaceName)
                    ? await _client.CoreV1.ListSecretForAllNamespacesAsync(fieldSelector: "type=kubernetes.io/tls", cancellationToken: ct)
                    : await _client.CoreV1.ListNamespacedSecretAsync(namespaceName, fieldSelector: "type=kubernetes.io/tls", cancellationToken: ct);

                if (secrets?.Items != null)
                {
                    foreach (var s in secrets.Items)
                    {
                        var dnsNames = new List<string>();
                        DateTime? notAfter = null;

                        if (s.Data != null && s.Data.TryGetValue("tls.crt", out var certBytes) && certBytes != null && certBytes.Length > 0)
                        {
                            try
                            {
                                using var x509 = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(certBytes);
                                notAfter = x509.NotAfter;
                                var mainDns = x509.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.DnsName, false);
                                if (!string.IsNullOrWhiteSpace(mainDns) && !dnsNames.Contains(mainDns, StringComparer.OrdinalIgnoreCase))
                                {
                                    dnsNames.Add(mainDns);
                                }

                                foreach (var ext in x509.Extensions)
                                {
                                    if (ext is System.Security.Cryptography.X509Certificates.X509SubjectAlternativeNameExtension sanExt)
                                    {
                                        foreach (var d in sanExt.EnumerateDnsNames())
                                        {
                                            if (!string.IsNullOrWhiteSpace(d) && !dnsNames.Contains(d, StringComparer.OrdinalIgnoreCase))
                                            {
                                                dnsNames.Add(d);
                                            }
                                        }
                                    }
                                }
                            }
                            catch
                            {
                                // Graceful fallback if TLS certificate cannot be parsed
                            }
                        }

                        result.Add(new K8sCertificateSummaryDto(
                            Name: s.Metadata?.Name ?? string.Empty,
                            Namespace: s.Metadata?.NamespaceProperty ?? "default",
                            Issuer: "Kubernetes TLS Secret",
                            SecretName: s.Metadata?.Name,
                            IsReady: true,
                            RenewalTime: null,
                            NotAfter: notAfter,
                            Conditions: new List<string> { "Ready:True" },
                            DnsNames: dnsNames
                        ));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to list certificates");
        }

        return result;
    }

    /// <summary>
    /// Reads live filesystem usage for every mounted PVC from the kubelet stats summary API.
    /// CSI volume sizes (e.g. Longhorn status.actualSize) describe bytes held on storage nodes and
    /// include snapshot layers plus blocks the guest filesystem already freed, so they cannot be
    /// presented as "used space" against a PVC capacity. Best effort: a node that cannot be reached
    /// simply contributes no usage entry for the claims mounted on it.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, long>> GetKubeletVolumeUsageAsync(CancellationToken ct)
    {
        var usage = new System.Collections.Concurrent.ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        var httpClient = (_client as k8s.Kubernetes)?.HttpClient;
        var baseUri = _client.BaseUri ?? httpClient?.BaseAddress;
        if (httpClient is null || baseUri is null)
        {
            _logger.LogWarning("Kubernetes client exposes no raw HTTP client or base URI; skipping kubelet volume usage");
            return usage;
        }

        var nodeNames = new List<string>();
        try
        {
            var nodes = await _client.CoreV1.ListNodeAsync(cancellationToken: ct);
            foreach (var node in nodes?.Items ?? new List<V1Node>())
            {
                var nodeName = node.Metadata?.Name;
                if (string.IsNullOrWhiteSpace(nodeName)) continue;

                var ready = node.Status?.Conditions
                    ?.Any(c => string.Equals(c.Type, "Ready", StringComparison.OrdinalIgnoreCase) && c.Status == "True") ?? false;
                if (ready) nodeNames.Add(nodeName);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to list nodes while collecting PVC filesystem usage");
            return usage;
        }

        if (nodeNames.Count == 0) return usage;

        using var gate = new SemaphoreSlim(4);
        var collectors = nodeNames.Select(async nodeName =>
        {
            await gate.WaitAsync(ct);
            try
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    new Uri(baseUri, $"/api/v1/nodes/{Uri.EscapeDataString(nodeName)}/proxy/stats/summary"));
                request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));

                using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogDebug("Node {Node} answered stats/summary with {Status}", nodeName, response.StatusCode);
                    return;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                if (!document.RootElement.TryGetProperty("pods", out var pods) || pods.ValueKind != JsonValueKind.Array) return;

                foreach (var pod in pods.EnumerateArray())
                {
                    if (!pod.TryGetProperty("volume", out var volumes) || volumes.ValueKind != JsonValueKind.Array) continue;

                    foreach (var volumeStats in volumes.EnumerateArray())
                    {
                        if (!volumeStats.TryGetProperty("pvcRef", out var pvcRef) || pvcRef.ValueKind != JsonValueKind.Object) continue;

                        var claimName = pvcRef.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                        var claimNamespace = pvcRef.TryGetProperty("namespace", out var nsProp) ? nsProp.GetString() : null;
                        if (string.IsNullOrWhiteSpace(claimName) || string.IsNullOrWhiteSpace(claimNamespace)) continue;

                        if (volumeStats.TryGetProperty("usedBytes", out var usedProp) && usedProp.TryGetInt64(out var usedBytes))
                        {
                            usage[$"{claimNamespace}/{claimName}"] = usedBytes;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to read PVC filesystem usage from node {Node}", nodeName);
            }
            finally
            {
                gate.Release();
            }
        });

        try
        {
            await Task.WhenAll(collectors);
        }
        catch (OperationCanceledException)
        {
            throw;
        }

        _logger.LogDebug("Collected kubelet filesystem usage for {Entries} of {Nodes} nodes", usage.Count, nodeNames.Count);
        return usage;
    }

    public async Task<K8sStorageOverviewDto> GetStorageOverviewAsync(string? namespaceName = null, CancellationToken ct = default)
    {
        try
        {
            var pvcs = string.IsNullOrWhiteSpace(namespaceName)
                ? await _client.CoreV1.ListPersistentVolumeClaimForAllNamespacesAsync(cancellationToken: ct)
                : await _client.CoreV1.ListNamespacedPersistentVolumeClaimAsync(namespaceName, cancellationToken: ct);

            var storageClasses = await _client.StorageV1.ListStorageClassAsync(cancellationToken: ct);
            var pods = string.IsNullOrWhiteSpace(namespaceName)
                ? await _client.CoreV1.ListPodForAllNamespacesAsync(cancellationToken: ct)
                : await _client.CoreV1.ListNamespacedPodAsync(namespaceName, cancellationToken: ct);

            var pvcToPods = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (pods?.Items != null)
            {
                foreach (var pod in pods.Items)
                {
                    var podName = pod.Metadata?.Name ?? string.Empty;
                    var podNs = pod.Metadata?.NamespaceProperty ?? "default";
                    if (pod.Spec?.Volumes != null)
                    {
                        foreach (var vol in pod.Spec.Volumes)
                        {
                            if (!string.IsNullOrWhiteSpace(vol.PersistentVolumeClaim?.ClaimName))
                            {
                                var key = $"{podNs}/{vol.PersistentVolumeClaim.ClaimName}";
                                if (!pvcToPods.TryGetValue(key, out var list))
                                {
                                    list = new List<string>();
                                    pvcToPods[key] = list;
                                }
                                list.Add(podName);
                            }
                        }
                    }
                }
            }

            var scDtos = new List<K8sStorageClassDto>();
            bool longhornDetected = false;
            if (storageClasses?.Items != null)
            {
                foreach (var sc in storageClasses.Items)
                {
                    var prov = sc.Provisioner ?? string.Empty;
                    if (prov.Contains("longhorn", StringComparison.OrdinalIgnoreCase)) longhornDetected = true;
                    bool isDefault = sc.Metadata?.Annotations?.TryGetValue("storageclass.kubernetes.io/is-default-class", out var def) == true && def == "true";

                    scDtos.Add(new K8sStorageClassDto(
                        Name: sc.Metadata?.Name ?? string.Empty,
                        Provisioner: prov,
                        ReclaimPolicy: sc.ReclaimPolicy ?? "Delete",
                        VolumeBindingMode: sc.VolumeBindingMode ?? "Immediate",
                        IsDefault: isDefault
                    ));
                }
            }

            // Longhorn reports status.actualSize = bytes physically held on the replica disks for this
            // volume, which includes snapshot layers and blocks the guest already deleted. It is not
            // filesystem usage, so it is carried separately from UsedBytes.
            var longhornVolumeMap = new Dictionary<string, (long physicalBytes, string robustness)>(StringComparer.OrdinalIgnoreCase);
            if (longhornDetected)
            {
                try
                {
                    var lhVolumes = await _client.CustomObjects.ListClusterCustomObjectAsync("longhorn.io", "v1beta2", "volumes", cancellationToken: ct);
                    if (lhVolumes is JsonElement lhElem && lhElem.TryGetProperty("items", out var lhItems) && lhItems.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var v in lhItems.EnumerateArray())
                        {
                            var vName = v.GetProperty("metadata").GetProperty("name").GetString();
                            if (string.IsNullOrWhiteSpace(vName)) continue;

                            string rob = "Healthy";
                            long actualSize = 0;
                            if (v.TryGetProperty("status", out var vStatus))
                            {
                                if (vStatus.TryGetProperty("robustness", out var rProp))
                                {
                                    var rStr = rProp.GetString()?.ToLowerInvariant();
                                    rob = rStr switch
                                    {
                                        "healthy" => "Healthy",
                                        "degraded" => "Degraded",
                                        "faulted" => "Faulted",
                                        _ => "Healthy"
                                    };
                                }
                                if (vStatus.TryGetProperty("actualSize", out var asProp) && asProp.TryGetInt64(out var sz))
                                {
                                    actualSize = sz;
                                }
                            }
                            longhornVolumeMap[vName] = (actualSize, rob);
                        }
                    }
                }
                catch
                {
                    // Fallback gracefully if Longhorn CRD is not present
                }
            }

            var volumeUsage = await GetKubeletVolumeUsageAsync(ct);

            var pvcDtos = new List<K8sPvcSummaryDto>();
            long totalCapacityBytes = 0;
            int boundCount = 0;

            if (pvcs?.Items != null)
            {
                foreach (var pvc in pvcs.Items)
                {
                    var pName = pvc.Metadata?.Name ?? string.Empty;
                    var pNs = pvc.Metadata?.NamespaceProperty ?? "default";
                    var status = pvc.Status?.Phase ?? "Unknown";
                    if (status == "Bound") boundCount++;

                    var capStr = pvc.Status?.Capacity?.TryGetValue("storage", out var cap) == true ? cap.Value : null;
                    long? capBytes = null;
                    if (!string.IsNullOrWhiteSpace(capStr))
                    {
                        var bytes = ParseQuantityToBytes(capStr);
                        totalCapacityBytes += bytes;
                        capBytes = bytes;
                    }

                    var key = $"{pNs}/{pName}";
                    var mountingPods = pvcToPods.TryGetValue(key, out var plist) ? plist : new List<string>();

                    long? usedBytes = null;
                    long? longhornPhysicalBytes = null;
                    string replicaHealth = status == "Bound" ? "Healthy" : "Degraded";

                    if (!string.IsNullOrWhiteSpace(pvc.Spec?.VolumeName) && longhornVolumeMap.TryGetValue(pvc.Spec.VolumeName, out var lhInfo))
                    {
                        longhornPhysicalBytes = lhInfo.physicalBytes > 0 ? lhInfo.physicalBytes : null;
                        replicaHealth = lhInfo.robustness;
                    }

                    // Usage is the mounted filesystem's own number. When a claim is not attached to a
                    // running pod the kubelet has nothing to report, so usage stays unknown instead of
                    // being guessed from the CSI physical size (or, as before, from a fixed percentage).
                    if (volumeUsage.TryGetValue(key, out var filesystemUsedBytes))
                    {
                        usedBytes = filesystemUsedBytes;
                    }

                    pvcDtos.Add(new K8sPvcSummaryDto(
                        Name: pName,
                        Namespace: pNs,
                        Status: status,
                        VolumeName: pvc.Spec?.VolumeName,
                        Capacity: capStr,
                        StorageClass: pvc.Spec?.StorageClassName,
                        AccessModes: pvc.Spec?.AccessModes?.ToList() ?? new List<string>(),
                        MountingPods: mountingPods,
                        CreationTimestamp: pvc.Metadata?.CreationTimestamp,
                        UsedBytes: usedBytes,
                        CapacityBytes: capBytes,
                        ReplicaHealth: replicaHealth,
                        LonghornPhysicalBytes: longhornPhysicalBytes
                    ));
                }
            }

            return new K8sStorageOverviewDto(
                TotalPvcs: pvcDtos.Count,
                BoundPvcs: boundCount,
                TotalCapacityBytes: totalCapacityBytes,
                Pvcs: pvcDtos,
                StorageClasses: scDtos,
                LonghornDetected: longhornDetected
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get storage overview");
            return new K8sStorageOverviewDto(0, 0, 0, new List<K8sPvcSummaryDto>(), new List<K8sStorageClassDto>(), false);
        }
    }

    public async Task<K8sClusterVitalsDto> GetClusterVitalsAsync(CancellationToken ct = default)
    {
        try
        {
            var nodes = await _client.CoreV1.ListNodeAsync(cancellationToken: ct);
            var nodeVitals = new List<K8sNodeVitalDto>();
            long totalAllocCpu = 0;
            long totalAllocMem = 0;
            long totalUsedCpu = 0;
            long totalUsedMem = 0;
            bool metricsServerAvailable = false;

            var nodeUsageMap = new Dictionary<string, (long cpuMillis, long memBytes)>(StringComparer.OrdinalIgnoreCase);
            var podVitals = new List<K8sPodVitalDto>();

            try
            {
                var nodeMetrics = await _client.CustomObjects.ListClusterCustomObjectAsync("metrics.k8s.io", "v1beta1", "nodes", cancellationToken: ct);
                if (nodeMetrics is JsonElement nmElem && nmElem.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                {
                    metricsServerAvailable = true;
                    foreach (var item in items.EnumerateArray())
                    {
                        var nname = item.GetProperty("metadata").GetProperty("name").GetString() ?? "";
                        long cpuM = 0;
                        long memB = 0;
                        if (item.TryGetProperty("usage", out var usage))
                        {
                            if (usage.TryGetProperty("cpu", out var cpuProp)) cpuM = ParseCpuToMillis(cpuProp.GetString());
                            if (usage.TryGetProperty("memory", out var memProp)) memB = ParseQuantityToBytes(memProp.GetString());
                        }
                        nodeUsageMap[nname] = (cpuM, memB);
                        totalUsedCpu += cpuM;
                        totalUsedMem += memB;
                    }
                }

                var podMetricsList = await ListPodMetricsAsync(ct: ct);
                foreach (var pm in podMetricsList)
                {
                    podVitals.Add(new K8sPodVitalDto(pm.PodName, pm.Namespace, pm.CpuUsageMillis, pm.MemoryUsageBytes));
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug("metrics.k8s.io metrics-server not available: {Message}", ex.Message);
            }

            if (nodes?.Items != null)
            {
                foreach (var n in nodes.Items)
                {
                    var name = n.Metadata?.Name ?? string.Empty;
                    var allocatable = n.Status?.Allocatable;
                    long cpuAlloc = allocatable?.TryGetValue("cpu", out var ca) == true ? ParseCpuToMillis(ca.Value) : 0;
                    long memAlloc = allocatable?.TryGetValue("memory", out var ma) == true ? ParseQuantityToBytes(ma.Value) : 0;
                    totalAllocCpu += cpuAlloc;
                    totalAllocMem += memAlloc;

                    var (cpuUsed, memUsed) = nodeUsageMap.TryGetValue(name, out var u) ? u : (0L, 0L);

                    bool diskPressure = n.Status?.Conditions?.Any(c => c.Type == "DiskPressure" && c.Status == "True") ?? false;
                    bool memoryPressure = n.Status?.Conditions?.Any(c => c.Type == "MemoryPressure" && c.Status == "True") ?? false;
                    bool pidPressure = n.Status?.Conditions?.Any(c => c.Type == "PIDPressure" && c.Status == "True") ?? false;
                    bool ready = n.Status?.Conditions?.Any(c => c.Type == "Ready" && c.Status == "True") ?? false;

                    var nodeInfo = n.Status?.NodeInfo;
                    nodeVitals.Add(new K8sNodeVitalDto(
                        NodeName: name,
                        CpuUsageMillis: cpuUsed,
                        CpuAllocatableMillis: cpuAlloc,
                        MemoryUsageBytes: memUsed,
                        MemoryAllocatableBytes: memAlloc,
                        DiskPressure: diskPressure,
                        MemoryPressure: memoryPressure,
                        PidPressure: pidPressure,
                        Ready: ready,
                        Unschedulable: n.Spec?.Unschedulable ?? false,
                        KubeletVersion: nodeInfo?.KubeletVersion,
                        OsImage: nodeInfo?.OsImage,
                        KernelVersion: nodeInfo?.KernelVersion,
                        ContainerRuntime: nodeInfo?.ContainerRuntimeVersion,
                        Architecture: nodeInfo?.Architecture
                    ));
                }
            }

            K8sVersionInfoDto? serverVersionInfo = null;
            try
            {
                var vInfo = await _client.Version.GetCodeAsync(cancellationToken: ct);
                if (vInfo != null && !string.IsNullOrWhiteSpace(vInfo.GitVersion))
                {
                    string gitVer = vInfo.GitVersion;
                    string? latestStable = await GetLatestK8sStableVersionAsync(ct);
                    bool isOutdated = false;
                    string? updateType = null;

                    if (!string.IsNullOrWhiteSpace(latestStable))
                    {
                        var curMatch = Regex.Match(gitVer, @"^v?(?<major>\d+)\.(?<minor>\d+)(?:\.(?<patch>\d+))?");
                        var stableMatch = Regex.Match(latestStable, @"^v?(?<major>\d+)\.(?<minor>\d+)(?:\.(?<patch>\d+))?");
                        if (curMatch.Success && stableMatch.Success)
                        {
                            int cMaj = int.Parse(curMatch.Groups["major"].Value);
                            int cMin = int.Parse(curMatch.Groups["minor"].Value);
                            int cPatch = curMatch.Groups["patch"].Success ? int.Parse(curMatch.Groups["patch"].Value) : 0;

                            int sMaj = int.Parse(stableMatch.Groups["major"].Value);
                            int sMin = int.Parse(stableMatch.Groups["minor"].Value);
                            int sPatch = stableMatch.Groups["patch"].Success ? int.Parse(stableMatch.Groups["patch"].Value) : 0;

                            if (sMaj > cMaj)
                            {
                                isOutdated = true;
                                updateType = "major";
                            }
                            else if (sMaj == cMaj && sMin > cMin)
                            {
                                isOutdated = true;
                                updateType = "minor";
                            }
                            else if (sMaj == cMaj && sMin == cMin && sPatch > cPatch)
                            {
                                isOutdated = true;
                                updateType = "patch";
                            }
                        }
                    }

                    serverVersionInfo = new K8sVersionInfoDto(
                        GitVersion: gitVer,
                        Major: vInfo.Major,
                        Minor: vInfo.Minor,
                        Platform: vInfo.Platform,
                        LatestStableVersion: latestStable,
                        IsOutdated: isOutdated,
                        UpdateType: updateType
                    );
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to query Kubernetes server version");
            }

            return new K8sClusterVitalsDto(
                MetricsServerAvailable: metricsServerAvailable,
                TotalCpuUsageMillis: totalUsedCpu,
                TotalCpuAllocatableMillis: totalAllocCpu,
                TotalMemoryUsageBytes: totalUsedMem,
                TotalMemoryAllocatableBytes: totalAllocMem,
                Nodes: nodeVitals,
                TopPods: podVitals.OrderByDescending(p => p.CpuUsageMillis).Take(10).ToList(),
                ServerVersion: serverVersionInfo
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get cluster vitals");
            return new K8sClusterVitalsDto(false, 0, 0, 0, 0, new List<K8sNodeVitalDto>(), new List<K8sPodVitalDto>());
        }
    }

    public static long ParseCpuToMillis(string? cpu)
    {
        if (string.IsNullOrWhiteSpace(cpu)) return 0;
        cpu = cpu.Trim();
        if (cpu.EndsWith("m", StringComparison.OrdinalIgnoreCase))
        {
            if (long.TryParse(cpu.Substring(0, cpu.Length - 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var m)) return m;
        }
        if (cpu.EndsWith("u", StringComparison.OrdinalIgnoreCase))
        {
            if (long.TryParse(cpu.Substring(0, cpu.Length - 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var u)) return u / 1_000;
        }
        if (cpu.EndsWith("n", StringComparison.OrdinalIgnoreCase))
        {
            if (long.TryParse(cpu.Substring(0, cpu.Length - 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n)) return n / 1_000_000;
        }
        if (double.TryParse(cpu, System.Globalization.CultureInfo.InvariantCulture, out var cores))
        {
            return (long)(cores * 1000);
        }
        return 0;
    }

    public static long ParseQuantityToBytes(string? q)
    {
        if (string.IsNullOrWhiteSpace(q)) return 0;
        q = q.Trim();
        long mult = 1;
        if (q.EndsWith("Ki", StringComparison.OrdinalIgnoreCase)) { mult = 1024L; q = q[..^2]; }
        else if (q.EndsWith("Mi", StringComparison.OrdinalIgnoreCase)) { mult = 1024L * 1024L; q = q[..^2]; }
        else if (q.EndsWith("Gi", StringComparison.OrdinalIgnoreCase)) { mult = 1024L * 1024L * 1024L; q = q[..^2]; }
        else if (q.EndsWith("Ti", StringComparison.OrdinalIgnoreCase)) { mult = 1024L * 1024L * 1024L * 1024L; q = q[..^2]; }
        else if (q.EndsWith("K", StringComparison.OrdinalIgnoreCase)) { mult = 1000L; q = q[..^1]; }
        else if (q.EndsWith("M", StringComparison.OrdinalIgnoreCase)) { mult = 1000L * 1000L; q = q[..^1]; }
        else if (q.EndsWith("G", StringComparison.OrdinalIgnoreCase)) { mult = 1000L * 1000L * 1000L; q = q[..^1]; }
        else if (q.EndsWith("T", StringComparison.OrdinalIgnoreCase)) { mult = 1000L * 1000L * 1000L * 1000L; q = q[..^1]; }

        if (double.TryParse(q, System.Globalization.CultureInfo.InvariantCulture, out var val))
        {
            return (long)(val * mult);
        }
        return 0;
    }

    // --- Secrets & ConfigMaps ---

    public async Task<List<K8sSecretSummaryDto>> ListSecretsAsync(string? namespaceName = null, CancellationToken ct = default)
    {
        var result = new List<K8sSecretSummaryDto>();
        try
        {
            var secrets = string.IsNullOrWhiteSpace(namespaceName)
                ? await _client.CoreV1.ListSecretForAllNamespacesAsync(cancellationToken: ct)
                : await _client.CoreV1.ListNamespacedSecretAsync(namespaceName, cancellationToken: ct);

            var secretToWorkloads = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var pods = string.IsNullOrWhiteSpace(namespaceName)
                    ? await _client.CoreV1.ListPodForAllNamespacesAsync(cancellationToken: ct)
                    : await _client.CoreV1.ListNamespacedPodAsync(namespaceName, cancellationToken: ct);

                if (pods?.Items != null)
                {
                    foreach (var pod in pods.Items)
                    {
                        var podNs = pod.Metadata?.NamespaceProperty ?? "default";
                        var rawWorkload = pod.Metadata?.OwnerReferences?.FirstOrDefault()?.Name ?? pod.Metadata?.Name ?? "workload";
                        var workloadName = rawWorkload;
                        if (workloadName.Contains('-'))
                        {
                            var parts = workloadName.Split('-');
                            if (parts.Length > 2 && parts[^1].Length >= 5)
                            {
                                workloadName = string.Join('-', parts.Take(parts.Length - 1));
                            }
                        }

                        if (pod.Spec?.Volumes != null)
                        {
                            foreach (var vol in pod.Spec.Volumes)
                            {
                                if (!string.IsNullOrWhiteSpace(vol.Secret?.SecretName))
                                {
                                    var key = $"{podNs}/{vol.Secret.SecretName}";
                                    if (!secretToWorkloads.TryGetValue(key, out var set))
                                    {
                                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                        secretToWorkloads[key] = set;
                                    }
                                    set.Add(workloadName);
                                }
                            }
                        }

                        if (pod.Spec?.Containers != null)
                        {
                            foreach (var container in pod.Spec.Containers)
                            {
                                if (container.EnvFrom != null)
                                {
                                    foreach (var ef in container.EnvFrom)
                                    {
                                        if (!string.IsNullOrWhiteSpace(ef.SecretRef?.Name))
                                        {
                                            var key = $"{podNs}/{ef.SecretRef.Name}";
                                            if (!secretToWorkloads.TryGetValue(key, out var set))
                                            {
                                                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                                secretToWorkloads[key] = set;
                                            }
                                            set.Add(workloadName);
                                        }
                                    }
                                }

                                if (container.Env != null)
                                {
                                    foreach (var env in container.Env)
                                    {
                                        if (!string.IsNullOrWhiteSpace(env.ValueFrom?.SecretKeyRef?.Name))
                                        {
                                            var key = $"{podNs}/{env.ValueFrom.SecretKeyRef.Name}";
                                            if (!secretToWorkloads.TryGetValue(key, out var set))
                                            {
                                                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                                secretToWorkloads[key] = set;
                                            }
                                            set.Add(workloadName);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // Fallback gracefully
            }

            foreach (var s in secrets.Items)
            {
                var name = s.Metadata?.Name ?? "unknown";
                var ns = s.Metadata?.NamespaceProperty ?? "default";
                var type = s.Type ?? "Opaque";
                var keys = s.Data?.Keys.ToList() ?? new List<string>();
                var isSystem = SystemCriticalNamespaces.Contains(ns) || type.StartsWith("kubernetes.io/service-account-token", StringComparison.OrdinalIgnoreCase);
                var usedBy = secretToWorkloads.TryGetValue($"{ns}/{name}", out var wSet) ? wSet.OrderBy(x => x).ToList() : new List<string>();

                result.Add(new K8sSecretSummaryDto(
                    Name: name,
                    Namespace: ns,
                    Type: type,
                    KeysCount: keys.Count,
                    Keys: keys,
                    CreationTimestamp: s.Metadata?.CreationTimestamp,
                    IsSystem: isSystem,
                    UsedBy: usedBy
                ));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list secrets in namespace {Namespace}", namespaceName);
        }
        return result.OrderBy(s => s.Namespace).ThenBy(s => s.Name).ToList();
    }

    public async Task<K8sSecretDetailDto?> GetSecretAsync(string namespaceName, string secretName, bool maskValues = true, CancellationToken ct = default)
    {
        try
        {
            var s = await _client.CoreV1.ReadNamespacedSecretAsync(secretName, namespaceName, cancellationToken: ct);
            if (s == null) return null;

            var data = new Dictionary<string, string>();
            if (s.Data != null)
            {
                foreach (var kvp in s.Data)
                {
                    if (maskValues)
                    {
                        data[kvp.Key] = "********";
                    }
                    else
                    {
                        try
                        {
                            data[kvp.Key] = Encoding.UTF8.GetString(kvp.Value);
                        }
                        catch
                        {
                            data[kvp.Key] = Convert.ToBase64String(kvp.Value);
                        }
                    }
                }
            }

            return new K8sSecretDetailDto(
                Name: s.Metadata?.Name ?? secretName,
                Namespace: s.Metadata?.NamespaceProperty ?? namespaceName,
                Type: s.Type ?? "Opaque",
                Data: data,
                Labels: s.Metadata?.Labels != null ? new Dictionary<string, string>(s.Metadata.Labels) : null,
                Annotations: s.Metadata?.Annotations != null ? new Dictionary<string, string>(s.Metadata.Annotations) : null,
                CreationTimestamp: s.Metadata?.CreationTimestamp
            );
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get secret {Namespace}/{Name}", namespaceName, secretName);
            return null;
        }
    }

    public async Task<K8sResourceOperationResultDto> CreateSecretAsync(string namespaceName, K8sCreateSecretRequestDto request, CancellationToken ct = default)
    {
        if (!IsValidK8sResourceName(request.Name))
        {
            return new K8sResourceOperationResultDto(
                false,
                $"Secret name '{request.Name}' is invalid. In Kubernetes, resource names must consist of lowercase alphanumeric characters, '-' or '.', and start and end with an alphanumeric character (e.g. 'my-secret').",
                request.Name
            );
        }

        try
        {
            await EnsureNamespaceExistsAsync(namespaceName, ct);

            var secret = new V1Secret
            {
                Metadata = new V1ObjectMeta
                {
                    Name = request.Name,
                    NamespaceProperty = namespaceName,
                    Labels = request.Labels,
                    Annotations = request.Annotations,
                },
                Type = !string.IsNullOrWhiteSpace(request.Type) ? request.Type : "Opaque",
                StringData = request.StringData ?? new Dictionary<string, string>()
            };

            try
            {
                await _client.CoreV1.CreateNamespacedSecretAsync(secret, namespaceName, cancellationToken: ct);
                return new K8sResourceOperationResultDto(true, $"Secret '{request.Name}' created successfully in '{namespaceName}'.", request.Name);
            }
            catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
            {
                var existing = await _client.CoreV1.ReadNamespacedSecretAsync(request.Name, namespaceName, cancellationToken: ct);
                secret.Metadata.ResourceVersion = existing?.Metadata?.ResourceVersion;
                if (request.StringData != null)
                {
                    secret.Data = request.StringData.ToDictionary(
                        kvp => kvp.Key,
                        kvp => Encoding.UTF8.GetBytes(kvp.Value)
                    );
                    secret.StringData = null;
                }
                await _client.CoreV1.ReplaceNamespacedSecretAsync(secret, request.Name, namespaceName, cancellationToken: ct);
                return new K8sResourceOperationResultDto(true, $"Secret '{request.Name}' updated successfully in '{namespaceName}'.", request.Name);
            }
            catch (HttpOperationException ex)
            {
                var detail = ExtractK8sErrorMessage(ex);
                _logger.LogError(ex, "Failed to create secret {Namespace}/{Name}: {Detail}", namespaceName, request.Name, detail);
                return new K8sResourceOperationResultDto(false, detail, request.Name);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create/replace secret {Namespace}/{Name}", namespaceName, request.Name);
            return new K8sResourceOperationResultDto(false, ex.Message, request.Name);
        }
    }

    public async Task<K8sResourceOperationResultDto> UpdateSecretAsync(string namespaceName, string secretName, K8sCreateSecretRequestDto request, CancellationToken ct = default)
    {
        try
        {
            var existing = await _client.CoreV1.ReadNamespacedSecretAsync(secretName, namespaceName, cancellationToken: ct);
            if (existing == null)
            {
                return new K8sResourceOperationResultDto(false, $"Secret '{secretName}' not found in '{namespaceName}'.", secretName);
            }

            var secret = new V1Secret
            {
                Metadata = new V1ObjectMeta
                {
                    Name = secretName,
                    NamespaceProperty = namespaceName,
                    ResourceVersion = existing.Metadata?.ResourceVersion,
                    Labels = request.Labels ?? existing.Metadata?.Labels,
                    Annotations = request.Annotations ?? existing.Metadata?.Annotations,
                },
                Type = !string.IsNullOrWhiteSpace(request.Type) ? request.Type : existing.Type ?? "Opaque",
                Data = (request.StringData ?? new Dictionary<string, string>()).ToDictionary(
                    kvp => kvp.Key,
                    kvp => Encoding.UTF8.GetBytes(kvp.Value)
                )
            };

            await _client.CoreV1.ReplaceNamespacedSecretAsync(secret, secretName, namespaceName, cancellationToken: ct);
            return new K8sResourceOperationResultDto(true, $"Secret '{secretName}' updated successfully in '{namespaceName}'.", secretName);
        }
        catch (HttpOperationException ex)
        {
            var detail = ExtractK8sErrorMessage(ex);
            _logger.LogError(ex, "Failed to update secret {Namespace}/{Name}: {Detail}", namespaceName, secretName, detail);
            return new K8sResourceOperationResultDto(false, detail, secretName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update secret {Namespace}/{Name}", namespaceName, secretName);
            return new K8sResourceOperationResultDto(false, ex.Message, secretName);
        }
    }

    public async Task<bool> DeleteSecretAsync(string namespaceName, string secretName, CancellationToken ct = default)
    {
        try
        {
            await _client.CoreV1.DeleteNamespacedSecretAsync(secretName, namespaceName, cancellationToken: ct);
            return true;
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete secret {Namespace}/{Name}", namespaceName, secretName);
            return false;
        }
    }

    public async Task<List<K8sConfigMapSummaryDto>> ListConfigMapsAsync(string? namespaceName = null, CancellationToken ct = default)
    {
        var result = new List<K8sConfigMapSummaryDto>();
        try
        {
            var cms = string.IsNullOrWhiteSpace(namespaceName)
                ? await _client.CoreV1.ListConfigMapForAllNamespacesAsync(cancellationToken: ct)
                : await _client.CoreV1.ListNamespacedConfigMapAsync(namespaceName, cancellationToken: ct);

            var cmToWorkloads = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var pods = string.IsNullOrWhiteSpace(namespaceName)
                    ? await _client.CoreV1.ListPodForAllNamespacesAsync(cancellationToken: ct)
                    : await _client.CoreV1.ListNamespacedPodAsync(namespaceName, cancellationToken: ct);

                if (pods?.Items != null)
                {
                    foreach (var pod in pods.Items)
                    {
                        var podNs = pod.Metadata?.NamespaceProperty ?? "default";
                        var rawWorkload = pod.Metadata?.OwnerReferences?.FirstOrDefault()?.Name ?? pod.Metadata?.Name ?? "workload";
                        var workloadName = rawWorkload;
                        if (workloadName.Contains('-'))
                        {
                            var parts = workloadName.Split('-');
                            if (parts.Length > 2 && parts[^1].Length >= 5)
                            {
                                workloadName = string.Join('-', parts.Take(parts.Length - 1));
                            }
                        }

                        if (pod.Spec?.Volumes != null)
                        {
                            foreach (var vol in pod.Spec.Volumes)
                            {
                                if (!string.IsNullOrWhiteSpace(vol.ConfigMap?.Name))
                                {
                                    var key = $"{podNs}/{vol.ConfigMap.Name}";
                                    if (!cmToWorkloads.TryGetValue(key, out var set))
                                    {
                                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                        cmToWorkloads[key] = set;
                                    }
                                    set.Add(workloadName);
                                }
                            }
                        }

                        if (pod.Spec?.Containers != null)
                        {
                            foreach (var container in pod.Spec.Containers)
                            {
                                if (container.EnvFrom != null)
                                {
                                    foreach (var ef in container.EnvFrom)
                                    {
                                        if (!string.IsNullOrWhiteSpace(ef.ConfigMapRef?.Name))
                                        {
                                            var key = $"{podNs}/{ef.ConfigMapRef.Name}";
                                            if (!cmToWorkloads.TryGetValue(key, out var set))
                                            {
                                                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                                cmToWorkloads[key] = set;
                                            }
                                            set.Add(workloadName);
                                        }
                                    }
                                }

                                if (container.Env != null)
                                {
                                    foreach (var env in container.Env)
                                    {
                                        if (!string.IsNullOrWhiteSpace(env.ValueFrom?.ConfigMapKeyRef?.Name))
                                        {
                                            var key = $"{podNs}/{env.ValueFrom.ConfigMapKeyRef.Name}";
                                            if (!cmToWorkloads.TryGetValue(key, out var set))
                                            {
                                                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                                cmToWorkloads[key] = set;
                                            }
                                            set.Add(workloadName);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // Fallback gracefully
            }

            foreach (var c in cms.Items)
            {
                var name = c.Metadata?.Name ?? "unknown";
                var ns = c.Metadata?.NamespaceProperty ?? "default";
                var keys = c.Data?.Keys.ToList() ?? new List<string>();
                var isSystem = SystemCriticalNamespaces.Contains(ns) || name.StartsWith("kube-root-ca.crt", StringComparison.OrdinalIgnoreCase);
                var usedBy = cmToWorkloads.TryGetValue($"{ns}/{name}", out var wSet) ? wSet.OrderBy(x => x).ToList() : new List<string>();

                result.Add(new K8sConfigMapSummaryDto(
                    Name: name,
                    Namespace: ns,
                    KeysCount: keys.Count,
                    Keys: keys,
                    CreationTimestamp: c.Metadata?.CreationTimestamp,
                    IsSystem: isSystem,
                    UsedBy: usedBy
                ));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list config maps in namespace {Namespace}", namespaceName);
        }
        return result.OrderBy(c => c.Namespace).ThenBy(c => c.Name).ToList();
    }

    public async Task<K8sConfigMapDetailDto?> GetConfigMapAsync(string namespaceName, string configMapName, CancellationToken ct = default)
    {
        try
        {
            var c = await _client.CoreV1.ReadNamespacedConfigMapAsync(configMapName, namespaceName, cancellationToken: ct);
            if (c == null) return null;

            return new K8sConfigMapDetailDto(
                Name: c.Metadata?.Name ?? configMapName,
                Namespace: c.Metadata?.NamespaceProperty ?? namespaceName,
                Data: c.Data != null ? new Dictionary<string, string>(c.Data) : new Dictionary<string, string>(),
                Labels: c.Metadata?.Labels != null ? new Dictionary<string, string>(c.Metadata.Labels) : null,
                Annotations: c.Metadata?.Annotations != null ? new Dictionary<string, string>(c.Metadata.Annotations) : null,
                CreationTimestamp: c.Metadata?.CreationTimestamp
            );
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get config map {Namespace}/{Name}", namespaceName, configMapName);
            return null;
        }
    }

    public async Task<K8sResourceOperationResultDto> CreateConfigMapAsync(string namespaceName, K8sCreateConfigMapRequestDto request, CancellationToken ct = default)
    {
        if (!IsValidK8sResourceName(request.Name))
        {
            return new K8sResourceOperationResultDto(
                false,
                $"ConfigMap name '{request.Name}' is invalid. In Kubernetes, resource names must consist of lowercase alphanumeric characters, '-' or '.', and start and end with an alphanumeric character (e.g. 'my-config').",
                request.Name
            );
        }

        try
        {
            await EnsureNamespaceExistsAsync(namespaceName, ct);

            var cm = new V1ConfigMap
            {
                Metadata = new V1ObjectMeta
                {
                    Name = request.Name,
                    NamespaceProperty = namespaceName,
                    Labels = request.Labels,
                    Annotations = request.Annotations,
                },
                Data = request.Data ?? new Dictionary<string, string>()
            };

            try
            {
                await _client.CoreV1.CreateNamespacedConfigMapAsync(cm, namespaceName, cancellationToken: ct);
                return new K8sResourceOperationResultDto(true, $"ConfigMap '{request.Name}' created successfully in '{namespaceName}'.", request.Name);
            }
            catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
            {
                var existing = await _client.CoreV1.ReadNamespacedConfigMapAsync(request.Name, namespaceName, cancellationToken: ct);
                cm.Metadata.ResourceVersion = existing?.Metadata?.ResourceVersion;
                await _client.CoreV1.ReplaceNamespacedConfigMapAsync(cm, request.Name, namespaceName, cancellationToken: ct);
                return new K8sResourceOperationResultDto(true, $"ConfigMap '{request.Name}' updated successfully in '{namespaceName}'.", request.Name);
            }
            catch (HttpOperationException ex)
            {
                var detail = ExtractK8sErrorMessage(ex);
                _logger.LogError(ex, "Failed to create config map {Namespace}/{Name}: {Detail}", namespaceName, request.Name, detail);
                return new K8sResourceOperationResultDto(false, detail, request.Name);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create/replace config map {Namespace}/{Name}", namespaceName, request.Name);
            return new K8sResourceOperationResultDto(false, ex.Message, request.Name);
        }
    }

    public async Task<K8sResourceOperationResultDto> UpdateConfigMapAsync(string namespaceName, string configMapName, K8sCreateConfigMapRequestDto request, CancellationToken ct = default)
    {
        try
        {
            var existing = await _client.CoreV1.ReadNamespacedConfigMapAsync(configMapName, namespaceName, cancellationToken: ct);
            if (existing == null)
            {
                return new K8sResourceOperationResultDto(false, $"ConfigMap '{configMapName}' not found in '{namespaceName}'.", configMapName);
            }

            var cm = new V1ConfigMap
            {
                Metadata = new V1ObjectMeta
                {
                    Name = configMapName,
                    NamespaceProperty = namespaceName,
                    ResourceVersion = existing.Metadata?.ResourceVersion,
                    Labels = request.Labels ?? existing.Metadata?.Labels,
                    Annotations = request.Annotations ?? existing.Metadata?.Annotations,
                },
                Data = request.Data ?? new Dictionary<string, string>()
            };

            await _client.CoreV1.ReplaceNamespacedConfigMapAsync(cm, configMapName, namespaceName, cancellationToken: ct);
            return new K8sResourceOperationResultDto(true, $"ConfigMap '{configMapName}' updated successfully in '{namespaceName}'.", configMapName);
        }
        catch (HttpOperationException ex)
        {
            var detail = ExtractK8sErrorMessage(ex);
            _logger.LogError(ex, "Failed to update config map {Namespace}/{Name}: {Detail}", namespaceName, configMapName, detail);
            return new K8sResourceOperationResultDto(false, detail, configMapName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update config map {Namespace}/{Name}", namespaceName, configMapName);
            return new K8sResourceOperationResultDto(false, ex.Message, configMapName);
        }
    }

    public async Task<bool> DeleteConfigMapAsync(string namespaceName, string configMapName, CancellationToken ct = default)
    {
        try
        {
            await _client.CoreV1.DeleteNamespacedConfigMapAsync(configMapName, namespaceName, cancellationToken: ct);
            return true;
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete config map {Namespace}/{Name}", namespaceName, configMapName);
            return false;
        }
    }

    private static bool IsValidK8sResourceName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 253) return false;
        return System.Text.RegularExpressions.Regex.IsMatch(name, @"^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*$");
    }

    private async Task EnsureNamespaceExistsAsync(string namespaceName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(namespaceName) || namespaceName == "default") return;
        try
        {
            await _client.CoreV1.ReadNamespaceAsync(namespaceName, cancellationToken: ct);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            try
            {
                var nsObj = new V1Namespace { Metadata = new V1ObjectMeta { Name = namespaceName } };
                await _client.CoreV1.CreateNamespaceAsync(nsObj, cancellationToken: ct);
                _logger.LogInformation("Auto-created missing namespace '{Namespace}'", namespaceName);
            }
            catch (Exception createEx)
            {
                _logger.LogWarning(createEx, "Could not auto-create namespace '{Namespace}'", namespaceName);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not check namespace '{Namespace}'", namespaceName);
        }
    }

    private static string ExtractK8sErrorMessage(HttpOperationException ex)
    {
        if (!string.IsNullOrWhiteSpace(ex.Response?.Content))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(ex.Response.Content);
                if (doc.RootElement.TryGetProperty("message", out var msgProp) && !string.IsNullOrWhiteSpace(msgProp.GetString()))
                {
                    return msgProp.GetString()!;
                }
            }
            catch
            {
                return ex.Response.Content;
            }
        }
        return ex.Message;
    }

    public async Task<string> GetPodLogsAsync(string namespaceName, string podName, string? container = null, int? tailLines = 100, CancellationToken ct = default)
    {
        var result = await GetPodLogsDetailedAsync(namespaceName, podName, container, tailLines, previous: false, ct);
        if (result.IsContainerUnavailable)
        {
            return $"[ControlPlane] Error retrieving pod logs: {result.UnavailableMessage ?? result.UnavailableReason ?? "Container logs unavailable"}";
        }
        return result.Logs;
    }

    public async Task<K8sPodLogsResultDto> GetPodLogsDetailedAsync(
        string namespaceName,
        string podName,
        string? container = null,
        int? tailLines = 100,
        bool previous = false,
        CancellationToken ct = default)
    {
        try
        {
            var stream = await _client.CoreV1.ReadNamespacedPodLogAsync(
                name: podName,
                namespaceParameter: namespaceName,
                container: container,
                previous: previous ? true : null,
                tailLines: tailLines ?? 100,
                cancellationToken: ct);

            using var reader = new StreamReader(stream);
            var logs = await reader.ReadToEndAsync(ct);
            return new K8sPodLogsResultDto(podName, container, logs, previous);
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.BadRequest)
        {
            var cleanMessage = ExtractK8sErrorMessage(ex);
            string reason = "LogUnavailable";
            if (previous || cleanMessage.Contains("previous terminated container", StringComparison.OrdinalIgnoreCase))
            {
                reason = "NoPreviousLogs";
            }
            else
            {
                var match = Regex.Match(cleanMessage, @"is waiting to start:\s*([A-Za-z0-9_.:-]+)", RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    reason = match.Groups[1].Value;
                }
            }

            _logger.LogDebug("Pod logs unavailable for '{Namespace}/{Pod}' (container: {Container}, previous: {Previous}): {Reason} - {Message}",
                namespaceName, podName, container, previous, reason, cleanMessage);

            return new K8sPodLogsResultDto(
                PodName: podName,
                Container: container,
                Logs: string.Empty,
                Previous: previous,
                IsContainerUnavailable: true,
                UnavailableReason: reason,
                UnavailableMessage: cleanMessage);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read logs for pod '{Namespace}/{Pod}' (container: {Container}, previous: {Previous})", namespaceName, podName, container, previous);
            return new K8sPodLogsResultDto(
                PodName: podName,
                Container: container,
                Logs: string.Empty,
                Previous: previous,
                IsContainerUnavailable: true,
                UnavailableReason: "LogError",
                UnavailableMessage: ex.Message);
        }
    }

    public async Task<List<K8sDeploymentRevisionDto>> GetDeploymentRevisionsAsync(string namespaceName, string deploymentName, CancellationToken ct = default)
    {
        var revisions = new List<K8sDeploymentRevisionDto>();
        try
        {
            var deployment = await _client.AppsV1.ReadNamespacedDeploymentAsync(deploymentName, namespaceName, cancellationToken: ct);
            var currentRevStr = deployment?.Metadata?.Annotations?.TryGetValue("deployment.kubernetes.io/revision", out var cr) == true ? cr : "1";
            int.TryParse(currentRevStr, out var currentRev);

            var replicaSets = await _client.AppsV1.ListNamespacedReplicaSetAsync(namespaceName, cancellationToken: ct);
            if (replicaSets?.Items != null)
            {
                var matchingRs = replicaSets.Items.Where(rs =>
                    rs.Metadata?.OwnerReferences?.Any(o => o.Kind == "Deployment" && string.Equals(o.Name, deploymentName, StringComparison.OrdinalIgnoreCase)) == true ||
                    (rs.Metadata?.Name?.StartsWith($"{deploymentName}-", StringComparison.OrdinalIgnoreCase) == true)
                );

                foreach (var rs in matchingRs)
                {
                    var revStr = rs.Metadata?.Annotations?.TryGetValue("deployment.kubernetes.io/revision", out var r) == true ? r : "1";
                    int.TryParse(revStr, out var rev);

                    var images = rs.Spec?.Template?.Spec?.Containers?.Select(c => c.Image).Where(img => !string.IsNullOrWhiteSpace(img)).ToList() ?? new List<string>();
                    var reps = rs.Status?.Replicas ?? 0;
                    var readyReps = rs.Status?.ReadyReplicas ?? 0;
                    var isCurrent = rev == currentRev || (reps > 0 && readyReps > 0 && rev >= currentRev);

                    revisions.Add(new K8sDeploymentRevisionDto(
                        Revision: rev,
                        CreationTimestamp: rs.Metadata?.CreationTimestamp,
                        Images: images,
                        Replicas: reps,
                        ReadyReplicas: readyReps,
                        IsCurrent: isCurrent
                    ));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch deployment revisions for '{Namespace}/{Deployment}'", namespaceName, deploymentName);
        }

        if (revisions.Count == 0)
        {
            revisions.Add(new K8sDeploymentRevisionDto(1, DateTime.UtcNow, new List<string>(), 1, 1, true));
        }

        return revisions.OrderByDescending(r => r.Revision).ToList();
    }

    public async Task<bool> RollbackDeploymentAsync(string namespaceName, string deploymentName, int revision, CancellationToken ct = default)
    {
        _logger.LogInformation("Rolling back deployment '{Namespace}/{Deployment}' to revision {Revision}...", namespaceName, deploymentName, revision);
        try
        {
            var replicaSets = await _client.AppsV1.ListNamespacedReplicaSetAsync(namespaceName, cancellationToken: ct);
            var targetRs = replicaSets?.Items?.FirstOrDefault(rs =>
                (rs.Metadata?.OwnerReferences?.Any(o => o.Kind == "Deployment" && string.Equals(o.Name, deploymentName, StringComparison.OrdinalIgnoreCase)) == true ||
                 rs.Metadata?.Name?.StartsWith($"{deploymentName}-", StringComparison.OrdinalIgnoreCase) == true) &&
                rs.Metadata?.Annotations?.TryGetValue("deployment.kubernetes.io/revision", out var r) == true &&
                r == revision.ToString()
            );

            if (targetRs?.Spec?.Template != null)
            {
                var templateJson = JsonSerializer.Serialize(targetRs.Spec.Template);
                var patch = new V1Patch($"{{\"spec\": {{\"template\": {templateJson}}}}}", V1Patch.PatchType.MergePatch);
                await _client.AppsV1.PatchNamespacedDeploymentAsync(patch, deploymentName, namespaceName, cancellationToken: ct);
                _logger.LogInformation("Successfully rolled back deployment '{Namespace}/{Deployment}' to revision {Revision}", namespaceName, deploymentName, revision);
                return true;
            }

            var fallbackPatch = new V1Patch($"{{\"spec\": {{\"template\": {{\"metadata\": {{\"annotations\": {{\"controlplane.homelab/rollback-target-revision\": \"{revision}\", \"kubectl.kubernetes.io/restartedAt\": \"{DateTime.UtcNow:O}\"}}}}}}}}}}", V1Patch.PatchType.MergePatch);
            await _client.AppsV1.PatchNamespacedDeploymentAsync(fallbackPatch, deploymentName, namespaceName, cancellationToken: ct);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to rollback deployment '{Namespace}/{Deployment}' to revision {Revision}", namespaceName, deploymentName, revision);
            return false;
        }
    }

    public async Task<List<K8sEventDto>> ListEventsAsync(string? namespaceName = null, string? type = null, CancellationToken ct = default)
    {
        var eventsList = new List<K8sEventDto>();
        try
        {
            var events = string.IsNullOrWhiteSpace(namespaceName)
                ? await _client.CoreV1.ListEventForAllNamespacesAsync(cancellationToken: ct)
                : await _client.CoreV1.ListNamespacedEventAsync(namespaceName, cancellationToken: ct);

            if (events?.Items != null)
            {
                foreach (var ev in events.Items)
                {
                    var evType = ev.Type ?? "Normal";
                    if (!string.IsNullOrWhiteSpace(type) && !string.Equals(evType, type, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var lastTs = ev.LastTimestamp ?? ev.EventTime ?? ev.FirstTimestamp ?? ev.Metadata?.CreationTimestamp;

                    eventsList.Add(new K8sEventDto(
                        Name: ev.Metadata?.Name ?? string.Empty,
                        Namespace: ev.Metadata?.NamespaceProperty ?? "default",
                        Type: evType,
                        Reason: ev.Reason ?? "Unknown",
                        Message: ev.Message ?? string.Empty,
                        InvolvedObjectKind: ev.InvolvedObject?.Kind ?? "Unknown",
                        InvolvedObjectName: ev.InvolvedObject?.Name ?? string.Empty,
                        Count: ev.Count,
                        LastTimestamp: lastTs,
                        SourceComponent: ev.Source?.Component
                    ));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to list Kubernetes events");
        }

        return eventsList.OrderByDescending(e => e.LastTimestamp ?? DateTime.MinValue).Take(200).ToList();
    }

    public async Task<K8sResourceDescribeDto?> DescribeResourceAsync(
        string kind,
        string name,
        string? namespaceName = null,
        string? apiVersion = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var normalizedNs = string.IsNullOrWhiteSpace(namespaceName) ||
                           string.Equals(namespaceName.Trim(), "cluster-wide", StringComparison.OrdinalIgnoreCase)
            ? null
            : namespaceName.Trim();

        var effectiveNs = normalizedNs ?? "default";
        var normalizedKind = kind.Trim();
        var k = normalizedKind.ToLowerInvariant();

        try
        {
            switch (k)
            {
                case "pod":
                    return await DescribePodAsync(effectiveNs, name, ct);
                case "deployment":
                    return await DescribeDeploymentAsync(effectiveNs, name, ct);
                case "statefulset":
                    return await DescribeStatefulSetAsync(effectiveNs, name, ct);
                case "daemonset":
                    return await DescribeDaemonSetAsync(effectiveNs, name, ct);
                case "replicaset":
                    return await DescribeReplicaSetAsync(effectiveNs, name, ct);
                case "job":
                    return await DescribeJobAsync(effectiveNs, name, ct);
                case "cronjob":
                    return await DescribeCronJobAsync(effectiveNs, name, ct);
                case "node":
                    return await DescribeNodeAsync(name, ct);
                case "service":
                    return await DescribeServiceAsync(effectiveNs, name, ct);
                case "ingress":
                    return await DescribeIngressAsync(effectiveNs, name, ct);
                case "persistentvolumeclaim" or "pvc":
                    return await DescribePvcAsync(effectiveNs, name, ct);
                case "storageclass":
                    return await DescribeStorageClassAsync(name, ct);
                case "persistentvolume" or "pv":
                    return await DescribePersistentVolumeAsync(name, ct);
                case "configmap":
                    return await DescribeConfigMapAsync(effectiveNs, name, ct);
                case "secret":
                    return await DescribeSecretAsync(effectiveNs, name, ct);
                case "serviceaccount":
                    return await DescribeServiceAccountAsync(effectiveNs, name, ct);
                case "namespace":
                    return await DescribeNamespaceAsync(name, ct);
                default:
                    return await DescribeCustomResourceAsync(normalizedKind, name, normalizedNs, apiVersion, ct);
            }
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to describe Kubernetes resource {Kind} '{Namespace}/{Name}'", normalizedKind, normalizedNs ?? "(cluster)", name);
            throw;
        }
    }

    private async Task<K8sResourceDescribeDto?> DescribePodAsync(string ns, string name, CancellationToken ct)
    {
        var pod = await _client.CoreV1.ReadNamespacedPodAsync(name, ns, cancellationToken: ct);
        if (pod == null) return null;

        var summary = MapPodSummary(pod);
        var events = await ListScopedEventsAsync(ns, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name }, "Pod", ct);
        var severity = DeterminePodSeverity(summary);

        var sections = new List<K8sResourceSectionDto>();
        var schedulingItems = new List<K8sKeyValueDto>
        {
            new("Phase", pod.Status?.Phase ?? "Unknown"),
            new("Effective Status", summary.EffectiveStatus ?? summary.Phase),
            new("Node", pod.Spec?.NodeName ?? "Unassigned"),
            new("Pod IP", pod.Status?.PodIP ?? "-"),
            new("Host IP", pod.Status?.HostIP ?? "-"),
            new("QoS Class", pod.Status?.QosClass ?? "-"),
            new("Service Account", pod.Spec?.ServiceAccountName ?? "default"),
            new("Restart Policy", pod.Spec?.RestartPolicy ?? "Always")
        };
        if (!string.IsNullOrWhiteSpace(summary.StatusReason))
            schedulingItems.Add(new("Status Reason", summary.StatusReason));
        if (!string.IsNullOrWhiteSpace(summary.StatusMessage))
            schedulingItems.Add(new("Status Message", summary.StatusMessage));
        sections.Add(new K8sResourceSectionDto("Scheduling & Identity", schedulingItems));

        if (pod.Spec?.Containers is { Count: > 0 })
        {
            var containerItems = pod.Spec.Containers.Select(c =>
            {
                var reqs = FormatResourceMap(c.Resources?.Requests);
                var lims = FormatResourceMap(c.Resources?.Limits);
                var ports = c.Ports is { Count: > 0 }
                    ? string.Join(", ", c.Ports.Select(p => $"{p.ContainerPort}/{p.Protocol ?? "TCP"}"))
                    : "-";
                return new K8sKeyValueDto(c.Name, $"{c.Image} | Ports: {ports} | Req: {reqs} | Lim: {lims}");
            }).ToList();
            sections.Add(new K8sResourceSectionDto("Containers Spec", containerItems));
        }

        if (pod.Spec?.Volumes is { Count: > 0 })
        {
            var volItems = pod.Spec.Volumes.Select(v => new K8sKeyValueDto(v.Name, DescribeVolumeSource(v))).ToList();
            sections.Add(new K8sResourceSectionDto("Volumes", volItems));
        }

        if (pod.Spec?.NodeSelector is { Count: > 0 } || pod.Spec?.Tolerations is { Count: > 0 })
        {
            var schedConstraints = new List<K8sKeyValueDto>();
            if (pod.Spec.NodeSelector is { Count: > 0 })
            {
                schedConstraints.Add(new("Node Selector", string.Join(", ", pod.Spec.NodeSelector.Select(kv => $"{kv.Key}={kv.Value}"))));
            }
            if (pod.Spec.Tolerations is { Count: > 0 })
            {
                schedConstraints.Add(new("Tolerations", string.Join("; ", pod.Spec.Tolerations.Select(t => $"{t.Key ?? "*"}:{t.Effect ?? "*"} ({t.OperatorProperty ?? "Equal"})"))));
            }
            sections.Add(new K8sResourceSectionDto("Placement Constraints", schedConstraints));
        }

        return BuildDescribeDto(
            clusterId: string.Empty,
            kind: "Pod",
            apiVersion: pod.ApiVersion ?? "v1",
            meta: pod.Metadata,
            isClusterScoped: false,
            statusSummary: summary.EffectiveStatus ?? summary.Phase,
            statusSeverity: severity,
            conditions: MapPodConditionsToResourceConditions(summary.Conditions),
            sections: sections,
            containerStatuses: summary.ContainerStatuses,
            initContainerStatuses: summary.InitContainerStatuses,
            relatedPods: null,
            events: events,
            liveYaml: SerializeLiveYaml(pod, pod.Metadata));
    }

    private async Task<K8sResourceDescribeDto?> DescribeDeploymentAsync(string ns, string name, CancellationToken ct)
    {
        var dep = await _client.AppsV1.ReadNamespacedDeploymentAsync(name, ns, cancellationToken: ct);
        if (dep == null) return null;

        var rsList = await _client.AppsV1.ListNamespacedReplicaSetAsync(ns, cancellationToken: ct);
        var ownedRsNames = new HashSet<string>(
            rsList?.Items?
                .Where(rs => rs.Metadata?.OwnerReferences?.Any(o => string.Equals(o.Kind, "Deployment", StringComparison.OrdinalIgnoreCase) && string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)) == true)
                .Select(rs => rs.Metadata!.Name!)
                .Where(n => !string.IsNullOrWhiteSpace(n)) ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);

        var podsTask = _client.CoreV1.ListNamespacedPodAsync(ns, cancellationToken: ct);
        var allPods = (await podsTask)?.Items ?? new List<V1Pod>();
        var matchingPods = allPods
            .Where(p => p.Metadata?.OwnerReferences?.Any(o =>
                (string.Equals(o.Kind, "ReplicaSet", StringComparison.OrdinalIgnoreCase) && ownedRsNames.Contains(o.Name ?? string.Empty)) ||
                (string.Equals(o.Kind, "Deployment", StringComparison.OrdinalIgnoreCase) && string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase))) == true
                || MatchesSelector(p.Metadata?.Labels, dep.Spec?.Selector?.MatchLabels))
            .Take(50)
            .Select(p => MapPodSummary(p))
            .ToList();

        var involvedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
        foreach (var rsName in ownedRsNames) involvedNames.Add(rsName);
        foreach (var p in matchingPods) involvedNames.Add(p.Name);

        var events = await ListScopedEventsAsync(ns, involvedNames, null, ct);

        var desired = dep.Spec?.Replicas ?? 0;
        var ready = dep.Status?.ReadyReplicas ?? 0;
        var available = dep.Status?.AvailableReplicas ?? 0;
        var updated = dep.Status?.UpdatedReplicas ?? 0;
        var conditions = dep.Status?.Conditions?
            .Select(c => new K8sResourceConditionDto(c.Type ?? "Unknown", c.Status ?? "Unknown", c.Reason, c.Message, c.LastTransitionTime))
            .ToList() ?? new List<K8sResourceConditionDto>();

        var (statusSummary, severity) = ComputeControllerStatus(desired, ready, available, matchingPods, conditions);

        var sections = new List<K8sResourceSectionDto>
        {
            new("Rollout & Replicas", new List<K8sKeyValueDto>
            {
                new("Replicas", $"{ready}/{desired} ready ({updated} updated, {available} available)"),
                new("Strategy", dep.Spec?.Strategy?.Type ?? "RollingUpdate"),
                new("Revision", dep.Metadata?.Annotations?.TryGetValue("deployment.kubernetes.io/revision", out var rev) == true ? rev : "-"),
                new("Selector", FormatSelector(dep.Spec?.Selector?.MatchLabels))
            }),
            BuildPodTemplateSection(dep.Spec?.Template)
        };

        return BuildDescribeDto(
            clusterId: string.Empty,
            kind: "Deployment",
            apiVersion: dep.ApiVersion ?? "apps/v1",
            meta: dep.Metadata,
            isClusterScoped: false,
            statusSummary: statusSummary,
            statusSeverity: severity,
            conditions: conditions,
            sections: sections,
            containerStatuses: null,
            initContainerStatuses: null,
            relatedPods: matchingPods,
            events: events,
            liveYaml: SerializeLiveYaml(dep, dep.Metadata));
    }

    private async Task<K8sResourceDescribeDto?> DescribeStatefulSetAsync(string ns, string name, CancellationToken ct)
    {
        var sts = await _client.AppsV1.ReadNamespacedStatefulSetAsync(name, ns, cancellationToken: ct);
        if (sts == null) return null;

        var allPods = (await _client.CoreV1.ListNamespacedPodAsync(ns, cancellationToken: ct))?.Items ?? new List<V1Pod>();
        var matchingPods = allPods
            .Where(p => p.Metadata?.OwnerReferences?.Any(o => string.Equals(o.Kind, "StatefulSet", StringComparison.OrdinalIgnoreCase) && string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)) == true)
            .Take(50)
            .Select(p => MapPodSummary(p))
            .ToList();

        var involvedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
        foreach (var p in matchingPods) involvedNames.Add(p.Name);
        var events = await ListScopedEventsAsync(ns, involvedNames, null, ct);

        var desired = sts.Spec?.Replicas ?? 0;
        var ready = sts.Status?.ReadyReplicas ?? 0;
        var conditions = sts.Status?.Conditions?
            .Select(c => new K8sResourceConditionDto(c.Type ?? "Unknown", c.Status ?? "Unknown", c.Reason, c.Message, c.LastTransitionTime))
            .ToList() ?? new List<K8sResourceConditionDto>();
        var (statusSummary, severity) = ComputeControllerStatus(desired, ready, ready, matchingPods, conditions);

        var sections = new List<K8sResourceSectionDto>
        {
            new("StatefulSet Spec & Status", new List<K8sKeyValueDto>
            {
                new("Replicas", $"{ready}/{desired} ready ({sts.Status?.CurrentReplicas ?? 0} current, {sts.Status?.UpdatedReplicas ?? 0} updated)"),
                new("Service Name", sts.Spec?.ServiceName ?? "-"),
                new("Pod Management Policy", sts.Spec?.PodManagementPolicy ?? "OrderedReady"),
                new("Update Strategy", sts.Spec?.UpdateStrategy?.Type ?? "RollingUpdate")
            }),
            BuildPodTemplateSection(sts.Spec?.Template)
        };

        return BuildDescribeDto(string.Empty, "StatefulSet", sts.ApiVersion ?? "apps/v1", sts.Metadata, false, statusSummary, severity, conditions, sections, null, null, matchingPods, events, SerializeLiveYaml(sts, sts.Metadata));
    }

    private async Task<K8sResourceDescribeDto?> DescribeDaemonSetAsync(string ns, string name, CancellationToken ct)
    {
        var ds = await _client.AppsV1.ReadNamespacedDaemonSetAsync(name, ns, cancellationToken: ct);
        if (ds == null) return null;

        var allPods = (await _client.CoreV1.ListNamespacedPodAsync(ns, cancellationToken: ct))?.Items ?? new List<V1Pod>();
        var matchingPods = allPods
            .Where(p => p.Metadata?.OwnerReferences?.Any(o => string.Equals(o.Kind, "DaemonSet", StringComparison.OrdinalIgnoreCase) && string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)) == true)
            .Take(50)
            .Select(p => MapPodSummary(p))
            .ToList();

        var involvedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
        foreach (var p in matchingPods) involvedNames.Add(p.Name);
        var events = await ListScopedEventsAsync(ns, involvedNames, null, ct);

        var desired = ds.Status?.DesiredNumberScheduled ?? 0;
        var ready = ds.Status?.NumberReady ?? 0;
        var available = ds.Status?.NumberAvailable ?? 0;
        var conditions = ds.Status?.Conditions?
            .Select(c => new K8sResourceConditionDto(c.Type ?? "Unknown", c.Status ?? "Unknown", c.Reason, c.Message, c.LastTransitionTime))
            .ToList() ?? new List<K8sResourceConditionDto>();
        var (statusSummary, severity) = ComputeControllerStatus(desired, ready, available, matchingPods, conditions);

        var sections = new List<K8sResourceSectionDto>
        {
            new("DaemonSet Scheduling", new List<K8sKeyValueDto>
            {
                new("Desired Scheduled", desired.ToString()),
                new("Current Scheduled", (ds.Status?.CurrentNumberScheduled ?? 0).ToString()),
                new("Number Ready", ready.ToString()),
                new("Number Available", available.ToString()),
                new("Number Misscheduled", (ds.Status?.NumberMisscheduled ?? 0).ToString()),
                new("Update Strategy", ds.Spec?.UpdateStrategy?.Type ?? "RollingUpdate")
            }),
            BuildPodTemplateSection(ds.Spec?.Template)
        };

        return BuildDescribeDto(string.Empty, "DaemonSet", ds.ApiVersion ?? "apps/v1", ds.Metadata, false, statusSummary, severity, conditions, sections, null, null, matchingPods, events, SerializeLiveYaml(ds, ds.Metadata));
    }

    private async Task<K8sResourceDescribeDto?> DescribeReplicaSetAsync(string ns, string name, CancellationToken ct)
    {
        var rs = await _client.AppsV1.ReadNamespacedReplicaSetAsync(name, ns, cancellationToken: ct);
        if (rs == null) return null;

        var allPods = (await _client.CoreV1.ListNamespacedPodAsync(ns, cancellationToken: ct))?.Items ?? new List<V1Pod>();
        var matchingPods = allPods
            .Where(p => p.Metadata?.OwnerReferences?.Any(o => string.Equals(o.Kind, "ReplicaSet", StringComparison.OrdinalIgnoreCase) && string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)) == true)
            .Take(50)
            .Select(p => MapPodSummary(p))
            .ToList();

        var involvedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
        foreach (var p in matchingPods) involvedNames.Add(p.Name);
        var events = await ListScopedEventsAsync(ns, involvedNames, null, ct);

        var desired = rs.Spec?.Replicas ?? 0;
        var ready = rs.Status?.ReadyReplicas ?? 0;
        var conditions = rs.Status?.Conditions?
            .Select(c => new K8sResourceConditionDto(c.Type ?? "Unknown", c.Status ?? "Unknown", c.Reason, c.Message, c.LastTransitionTime))
            .ToList() ?? new List<K8sResourceConditionDto>();
        var (statusSummary, severity) = ComputeControllerStatus(desired, ready, rs.Status?.AvailableReplicas ?? ready, matchingPods, conditions);

        var sections = new List<K8sResourceSectionDto>
        {
            new("ReplicaSet Status", new List<K8sKeyValueDto>
            {
                new("Replicas", $"{ready}/{desired} ready"),
                new("Selector", FormatSelector(rs.Spec?.Selector?.MatchLabels))
            }),
            BuildPodTemplateSection(rs.Spec?.Template)
        };

        return BuildDescribeDto(string.Empty, "ReplicaSet", rs.ApiVersion ?? "apps/v1", rs.Metadata, false, statusSummary, severity, conditions, sections, null, null, matchingPods, events, SerializeLiveYaml(rs, rs.Metadata));
    }

    private async Task<K8sResourceDescribeDto?> DescribeJobAsync(string ns, string name, CancellationToken ct)
    {
        var job = await _client.BatchV1.ReadNamespacedJobAsync(name, ns, cancellationToken: ct);
        if (job == null) return null;

        var allPods = (await _client.CoreV1.ListNamespacedPodAsync(ns, cancellationToken: ct))?.Items ?? new List<V1Pod>();
        var matchingPods = allPods
            .Where(p => p.Metadata?.OwnerReferences?.Any(o => string.Equals(o.Kind, "Job", StringComparison.OrdinalIgnoreCase) && string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)) == true)
            .Take(50)
            .Select(p => MapPodSummary(p))
            .ToList();

        var involvedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
        foreach (var p in matchingPods) involvedNames.Add(p.Name);
        var events = await ListScopedEventsAsync(ns, involvedNames, null, ct);

        var conditions = job.Status?.Conditions?
            .Select(c => new K8sResourceConditionDto(c.Type ?? "Unknown", c.Status ?? "Unknown", c.Reason, c.Message, c.LastTransitionTime))
            .ToList() ?? new List<K8sResourceConditionDto>();

        var succeeded = job.Status?.Succeeded ?? 0;
        var failed = job.Status?.Failed ?? 0;
        var active = job.Status?.Active ?? 0;
        var isFailed = conditions.Any(c => string.Equals(c.Type, "Failed", StringComparison.OrdinalIgnoreCase) && string.Equals(c.Status, "True", StringComparison.OrdinalIgnoreCase));
        var isComplete = conditions.Any(c => string.Equals(c.Type, "Complete", StringComparison.OrdinalIgnoreCase) && string.Equals(c.Status, "True", StringComparison.OrdinalIgnoreCase));

        var statusSummary = isFailed ? "Failed" : isComplete ? "Complete" : active > 0 ? $"Running ({active} active)" : $"{succeeded} succeeded";
        var severity = isFailed ? "Error" : isComplete ? "Healthy" : "Warning";

        var sections = new List<K8sResourceSectionDto>
        {
            new("Job Execution", new List<K8sKeyValueDto>
            {
                new("Active / Succeeded / Failed", $"{active} / {succeeded} / {failed}"),
                new("Completions / Parallelism", $"{job.Spec?.Completions?.ToString() ?? "1"} / {job.Spec?.Parallelism?.ToString() ?? "1"}"),
                new("Backoff Limit", (job.Spec?.BackoffLimit ?? 6).ToString()),
                new("Start Time", job.Status?.StartTime?.ToString("u") ?? "-"),
                new("Completion Time", job.Status?.CompletionTime?.ToString("u") ?? "-")
            }),
            BuildPodTemplateSection(job.Spec?.Template)
        };

        return BuildDescribeDto(string.Empty, "Job", job.ApiVersion ?? "batch/v1", job.Metadata, false, statusSummary, severity, conditions, sections, null, null, matchingPods, events, SerializeLiveYaml(job, job.Metadata));
    }

    private async Task<K8sResourceDescribeDto?> DescribeCronJobAsync(string ns, string name, CancellationToken ct)
    {
        var cj = await _client.BatchV1.ReadNamespacedCronJobAsync(name, ns, cancellationToken: ct);
        if (cj == null) return null;

        var jobs = (await _client.BatchV1.ListNamespacedJobAsync(ns, cancellationToken: ct))?.Items ?? new List<V1Job>();
        var ownedJobNames = new HashSet<string>(
            jobs.Where(j => j.Metadata?.OwnerReferences?.Any(o => string.Equals(o.Kind, "CronJob", StringComparison.OrdinalIgnoreCase) && string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)) == true)
                .Select(j => j.Metadata!.Name!)
                .Where(n => !string.IsNullOrWhiteSpace(n)),
            StringComparer.OrdinalIgnoreCase);

        var allPods = (await _client.CoreV1.ListNamespacedPodAsync(ns, cancellationToken: ct))?.Items ?? new List<V1Pod>();
        var matchingPods = allPods
            .Where(p => p.Metadata?.OwnerReferences?.Any(o => string.Equals(o.Kind, "Job", StringComparison.OrdinalIgnoreCase) && ownedJobNames.Contains(o.Name ?? string.Empty)) == true)
            .Take(50)
            .Select(p => MapPodSummary(p))
            .ToList();

        var involvedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
        foreach (var jn in ownedJobNames) involvedNames.Add(jn);
        foreach (var p in matchingPods) involvedNames.Add(p.Name);
        var events = await ListScopedEventsAsync(ns, involvedNames, null, ct);

        var suspended = cj.Spec?.Suspend == true;
        var activeCount = cj.Status?.Active?.Count ?? 0;
        var statusSummary = suspended ? "Suspended" : activeCount > 0 ? $"Active ({activeCount})" : "Scheduled";
        var severity = suspended ? "Warning" : "Healthy";

        var sections = new List<K8sResourceSectionDto>
        {
            new("CronJob Schedule", new List<K8sKeyValueDto>
            {
                new("Schedule", cj.Spec?.Schedule ?? "-"),
                new("Suspend", suspended ? "True" : "False"),
                new("Concurrency Policy", cj.Spec?.ConcurrencyPolicy ?? "Allow"),
                new("Last Schedule Time", cj.Status?.LastScheduleTime?.ToString("u") ?? "-"),
                new("Last Successful Time", cj.Status?.LastSuccessfulTime?.ToString("u") ?? "-"),
                new("Active Jobs", activeCount.ToString())
            }),
            BuildPodTemplateSection(cj.Spec?.JobTemplate?.Spec?.Template)
        };

        return BuildDescribeDto(string.Empty, "CronJob", cj.ApiVersion ?? "batch/v1", cj.Metadata, false, statusSummary, severity, new List<K8sResourceConditionDto>(), sections, null, null, matchingPods, events, SerializeLiveYaml(cj, cj.Metadata));
    }

    private async Task<K8sResourceDescribeDto?> DescribeNodeAsync(string name, CancellationToken ct)
    {
        var node = await _client.CoreV1.ReadNodeAsync(name, cancellationToken: ct);
        if (node == null) return null;

        var events = await ListScopedEventsAsync(null, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name }, "Node", ct);
        var conditions = node.Status?.Conditions?
            .Select(c => new K8sResourceConditionDto(c.Type ?? "Unknown", c.Status ?? "Unknown", c.Reason, c.Message, c.LastTransitionTime))
            .ToList() ?? new List<K8sResourceConditionDto>();

        var isReady = conditions.Any(c => string.Equals(c.Type, "Ready", StringComparison.OrdinalIgnoreCase) && string.Equals(c.Status, "True", StringComparison.OrdinalIgnoreCase));
        var unschedulable = node.Spec?.Unschedulable == true;
        var hasPressure = conditions.Any(c => !string.Equals(c.Type, "Ready", StringComparison.OrdinalIgnoreCase) && string.Equals(c.Status, "True", StringComparison.OrdinalIgnoreCase));

        var statusSummary = !isReady ? "NotReady" : unschedulable ? "Ready,SchedulingDisabled" : hasPressure ? "Ready (Pressure)" : "Ready";
        var severity = !isReady ? "Error" : (unschedulable || hasPressure) ? "Warning" : "Healthy";

        var infoItems = new List<K8sKeyValueDto>
        {
            new("Kubelet Version", node.Status?.NodeInfo?.KubeletVersion ?? "-"),
            new("OS / Architecture", $"{node.Status?.NodeInfo?.OsImage ?? "-"} ({node.Status?.NodeInfo?.Architecture ?? "-"})"),
            new("Kernel Version", node.Status?.NodeInfo?.KernelVersion ?? "-"),
            new("Container Runtime", node.Status?.NodeInfo?.ContainerRuntimeVersion ?? "-"),
            new("Unschedulable", unschedulable ? "True" : "False")
        };
        if (node.Status?.Addresses is { Count: > 0 })
        {
            infoItems.Add(new("Addresses", string.Join(", ", node.Status.Addresses.Select(a => $"{a.Type}: {a.Address}"))));
        }

        var capacityItems = new List<K8sKeyValueDto>();
        if (node.Status?.Capacity != null)
        {
            foreach (var kv in node.Status.Capacity)
            {
                var alloc = node.Status.Allocatable != null && node.Status.Allocatable.TryGetValue(kv.Key, out var av) ? av.ToString() : "-";
                capacityItems.Add(new(kv.Key, $"Allocatable: {alloc} / Capacity: {kv.Value}"));
            }
        }

        var sections = new List<K8sResourceSectionDto>
        {
            new("Node Info & Addresses", infoItems),
            new("Capacity & Allocatable", capacityItems)
        };

        if (node.Spec?.Taints is { Count: > 0 })
        {
            sections.Add(new("Taints", node.Spec.Taints.Select(t => new K8sKeyValueDto(t.Key, $"{t.Value ?? ""}:{t.Effect}")).ToList()));
        }

        return BuildDescribeDto(string.Empty, "Node", node.ApiVersion ?? "v1", node.Metadata, true, statusSummary, severity, conditions, sections, null, null, null, events, SerializeLiveYaml(node, node.Metadata));
    }

    private async Task<K8sResourceDescribeDto?> DescribeServiceAsync(string ns, string name, CancellationToken ct)
    {
        var svc = await _client.CoreV1.ReadNamespacedServiceAsync(name, ns, cancellationToken: ct);
        if (svc == null) return null;

        V1Endpoints? endpoints = null;
        try { endpoints = await _client.CoreV1.ReadNamespacedEndpointsAsync(name, ns, cancellationToken: ct); } catch { /* ignore if missing */ }

        var events = await ListScopedEventsAsync(ns, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name }, "Service", ct);

        var readyAddresses = endpoints?.Subsets?.SelectMany(s => s.Addresses ?? new List<V1EndpointAddress>()).Select(a => a.Ip).Where(ip => !string.IsNullOrWhiteSpace(ip)).ToList() ?? new List<string>();
        var notReadyAddresses = endpoints?.Subsets?.SelectMany(s => s.NotReadyAddresses ?? new List<V1EndpointAddress>()).Select(a => a.Ip).Where(ip => !string.IsNullOrWhiteSpace(ip)).ToList() ?? new List<string>();

        var hasSelector = svc.Spec?.Selector is { Count: > 0 };
        var statusSummary = !hasSelector ? svc.Spec?.Type ?? "ClusterIP" : readyAddresses.Count > 0 ? $"{readyAddresses.Count} ready endpoint(s)" : "No ready endpoints";
        var severity = hasSelector && readyAddresses.Count == 0 ? "Warning" : "Healthy";

        var lbIngress = svc.Status?.LoadBalancer?.Ingress?.Select(i => i.Ip ?? i.Hostname).Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new List<string>();
        var netItems = new List<K8sKeyValueDto>
        {
            new("Type", svc.Spec?.Type ?? "ClusterIP"),
            new("Cluster IP", svc.Spec?.ClusterIP ?? "-"),
            new("External / LB IPs", lbIngress.Count > 0 ? string.Join(", ", lbIngress) : (svc.Spec?.ExternalIPs is { Count: > 0 } ? string.Join(", ", svc.Spec.ExternalIPs) : "-")),
            new("Session Affinity", svc.Spec?.SessionAffinity ?? "None"),
            new("Selector", FormatSelector(svc.Spec?.Selector)),
            new("Ready Endpoints", readyAddresses.Count > 0 ? string.Join(", ", readyAddresses) : "None"),
            new("Not-Ready Endpoints", notReadyAddresses.Count > 0 ? string.Join(", ", notReadyAddresses) : "None")
        };

        var sections = new List<K8sResourceSectionDto> { new("Service Networking & Endpoints", netItems) };
        if (svc.Spec?.Ports is { Count: > 0 })
        {
            sections.Add(new("Ports", svc.Spec.Ports.Select(p => new K8sKeyValueDto(
                p.Name ?? p.Port.ToString(),
                $"{p.Port} -> {p.TargetPort?.Value ?? p.Port.ToString()} ({p.Protocol ?? "TCP"}){(p.NodePort.HasValue ? $" [NodePort: {p.NodePort}]" : "")}"
            )).ToList()));
        }

        return BuildDescribeDto(string.Empty, "Service", svc.ApiVersion ?? "v1", svc.Metadata, false, statusSummary, severity, new List<K8sResourceConditionDto>(), sections, null, null, null, events, SerializeLiveYaml(svc, svc.Metadata));
    }

    private async Task<K8sResourceDescribeDto?> DescribeIngressAsync(string ns, string name, CancellationToken ct)
    {
        var ing = await _client.NetworkingV1.ReadNamespacedIngressAsync(name, ns, cancellationToken: ct);
        if (ing == null) return null;

        var events = await ListScopedEventsAsync(ns, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name }, "Ingress", ct);
        var lbAddrs = ing.Status?.LoadBalancer?.Ingress?.Select(i => i.Ip ?? i.Hostname).Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new List<string>();

        var statusSummary = lbAddrs.Count > 0 ? string.Join(", ", lbAddrs) : "Pending LoadBalancer";
        var severity = lbAddrs.Count > 0 ? "Healthy" : "Warning";

        var sections = new List<K8sResourceSectionDto>
        {
            new("Ingress Routing", new List<K8sKeyValueDto>
            {
                new("Ingress Class", ing.Spec?.IngressClassName ?? "-"),
                new("LoadBalancer Addresses", lbAddrs.Count > 0 ? string.Join(", ", lbAddrs) : "None"),
                new("TLS Secrets", ing.Spec?.Tls is { Count: > 0 } ? string.Join(", ", ing.Spec.Tls.Select(t => $"{t.SecretName ?? "-"} ({string.Join(", ", t.Hosts ?? new List<string>())})")) : "None")
            })
        };

        if (ing.Spec?.Rules is { Count: > 0 })
        {
            var ruleItems = new List<K8sKeyValueDto>();
            foreach (var r in ing.Spec.Rules)
            {
                var paths = r.Http?.Paths?.Select(p => $"{p.Path ?? "/"} -> {p.Backend?.Service?.Name}:{p.Backend?.Service?.Port?.Number?.ToString() ?? p.Backend?.Service?.Port?.Name ?? "-"}") ?? Array.Empty<string>();
                ruleItems.Add(new K8sKeyValueDto(r.Host ?? "*", string.Join("; ", paths)));
            }
            sections.Add(new("Rules & Backends", ruleItems));
        }

        return BuildDescribeDto(string.Empty, "Ingress", ing.ApiVersion ?? "networking.k8s.io/v1", ing.Metadata, false, statusSummary, severity, new List<K8sResourceConditionDto>(), sections, null, null, null, events, SerializeLiveYaml(ing, ing.Metadata));
    }

    private async Task<K8sResourceDescribeDto?> DescribePvcAsync(string ns, string name, CancellationToken ct)
    {
        var pvc = await _client.CoreV1.ReadNamespacedPersistentVolumeClaimAsync(name, ns, cancellationToken: ct);
        if (pvc == null) return null;

        var podsTask = _client.CoreV1.ListNamespacedPodAsync(ns, cancellationToken: ct);
        var eventsTask = ListScopedEventsAsync(ns, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name }, "PersistentVolumeClaim", ct);
        await Task.WhenAll(podsTask, eventsTask);

        var mountingPods = (await podsTask)?.Items?
            .Where(p => p.Spec?.Volumes?.Any(v => string.Equals(v.PersistentVolumeClaim?.ClaimName, name, StringComparison.OrdinalIgnoreCase)) == true)
            .Take(50)
            .Select(p => MapPodSummary(p))
            .ToList() ?? new List<K8sPodSummaryDto>();

        var phase = pvc.Status?.Phase ?? "Pending";
        var severity = string.Equals(phase, "Bound", StringComparison.OrdinalIgnoreCase) ? "Healthy"
            : string.Equals(phase, "Lost", StringComparison.OrdinalIgnoreCase) ? "Error" : "Warning";

        var conditions = pvc.Status?.Conditions?
            .Select(c => new K8sResourceConditionDto(c.Type ?? "Unknown", c.Status ?? "Unknown", c.Reason, c.Message, c.LastTransitionTime))
            .ToList() ?? new List<K8sResourceConditionDto>();

        var cap = pvc.Status?.Capacity != null && pvc.Status.Capacity.TryGetValue("storage", out var sc) ? sc.ToString() : null;
        var req = pvc.Spec?.Resources?.Requests != null && pvc.Spec.Resources.Requests.TryGetValue("storage", out var sr) ? sr.ToString() : "-";

        var sections = new List<K8sResourceSectionDto>
        {
            new("Volume Claim Details", new List<K8sKeyValueDto>
            {
                new("Phase", phase),
                new("StorageClass", pvc.Spec?.StorageClassName ?? "-"),
                new("Volume Name", pvc.Spec?.VolumeName ?? "Unbound"),
                new("Capacity / Requested", $"{cap ?? "Pending"} / {req}"),
                new("Access Modes", pvc.Spec?.AccessModes is { Count: > 0 } ? string.Join(", ", pvc.Spec.AccessModes) : "-"),
                new("Volume Mode", pvc.Spec?.VolumeMode ?? "Filesystem")
            })
        };

        return BuildDescribeDto(string.Empty, "PersistentVolumeClaim", pvc.ApiVersion ?? "v1", pvc.Metadata, false, phase, severity, conditions, sections, null, null, mountingPods, await eventsTask, SerializeLiveYaml(pvc, pvc.Metadata));
    }

    private async Task<K8sResourceDescribeDto?> DescribeStorageClassAsync(string name, CancellationToken ct)
    {
        var sc = await _client.StorageV1.ReadStorageClassAsync(name, cancellationToken: ct);
        if (sc == null) return null;

        var events = await ListScopedEventsAsync(null, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name }, "StorageClass", ct);
        var sections = new List<K8sResourceSectionDto>
        {
            new("StorageClass Configuration", new List<K8sKeyValueDto>
            {
                new("Provisioner", sc.Provisioner ?? "-"),
                new("Reclaim Policy", sc.ReclaimPolicy ?? "Delete"),
                new("Volume Binding Mode", sc.VolumeBindingMode ?? "Immediate"),
                new("Allow Volume Expansion", sc.AllowVolumeExpansion == true ? "True" : "False")
            })
        };
        if (sc.Parameters is { Count: > 0 })
        {
            sections.Add(new("Parameters", sc.Parameters.Select(kv => new K8sKeyValueDto(kv.Key, kv.Value)).ToList()));
        }

        return BuildDescribeDto(string.Empty, "StorageClass", sc.ApiVersion ?? "storage.k8s.io/v1", sc.Metadata, true, "Active", "Healthy", new List<K8sResourceConditionDto>(), sections, null, null, null, events, SerializeLiveYaml(sc, sc.Metadata));
    }

    private async Task<K8sResourceDescribeDto?> DescribePersistentVolumeAsync(string name, CancellationToken ct)
    {
        var pv = await _client.CoreV1.ReadPersistentVolumeAsync(name, cancellationToken: ct);
        if (pv == null) return null;

        var events = await ListScopedEventsAsync(null, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name }, "PersistentVolume", ct);
        var phase = pv.Status?.Phase ?? "Unknown";
        var severity = string.Equals(phase, "Bound", StringComparison.OrdinalIgnoreCase) || string.Equals(phase, "Available", StringComparison.OrdinalIgnoreCase) ? "Healthy" : "Warning";

        var sections = new List<K8sResourceSectionDto>
        {
            new("PersistentVolume Details", new List<K8sKeyValueDto>
            {
                new("Phase", phase),
                new("StorageClass", pv.Spec?.StorageClassName ?? "-"),
                new("Capacity", pv.Spec?.Capacity != null && pv.Spec.Capacity.TryGetValue("storage", out var cap) ? cap.ToString() : "-"),
                new("Reclaim Policy", pv.Spec?.PersistentVolumeReclaimPolicy ?? "-"),
                new("Claim", pv.Spec?.ClaimRef != null ? $"{pv.Spec.ClaimRef.NamespaceProperty}/{pv.Spec.ClaimRef.Name}" : "Unbound")
            })
        };

        return BuildDescribeDto(string.Empty, "PersistentVolume", pv.ApiVersion ?? "v1", pv.Metadata, true, phase, severity, new List<K8sResourceConditionDto>(), sections, null, null, null, events, SerializeLiveYaml(pv, pv.Metadata));
    }

    private async Task<K8sResourceDescribeDto?> DescribeConfigMapAsync(string ns, string name, CancellationToken ct)
    {
        var cm = await _client.CoreV1.ReadNamespacedConfigMapAsync(name, ns, cancellationToken: ct);
        if (cm == null) return null;

        var events = await ListScopedEventsAsync(ns, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name }, "ConfigMap", ct);
        var keyItems = cm.Data?.Select(kv => new K8sKeyValueDto(kv.Key, $"{Encoding.UTF8.GetByteCount(kv.Value ?? string.Empty)} bytes")).ToList() ?? new List<K8sKeyValueDto>();
        if (cm.BinaryData != null)
        {
            foreach (var kv in cm.BinaryData)
            {
                keyItems.Add(new K8sKeyValueDto(kv.Key, $"{kv.Value?.Length ?? 0} bytes (binary)"));
            }
        }

        var sections = new List<K8sResourceSectionDto>
        {
            new("ConfigMap Data Keys", keyItems.Count > 0 ? keyItems : new List<K8sKeyValueDto> { new("Keys", "0 entries") })
        };

        return BuildDescribeDto(string.Empty, "ConfigMap", cm.ApiVersion ?? "v1", cm.Metadata, false, $"{keyItems.Count} key(s)", "Healthy", new List<K8sResourceConditionDto>(), sections, null, null, null, events, SerializeLiveYaml(cm, cm.Metadata));
    }

    private async Task<K8sResourceDescribeDto?> DescribeSecretAsync(string ns, string name, CancellationToken ct)
    {
        var secret = await _client.CoreV1.ReadNamespacedSecretAsync(name, ns, cancellationToken: ct);
        if (secret == null) return null;

        var events = await ListScopedEventsAsync(ns, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name }, "Secret", ct);

        var keyItems = new List<K8sKeyValueDto> { new("Type", secret.Type ?? "Opaque") };
        var redactedData = new Dictionary<string, string>();
        if (secret.Data != null)
        {
            foreach (var kv in secret.Data)
            {
                var len = kv.Value?.Length ?? 0;
                keyItems.Add(new K8sKeyValueDto(kv.Key, $"<REDACTED: {len} bytes>"));
                redactedData[kv.Key] = $"<REDACTED: {len} bytes>";
            }
        }
        if (secret.StringData != null)
        {
            foreach (var kv in secret.StringData)
            {
                var len = Encoding.UTF8.GetByteCount(kv.Value ?? string.Empty);
                keyItems.Add(new K8sKeyValueDto(kv.Key, $"<REDACTED: {len} bytes>"));
                redactedData[kv.Key] = $"<REDACTED: {len} bytes>";
            }
        }

        var redactedMeta = CloneMetadataWithoutManagedFields(secret.Metadata, redactSecretAnnotations: true);
        var redactedObj = new
        {
            apiVersion = secret.ApiVersion ?? "v1",
            kind = "Secret",
            metadata = redactedMeta,
            type = secret.Type ?? "Opaque",
            data = redactedData
        };
        var liveYaml = k8s.KubernetesYaml.Serialize(redactedObj);

        var sections = new List<K8sResourceSectionDto>
        {
            new("Secret Summary (Values Redacted)", keyItems)
        };

        return BuildDescribeDto(
            clusterId: string.Empty,
            kind: "Secret",
            apiVersion: secret.ApiVersion ?? "v1",
            meta: redactedMeta,
            isClusterScoped: false,
            statusSummary: secret.Type ?? "Opaque",
            statusSeverity: "Healthy",
            conditions: new List<K8sResourceConditionDto>(),
            sections: sections,
            containerStatuses: null,
            initContainerStatuses: null,
            relatedPods: null,
            events: events,
            liveYaml: liveYaml,
            secretsMasked: true);
    }

    private async Task<K8sResourceDescribeDto?> DescribeServiceAccountAsync(string ns, string name, CancellationToken ct)
    {
        var sa = await _client.CoreV1.ReadNamespacedServiceAccountAsync(name, ns, cancellationToken: ct);
        if (sa == null) return null;

        var events = await ListScopedEventsAsync(ns, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name }, "ServiceAccount", ct);
        var sections = new List<K8sResourceSectionDto>
        {
            new("ServiceAccount Details", new List<K8sKeyValueDto>
            {
                new("Secrets", sa.Secrets is { Count: > 0 } ? string.Join(", ", sa.Secrets.Select(s => s.Name)) : "None"),
                new("ImagePullSecrets", sa.ImagePullSecrets is { Count: > 0 } ? string.Join(", ", sa.ImagePullSecrets.Select(s => s.Name)) : "None")
            })
        };

        return BuildDescribeDto(string.Empty, "ServiceAccount", sa.ApiVersion ?? "v1", sa.Metadata, false, "Active", "Healthy", new List<K8sResourceConditionDto>(), sections, null, null, null, events, SerializeLiveYaml(sa, sa.Metadata));
    }

    private async Task<K8sResourceDescribeDto?> DescribeNamespaceAsync(string name, CancellationToken ct)
    {
        var nsObj = await _client.CoreV1.ReadNamespaceAsync(name, cancellationToken: ct);
        if (nsObj == null) return null;

        var events = await ListScopedEventsAsync(null, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name }, "Namespace", ct);
        var phase = nsObj.Status?.Phase ?? "Active";
        var severity = string.Equals(phase, "Active", StringComparison.OrdinalIgnoreCase) ? "Healthy" : "Warning";
        var conditions = nsObj.Status?.Conditions?
            .Select(c => new K8sResourceConditionDto(c.Type ?? "Unknown", c.Status ?? "Unknown", c.Reason, c.Message, c.LastTransitionTime))
            .ToList() ?? new List<K8sResourceConditionDto>();

        var sections = new List<K8sResourceSectionDto>
        {
            new("Namespace Status", new List<K8sKeyValueDto>
            {
                new("Phase", phase),
                new("Finalizers", nsObj.Spec?.Finalizers is { Count: > 0 } ? string.Join(", ", nsObj.Spec.Finalizers) : "None")
            })
        };

        return BuildDescribeDto(string.Empty, "Namespace", nsObj.ApiVersion ?? "v1", nsObj.Metadata, true, phase, severity, conditions, sections, null, null, null, events, SerializeLiveYaml(nsObj, nsObj.Metadata));
    }

    private async Task<K8sResourceDescribeDto?> DescribeCustomResourceAsync(
        string kind,
        string name,
        string? ns,
        string? apiVersion,
        CancellationToken ct)
    {
        var crds = await _client.ApiextensionsV1.ListCustomResourceDefinitionAsync(cancellationToken: ct);
        if (crds?.Items == null || crds.Items.Count == 0) return null;

        string? preferredGroup = null;
        if (!string.IsNullOrWhiteSpace(apiVersion) && apiVersion.Contains('/'))
        {
            preferredGroup = apiVersion.Split('/')[0];
        }

        var matchingCrd = crds.Items.FirstOrDefault(c =>
            (preferredGroup == null || string.Equals(c.Spec?.Group, preferredGroup, StringComparison.OrdinalIgnoreCase)) &&
            (string.Equals(c.Spec?.Names?.Kind, kind, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(c.Spec?.Names?.Singular, kind, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(c.Spec?.Names?.Plural, kind, StringComparison.OrdinalIgnoreCase) ||
             (c.Spec?.Names?.ShortNames?.Any(s => string.Equals(s, kind, StringComparison.OrdinalIgnoreCase)) == true)))
            ?? crds.Items.FirstOrDefault(c =>
                string.Equals(c.Spec?.Names?.Kind, kind, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.Spec?.Names?.Plural, kind, StringComparison.OrdinalIgnoreCase));

        if (matchingCrd?.Spec == null || string.IsNullOrWhiteSpace(matchingCrd.Spec.Group) || string.IsNullOrWhiteSpace(matchingCrd.Spec.Names?.Plural))
        {
            return null;
        }

        var group = matchingCrd.Spec.Group;
        var version = matchingCrd.Spec.Versions?.FirstOrDefault(v => v.Served)?.Name
            ?? matchingCrd.Spec.Versions?.FirstOrDefault()?.Name
            ?? "v1";
        var plural = matchingCrd.Spec.Names.Plural;
        var resolvedKind = matchingCrd.Spec.Names.Kind ?? kind;
        var isClusterScoped = string.Equals(matchingCrd.Spec.Scope, "Cluster", StringComparison.OrdinalIgnoreCase);

        object? rawObj = isClusterScoped || string.IsNullOrWhiteSpace(ns)
            ? await _client.CustomObjects.GetClusterCustomObjectAsync(group, version, plural, name, cancellationToken: ct)
            : await _client.CustomObjects.GetNamespacedCustomObjectAsync(group, version, ns, plural, name, cancellationToken: ct);

        if (rawObj == null) return null;

        var jsonText = rawObj is JsonElement je ? je.GetRawText() : JsonSerializer.Serialize(rawObj);
        var rootNode = JsonNode.Parse(jsonText) as JsonObject;
        if (rootNode == null) return null;

        var metaObj = rootNode["metadata"] as JsonObject;
        metaObj?.Remove("managedFields");

        var objNs = isClusterScoped ? null : (metaObj?["namespace"]?.GetValue<string>() ?? ns ?? "default");
        var uid = metaObj?["uid"]?.GetValue<string>();
        DateTime? created = null;
        if (DateTime.TryParse(metaObj?["creationTimestamp"]?.GetValue<string>(), out var parsedCreated))
        {
            created = parsedCreated;
        }

        var labels = ExtractJsonStringMap(metaObj?["labels"] as JsonObject);
        var annotations = ExtractJsonStringMap(metaObj?["annotations"] as JsonObject);
        var ownerRefs = new List<K8sOwnerReferenceDto>();
        if (metaObj?["ownerReferences"] is JsonArray ownerArr)
        {
            foreach (var o in ownerArr.OfType<JsonObject>())
            {
                var ok = o["kind"]?.GetValue<string>();
                var on = o["name"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(ok) && !string.IsNullOrWhiteSpace(on))
                {
                    ownerRefs.Add(new K8sOwnerReferenceDto(ok, on));
                }
            }
        }

        var conditions = new List<K8sResourceConditionDto>();
        var statusObj = rootNode["status"] as JsonObject;
        if (statusObj?["conditions"] is JsonArray condArr)
        {
            foreach (var c in condArr.OfType<JsonObject>())
            {
                DateTime? ltt = DateTime.TryParse(c["lastTransitionTime"]?.GetValue<string>(), out var dt) ? dt : null;
                conditions.Add(new K8sResourceConditionDto(
                    Type: c["type"]?.GetValue<string>() ?? "Unknown",
                    Status: c["status"]?.GetValue<string>() ?? "Unknown",
                    Reason: c["reason"]?.GetValue<string>(),
                    Message: c["message"]?.GetValue<string>(),
                    LastTransitionTime: ltt));
            }
        }

        var sections = new List<K8sResourceSectionDto>();
        if (statusObj != null)
        {
            var statusItems = statusObj
                .Where(kv => kv.Key != "conditions" && kv.Value != null)
                .Select(kv => new K8sKeyValueDto(kv.Key, FormatJsonNodeSummary(kv.Value!)))
                .ToList();
            if (statusItems.Count > 0) sections.Add(new K8sResourceSectionDto("Status", statusItems));
        }

        if (rootNode["spec"] is JsonObject specObj)
        {
            var specItems = specObj
                .Where(kv => kv.Value != null)
                .Take(20)
                .Select(kv => new K8sKeyValueDto(kv.Key, FormatJsonNodeSummary(kv.Value!)))
                .ToList();
            if (specItems.Count > 0) sections.Add(new K8sResourceSectionDto("Spec Highlights", specItems));
        }

        var (statusSummary, severity) = ComputeConditionSummary(conditions, statusObj?["phase"]?.GetValue<string>() ?? statusObj?["state"]?.GetValue<string>());
        var events = await ListScopedEventsAsync(objNs, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name }, resolvedKind, ct);

        var yamlInput = k8s.KubernetesYaml.Deserialize<object>(rootNode.ToJsonString());
        var liveYaml = k8s.KubernetesYaml.Serialize(yamlInput);

        return new K8sResourceDescribeDto(
            ClusterId: string.Empty,
            Kind: resolvedKind,
            ApiVersion: rootNode["apiVersion"]?.GetValue<string>() ?? $"{group}/{version}",
            Name: metaObj?["name"]?.GetValue<string>() ?? name,
            Namespace: objNs,
            IsClusterScoped: isClusterScoped,
            Uid: uid,
            CreationTimestamp: created,
            StatusSummary: statusSummary,
            StatusSeverity: severity,
            Labels: labels,
            Annotations: annotations,
            OwnerReferences: ownerRefs,
            Conditions: conditions,
            Sections: sections,
            ContainerStatuses: null,
            InitContainerStatuses: null,
            RelatedPods: null,
            Events: events,
            LiveYaml: liveYaml,
            SecretsMasked: false);
    }

    private async Task<List<K8sEventDto>> ListScopedEventsAsync(
        string? ns,
        HashSet<string> involvedNames,
        string? involvedKind,
        CancellationToken ct)
    {
        var eventsList = new List<K8sEventDto>();
        try
        {
            var fieldSelector = involvedNames.Count == 1 ? $"involvedObject.name={involvedNames.First()}" : null;
            var events = string.IsNullOrWhiteSpace(ns)
                ? await _client.CoreV1.ListEventForAllNamespacesAsync(fieldSelector: fieldSelector, cancellationToken: ct)
                : await _client.CoreV1.ListNamespacedEventAsync(ns, fieldSelector: fieldSelector, cancellationToken: ct);

            if (events?.Items != null)
            {
                foreach (var ev in events.Items)
                {
                    var objName = ev.InvolvedObject?.Name ?? string.Empty;
                    if (!involvedNames.Contains(objName)) continue;
                    if (!string.IsNullOrWhiteSpace(involvedKind) &&
                        !string.Equals(ev.InvolvedObject?.Kind, involvedKind, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var lastTs = ev.LastTimestamp ?? ev.EventTime ?? ev.FirstTimestamp ?? ev.Metadata?.CreationTimestamp;
                    eventsList.Add(new K8sEventDto(
                        Name: ev.Metadata?.Name ?? string.Empty,
                        Namespace: ev.Metadata?.NamespaceProperty ?? ns ?? "default",
                        Type: ev.Type ?? "Normal",
                        Reason: ev.Reason ?? "Unknown",
                        Message: ev.Message ?? string.Empty,
                        InvolvedObjectKind: ev.InvolvedObject?.Kind ?? "Unknown",
                        InvolvedObjectName: objName,
                        Count: ev.Count,
                        LastTimestamp: lastTs,
                        SourceComponent: ev.Source?.Component
                    ));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to list scoped events for {Namespace}", ns ?? "(all)");
        }

        return eventsList.OrderByDescending(e => e.LastTimestamp ?? DateTime.MinValue).Take(100).ToList();
    }

    private static K8sResourceDescribeDto BuildDescribeDto(
        string clusterId,
        string kind,
        string apiVersion,
        V1ObjectMeta? meta,
        bool isClusterScoped,
        string? statusSummary,
        string statusSeverity,
        List<K8sResourceConditionDto> conditions,
        List<K8sResourceSectionDto> sections,
        List<K8sContainerStateDto>? containerStatuses,
        List<K8sContainerStateDto>? initContainerStatuses,
        List<K8sPodSummaryDto>? relatedPods,
        List<K8sEventDto> events,
        string liveYaml,
        bool secretsMasked = false)
    {
        var ownerRefs = meta?.OwnerReferences?
            .Where(o => !string.IsNullOrWhiteSpace(o.Kind) && !string.IsNullOrWhiteSpace(o.Name))
            .Select(o => new K8sOwnerReferenceDto(o.Kind, o.Name))
            .ToList() ?? new List<K8sOwnerReferenceDto>();

        return new K8sResourceDescribeDto(
            ClusterId: clusterId,
            Kind: kind,
            ApiVersion: apiVersion,
            Name: meta?.Name ?? string.Empty,
            Namespace: isClusterScoped ? null : meta?.NamespaceProperty,
            IsClusterScoped: isClusterScoped,
            Uid: meta?.Uid,
            CreationTimestamp: meta?.CreationTimestamp,
            StatusSummary: statusSummary,
            StatusSeverity: statusSeverity,
            Labels: meta?.Labels != null ? new Dictionary<string, string>(meta.Labels) : new Dictionary<string, string>(),
            Annotations: meta?.Annotations != null ? new Dictionary<string, string>(meta.Annotations) : new Dictionary<string, string>(),
            OwnerReferences: ownerRefs,
            Conditions: conditions,
            Sections: sections,
            ContainerStatuses: containerStatuses,
            InitContainerStatuses: initContainerStatuses,
            RelatedPods: relatedPods,
            Events: events,
            LiveYaml: liveYaml,
            SecretsMasked: secretsMasked);
    }

    private static string SerializeLiveYaml(object? obj, V1ObjectMeta? metadata)
    {
        if (obj == null) return string.Empty;
        var originalManagedFields = metadata?.ManagedFields;
        if (metadata != null) metadata.ManagedFields = null;
        try
        {
            return k8s.KubernetesYaml.Serialize(obj);
        }
        finally
        {
            if (metadata != null) metadata.ManagedFields = originalManagedFields;
        }
    }

    private static V1ObjectMeta? CloneMetadataWithoutManagedFields(V1ObjectMeta? meta, bool redactSecretAnnotations = false)
    {
        if (meta == null) return null;

        Dictionary<string, string>? annotations = null;
        if (meta.Annotations != null)
        {
            annotations = new Dictionary<string, string>(meta.Annotations);
            if (redactSecretAnnotations)
            {
                foreach (var key in annotations.Keys.ToList())
                {
                    if (string.Equals(key, "kubectl.kubernetes.io/last-applied-configuration", StringComparison.OrdinalIgnoreCase))
                    {
                        var len = Encoding.UTF8.GetByteCount(annotations[key] ?? string.Empty);
                        annotations[key] = $"<REDACTED: {len} bytes>";
                    }
                }
            }
        }

        return new V1ObjectMeta
        {
            Name = meta.Name,
            NamespaceProperty = meta.NamespaceProperty,
            Uid = meta.Uid,
            ResourceVersion = meta.ResourceVersion,
            CreationTimestamp = meta.CreationTimestamp,
            Labels = meta.Labels != null ? new Dictionary<string, string>(meta.Labels) : null,
            Annotations = annotations,
            OwnerReferences = meta.OwnerReferences
        };
    }

    private static List<K8sResourceConditionDto> MapPodConditionsToResourceConditions(List<K8sPodConditionDto>? conditions)
        => conditions?.Select(c => new K8sResourceConditionDto(c.Type, c.Status, c.Reason, c.Message, c.LastTransitionTime)).ToList()
           ?? new List<K8sResourceConditionDto>();

    private static string DeterminePodSeverity(K8sPodSummaryDto pod)
    {
        if (pod.IsTerminating) return "Warning";
        var eff = pod.EffectiveStatus ?? pod.Phase;
        if (eff.Contains("BackOff", StringComparison.OrdinalIgnoreCase) ||
            eff.Contains("Err", StringComparison.OrdinalIgnoreCase) ||
            eff.Contains("OOMKilled", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(eff, "Failed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(eff, "Unschedulable", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(eff, "Evicted", StringComparison.OrdinalIgnoreCase))
        {
            return "Error";
        }
        if (pod.IsReady || string.Equals(eff, "Completed", StringComparison.OrdinalIgnoreCase) || string.Equals(eff, "Succeeded", StringComparison.OrdinalIgnoreCase))
        {
            return "Healthy";
        }
        return "Warning";
    }

    private static (string Summary, string Severity) ComputeControllerStatus(
        int desired,
        int ready,
        int available,
        List<K8sPodSummaryDto> pods,
        List<K8sResourceConditionDto> conditions)
    {
        if (desired == 0) return ("Scaled to 0", "Healthy");
        if (ready >= desired && available >= desired) return ($"{ready}/{desired} Ready", "Healthy");

        var hasErrorPod = pods.Any(p => DeterminePodSeverity(p) == "Error");
        var hasReplicaFailure = conditions.Any(c => string.Equals(c.Type, "ReplicaFailure", StringComparison.OrdinalIgnoreCase) && string.Equals(c.Status, "True", StringComparison.OrdinalIgnoreCase));
        var severity = (hasErrorPod || hasReplicaFailure) ? "Error" : "Warning";
        return ($"{ready}/{desired} Ready", severity);
    }

    private static (string? Summary, string Severity) ComputeConditionSummary(List<K8sResourceConditionDto> conditions, string? fallbackPhase)
    {
        var readyCond = conditions.FirstOrDefault(c => string.Equals(c.Type, "Ready", StringComparison.OrdinalIgnoreCase));
        if (readyCond != null)
        {
            var isTrue = string.Equals(readyCond.Status, "True", StringComparison.OrdinalIgnoreCase);
            return (isTrue ? "Ready" : (readyCond.Reason ?? "NotReady"), isTrue ? "Healthy" : "Warning");
        }
        if (!string.IsNullOrWhiteSpace(fallbackPhase))
        {
            var ok = string.Equals(fallbackPhase, "Active", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(fallbackPhase, "Ready", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(fallbackPhase, "Bound", StringComparison.OrdinalIgnoreCase);
            return (fallbackPhase, ok ? "Healthy" : "Warning");
        }
        return (conditions.Count > 0 ? "Active" : null, "Healthy");
    }

    private static K8sResourceSectionDto BuildPodTemplateSection(V1PodTemplateSpec? template)
    {
        var items = new List<K8sKeyValueDto>();
        if (template?.Spec?.Containers != null)
        {
            foreach (var c in template.Spec.Containers)
            {
                items.Add(new K8sKeyValueDto($"Container: {c.Name}", c.Image ?? "-"));
            }
        }
        if (!string.IsNullOrWhiteSpace(template?.Spec?.ServiceAccountName))
        {
            items.Add(new K8sKeyValueDto("Service Account", template.Spec.ServiceAccountName));
        }
        return new K8sResourceSectionDto("Pod Template", items.Count > 0 ? items : new List<K8sKeyValueDto> { new("Containers", "-") });
    }

    private static bool MatchesSelector(IDictionary<string, string>? labels, IDictionary<string, string>? selector)
    {
        if (labels == null || selector == null || selector.Count == 0) return false;
        return selector.All(kv => labels.TryGetValue(kv.Key, out var val) && string.Equals(val, kv.Value, StringComparison.Ordinal));
    }

    private static string FormatSelector(IDictionary<string, string>? selector)
        => selector is { Count: > 0 } ? string.Join(", ", selector.Select(kv => $"{kv.Key}={kv.Value}")) : "-";

    private static string FormatResourceMap(IDictionary<string, ResourceQuantity>? map)
        => map is { Count: > 0 } ? string.Join(", ", map.Select(kv => $"{kv.Key}={kv.Value}")) : "-";

    private static string DescribeVolumeSource(V1Volume v)
    {
        if (v.PersistentVolumeClaim != null) return $"PVC ({v.PersistentVolumeClaim.ClaimName})";
        if (v.ConfigMap != null) return $"ConfigMap ({v.ConfigMap.Name})";
        if (v.Secret != null) return $"Secret ({v.Secret.SecretName})";
        if (v.EmptyDir != null) return "EmptyDir";
        if (v.HostPath != null) return $"HostPath ({v.HostPath.Path})";
        if (v.Projected != null) return "Projected";
        return "Other";
    }

    private static Dictionary<string, string> ExtractJsonStringMap(JsonObject? obj)
    {
        var dict = new Dictionary<string, string>();
        if (obj == null) return dict;
        foreach (var kv in obj)
        {
            if (kv.Value != null) dict[kv.Key] = kv.Value.ToString();
        }
        return dict;
    }

    private static string FormatJsonNodeSummary(JsonNode node)
    {
        if (node is JsonValue val) return val.ToString();
        if (node is JsonArray arr) return $"[{arr.Count} item(s)]";
        return node.ToJsonString();
    }
}
