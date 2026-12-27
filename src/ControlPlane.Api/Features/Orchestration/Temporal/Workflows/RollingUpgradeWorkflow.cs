using ControlPlane.Api.Features.Adapters.Kubernetes;
using ControlPlane.Api.Features.Orchestration.Temporal.Activities;
using ControlPlane.Api.Features.Orchestration.Temporal.Workflows.Models;
using Microsoft.Extensions.Logging;
using Temporalio.Common;
using Temporalio.Exceptions;
using Temporalio.Workflows;

namespace ControlPlane.Api.Features.Orchestration.Temporal.Workflows;

[Workflow]
public class RollingUpgradeWorkflow : IRollingUpgradeWorkflow
{
    private readonly RollingUpgradeWorkflowState _state = new();
    private bool _isPaused;
    private bool _cancelled;
    private string? _cancelReason;

    [WorkflowSignal]
    public Task PauseAsync()
    {
        _isPaused = true;
        _state.IsPaused = true;
        if (_state.Status == "Running")
        {
            _state.Status = "Paused";
        }
        return Task.CompletedTask;
    }

    [WorkflowSignal]
    public Task ResumeAsync()
    {
        _isPaused = false;
        _state.IsPaused = false;
        if (_state.Status == "Paused")
        {
            _state.Status = "Running";
        }
        return Task.CompletedTask;
    }

    [WorkflowSignal]
    public Task CancelAsync(string? reason = null)
    {
        _cancelled = true;
        _cancelReason = reason;
        _state.Cancelled = true;
        _state.CancelReason = reason;
        _state.Status = "Cancelled";
        return Task.CompletedTask;
    }

    [WorkflowQuery]
    public RollingUpgradeWorkflowState GetWorkflowState() => _state;

    [WorkflowRun]
    public async Task<RollingUpgradeWorkflowResult> RunAsync(RollingUpgradeWorkflowInput input)
    {
        _state.BatchId = input.BatchId;
        _state.Status = "Running";
        _state.TotalHosts = input.TargetHosts.Count;
        _state.CompletedHosts = 0;
        _state.FailedHosts = 0;

        foreach (var host in input.TargetHosts)
        {
            _state.HostProgresses[host.HostId.ToString()] = new RollingHostProgress
            {
                HostId = host.HostId,
                Hostname = host.Hostname,
                Status = "Pending"
            };
        }

        var maxParallelism = Math.Max(1, input.MaxParallelism);
        var activeOrchestratorNode = input.ActiveOrchestratorNode;

        var remainingTargets = SortTargetsOrchestratorLast(input.TargetHosts, activeOrchestratorNode);
        bool firstHostProcessed = false;

        var topologyOptions = new ActivityOptions
        {
            StartToCloseTimeout = TimeSpan.FromSeconds(30),
            RetryPolicy = new RetryPolicy
            {
                InitialInterval = TimeSpan.FromSeconds(3),
                BackoffCoefficient = 2f,
                MaximumInterval = TimeSpan.FromSeconds(15),
                MaximumAttempts = 3
            }
        };

        while (remainingTargets.Count > 0)
        {
            // Check cancellation
            if (_cancelled || Workflow.CancellationToken.IsCancellationRequested)
            {
                MarkRemainingSkipped(remainingTargets, "Workflow was cancelled by operator.");
                _state.Status = "Cancelled";
                throw new OperationCanceledException(_cancelReason ?? "Rolling upgrade cancelled by operator.");
            }

            // Await pause or approval between hosts
            if (_isPaused || (input.RequireApprovalBetweenHosts && firstHostProcessed))
            {
                _state.Status = "Paused";
                _state.IsPaused = true;
                await Workflow.WaitConditionAsync(() => !_isPaused || _cancelled || Workflow.CancellationToken.IsCancellationRequested);

                if (_cancelled || Workflow.CancellationToken.IsCancellationRequested)
                {
                    continue; // Loop will handle cancel above
                }
                _state.Status = "Running";
                _state.IsPaused = false;
            }

            // Inspect live cluster topology before each wave so migrated critical workloads are serialized
            IReadOnlyList<K8sNodeTopologyInfo>? topology = null;
            try
            {
                var topoResult = await Workflow.ExecuteActivityAsync(
                    (IKubernetesActivities a) => a.InspectClusterTopologyAsync(),
                    topologyOptions);
                if (topoResult.Available)
                {
                    topology = topoResult.Nodes;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Workflow.Logger.LogWarning(ex, "Cluster topology inspection failed; falling back to orchestrator-last ordering.");
            }

            var batch = SelectNextBatch(remainingTargets, maxParallelism, topology, activeOrchestratorNode);
            foreach (var selected in batch)
            {
                remainingTargets.Remove(selected);
            }

            // Execute batch child workflows in parallel
            var tasks = batch.Select(target => ProcessHostAsync(target, input)).ToList();
            var results = await Task.WhenAll(tasks);
            firstHostProcessed = true;

            // Evaluate failure strategy
            if (results.Any(r => !r.Success) && string.Equals(input.FailureStrategy, "StopOnFirstFailure", StringComparison.OrdinalIgnoreCase))
            {
                var failedResult = results.First(r => !r.Success);
                MarkRemainingSkipped(remainingTargets, $"Rolling update halted after failure on '{failedResult.Hostname}'.");
                _state.Status = "Failed";
                _state.FailureReason = failedResult.ErrorMessage;

                return new RollingUpgradeWorkflowResult(
                    Success: false,
                    Status: "Failed",
                    TotalHosts: _state.TotalHosts,
                    CompletedHosts: _state.CompletedHosts,
                    FailedHosts: _state.FailedHosts,
                    ErrorMessage: _state.FailureReason
                );
            }
        }

        var allSuccessful = _state.FailedHosts == 0;
        _state.Status = allSuccessful ? "Completed" : "PartiallyFailed";
        _state.ActiveHostId = null;
        _state.ActiveHostname = null;

        return new RollingUpgradeWorkflowResult(
            Success: allSuccessful,
            Status: _state.Status,
            TotalHosts: _state.TotalHosts,
            CompletedHosts: _state.CompletedHosts,
            FailedHosts: _state.FailedHosts,
            ErrorMessage: allSuccessful ? null : $"{_state.FailedHosts} of {_state.TotalHosts} hosts failed."
        );
    }

    /// <summary>
    /// Pure construction of a child host-upgrade workflow input from rolling batch input.
    /// Extracted so the <see cref="RollingUpgradeWorkflowInput.UpgradeTimeoutMinutes"/> forwarding
    /// contract is unit-testable without a Temporal test environment.
    /// </summary>
    public static HostUpgradeWorkflowInput BuildChildWorkflowInput(
        RollingHostTarget target,
        RollingUpgradeWorkflowInput input,
        Guid childJobId)
    {
        var snapshotName = !string.IsNullOrWhiteSpace(input.SnapshotPrefix)
            ? $"{input.SnapshotPrefix}-{target.Hostname}"
            : null;

        return new HostUpgradeWorkflowInput(
            JobId: childJobId,
            HostId: target.HostId,
            Hostname: target.Hostname,
            TargetType: target.TargetType,
            OsFamily: target.OsFamily,
            RequireApprovalBeforeReboot: input.RequireApprovalBeforeReboot,
            AlwaysReboot: input.AlwaysReboot,
            ProbeUrls: input.ProbeUrls,
            SnapshotName: snapshotName,
            K8sNodeName: target.K8sNodeName ?? target.Hostname,
            UpgradeTimeoutMinutes: input.UpgradeTimeoutMinutes
        );
    }

    private async Task<(bool Success, string Hostname, string? ErrorMessage)> ProcessHostAsync(
        RollingHostTarget target,
        RollingUpgradeWorkflowInput input)
    {
        var hostKey = target.HostId.ToString();
        var progress = _state.HostProgresses[hostKey];

        progress.Status = "Running";
        progress.StartedAt = Workflow.UtcNow;
        _state.ActiveHostId = target.HostId;
        _state.ActiveHostname = target.Hostname;

        var childJobId = Workflow.NewGuid();
        var childWorkflowId = $"host-upgrade-{target.HostId}-{input.BatchId}";
        progress.ChildWorkflowId = childWorkflowId;

        var childInput = BuildChildWorkflowInput(target, input, childJobId);

        try
        {
            var childOptions = new ChildWorkflowOptions
            {
                Id = childWorkflowId,
            };

            var childResult = await Workflow.ExecuteChildWorkflowAsync(
                (IHostUpgradeWorkflow w) => w.RunAsync(childInput),
                childOptions
            );

            if (childResult.Success)
            {
                progress.Status = "Completed";
                progress.CompletedAt = Workflow.UtcNow;
                _state.CompletedHosts++;
                return (true, target.Hostname, null);
            }
            else
            {
                progress.Status = "Failed";
                progress.CompletedAt = Workflow.UtcNow;
                progress.ErrorMessage = childResult.ErrorMessage ?? "Child workflow execution failed.";
                _state.FailedHosts++;
                return (false, target.Hostname, progress.ErrorMessage);
            }
        }
        catch (Exception ex)
        {
            progress.Status = "Failed";
            progress.CompletedAt = Workflow.UtcNow;
            progress.ErrorMessage = ex.Message;
            _state.FailedHosts++;
            return (false, target.Hostname, ex.Message);
        }
    }

    private void MarkRemainingSkipped(List<RollingHostTarget> remainingTargets, string reason)
    {
        foreach (var remaining in remainingTargets)
        {
            var progress = _state.HostProgresses[remaining.HostId.ToString()];
            progress.Status = "Skipped";
            progress.ErrorMessage = reason;
            progress.CompletedAt = Workflow.UtcNow;
        }
        remainingTargets.Clear();
    }

    public static List<RollingHostTarget> SelectNextBatch(
        IReadOnlyList<RollingHostTarget> remainingTargets,
        int maxParallelism,
        IReadOnlyList<K8sNodeTopologyInfo>? topology,
        string? activeOrchestratorNode)
    {
        if (remainingTargets.Count == 0)
        {
            return new List<RollingHostTarget>();
        }

        Dictionary<string, K8sNodeTopologyInfo>? topoByName = null;
        if (topology is { Count: > 0 })
        {
            topoByName = new Dictionary<string, K8sNodeTopologyInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in topology)
            {
                if (!string.IsNullOrWhiteSpace(node.NodeName))
                {
                    topoByName[node.NodeName] = node;
                }
            }
        }

        var tier1Standard = new List<RollingHostTarget>();
        var tier2ControlPlane = new List<RollingHostTarget>();
        var tier3CriticalInfra = new List<RollingHostTarget>();
        var tier4Orchestrator = new List<RollingHostTarget>();

        foreach (var target in remainingTargets)
        {
            var isOrchestrator = !string.IsNullOrWhiteSpace(activeOrchestratorNode)
                && (string.Equals(target.K8sNodeName, activeOrchestratorNode, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(target.Hostname, activeOrchestratorNode, StringComparison.OrdinalIgnoreCase));

            if (isOrchestrator)
            {
                tier4Orchestrator.Add(target);
                continue;
            }

            K8sNodeTopologyInfo? topoNode = null;
            if (topoByName != null)
            {
                var lookupName = target.K8sNodeName ?? target.Hostname;
                if (!topoByName.TryGetValue(lookupName, out topoNode)
                    && !string.Equals(lookupName, target.Hostname, StringComparison.OrdinalIgnoreCase))
                {
                    topoByName.TryGetValue(target.Hostname, out topoNode);
                }
            }

            var isCriticalInfra = topoNode != null && topoNode.CriticalWorkloads.Count > 0;
            var isControlPlane = topoNode != null && topoNode.IsControlPlane;

            if (isCriticalInfra)
            {
                tier3CriticalInfra.Add(target);
            }
            else if (isControlPlane)
            {
                tier2ControlPlane.Add(target);
            }
            else
            {
                tier1Standard.Add(target);
            }
        }

        if (tier1Standard.Count > 0)
        {
            return tier1Standard.Take(Math.Max(1, maxParallelism)).ToList();
        }

        if (tier2ControlPlane.Count > 0)
        {
            return new List<RollingHostTarget> { tier2ControlPlane[0] };
        }

        if (tier3CriticalInfra.Count > 0)
        {
            return new List<RollingHostTarget> { tier3CriticalInfra[0] };
        }

        return new List<RollingHostTarget> { tier4Orchestrator[0] };
    }

    public static List<RollingHostTarget> SortTargetsOrchestratorLast(
        IEnumerable<RollingHostTarget> targets,
        string? activeOrchestratorNode)
    {
        var list = new List<RollingHostTarget>(targets);
        if (string.IsNullOrWhiteSpace(activeOrchestratorNode) || list.Count <= 1)
        {
            return list;
        }

        var orchestratorTarget = list.FirstOrDefault(t =>
            string.Equals(t.K8sNodeName, activeOrchestratorNode, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(t.Hostname, activeOrchestratorNode, StringComparison.OrdinalIgnoreCase));

        if (orchestratorTarget != null)
        {
            list.Remove(orchestratorTarget);
            list.Add(orchestratorTarget);
        }

        return list;
    }
}
