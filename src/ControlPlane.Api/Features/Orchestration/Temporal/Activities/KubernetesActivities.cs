using ControlPlane.Api.Features.Adapters.Kubernetes;
using ControlPlane.Api.Features.Orchestration.Temporal.Activities.Models;
using ControlPlane.Api.Storage;
using k8s.Autorest;
using Microsoft.EntityFrameworkCore;
using Temporalio.Activities;

namespace ControlPlane.Api.Features.Orchestration.Temporal.Activities;

public class KubernetesActivities : IKubernetesActivities
{
    private readonly IKubernetesAdapter? _adapter;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IWorkflowLogEmitter _logEmitter;
    private readonly ILogger<KubernetesActivities> _logger;

    public KubernetesActivities(
        IServiceScopeFactory scopeFactory,
        IWorkflowLogEmitter logEmitter,
        ILogger<KubernetesActivities> logger,
        IKubernetesAdapter? adapter = null)
    {
        _scopeFactory = scopeFactory;
        _logEmitter = logEmitter;
        _logger = logger;
        _adapter = adapter;
    }

    private static CancellationToken GetActivityCancellationToken() =>
        ActivityExecutionContext.HasCurrent
            ? ActivityExecutionContext.Current.CancellationToken
            : CancellationToken.None;

    [Activity]
    public async Task<KubernetesCordonResult> CordonNodeAsync(KubernetesNodeInput input)
    {
        var ct = GetActivityCancellationToken();
        using var scope = _scopeFactory.CreateScope();
        var adapter = _adapter ?? scope.ServiceProvider.GetService<IKubernetesAdapter>();
        if (adapter == null)
        {
            await _logEmitter.EmitLogAsync(input.JobId, "system", "[K8S] Kubernetes adapter is not configured; skipping cordon step.");
            return new KubernetesCordonResult(true, false, null, "Skipped: Kubernetes adapter unavailable.");
        }

        var nodeName = input.NodeName;
        if (string.IsNullOrWhiteSpace(nodeName))
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var host = await db.Hosts.AsNoTracking().FirstOrDefaultAsync(h => h.Id == input.HostId, ct);
            nodeName = host?.Hostname;
        }

        if (string.IsNullOrWhiteSpace(nodeName))
        {
            await _logEmitter.EmitLogAsync(input.JobId, "system", "[K8S] No Kubernetes node name specified or resolvable; skipping cordon step.");
            return new KubernetesCordonResult(true, false, null, "Skipped: No Kubernetes node name found.");
        }

        // Only skip when Kubernetes explicitly returns 404 NotFound.
        // Timeouts, 5xx, and network errors propagate so Temporal retries CordonNodeAsync.
        var lookup = await adapter.LookupNodeStatusAsync(nodeName, ct);
        if (!lookup.Exists)
        {
            await _logEmitter.EmitLogAsync(input.JobId, "system", $"[K8S] Node '{nodeName}' does not exist in Kubernetes cluster (404); skipping cordon step.");
            return new KubernetesCordonResult(true, false, nodeName, $"Skipped: Node '{nodeName}' not registered in Kubernetes.");
        }

        await _logEmitter.EmitLogAsync(input.JobId, "system", $"[K8S] Cordoning Kubernetes node '{nodeName}'...");
        var cordoned = await adapter.CordonNodeAsync(nodeName, ct);

        if (!cordoned)
        {
            var errorMsg = $"Failed to cordon Kubernetes node '{nodeName}'.";
            await _logEmitter.EmitLogAsync(input.JobId, "system", $"[K8S] Error: {errorMsg}");
            return new KubernetesCordonResult(false, false, nodeName, errorMsg);
        }

        var successMsg = $"Node '{nodeName}' cordoned successfully (unschedulable = true).";
        await _logEmitter.EmitLogAsync(input.JobId, "system", $"[K8S] {successMsg}");
        return new KubernetesCordonResult(true, true, nodeName, successMsg);
    }

    [Activity]
    public async Task<KubernetesDrainResult> DrainNodeAsync(KubernetesDrainInput input)
    {
        var ct = GetActivityCancellationToken();
        using var scope = _scopeFactory.CreateScope();
        var adapter = _adapter ?? scope.ServiceProvider.GetService<IKubernetesAdapter>();
        if (adapter == null)
        {
            await _logEmitter.EmitLogAsync(input.JobId, "system", "[K8S] Kubernetes adapter unavailable; skipping drain step.");
            return new KubernetesDrainResult(true, false, 0, "Skipped: Kubernetes adapter unavailable.");
        }

        var timeout = TimeSpan.FromSeconds(input.TimeoutSeconds);
        await _logEmitter.EmitLogAsync(
            input.JobId,
            "system",
            $"[K8S] Draining workloads from node '{input.NodeName}' (timeout: {timeout.TotalSeconds}s)..."
        );

        try
        {
            var result = await adapter.DrainNodeAsync(
                input.NodeName,
                timeout,
                input.IgnoreDaemonSets,
                deleteEmptyDirData: true,
                ct: ct,
                onProgress: async msg => await _logEmitter.EmitLogAsync(input.JobId, "system", msg)
            );

            if (!result.Success)
            {
                var msg = result.ErrorMessage ?? $"Failed to drain workloads from node '{input.NodeName}'.";
                await _logEmitter.EmitLogAsync(input.JobId, "system", $"[K8S] Error: {msg}");
                return new KubernetesDrainResult(false, false, result.EvictedPodCount, msg, result.EvictedCriticalWorkloads);
            }

            var successMsg = $"Node '{input.NodeName}' drained successfully ({result.EvictedPodCount} pods evicted).";
            await _logEmitter.EmitLogAsync(input.JobId, "system", $"[K8S] {successMsg}");
            return new KubernetesDrainResult(true, true, result.EvictedPodCount, successMsg, result.EvictedCriticalWorkloads);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException ||
                                   (ex is HttpOperationException httpEx && (int)httpEx.Response.StatusCode >= 500))
        {
            _logger.LogWarning(ex, "Transient error or cancellation draining node '{NodeName}'; rethrowing for Temporal retry.", input.NodeName);
            try
            {
                await _logEmitter.EmitLogAsync(input.JobId, "system", $"[K8S] Drain interrupted ({ex.Message}); retrying on surviving replica...");
            }
            catch
            {
                // Best-effort log emission during pod shutdown or transient outage
            }
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error draining node '{NodeName}'", input.NodeName);
            var msg = $"Drain failed with exception: {ex.Message}";
            await _logEmitter.EmitLogAsync(input.JobId, "system", $"[K8S] Error: {msg}");
            return new KubernetesDrainResult(false, false, 0, msg);
        }
    }

    [Activity]
    public async Task<KubernetesNodeReadyResult> AwaitNodeReadyAsync(KubernetesNodeInput input)
    {
        if (string.IsNullOrWhiteSpace(input.NodeName))
        {
            await _logEmitter.EmitLogAsync(input.JobId, "system", "[K8S] No node name specified; skipping Ready condition check.");
            return new KubernetesNodeReadyResult(true, true, "Skipped: No node name provided.");
        }

        using var scope = _scopeFactory.CreateScope();
        var adapter = _adapter ?? scope.ServiceProvider.GetService<IKubernetesAdapter>();
        if (adapter == null)
        {
            await _logEmitter.EmitLogAsync(input.JobId, "system", "[K8S] Kubernetes adapter unavailable; skipping Ready condition check.");
            return new KubernetesNodeReadyResult(true, true, "Skipped: Kubernetes adapter unavailable.");
        }

        await _logEmitter.EmitLogAsync(input.JobId, "system", $"[K8S] Awaiting Kubernetes node '{input.NodeName}' to reach Ready condition (timeout: 180s)...");

        using var heartbeatCts = new CancellationTokenSource();
        var heartbeatTask = Task.Run(async () =>
        {
            while (!heartbeatCts.Token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), heartbeatCts.Token);
                    ActivityExecutionContext.Current.Heartbeat($"Waiting for node '{input.NodeName}' to report Ready");
                }
                catch
                {
                    break;
                }
            }
        });

        try
        {
            var isReady = await adapter.WaitForNodeReadyAsync(input.NodeName, TimeSpan.FromSeconds(180));
            if (!isReady)
            {
                var timeoutMsg = $"Kubernetes node '{input.NodeName}' failed to report Ready condition within 180 seconds.";
                await _logEmitter.EmitLogAsync(input.JobId, "system", $"[K8S] Error: {timeoutMsg}");
                return new KubernetesNodeReadyResult(false, false, timeoutMsg);
            }

            var successMsg = $"Kubernetes node '{input.NodeName}' is Ready.";
            await _logEmitter.EmitLogAsync(input.JobId, "system", $"[K8S] {successMsg}");
            return new KubernetesNodeReadyResult(true, true, successMsg);
        }
        finally
        {
            heartbeatCts.Cancel();
            try { await heartbeatTask; } catch { }
        }
    }

    [Activity]
    public async Task<KubernetesUncordonResult> UncordonNodeAsync(KubernetesNodeInput input)
    {
        if (string.IsNullOrWhiteSpace(input.NodeName))
        {
            await _logEmitter.EmitLogAsync(input.JobId, "system", "[K8S] No node name specified; skipping uncordon step.");
            return new KubernetesUncordonResult(true, null, "Skipped: No node name provided.");
        }

        using var scope = _scopeFactory.CreateScope();
        var adapter = _adapter ?? scope.ServiceProvider.GetService<IKubernetesAdapter>();
        if (adapter == null)
        {
            await _logEmitter.EmitLogAsync(input.JobId, "system", "[K8S] Kubernetes adapter unavailable; skipping uncordon step.");
            return new KubernetesUncordonResult(true, input.NodeName, "Skipped: Kubernetes adapter unavailable.");
        }

        await _logEmitter.EmitLogAsync(input.JobId, "system", $"[K8S] Uncordoning node '{input.NodeName}' (restoring scheduling)...");
        var uncordoned = await adapter.UncordonNodeAsync(input.NodeName);

        if (!uncordoned)
        {
            var msg = $"Failed to uncordon node '{input.NodeName}'.";
            await _logEmitter.EmitLogAsync(input.JobId, "system", $"[K8S] Warning: {msg}");
            return new KubernetesUncordonResult(false, input.NodeName, msg);
        }

        var successMsg = $"Node '{input.NodeName}' uncordoned successfully (unschedulable = false). Scheduling restored.";
        await _logEmitter.EmitLogAsync(input.JobId, "system", $"[K8S] {successMsg}");
        return new KubernetesUncordonResult(true, input.NodeName, successMsg);
    }

    [Activity]
    public async Task<KubernetesTopologyResult> InspectClusterTopologyAsync()
    {
        var ct = GetActivityCancellationToken();
        using var scope = _scopeFactory.CreateScope();
        var adapter = _adapter ?? scope.ServiceProvider.GetService<IKubernetesAdapter>();
        if (adapter == null)
        {
            return new KubernetesTopologyResult(false, new List<K8sNodeTopologyInfo>());
        }

        var nodes = await adapter.InspectClusterTopologyAsync(ct);
        return new KubernetesTopologyResult(true, nodes);
    }

    [Activity]
    public async Task<KubernetesCheckWorkloadsReadyResult> CheckCriticalWorkloadsReadyAsync(KubernetesCheckWorkloadsReadyInput input)
    {
        var ct = GetActivityCancellationToken();
        if (input.Workloads == null || input.Workloads.Count == 0)
        {
            return new KubernetesCheckWorkloadsReadyResult(true, new List<string>(), new List<string>());
        }

        using var scope = _scopeFactory.CreateScope();
        var adapter = _adapter ?? scope.ServiceProvider.GetService<IKubernetesAdapter>();
        if (adapter == null)
        {
            return new KubernetesCheckWorkloadsReadyResult(true, new List<string>(), new List<string>());
        }

        var check = await adapter.CheckCriticalWorkloadsReadyAsync(input.Workloads, input.ExcludedNodeName, ct);

        if (check.AllReady)
        {
            await _logEmitter.EmitLogAsync(
                input.JobId,
                "system",
                $"[K8S] All {check.ReadyWorkloads.Count} critical workload(s) verified Ready off node '{input.ExcludedNodeName}'.");
        }
        else
        {
            await _logEmitter.EmitLogAsync(
                input.JobId,
                "system",
                $"[K8S] Waiting for critical workload(s) to become Ready off node '{input.ExcludedNodeName}': {string.Join(", ", check.PendingWorkloads)}");
        }

        return new KubernetesCheckWorkloadsReadyResult(check.AllReady, check.ReadyWorkloads, check.PendingWorkloads);
    }
}
