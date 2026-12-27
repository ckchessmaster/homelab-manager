using ControlPlane.Api.Hubs;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Temporalio.Client;
using Temporalio.Exceptions;

namespace ControlPlane.Api.Features.Orchestration.Temporal;

/// <summary>
/// Reconciles update jobs whose Temporal workflow no longer exists (retention expiry, Temporal
/// reset, or a failed workflow start). Without this, a <c>StartWorkflowAsync</c> failure or an
/// expired workflow leaves the DB job stuck in an active status forever: the DAG UI polls a
/// workflow that 404s (previously surfaced as HTTP 500), and the host can never start a new
/// upgrade because the orphaned active row triggers 409 Conflict.
/// </summary>
public class TemporalJobReconciler
{
    /// <summary>
    /// Job statuses considered active (matching the upgrade-start conflict check). Jobs in any
    /// other status are terminal and are never touched by reconciliation.
    /// </summary>
    internal static readonly string[] ActiveStatuses =
    {
        UpdateJobState.Pending,
        UpdateJobState.Running,
        UpdateJobState.Verifying,
        UpdateJobState.AwaitingReconnect,
        "AwaitingApproval"
    };

    private readonly ITemporalClient? _temporalClient;
    private readonly ILogger<TemporalJobReconciler> _logger;

    public TemporalJobReconciler(
        ITemporalClient? temporalClient,
        ILogger<TemporalJobReconciler> logger)
    {
        _temporalClient = temporalClient;
        _logger = logger;
    }

    /// <summary>
    /// True when the job belongs to the standalone Temporal host-upgrade path (workflow id
    /// <c>host-upgrade-{jobId}</c>). Rolling-upgrade child jobs are managed by their parent
    /// workflow and must never be reconciled here.
    /// </summary>
    public static bool IsStandaloneHostUpgradeJob(UpdateJob job) =>
        job.PipelineId == "temporal-host-upgrade" &&
        !string.Equals(job.InitiatedBy, "RollingUpgradeWorkflow", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Transitions an active job to Failed with the given reason, clears its active step, and
    /// broadcasts the status change over SignalR. No-op (returns false) for unknown or already
    /// terminal jobs.
    /// </summary>
    public async Task<bool> MarkJobOrphanedAsync(
        Guid jobId,
        string reason,
        ControlPlaneDbContext db,
        IHubContext<JobLogHub, IJobClient> hubContext,
        CancellationToken ct = default)
    {
        var job = await db.UpdateJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null || !ActiveStatuses.Contains(job.Status))
        {
            return false;
        }

        job.Status = UpdateJobState.Failed;
        job.FailureReason = reason;
        job.CompletedAt = DateTimeOffset.UtcNow;
        job.ActiveStep = null;
        await db.SaveChangesAsync(ct);

        _ = hubContext.Clients.Group(jobId.ToString()).JobStatusChanged(jobId, UpdateJobState.Failed, reason);

        _logger.LogWarning(
            "Reconciled orphaned update job {JobId} to Failed: {Reason}",
            jobId,
            reason);

        return true;
    }

    /// <summary>
    /// Describes the workflow and, only when Temporal definitively reports it as not found,
    /// marks the corresponding DB job as failed. Transient Temporal errors (network, auth,
    /// timeout) never fail jobs — they leave the job untouched and return false.
    /// </summary>
    public async Task<bool> TryReconcileIfNotFoundAsync(
        Guid jobId,
        string workflowId,
        ControlPlaneDbContext db,
        IHubContext<JobLogHub, IJobClient> hubContext,
        CancellationToken ct = default)
    {
        if (_temporalClient is null)
        {
            return false;
        }

        var job = await db.UpdateJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null || !ActiveStatuses.Contains(job.Status) || !IsStandaloneHostUpgradeJob(job))
        {
            return false;
        }

        try
        {
            var handle = _temporalClient.GetWorkflowHandle(workflowId);
            await handle.DescribeAsync();
            return false; // Workflow exists; nothing to reconcile.
        }
        catch (RpcException rpcEx) when (rpcEx.Code == RpcException.StatusCode.NotFound)
        {
            return await MarkJobOrphanedAsync(
                jobId,
                $"Temporal workflow '{workflowId}' was not found (retention expired, workflow reset, or start failed); job reconciled as orphaned.",
                db,
                hubContext,
                ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Transient error describing Temporal workflow {WorkflowId}; leaving job {JobId} untouched.",
                workflowId,
                jobId);
            return false;
        }
    }

    /// <summary>
    /// Sweeps the active standalone Temporal host-upgrade jobs for a host and reconciles any
    /// whose workflow no longer exists. Returns true when at least one job was reconciled —
    /// callers use this to decide whether a previously conflicting host is now free.
    /// </summary>
    public async Task<bool> ReconcileOrphanedJobsForHostAsync(
        Guid hostId,
        ControlPlaneDbContext db,
        IHubContext<JobLogHub, IJobClient> hubContext,
        CancellationToken ct = default)
    {
        if (_temporalClient is null)
        {
            return false;
        }

        var activeJobs = await db.UpdateJobs
            .Where(j => j.TargetHostId == hostId && ActiveStatuses.Contains(j.Status))
            .ToListAsync(ct);

        var reconciledAny = false;
        foreach (var job in activeJobs.Where(IsStandaloneHostUpgradeJob))
        {
            var workflowId = $"host-upgrade-{job.Id}";
            if (await TryReconcileIfNotFoundAsync(job.Id, workflowId, db, hubContext, ct))
            {
                reconciledAny = true;
            }
        }

        return reconciledAny;
    }
}

/// <summary>
/// Background worker that sweeps active standalone Temporal host-upgrade jobs older than a short
/// grace period and fails any whose workflow has disappeared from Temporal, so orphaned
/// Pending/Running DB rows self-heal instead of blocking future upgrades on the host.
/// </summary>
public class TemporalOrphanReconciliationWorker : BackgroundService
{
    private static readonly TimeSpan StartupGracePeriod = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MinimumJobAge = TimeSpan.FromMinutes(2);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ITemporalClient? _temporalClient;
    private readonly ILogger<TemporalOrphanReconciliationWorker> _logger;

    public TemporalOrphanReconciliationWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<TemporalOrphanReconciliationWorker> logger,
        ITemporalClient? temporalClient = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _temporalClient = temporalClient;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_temporalClient is null)
        {
            _logger.LogDebug("[Temporal Reconciler] Temporal client unavailable; orphan reconciliation worker idle.");
            return;
        }

        // Grace period: avoid racing workflows that are still starting up.
        try
        {
            await Task.Delay(StartupGracePeriod, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Temporal Reconciler] Orphan reconciliation sweep failed; will retry on next interval.");
            }

            try
            {
                await Task.Delay(SweepInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var hubContext = scope.ServiceProvider.GetRequiredService<IHubContext<JobLogHub, IJobClient>>();
        var reconciler = scope.ServiceProvider.GetRequiredService<TemporalJobReconciler>();

        var cutoff = DateTimeOffset.UtcNow.Subtract(MinimumJobAge);
        var candidates = await db.UpdateJobs
            .Where(j => j.PipelineId == "temporal-host-upgrade"
                        && TemporalJobReconciler.ActiveStatuses.Contains(j.Status)
                        && j.StartedAt != null
                        && j.StartedAt < cutoff)
            .ToListAsync(ct);

        foreach (var job in candidates.Where(TemporalJobReconciler.IsStandaloneHostUpgradeJob))
        {
            try
            {
                var workflowId = $"host-upgrade-{job.Id}";
                if (await reconciler.TryReconcileIfNotFoundAsync(job.Id, workflowId, db, hubContext, ct))
                {
                    _logger.LogInformation(
                        "[Temporal Reconciler] Marked orphaned job {JobId} as Failed (workflow {WorkflowId} not found in Temporal).",
                        job.Id,
                        workflowId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Temporal Reconciler] Failed to reconcile job {JobId}; skipping.", job.Id);
            }
        }
    }
}