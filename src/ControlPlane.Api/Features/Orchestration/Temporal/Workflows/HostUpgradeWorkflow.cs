using ControlPlane.Api.Features.Orchestration.Temporal.Activities;
using ControlPlane.Api.Features.Orchestration.Temporal.Activities.Models;
using ControlPlane.Api.Features.Orchestration.Temporal.Workflows.Models;
using Microsoft.Extensions.Logging;
using Temporalio.Common;
using Temporalio.Exceptions;
using Temporalio.Workflows;

namespace ControlPlane.Api.Features.Orchestration.Temporal.Workflows;

[Workflow]
public class HostUpgradeWorkflow : IHostUpgradeWorkflow
{
    private readonly HostUpgradeWorkflowState _state = new();
    private bool _rebootApproved;
    private bool _cancelled;
    private string? _cancelReason;

    [WorkflowSignal]
    public Task ApproveRebootAsync()
    {
        _rebootApproved = true;
        _state.RebootApproved = true;
        try
        {
            Workflow.Logger.LogInformation("Operator reboot approval signal received");
        }
        catch
        {
            // Outside workflow execution context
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
        try
        {
            Workflow.Logger.LogWarning("Workflow cancel signal received. Reason: {Reason}", reason ?? "None provided");
        }
        catch
        {
            // Outside workflow execution context
        }
        return Task.CompletedTask;
    }

    [WorkflowQuery]
    public HostUpgradeWorkflowState GetWorkflowState() => _state;

    /// <summary>
    /// Deterministically resolves the package upgrade deadline (in minutes) from workflow input.
    /// Never reads the database inside the workflow (Temporal replay safety): the configuring
    /// endpoint snapshots the global orchestration setting into the workflow input at start time.
    /// Non-positive or out-of-range values fall back to the default and are clamped to 10..360.
    /// </summary>
    public static int ResolveUpgradeTimeoutMinutes(int configuredMinutes)
    {
        var minutes = configuredMinutes > 0
            ? configuredMinutes
            : OrchestrationSettings.DefaultUpgradeTimeoutMinutes;

        return Math.Clamp(
            minutes,
            OrchestrationSettings.MinUpgradeTimeoutMinutes,
            OrchestrationSettings.MaxUpgradeTimeoutMinutes);
    }

    [WorkflowRun]
    public async Task<HostUpgradeWorkflowResult> RunAsync(HostUpgradeWorkflowInput input)
    {
        // Resolved once from workflow input so the detached polling deadline and the legacy
        // activity StartToClose timeout always agree (historically hardcoded to 35/30 minutes,
        // which cut off ~57-minute Windows Server 2025 cumulative updates mid-install).
        var upgradeTimeoutMinutes = ResolveUpgradeTimeoutMinutes(input.UpgradeTimeoutMinutes);
        var upgradeTimeout = TimeSpan.FromMinutes(upgradeTimeoutMinutes);

        var defaultOptions = new ActivityOptions
        {
            StartToCloseTimeout = TimeSpan.FromMinutes(1),
            RetryPolicy = new RetryPolicy
            {
                InitialInterval = TimeSpan.FromSeconds(3),
                BackoffCoefficient = 2f,
                MaximumInterval = TimeSpan.FromSeconds(30),
                MaximumAttempts = 10
            }
        };
        var preflightOptions = new ActivityOptions
        {
            StartToCloseTimeout = TimeSpan.FromMinutes(2),
            RetryPolicy = new RetryPolicy
            {
                InitialInterval = TimeSpan.FromSeconds(5),
                BackoffCoefficient = 2f,
                MaximumInterval = TimeSpan.FromSeconds(30),
                MaximumAttempts = 5
            }
        };
        var snapshotOptions = new ActivityOptions
        {
            StartToCloseTimeout = TimeSpan.FromMinutes(10),
            RetryPolicy = new RetryPolicy
            {
                InitialInterval = TimeSpan.FromSeconds(10),
                BackoffCoefficient = 2f,
                MaximumInterval = TimeSpan.FromSeconds(30),
                MaximumAttempts = 3
            }
        };
        var k8sOptions = new ActivityOptions
        {
            StartToCloseTimeout = TimeSpan.FromMinutes(2),
            RetryPolicy = new RetryPolicy
            {
                InitialInterval = TimeSpan.FromSeconds(5),
                BackoffCoefficient = 2f,
                MaximumInterval = TimeSpan.FromSeconds(30),
                MaximumAttempts = 6
            }
        };
        var k8sReadyOptions = new ActivityOptions
        {
            StartToCloseTimeout = TimeSpan.FromMinutes(5),
            HeartbeatTimeout = TimeSpan.FromMinutes(1),
            RetryPolicy = new RetryPolicy
            {
                InitialInterval = TimeSpan.FromSeconds(10),
                BackoffCoefficient = 2f,
                MaximumInterval = TimeSpan.FromSeconds(30),
                MaximumAttempts = 3
            }
        };
        var drainOptions = new ActivityOptions
        {
            StartToCloseTimeout = TimeSpan.FromMinutes(4),
            RetryPolicy = new RetryPolicy
            {
                InitialInterval = TimeSpan.FromSeconds(10),
                BackoffCoefficient = 2f,
                MaximumInterval = TimeSpan.FromSeconds(30),
                MaximumAttempts = 3
            }
        };
        var startUpgradeOptions = new ActivityOptions
        {
            StartToCloseTimeout = TimeSpan.FromMinutes(1),
            RetryPolicy = new RetryPolicy
            {
                InitialInterval = TimeSpan.FromSeconds(5),
                BackoffCoefficient = 2f,
                MaximumInterval = TimeSpan.FromSeconds(30),
                MaximumAttempts = 6
            }
        };
        var pollUpgradeOptions = new ActivityOptions
        {
            StartToCloseTimeout = TimeSpan.FromSeconds(45),
            RetryPolicy = new RetryPolicy
            {
                InitialInterval = TimeSpan.FromSeconds(5),
                BackoffCoefficient = 2f,
                MaximumInterval = TimeSpan.FromSeconds(30),
                MaximumAttempts = 10
            }
        };
        var legacyUpgradeOptions = new ActivityOptions
        {
            StartToCloseTimeout = upgradeTimeout,
            HeartbeatTimeout = TimeSpan.FromMinutes(2),
            RetryPolicy = new RetryPolicy { MaximumAttempts = 1 }
        };
        var rebootOptions = new ActivityOptions
        {
            StartToCloseTimeout = TimeSpan.FromMinutes(1),
            RetryPolicy = new RetryPolicy
            {
                InitialInterval = TimeSpan.FromSeconds(5),
                BackoffCoefficient = 2f,
                MaximumInterval = TimeSpan.FromSeconds(20),
                MaximumAttempts = 4
            }
        };
        var checkReconnectOptions = new ActivityOptions
        {
            StartToCloseTimeout = TimeSpan.FromSeconds(30),
            RetryPolicy = new RetryPolicy
            {
                InitialInterval = TimeSpan.FromSeconds(5),
                BackoffCoefficient = 2f,
                MaximumInterval = TimeSpan.FromSeconds(30),
                MaximumAttempts = 10
            }
        };
        // Post-reboot settling window: hosts can take a couple of minutes to fully accept inbound
        // connections after a kernel upgrade (datapath/firewall settling). 5 attempts with
        // 10s -> 15s -> 22.5s -> 30s backoff (~77.5s of waits + up to 75s of probe time ~= 2.5 min)
        // absorbs transient unreachability without masking a genuine regression.
        var healthOptions = new ActivityOptions
        {
            StartToCloseTimeout = TimeSpan.FromMinutes(3),
            RetryPolicy = new RetryPolicy
            {
                InitialInterval = TimeSpan.FromSeconds(10),
                BackoffCoefficient = 1.5f,
                MaximumInterval = TimeSpan.FromSeconds(30),
                MaximumAttempts = 5
            }
        };
        var compensationRetryPolicy = new RetryPolicy
        {
            InitialInterval = TimeSpan.FromSeconds(10),
            BackoffCoefficient = 2f,
            MaximumInterval = TimeSpan.FromSeconds(30),
            MaximumAttempts = 5
        };

        var compensations = new List<Func<Task>>();
        bool isK8sCordoned = false;

        void EnsureNotCancelled()
        {
            if (_cancelled || Workflow.CancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(
                    $"Workflow cancelled by operator: {_cancelReason ?? "Operator requested cancellation"}"
                );
            }
        }

        try
        {
            _state.Status = "Running";
            _state.ActiveStep = "Preflight Checks";

            // Step 0: Set Running status in DB
            await Workflow.ExecuteActivityAsync(
                (IUpdateJobActivities a) => a.UpdateJobStatusAsync(new UpdateJobStatusInput(input.JobId, "Running", _state.ActiveStep, null, input.HostId)),
                defaultOptions
            );

            EnsureNotCancelled();

            // Step 1: Preflight Heartbeat
            _state.ActiveStep = "Preflight: Heartbeat Freshness";
            var hbResult = await Workflow.ExecuteActivityAsync(
                (IPreflightActivities a) => a.CheckHeartbeatAsync(new PreflightHeartbeatInput(input.JobId, input.HostId, input.Hostname)),
                preflightOptions
            );
            if (!hbResult.Success)
            {
                throw new ApplicationFailureException(hbResult.Message, nonRetryable: true);
            }
            _state.CompletedSteps.Add(_state.ActiveStep);

            EnsureNotCancelled();

            // Step 2: Preflight Disk Headroom
            _state.ActiveStep = "Preflight: Disk Headroom";
            var diskResult = await Workflow.ExecuteActivityAsync(
                (IPreflightActivities a) => a.CheckDiskHeadroomAsync(new PreflightDiskHeadroomInput(input.JobId, input.HostId, input.Hostname, 20.0, input.OsFamily)),
                preflightOptions
            );
            if (!diskResult.Success)
            {
                throw new ApplicationFailureException(diskResult.Message, nonRetryable: true);
            }
            _state.CompletedSteps.Add(_state.ActiveStep);

            EnsureNotCancelled();

            // Step 3: Preflight Package Lock Check
            _state.ActiveStep = "Preflight: Package Lock Check";
            var lockResult = await Workflow.ExecuteActivityAsync(
                (IPreflightActivities a) => a.CheckPackageLockAsync(new PreflightPackageLockInput(input.JobId, input.HostId, input.Hostname, input.OsFamily)),
                preflightOptions
            );
            if (!lockResult.Success)
            {
                throw new ApplicationFailureException(lockResult.Message, nonRetryable: true);
            }
            _state.CompletedSteps.Add(_state.ActiveStep);

            EnsureNotCancelled();

            // Step 4: Proxmox Safety Snapshot
            _state.ActiveStep = "Hypervisor Safety Snapshot";
            await Workflow.ExecuteActivityAsync(
                (IUpdateJobActivities a) => a.UpdateJobStatusAsync(new UpdateJobStatusInput(input.JobId, "Running", _state.ActiveStep)),
                defaultOptions
            );
            var snapResult = await Workflow.ExecuteActivityAsync(
                (IProxmoxActivities a) => a.CreateSnapshotAsync(new ProxmoxSnapshotInput(input.JobId, input.HostId, input.Hostname, input.TargetType, input.SnapshotName)),
                snapshotOptions
            );
            if (!snapResult.Success)
            {
                throw new ApplicationFailureException(snapResult.Message, nonRetryable: true);
            }
            if (snapResult.Created && !string.IsNullOrEmpty(snapResult.SnapshotName))
            {
                _state.SnapshotIdentifier = snapResult.SnapshotName;
                // Register Saga Compensation: Rollback snapshot on failure
                compensations.Add(async () =>
                {
                    await Workflow.ExecuteActivityAsync(
                        (IProxmoxActivities a) => a.RollbackSnapshotAsync(new ProxmoxRollbackInput(input.JobId, input.HostId, snapResult.SnapshotName, input.TargetType)),
                        new ActivityOptions
                        {
                            StartToCloseTimeout = TimeSpan.FromMinutes(10),
                            RetryPolicy = compensationRetryPolicy
                        }
                    );
                });
            }
            _state.CompletedSteps.Add(_state.ActiveStep);

            EnsureNotCancelled();

            // Step 5: Kubernetes Cordon
            _state.ActiveStep = "Kubernetes Node Cordon";
            await Workflow.ExecuteActivityAsync(
                (IUpdateJobActivities a) => a.UpdateJobStatusAsync(new UpdateJobStatusInput(input.JobId, "Running", _state.ActiveStep)),
                defaultOptions
            );
            var cordonResult = await Workflow.ExecuteActivityAsync(
                (IKubernetesActivities a) => a.CordonNodeAsync(new KubernetesNodeInput(input.JobId, input.HostId, input.K8sNodeName)),
                k8sOptions
            );
            if (!cordonResult.Success)
            {
                throw new ApplicationFailureException(cordonResult.Message, nonRetryable: true);
            }

            if (cordonResult.Cordoned)
            {
                isK8sCordoned = true;
                _state.K8sNodeName = cordonResult.NodeName;
                // Register Saga Compensation: Uncordon node on failure
                compensations.Add(async () =>
                {
                    if (isK8sCordoned && _state.K8sNodeName != null)
                    {
                        await Workflow.ExecuteActivityAsync(
                            (IKubernetesActivities a) => a.UncordonNodeAsync(new KubernetesNodeInput(input.JobId, input.HostId, _state.K8sNodeName)),
                            new ActivityOptions
                            {
                                StartToCloseTimeout = TimeSpan.FromMinutes(2),
                                RetryPolicy = compensationRetryPolicy
                            }
                        );
                    }
                });

                EnsureNotCancelled();

                // Step 6: Kubernetes Drain
                _state.ActiveStep = "Kubernetes Workload Eviction";
                await Workflow.ExecuteActivityAsync(
                    (IUpdateJobActivities a) => a.UpdateJobStatusAsync(new UpdateJobStatusInput(input.JobId, "Running", _state.ActiveStep)),
                    defaultOptions
                );
                var drainResult = await Workflow.ExecuteActivityAsync(
                    (IKubernetesActivities a) => a.DrainNodeAsync(new KubernetesDrainInput(input.JobId, input.HostId, cordonResult.NodeName!)),
                    drainOptions
                );
                if (!drainResult.Success)
                {
                    throw new ApplicationFailureException(drainResult.Message, nonRetryable: true);
                }
                _state.CompletedSteps.Add(_state.ActiveStep);

                // Step 6b: Bounded Post-Drain Critical Workload Readiness Gate (warn_and_proceed)
                if (drainResult.EvictedCriticalWorkloads is { Count: > 0 })
                {
                    EnsureNotCancelled();

                    _state.ActiveStep = "Await Evicted Critical Workloads Ready";
                    await Workflow.ExecuteActivityAsync(
                        (IUpdateJobActivities a) => a.UpdateJobStatusAsync(new UpdateJobStatusInput(input.JobId, "Running", _state.ActiveStep)),
                        defaultOptions
                    );

                    var gateSeconds = Math.Clamp(input.PostDrainReadyTimeoutSeconds, 10, 120);
                    var gateDeadline = Workflow.UtcNow.AddSeconds(gateSeconds);
                    var allReady = false;
                    List<string> pendingWorkloads = new();

                    while (true)
                    {
                        EnsureNotCancelled();

                        try
                        {
                            var check = await Workflow.ExecuteActivityAsync(
                                (IKubernetesActivities a) => a.CheckCriticalWorkloadsReadyAsync(
                                    new KubernetesCheckWorkloadsReadyInput(
                                        input.JobId,
                                        cordonResult.NodeName!,
                                        drainResult.EvictedCriticalWorkloads)),
                                k8sOptions
                            );

                            if (check.AllReady)
                            {
                                allReady = true;
                                break;
                            }

                            pendingWorkloads = check.PendingWorkloads;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Workflow.Logger.LogWarning(
                                ex,
                                "Critical workload readiness check failed for node '{NodeName}'; proceeding per warn_and_proceed policy.",
                                cordonResult.NodeName);
                            break;
                        }

                        if (Workflow.UtcNow >= gateDeadline)
                        {
                            break;
                        }

                        var remaining = gateDeadline - Workflow.UtcNow;
                        var delay = remaining < TimeSpan.FromSeconds(5) ? remaining : TimeSpan.FromSeconds(5);
                        if (delay > TimeSpan.Zero)
                        {
                            await Workflow.DelayAsync(delay);
                        }
                    }

                    if (!allReady)
                    {
                        var pendingSummary = pendingWorkloads.Count > 0 ? string.Join(", ", pendingWorkloads) : "unknown";
                        Workflow.Logger.LogWarning(
                            "Post-drain critical workload readiness gate timed out after {GateSeconds}s (pending: {Pending}); proceeding with upgrade per warn_and_proceed policy.",
                            gateSeconds,
                            pendingSummary);
                        await Workflow.ExecuteActivityAsync(
                            (IUpdateJobActivities a) => a.UpdateJobStatusAsync(
                                new UpdateJobStatusInput(
                                    input.JobId,
                                    "Running",
                                    $"Warning: Proceeding after {gateSeconds}s gate (pending: {pendingSummary})")),
                            defaultOptions
                        );
                    }

                    _state.CompletedSteps.Add("Await Evicted Critical Workloads Ready");
                }
            }
            _state.CompletedSteps.Add("Kubernetes Node Cordon");

            EnsureNotCancelled();

            // Step 7: Package Upgrade Execution (Detached with legacy fallback)
            _state.ActiveStep = "Package Upgrade Execution";
            await Workflow.ExecuteActivityAsync(
                (IUpdateJobActivities a) => a.UpdateJobStatusAsync(new UpdateJobStatusInput(input.JobId, "Running", _state.ActiveStep)),
                defaultOptions
            );

            var startResult = await Workflow.ExecuteActivityAsync(
                (IAgentActivities a) => a.StartPackageUpgradeAsync(new AgentUpgradeInput(input.JobId, input.HostId, input.Hostname, input.OsFamily)),
                startUpgradeOptions
            );

            if (!startResult.DetachedSupported)
            {
                var upgradeResult = await Workflow.ExecuteActivityAsync(
                    (IAgentActivities a) => a.UpgradePackagesAsync(new AgentUpgradeInput(input.JobId, input.HostId, input.Hostname, input.OsFamily)),
                    legacyUpgradeOptions
                );
                if (!upgradeResult.Success)
                {
                    throw new ApplicationFailureException(upgradeResult.Message, nonRetryable: true);
                }
            }
            else if (string.Equals(startResult.State, "failed", StringComparison.OrdinalIgnoreCase))
            {
                throw new ApplicationFailureException(startResult.Message, nonRetryable: true);
            }
            else if (!string.Equals(startResult.State, "completed", StringComparison.OrdinalIgnoreCase))
            {
                var upgradeStart = Workflow.UtcNow;
                var upgradeDeadline = upgradeStart.Add(upgradeTimeout);
                long logOffset = 0;

                while (true)
                {
                    var elapsed = Workflow.UtcNow - upgradeStart;
                    var delay = elapsed < TimeSpan.FromMinutes(1)
                        ? TimeSpan.FromSeconds(5)
                        : (elapsed < TimeSpan.FromMinutes(5)
                            ? TimeSpan.FromSeconds(10)
                            : TimeSpan.FromSeconds(15));

                    await Workflow.DelayAsync(delay);
                    EnsureNotCancelled();

                    var poll = await Workflow.ExecuteActivityAsync(
                        (IAgentActivities a) => a.PollPackageUpgradeStatusAsync(
                            new AgentPollUpgradeInput(input.JobId, input.HostId, input.Hostname, logOffset)),
                        pollUpgradeOptions
                    );

                    logOffset = poll.NextLogOffset;

                    if (string.Equals(poll.State, "completed", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    if (string.Equals(poll.State, "failed", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(poll.State, "not_found", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ApplicationFailureException(
                            poll.Message ?? $"Detached package upgrade ended with state '{poll.State}'.",
                            nonRetryable: true);
                    }

                    if (Workflow.UtcNow >= upgradeDeadline)
                    {
                        throw new ApplicationFailureException(
                            $"Package upgrade timed out after {upgradeTimeoutMinutes} minutes.",
                            nonRetryable: true);
                    }
                }
            }
            _state.CompletedSteps.Add(_state.ActiveStep);

            // Step 8: Approval Gate (Human-in-the-Loop)
            if (input.RequireApprovalBeforeReboot)
            {
                _state.ActiveStep = "Awaiting Operator Reboot Approval";
                _state.AwaitingApproval = true;
                await Workflow.ExecuteActivityAsync(
                    (IUpdateJobActivities a) => a.UpdateJobStatusAsync(new UpdateJobStatusInput(input.JobId, "AwaitingApproval", _state.ActiveStep)),
                    defaultOptions
                );

                var timeout = input.ApprovalTimeout ?? TimeSpan.FromHours(4);
                var signaled = await Workflow.WaitConditionAsync(() => _rebootApproved || _cancelled || Workflow.CancellationToken.IsCancellationRequested, timeout);

                _state.AwaitingApproval = false;
                EnsureNotCancelled();
                if (!signaled || !_rebootApproved)
                {
                    throw new ApplicationFailureException($"Operator reboot approval timed out after {timeout.TotalHours} hours", nonRetryable: true);
                }
                _state.CompletedSteps.Add(_state.ActiveStep);
            }

            EnsureNotCancelled();

            // Step 9: Reboot Initiation
            _state.ActiveStep = "Deterministic Host Reboot";
            await Workflow.ExecuteActivityAsync(
                (IUpdateJobActivities a) => a.UpdateJobStatusAsync(new UpdateJobStatusInput(input.JobId, "Running", _state.ActiveStep)),
                defaultOptions
            );
            var rebootResult = await Workflow.ExecuteActivityAsync(
                (IAgentActivities a) => a.InitiateRebootAsync(new AgentRebootInput(input.JobId, input.HostId, input.Hostname, input.AlwaysReboot, 5, input.OsFamily)),
                rebootOptions
            );
            if (!rebootResult.Success)
            {
                throw new ApplicationFailureException(rebootResult.Message, nonRetryable: true);
            }

            // Step 10: Await Reconnection (if reboot performed) via durable poll loop
            if (rebootResult.Skipped)
            {
                _state.SkippedSteps.Add("Deterministic Host Reboot");
                _state.SkippedSteps.Add("Await Agent Reconnection");
            }
            else
            {
                _state.CompletedSteps.Add(_state.ActiveStep);

                EnsureNotCancelled();

                _state.ActiveStep = "Await Agent Reconnection";
                await Workflow.ExecuteActivityAsync(
                    (IUpdateJobActivities a) => a.UpdateJobStatusAsync(new UpdateJobStatusInput(input.JobId, "AwaitingReconnect", _state.ActiveStep)),
                    defaultOptions
                );

                var reconnectStart = Workflow.UtcNow;
                var reconnectDeadline = reconnectStart.AddSeconds(300);
                var disconnectObserved = false;

                while (true)
                {
                    var elapsed = Workflow.UtcNow - reconnectStart;
                    var delay = elapsed < TimeSpan.FromMinutes(1)
                        ? TimeSpan.FromSeconds(5)
                        : TimeSpan.FromSeconds(10);

                    await Workflow.DelayAsync(delay);
                    EnsureNotCancelled();

                    var check = await Workflow.ExecuteActivityAsync(
                        (IAgentActivities a) => a.CheckAgentReconnectedAsync(
                            new AgentCheckReconnectedInput(
                                input.JobId,
                                input.HostId,
                                input.Hostname,
                                rebootResult.PreRebootKernel,
                                rebootResult.PreRebootBootId,
                                rebootResult.PreRebootSessionId,
                                rebootResult.RebootDispatchedAt,
                                disconnectObserved)),
                        checkReconnectOptions
                    );

                    disconnectObserved = check.DisconnectObserved;

                    if (check.Reconnected)
                    {
                        break;
                    }

                    if (Workflow.UtcNow >= reconnectDeadline)
                    {
                        throw new ApplicationFailureException(
                            $"Reboot timeout: Host '{input.Hostname}' failed to reconnect within 300 seconds.",
                            nonRetryable: true);
                    }
                }
                _state.CompletedSteps.Add(_state.ActiveStep);
            }

            EnsureNotCancelled();

            // Step 11: Post-Flight Health Probes
            _state.ActiveStep = "Post-Flight Health Probes";
            await Workflow.ExecuteActivityAsync(
                (IUpdateJobActivities a) => a.UpdateJobStatusAsync(new UpdateJobStatusInput(input.JobId, "Verifying", _state.ActiveStep)),
                defaultOptions
            );
            var healthResult = await Workflow.ExecuteActivityAsync(
                (IHealthProbeActivities a) => a.RunHealthProbesAsync(new HealthProbeInput(
                    input.JobId,
                    input.HostId,
                    input.Hostname,
                    input.OsFamily,
                    input.ProbeUrls,
                    true,
                    input.ProbeTimeoutSeconds)),
                healthOptions
            );
            if (!healthResult.Success)
            {
                throw new ApplicationFailureException(healthResult.Message, nonRetryable: true);
            }
            _state.CompletedSteps.Add(_state.ActiveStep);

            // Step 12: Kubernetes Await Node Ready & Uncordon (if cordoned earlier)
            if (isK8sCordoned && _state.K8sNodeName != null)
            {
                EnsureNotCancelled();

                _state.ActiveStep = "Await Kubernetes Node Ready";
                await Workflow.ExecuteActivityAsync(
                    (IUpdateJobActivities a) => a.UpdateJobStatusAsync(new UpdateJobStatusInput(input.JobId, "Verifying", _state.ActiveStep)),
                    defaultOptions
                );
                var readyResult = await Workflow.ExecuteActivityAsync(
                    (IKubernetesActivities a) => a.AwaitNodeReadyAsync(new KubernetesNodeInput(input.JobId, input.HostId, _state.K8sNodeName)),
                    k8sReadyOptions
                );
                if (!readyResult.Success)
                {
                    throw new ApplicationFailureException(readyResult.Message, nonRetryable: true);
                }
                _state.CompletedSteps.Add(_state.ActiveStep);

                EnsureNotCancelled();

                _state.ActiveStep = "Kubernetes Node Uncordon";
                await Workflow.ExecuteActivityAsync(
                    (IUpdateJobActivities a) => a.UpdateJobStatusAsync(new UpdateJobStatusInput(input.JobId, "Verifying", _state.ActiveStep)),
                    defaultOptions
                );
                await Workflow.ExecuteActivityAsync(
                    (IKubernetesActivities a) => a.UncordonNodeAsync(new KubernetesNodeInput(input.JobId, input.HostId, _state.K8sNodeName)),
                    k8sOptions
                );
                isK8sCordoned = false; // Successfully uncordoned, no compensation needed
                _state.CompletedSteps.Add(_state.ActiveStep);
            }

            // Mark Completed
            _state.Status = "Completed";
            _state.ActiveStep = null;
            await Workflow.ExecuteActivityAsync(
                (IUpdateJobActivities a) => a.RecordJobCompletionAsync(new RecordJobCompletionInput(input.JobId, "Completed", null)),
                defaultOptions
            );

            return new HostUpgradeWorkflowResult(
                Success: true,
                Status: "Completed",
                CompletedSteps: _state.CompletedSteps,
                SnapshotIdentifier: _state.SnapshotIdentifier,
                ErrorMessage: null
            );
        }
        catch (Exception ex)
        {
            Workflow.Logger.LogError(ex, "Host upgrade workflow execution failed during step: {ActiveStep}", _state.ActiveStep);

            // Unwrap activity failures so the persisted FailureReason (and the DAG UI) surfaces the
            // concrete probe/error message instead of a generic "Activity task failed" wrapper.
            var failureMsg = ex is ActivityFailureException afe && afe.InnerException != null
                ? afe.InnerException.Message
                : ex.Message;
            _state.FailureReason = failureMsg;

            // Execute Saga compensations in reverse order
            bool hadRollback = false;
            for (int i = compensations.Count - 1; i >= 0; i--)
            {
                try
                {
                    await compensations[i]();
                    hadRollback = true;
                }
                catch (Exception compEx)
                {
                    Workflow.Logger.LogError(compEx, "Saga compensation execution failed");
                }
            }

            var isCancelled = ex is OperationCanceledException || _cancelled || Workflow.CancellationToken.IsCancellationRequested;

            var finalStatus = hadRollback && !string.IsNullOrWhiteSpace(_state.SnapshotIdentifier)
                ? "RolledBack"
                : (isCancelled ? "Cancelled" : "Failed");
            _state.Status = finalStatus;

            try
            {
                await Workflow.ExecuteActivityAsync(
                    (IUpdateJobActivities a) => a.RecordJobCompletionAsync(new RecordJobCompletionInput(input.JobId, finalStatus, failureMsg)),
                    new ActivityOptions
                    {
                        StartToCloseTimeout = TimeSpan.FromMinutes(1),
                        CancellationType = ActivityCancellationType.Abandon,
                        RetryPolicy = defaultOptions.RetryPolicy
                    }
                );
            }
            catch (Exception recordEx)
            {
                Workflow.Logger.LogError(recordEx, "Failed to record job completion during error handling");
            }

            if (isCancelled)
            {
                throw new OperationCanceledException($"Workflow cancelled by operator: {_cancelReason ?? failureMsg}");
            }

            if (ex is ApplicationFailureException)
            {
                throw;
            }

            throw new ApplicationFailureException(failureMsg, nonRetryable: true);
        }
    }
}
