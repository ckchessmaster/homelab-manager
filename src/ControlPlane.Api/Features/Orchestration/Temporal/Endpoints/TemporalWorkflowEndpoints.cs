using System.Security.Claims;
using ControlPlane.Api.Features.Orchestration.Temporal.Workflows;
using ControlPlane.Api.Features.Orchestration.Temporal.Workflows.Models;
using ControlPlane.Api.Hubs;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Temporalio.Client;
using Temporalio.Exceptions;

namespace ControlPlane.Api.Features.Orchestration.Temporal.Endpoints;

public record StartWorkflowRequest(
    Guid HostId,
    bool RequireApprovalBeforeReboot = false,
    bool AlwaysReboot = false,
    List<string>? ProbeUrls = null,
    string? SnapshotName = null,
    string? K8sNodeName = null,
    string InitiatedBy = "Operator"
);

public record StartWindowsLicenseRearmRequest(
    Guid HostId,
    bool RebootAfter = false,
    string InitiatedBy = "Operator"
);

public record StartWorkflowResponse(string WorkflowId, string? RunId, Guid JobId, Guid HostId);

public record SignalRequest(string? Reason = null);

public record WorkflowStatusResponse(string WorkflowId, string ExecutionStatus, HostUpgradeWorkflowState? State);

public record StartRollingUpgradeRequest(
    List<Guid> HostIds,
    int MaxParallelism = 1,
    string FailureStrategy = "StopOnFirstFailure",
    bool RequireApprovalBeforeReboot = false,
    bool RequireApprovalBetweenHosts = false,
    bool AlwaysReboot = false,
    List<string>? ProbeUrls = null,
    string? SnapshotPrefix = null,
    string InitiatedBy = "Operator"
);

public record StartRollingUpgradeResponse(
    Guid BatchId,
    string WorkflowId,
    int TotalHosts,
    List<Guid> TargetHostIds
);

public record RollingUpgradeStatusResponse(
    string WorkflowId,
    string ExecutionStatus,
    RollingUpgradeWorkflowState? State
);

public record StoredRollingBatch(
    string BatchId,
    string WorkflowId,
    List<string> HostIds,
    List<string> Hostnames,
    int MaxParallelism,
    string FailureStrategy,
    string InitiatedBy,
    DateTimeOffset StartedAt,
    string? LastKnownStatus = null,
    int CompletedHosts = 0,
    int FailedHosts = 0,
    string? ActiveHostname = null,
    bool IsPaused = false,
    DateTimeOffset? FinishedAt = null
);

public record RollingBatchSummaryDto(
    string BatchId,
    string WorkflowId,
    string Status,
    int TotalHosts,
    int CompletedHosts,
    int FailedHosts,
    string? ActiveHostname,
    bool IsPaused,
    List<string> HostIds,
    List<string> Hostnames,
    string InitiatedBy,
    DateTimeOffset StartedAt
);

public static class TemporalWorkflowEndpoints
{
    public static IEndpointRouteBuilder MapTemporalWorkflowEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/orchestration/temporal/workflows")
            .WithTags("Temporal Orchestration")
            .RequireAuthorization(AuthConstants.RequireViewer);

        group.MapPost("/start", async (
            [FromBody] StartWorkflowRequest request,
            ControlPlaneDbContext db,
            IOptions<TemporalOptions> options,
            IOrchestrationSettingsService settingsService,
            IHubContext<JobLogHub, IJobClient> hubContext,
            CancellationToken ct,
            [FromServices] ITemporalClient? temporalClient = null,
            [FromServices] TemporalJobReconciler? reconciler = null) =>
        {
            if (temporalClient == null)
            {
                return Results.Problem(
                    "Temporal client is not available in the current runtime mode.",
                    statusCode: StatusCodes.Status503ServiceUnavailable
                );
            }

            var host = await db.Hosts.AsNoTracking().FirstOrDefaultAsync(h => h.Id == request.HostId, ct);
            if (host == null)
            {
                return Results.NotFound(new { error = $"Target host '{request.HostId}' not found." });
            }

            var activeStatuses = new[] { "Pending", "Running", "Verifying", "AwaitingReconnect", "AwaitingApproval" };
            var hasActiveJob = await db.UpdateJobs.AnyAsync(j => j.TargetHostId == host.Id && activeStatuses.Contains(j.Status), ct);
            if (hasActiveJob && reconciler != null)
            {
                // An orphaned standalone job whose Temporal workflow no longer exists must not
                // permanently block new upgrades on this host with a 409; reconcile it first.
                await reconciler.ReconcileOrphanedJobsForHostAsync(host.Id, db, hubContext, ct);
                hasActiveJob = await db.UpdateJobs.AnyAsync(j => j.TargetHostId == host.Id && activeStatuses.Contains(j.Status), ct);
            }
            if (hasActiveJob)
            {
                return Results.Conflict(new { error = $"Host '{host.Hostname}' already has an active update workflow in progress." });
            }

            var job = new UpdateJob
            {
                Id = Guid.NewGuid(),
                TargetHostId = host.Id,
                PipelineId = "temporal-host-upgrade",
                InitiatedBy = request.InitiatedBy,
                Status = "Pending",
                StartedAt = DateTimeOffset.UtcNow
            };
            db.UpdateJobs.Add(job);
            await db.SaveChangesAsync(ct);

            // Snapshot the global orchestration timeout into the workflow input at start time so
            // the workflow never reads the database (Temporal replay safety).
            var orchestrationSettings = await settingsService.GetSettingsAsync(ct);

            var workflowId = $"host-upgrade-{job.Id}";
            var workflowInput = new HostUpgradeWorkflowInput(
                JobId: job.Id,
                HostId: host.Id,
                Hostname: host.Hostname,
                TargetType: host.TargetType,
                OsFamily: host.OsFamily,
                RequireApprovalBeforeReboot: request.RequireApprovalBeforeReboot,
                AlwaysReboot: request.AlwaysReboot,
                ProbeUrls: request.ProbeUrls,
                SnapshotName: request.SnapshotName,
                K8sNodeName: request.K8sNodeName,
                UpgradeTimeoutMinutes: orchestrationSettings.UpgradeTimeoutMinutes
            );

            var taskQueue = options.Value.TaskQueue;
            try
            {
                var handle = await temporalClient.StartWorkflowAsync(
                    (IHostUpgradeWorkflow w) => w.RunAsync(workflowInput),
                    new WorkflowOptions(workflowId, taskQueue)
                );

                return Results.Ok(new StartWorkflowResponse(handle.Id, handle.ResultRunId, job.Id, host.Id));
            }
            catch (Exception ex)
            {
                // Never leave the freshly created job stuck in Pending: mark it Failed, broadcast
                // the status change, and surface 503 so the operator can retry immediately.
                var startFailureReason = $"Failed to start Temporal workflow: {ex.Message}";
                if (reconciler != null)
                {
                    await reconciler.MarkJobOrphanedAsync(job.Id, startFailureReason, db, hubContext, ct);
                }
                else
                {
                    job.Status = UpdateJobState.Failed;
                    job.FailureReason = startFailureReason;
                    job.CompletedAt = DateTimeOffset.UtcNow;
                    job.ActiveStep = null;
                    await db.SaveChangesAsync(ct);
                    _ = hubContext.Clients.Group(job.Id.ToString()).JobStatusChanged(job.Id, UpdateJobState.Failed, startFailureReason);
                }

                return Results.Problem(
                    $"Failed to start Temporal workflow for host '{host.Hostname}': {ex.Message}",
                    statusCode: StatusCodes.Status503ServiceUnavailable
                );
            }
        })
        .RequireAuthorization(AuthConstants.RequireOperator);

        group.MapPost("/{workflowId}/signals/{signalName}", async (
            string workflowId,
            string signalName,
            [FromBody] SignalRequest? body,
            ControlPlaneDbContext db,
            IHubContext<JobLogHub, IJobClient> hubContext,
            [FromServices] ITemporalClient? temporalClient = null) =>
        {
            if (temporalClient == null)
            {
                return Results.Problem(
                    "Temporal client is not available in the current runtime mode.",
                    statusCode: StatusCodes.Status503ServiceUnavailable
                );
            }

            var handle = temporalClient.GetWorkflowHandle<IHostUpgradeWorkflow>(workflowId);

            if (signalName.Equals("approve-reboot", StringComparison.OrdinalIgnoreCase) ||
                signalName.Equals("approve", StringComparison.OrdinalIgnoreCase))
            {
                await handle.SignalAsync(w => w.ApproveRebootAsync());
                return Results.Ok(new { success = true, signal = "approve-reboot", workflowId });
            }

            if (signalName.Equals("cancel", StringComparison.OrdinalIgnoreCase))
            {
                var cancelReason = body?.Reason;
                try
                {
                    await handle.CancelAsync();
                }
                catch
                {
                    // Fall back to signal if direct workflow cancellation encounters an error
                }

                try
                {
                    await handle.SignalAsync(w => w.CancelAsync(cancelReason));
                }
                catch
                {
                    // Workflow may have already terminated
                }

                // Synchronize DB job state immediately to prevent UI desync
                var prefix = "host-upgrade-";
                if (workflowId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    Guid.TryParse(workflowId[prefix.Length..], out var jId))
                {
                    var job = await db.UpdateJobs.FirstOrDefaultAsync(j => j.Id == jId);
                    if (job != null && job.Status != UpdateJobState.Failed && job.Status != UpdateJobState.Completed && job.Status != UpdateJobState.Cancelled)
                    {
                        job.Status = UpdateJobState.Cancelled;
                        job.FailureReason = cancelReason ?? "Workflow cancelled by operator";
                        job.CompletedAt = DateTimeOffset.UtcNow;
                        await db.SaveChangesAsync();
                        _ = hubContext.Clients.Group(jId.ToString()).JobStatusChanged(jId, UpdateJobState.Cancelled, job.FailureReason);
                    }
                }

                return Results.Ok(new { success = true, signal = "cancel", workflowId, reason = cancelReason });
            }

            return Results.BadRequest(new
            {
                error = $"Unsupported signal '{signalName}'. Supported signals: 'approve-reboot', 'cancel'."
            });
        })
        .RequireAuthorization(AuthConstants.RequireOperator);

        group.MapGet("/{workflowId}/status", async (
            string workflowId,
            ControlPlaneDbContext db,
            IHubContext<JobLogHub, IJobClient> hubContext,
            CancellationToken ct,
            [FromServices] ITemporalClient? temporalClient = null,
            [FromServices] TemporalJobReconciler? reconciler = null) =>
        {
            if (temporalClient == null)
            {
                return Results.Problem(
                    "Temporal client is not available in the current runtime mode.",
                    statusCode: StatusCodes.Status503ServiceUnavailable
                );
            }

            var handle = temporalClient.GetWorkflowHandle<IHostUpgradeWorkflow>(workflowId);

            Temporalio.Client.WorkflowExecutionDescription describe;
            try
            {
                describe = await handle.DescribeAsync();
            }
            catch (RpcException rpcEx) when (rpcEx.Code == RpcException.StatusCode.NotFound)
            {
                // Workflow no longer exists in Temporal (retention expired or reset). Reconcile
                // the orphaned standalone DB job (if any) and return a clean 404 instead of 500.
                Guid? reconciledJobId = null;
                const string prefix = "host-upgrade-";
                if (workflowId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    Guid.TryParse(workflowId[prefix.Length..], out var orphanJobId) &&
                    reconciler != null &&
                    await reconciler.TryReconcileIfNotFoundAsync(orphanJobId, workflowId, db, hubContext, ct))
                {
                    reconciledJobId = orphanJobId;
                }

                return Results.NotFound(new
                {
                    error = $"Workflow '{workflowId}' was not found in Temporal.",
                    workflowId,
                    executionStatus = "NotFound",
                    reconciledJobId
                });
            }

            HostUpgradeWorkflowState? state = null;

            try
            {
                state = await handle.QueryAsync(w => w.GetWorkflowState());
            }
            catch
            {
                // Query may not be available if workflow has not yet dispatched first task
            }

            return Results.Ok(new WorkflowStatusResponse(
                workflowId,
                describe.Status.ToString(),
                state
            ));
        });

        group.MapPost("/windows-license-rearm/start", async (
            [FromBody] StartWindowsLicenseRearmRequest request,
            ControlPlane.Api.Features.Hosts.WindowsLicense.IWindowsLicenseService licenseService,
            ClaimsPrincipal user,
            CancellationToken ct) =>
        {
            var initiatedBy = string.IsNullOrWhiteSpace(request.InitiatedBy) ? (user.Identity?.Name ?? "Operator") : request.InitiatedBy;
            var result = await licenseService.RearmWindowsLicenseAsync(request.HostId, request.RebootAfter, initiatedBy, ct);
            if (!result.Success && result.JobId == Guid.Empty)
            {
                return Results.BadRequest(new { error = result.Message });
            }
            if (!result.Success)
            {
                return Results.Conflict(new { error = result.Message, jobId = result.JobId });
            }
            return Results.Accepted($"/api/v1/jobs/{result.JobId}", result);
        })
        .WithName("StartWindowsLicenseRearmWorkflow")
        .WithSummary("Trigger a Windows license rearm Temporal workflow")
        .RequireAuthorization(AuthConstants.RequireOperator);

        // Batch Rolling Upgrade Endpoints
        var batchGroup = app.MapGroup("/api/v1/orchestration/temporal/batch")
            .WithTags("Temporal Batch Orchestration")
            .RequireAuthorization(AuthConstants.RequireViewer);

        batchGroup.MapPost("/rolling-upgrade", async (
            [FromBody] StartRollingUpgradeRequest request,
            ControlPlaneDbContext db,
            IOptions<TemporalOptions> options,
            IOrchestrationSettingsService settingsService,
            CancellationToken ct,
            [FromServices] ITemporalClient? temporalClient = null) =>
        {
            if (temporalClient == null)
            {
                return Results.Problem(
                    "Temporal client is not available in the current runtime mode.",
                    statusCode: StatusCodes.Status503ServiceUnavailable
                );
            }

            if (request.HostIds == null || request.HostIds.Count == 0)
            {
                return Results.BadRequest(new { error = "At least one target host must be specified." });
            }

            var hosts = await db.Hosts.AsNoTracking()
                .Where(h => request.HostIds.Contains(h.Id))
                .ToListAsync();

            if (hosts.Count == 0)
            {
                return Results.BadRequest(new { error = "None of the specified target hosts were found." });
            }

            var targets = hosts.Select(h => new RollingHostTarget(
                HostId: h.Id,
                Hostname: h.Hostname,
                TargetType: h.TargetType,
                OsFamily: h.OsFamily,
                K8sNodeName: h.Hostname
            )).ToList();

            var batchId = Guid.NewGuid();
            var workflowId = $"rolling-upgrade-{batchId}";

            // Snapshot the global orchestration timeout so child host-upgrade workflows inherit
            // it deterministically (workflows never read the database).
            var orchestrationSettings = await settingsService.GetSettingsAsync(ct);

            var workflowInput = new RollingUpgradeWorkflowInput(
                BatchId: batchId,
                TargetHosts: targets,
                MaxParallelism: request.MaxParallelism,
                FailureStrategy: request.FailureStrategy,
                RequireApprovalBeforeReboot: request.RequireApprovalBeforeReboot,
                RequireApprovalBetweenHosts: request.RequireApprovalBetweenHosts,
                AlwaysReboot: request.AlwaysReboot,
                ProbeUrls: request.ProbeUrls,
                SnapshotPrefix: request.SnapshotPrefix,
                InitiatedBy: request.InitiatedBy,
                ActiveOrchestratorNode: Environment.GetEnvironmentVariable("KUBERNETES_NODE_NAME"),
                UpgradeTimeoutMinutes: orchestrationSettings.UpgradeTimeoutMinutes
            );

            var taskQueue = options.Value.TaskQueue;
            await temporalClient.StartWorkflowAsync(
                (IRollingUpgradeWorkflow w) => w.RunAsync(workflowInput),
                new WorkflowOptions(workflowId, taskQueue)
            );

            // Persist batch metadata to system settings for fleet discovery & tracking
            try
            {
                var storedBatch = new StoredRollingBatch(
                    batchId.ToString(),
                    workflowId,
                    targets.Select(t => t.HostId.ToString()).ToList(),
                    targets.Select(t => t.Hostname).ToList(),
                    request.MaxParallelism,
                    request.FailureStrategy ?? "StopOnFirstFailure",
                    request.InitiatedBy ?? "Operator",
                    DateTimeOffset.UtcNow,
                    LastKnownStatus: "Running"
                );

                db.SystemSettings.Add(new SystemSetting
                {
                    Key = $"rolling_batch:{batchId}",
                    ValueJson = System.Text.Json.JsonSerializer.Serialize(storedBatch),
                    UpdatedAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
            }
            catch
            {
                // Non-fatal if setting persistence fails
            }

            return Results.Ok(new StartRollingUpgradeResponse(
                batchId,
                workflowId,
                targets.Count,
                targets.Select(t => t.HostId).ToList()
            ));
        })
        .RequireAuthorization(AuthConstants.RequireOperator);

        batchGroup.MapGet("/", async (
            ControlPlaneDbContext db,
            [FromServices] ITemporalClient? temporalClient = null) =>
        {
            var rawBatches = await db.SystemSettings
                .Where(s => s.Key.StartsWith("rolling_batch:"))
                .ToListAsync();

            var list = new List<RollingBatchSummaryDto>();
            var dbDirty = false;

            foreach (var raw in rawBatches)
            {
                try
                {
                    var meta = System.Text.Json.JsonSerializer.Deserialize<StoredRollingBatch>(raw.ValueJson);
                    if (meta == null) continue;

                    var status = NormalizeBatchStatus(meta.LastKnownStatus) ?? "Unknown";
                    var completedHosts = meta.CompletedHosts;
                    var failedHosts = meta.FailedHosts;
                    var activeHostname = meta.ActiveHostname;
                    var isPaused = meta.IsPaused;

                    if (IsTerminalBatchStatus(status))
                    {
                        list.Add(new RollingBatchSummaryDto(
                            meta.BatchId,
                            meta.WorkflowId,
                            status,
                            meta.Hostnames.Count,
                            completedHosts,
                            failedHosts,
                            null,
                            false,
                            meta.HostIds,
                            meta.Hostnames,
                            meta.InitiatedBy,
                            meta.StartedAt
                        ));
                        continue;
                    }

                    if (temporalClient != null)
                    {
                        try
                        {
                            var handle = temporalClient.GetWorkflowHandle<IRollingUpgradeWorkflow>(meta.WorkflowId);
                            var describe = await handle.DescribeAsync();
                            status = NormalizeBatchStatus(describe.Status.ToString()) ?? "Running";

                            try
                            {
                                var state = await handle.QueryAsync(w => w.GetWorkflowState());
                                if (state != null)
                                {
                                    status = NormalizeBatchStatus(state.Status) ?? status;
                                    completedHosts = state.CompletedHosts;
                                    failedHosts = state.FailedHosts;
                                    activeHostname = state.ActiveHostname;
                                    isPaused = state.IsPaused;
                                }
                            }
                            catch
                            {
                                // Closed/incompatible workflows may reject queries; preserve describe status & any stored counts
                            }

                            if (IsTerminalBatchStatus(status))
                            {
                                activeHostname = null;
                                isPaused = false;
                            }

                            var updatedMeta = meta with
                            {
                                LastKnownStatus = status,
                                CompletedHosts = completedHosts,
                                FailedHosts = failedHosts,
                                ActiveHostname = activeHostname,
                                IsPaused = isPaused,
                                FinishedAt = IsTerminalBatchStatus(status) ? (meta.FinishedAt ?? DateTimeOffset.UtcNow) : null
                            };

                            if (updatedMeta != meta)
                            {
                                raw.ValueJson = System.Text.Json.JsonSerializer.Serialize(updatedMeta);
                                dbDirty = true;
                            }
                        }
                        catch (RpcException rpcEx) when (rpcEx.Code == RpcException.StatusCode.NotFound)
                        {
                            // Workflow no longer exists in Temporal (retention expired or Temporal reset);
                            // never resurrect expired batches as "Pending".
                            status = IsTerminalBatchStatus(meta.LastKnownStatus) ? meta.LastKnownStatus! : "Expired";
                            activeHostname = null;
                            isPaused = false;
                            var expiredMeta = meta with
                            {
                                LastKnownStatus = status,
                                ActiveHostname = null,
                                IsPaused = false,
                                FinishedAt = meta.FinishedAt ?? DateTimeOffset.UtcNow
                            };
                            raw.ValueJson = System.Text.Json.JsonSerializer.Serialize(expiredMeta);
                            dbDirty = true;
                        }
                        catch
                        {
                            // Temporal temporarily unreachable; surface last known state rather than "Pending"
                            status = NormalizeBatchStatus(meta.LastKnownStatus) ?? "Unknown";
                        }
                    }

                    list.Add(new RollingBatchSummaryDto(
                        meta.BatchId,
                        meta.WorkflowId,
                        status,
                        meta.Hostnames.Count,
                        completedHosts,
                        failedHosts,
                        activeHostname,
                        isPaused,
                        meta.HostIds,
                        meta.Hostnames,
                        meta.InitiatedBy,
                        meta.StartedAt
                    ));
                }
                catch
                {
                }
            }

            if (dbDirty)
            {
                try
                {
                    await db.SaveChangesAsync();
                }
                catch
                {
                    // Best-effort status cache update
                }
            }

            return Results.Ok(list.OrderByDescending(b => b.StartedAt).Take(25).ToList());
        });

        batchGroup.MapGet("/active", async (
            ControlPlaneDbContext db,
            [FromServices] ITemporalClient? temporalClient = null) =>
        {
            if (temporalClient == null)
            {
                return Results.Ok((RollingBatchSummaryDto?)null);
            }

            var rawBatches = (await db.SystemSettings
                .Where(s => s.Key.StartsWith("rolling_batch:"))
                .ToListAsync())
                .OrderByDescending(s => s.UpdatedAt)
                .Take(15)
                .ToList();

            var dbDirty = false;
            RollingBatchSummaryDto? activeBatch = null;

            foreach (var raw in rawBatches)
            {
                try
                {
                    var meta = System.Text.Json.JsonSerializer.Deserialize<StoredRollingBatch>(raw.ValueJson);
                    if (meta == null) continue;
                    if (IsTerminalBatchStatus(meta.LastKnownStatus)) continue;

                    var handle = temporalClient.GetWorkflowHandle<IRollingUpgradeWorkflow>(meta.WorkflowId);
                    var describe = await handle.DescribeAsync();
                    var descStatus = NormalizeBatchStatus(describe.Status.ToString()) ?? "Running";

                    if (descStatus.Equals("Running", StringComparison.OrdinalIgnoreCase))
                    {
                        int completedHosts = meta.CompletedHosts;
                        int failedHosts = meta.FailedHosts;
                        string? activeHostname = meta.ActiveHostname;
                        bool isPaused = meta.IsPaused;
                        string status = "Running";

                        try
                        {
                            var state = await handle.QueryAsync(w => w.GetWorkflowState());
                            if (state != null)
                            {
                                status = NormalizeBatchStatus(state.Status) ?? status;
                                completedHosts = state.CompletedHosts;
                                failedHosts = state.FailedHosts;
                                activeHostname = state.ActiveHostname;
                                isPaused = state.IsPaused;
                            }
                        }
                        catch
                        {
                        }

                        if (!IsTerminalBatchStatus(status))
                        {
                            activeBatch = new RollingBatchSummaryDto(
                                meta.BatchId,
                                meta.WorkflowId,
                                status,
                                meta.Hostnames.Count,
                                completedHosts,
                                failedHosts,
                                activeHostname,
                                isPaused,
                                meta.HostIds,
                                meta.Hostnames,
                                meta.InitiatedBy,
                                meta.StartedAt
                            );
                            break;
                        }
                    }
                    else if (IsTerminalBatchStatus(descStatus))
                    {
                        var closedMeta = meta with
                        {
                            LastKnownStatus = descStatus,
                            ActiveHostname = null,
                            IsPaused = false,
                            FinishedAt = meta.FinishedAt ?? DateTimeOffset.UtcNow
                        };
                        raw.ValueJson = System.Text.Json.JsonSerializer.Serialize(closedMeta);
                        dbDirty = true;
                    }
                }
                catch (RpcException rpcEx) when (rpcEx.Code == RpcException.StatusCode.NotFound)
                {
                    try
                    {
                        var meta = System.Text.Json.JsonSerializer.Deserialize<StoredRollingBatch>(raw.ValueJson);
                        if (meta != null && !IsTerminalBatchStatus(meta.LastKnownStatus))
                        {
                            var expiredMeta = meta with
                            {
                                LastKnownStatus = "Expired",
                                ActiveHostname = null,
                                IsPaused = false,
                                FinishedAt = meta.FinishedAt ?? DateTimeOffset.UtcNow
                            };
                            raw.ValueJson = System.Text.Json.JsonSerializer.Serialize(expiredMeta);
                            dbDirty = true;
                        }
                    }
                    catch
                    {
                    }
                }
                catch
                {
                }
            }

            if (dbDirty)
            {
                try
                {
                    await db.SaveChangesAsync();
                }
                catch
                {
                }
            }

            return Results.Ok(activeBatch);
        });

        batchGroup.MapGet("/{batchId}/status", async (
            string batchId,
            [FromServices] ITemporalClient? temporalClient = null) =>
        {
            if (temporalClient == null)
            {
                return Results.Problem(
                    "Temporal client is not available in the current runtime mode.",
                    statusCode: StatusCodes.Status503ServiceUnavailable
                );
            }

            var workflowId = batchId.StartsWith("rolling-upgrade-", StringComparison.OrdinalIgnoreCase)
                ? batchId
                : $"rolling-upgrade-{batchId}";

            var handle = temporalClient.GetWorkflowHandle<IRollingUpgradeWorkflow>(workflowId);
            var describe = await handle.DescribeAsync();
            RollingUpgradeWorkflowState? state = null;

            try
            {
                state = await handle.QueryAsync(w => w.GetWorkflowState());
            }
            catch
            {
                // Query may not be available if workflow has not yet dispatched first task
            }

            var normalizedStatus = NormalizeBatchStatus(describe.Status.ToString()) ?? describe.Status.ToString();
            return Results.Ok(new RollingUpgradeStatusResponse(
                workflowId,
                normalizedStatus,
                state
            ));
        });

        batchGroup.MapPost("/{batchId}/signals/{signalName}", async (
            string batchId,
            string signalName,
            [FromBody] SignalRequest? body,
            ControlPlaneDbContext db,
            IHubContext<JobLogHub, IJobClient> hubContext,
            [FromServices] ITemporalClient? temporalClient = null) =>
        {
            if (temporalClient == null)
            {
                return Results.Problem(
                    "Temporal client is not available in the current runtime mode.",
                    statusCode: StatusCodes.Status503ServiceUnavailable
                );
            }

            var normalizedBatchId = batchId.StartsWith("rolling-upgrade-", StringComparison.OrdinalIgnoreCase)
                ? batchId["rolling-upgrade-".Length..]
                : batchId;
            var workflowId = $"rolling-upgrade-{normalizedBatchId}";

            var handle = temporalClient.GetWorkflowHandle<IRollingUpgradeWorkflow>(workflowId);

            if (signalName.Equals("pause", StringComparison.OrdinalIgnoreCase))
            {
                await handle.SignalAsync(w => w.PauseAsync());
                return Results.Ok(new { success = true, signal = "pause", workflowId });
            }

            if (signalName.Equals("resume", StringComparison.OrdinalIgnoreCase))
            {
                await handle.SignalAsync(w => w.ResumeAsync());
                return Results.Ok(new { success = true, signal = "resume", workflowId });
            }

            if (signalName.Equals("cancel", StringComparison.OrdinalIgnoreCase) ||
                signalName.Equals("abort", StringComparison.OrdinalIgnoreCase))
            {
                var cancelReason = body?.Reason ?? "Operator aborted rolling upgrade";
                bool signalSucceeded = false;
                try
                {
                    await handle.CancelAsync();
                    signalSucceeded = true;
                }
                catch
                {
                }

                try
                {
                    await handle.SignalAsync(w => w.CancelAsync(cancelReason));
                    signalSucceeded = true;
                }
                catch
                {
                }

                // If cooperative cancel failed or workflow is stuck, force-terminate parent & children
                if (!signalSucceeded)
                {
                    await TerminateBatchCoreAsync(normalizedBatchId, cancelReason, db, hubContext, temporalClient);
                }
                else
                {
                    await PersistBatchCancelledAsync(normalizedBatchId, cancelReason, db, hubContext, temporalClient, terminateChildren: false);
                }

                return Results.Ok(new { success = true, signal = "cancel", workflowId, reason = cancelReason });
            }

            return Results.BadRequest(new
            {
                error = $"Unsupported batch signal '{signalName}'. Supported: 'pause', 'resume', 'cancel'."
            });
        })
        .RequireAuthorization(AuthConstants.RequireOperator);

        batchGroup.MapPost("/{batchId}/terminate", async (
            string batchId,
            [FromBody] SignalRequest? body,
            ControlPlaneDbContext db,
            IHubContext<JobLogHub, IJobClient> hubContext,
            [FromServices] ITemporalClient? temporalClient = null) =>
        {
            var normalizedBatchId = batchId.StartsWith("rolling-upgrade-", StringComparison.OrdinalIgnoreCase)
                ? batchId["rolling-upgrade-".Length..]
                : batchId;
            var reason = body?.Reason ?? "Force-terminated by operator";

            var (terminatedWorkflows, cancelledJobs) = await TerminateBatchCoreAsync(
                normalizedBatchId, reason, db, hubContext, temporalClient);

            return Results.Ok(new
            {
                success = true,
                batchId = normalizedBatchId,
                workflowId = $"rolling-upgrade-{normalizedBatchId}",
                terminatedWorkflows,
                cancelledJobs,
                reason
            });
        })
        .RequireAuthorization(AuthConstants.RequireOperator);

        batchGroup.MapPost("/terminate-all", async (
            [FromBody] SignalRequest? body,
            ControlPlaneDbContext db,
            IHubContext<JobLogHub, IJobClient> hubContext,
            [FromServices] ITemporalClient? temporalClient = null) =>
        {
            var reason = body?.Reason ?? "Bulk force-terminated by operator";
            var terminatedBatches = 0;
            var terminatedWorkflows = 0;
            var cancelledJobs = 0;

            var rawBatches = await db.SystemSettings
                .Where(s => s.Key.StartsWith("rolling_batch:"))
                .ToListAsync();

            foreach (var raw in rawBatches)
            {
                StoredRollingBatch? meta = null;
                try
                {
                    meta = System.Text.Json.JsonSerializer.Deserialize<StoredRollingBatch>(raw.ValueJson);
                }
                catch
                {
                }

                if (meta == null) continue;
                if (IsTerminalBatchStatus(meta.LastKnownStatus)) continue;

                var (wfCount, jobCount) = await TerminateBatchCoreAsync(
                    meta.BatchId, reason, db, hubContext, temporalClient);
                terminatedBatches++;
                terminatedWorkflows += wfCount;
                cancelledJobs += jobCount;
            }

            // Sweep any orphaned Running Temporal workflows (rolling-upgrade-* or host-upgrade-*)
            if (temporalClient != null)
            {
                try
                {
                    await foreach (var exec in temporalClient.ListWorkflowsAsync("ExecutionStatus = 'Running'"))
                    {
                        if (exec.Id.StartsWith("rolling-upgrade-", StringComparison.OrdinalIgnoreCase) ||
                            exec.Id.StartsWith("host-upgrade-", StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                var wfHandle = temporalClient.GetWorkflowHandle(exec.Id);
                                await wfHandle.TerminateAsync(reason);
                                terminatedWorkflows++;
                            }
                            catch
                            {
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            // Sweep any remaining active UpdateJobs in DB
            var activeStatuses = new[] { "Pending", "Running", "Verifying", "AwaitingReconnect", "AwaitingApproval" };
            var activeJobs = await db.UpdateJobs
                .Where(j => activeStatuses.Contains(j.Status))
                .ToListAsync();

            foreach (var job in activeJobs)
            {
                job.Status = UpdateJobState.Cancelled;
                job.FailureReason = reason;
                job.CompletedAt = DateTimeOffset.UtcNow;
                cancelledJobs++;
                _ = hubContext.Clients.Group(job.Id.ToString()).JobStatusChanged(job.Id, UpdateJobState.Cancelled, reason);
            }

            if (activeJobs.Count > 0)
            {
                await db.SaveChangesAsync();
            }

            return Results.Ok(new
            {
                success = true,
                terminatedBatches,
                terminatedWorkflows,
                cancelledJobs,
                reason
            });
        })
        .RequireAuthorization(AuthConstants.RequireOperator);

        batchGroup.MapDelete("/{batchId}", async (
            string batchId,
            ControlPlaneDbContext db) =>
        {
            var normalizedBatchId = batchId.StartsWith("rolling-upgrade-", StringComparison.OrdinalIgnoreCase)
                ? batchId["rolling-upgrade-".Length..]
                : batchId;
            var key = $"rolling_batch:{normalizedBatchId}";
            var setting = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == key);
            if (setting == null)
            {
                return Results.NotFound(new { error = $"Fleet batch '{normalizedBatchId}' not found." });
            }

            db.SystemSettings.Remove(setting);
            await db.SaveChangesAsync();
            return Results.Ok(new { success = true, batchId = normalizedBatchId });
        })
        .RequireAuthorization(AuthConstants.RequireOperator);

        batchGroup.MapPost("/purge", async (
            ControlPlaneDbContext db) =>
        {
            var rawBatches = await db.SystemSettings
                .Where(s => s.Key.StartsWith("rolling_batch:"))
                .ToListAsync();

            var toRemove = new List<SystemSetting>();
            foreach (var raw in rawBatches)
            {
                try
                {
                    var meta = System.Text.Json.JsonSerializer.Deserialize<StoredRollingBatch>(raw.ValueJson);
                    if (meta == null || IsTerminalBatchStatus(meta.LastKnownStatus))
                    {
                        toRemove.Add(raw);
                    }
                }
                catch
                {
                    toRemove.Add(raw);
                }
            }

            if (toRemove.Count > 0)
            {
                db.SystemSettings.RemoveRange(toRemove);
                await db.SaveChangesAsync();
            }

            return Results.Ok(new { success = true, purgedCount = toRemove.Count });
        })
        .RequireAuthorization(AuthConstants.RequireOperator);

        return app;
    }

    private static string? NormalizeBatchStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return null;
        return status.Equals("Canceled", StringComparison.OrdinalIgnoreCase)
            ? "Cancelled"
            : status;
    }

    private static bool IsTerminalBatchStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return false;
        return status.Equals("Completed", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("Failed", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("PartiallyFailed", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("Cancelled", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("Canceled", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("Terminated", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("TimedOut", StringComparison.OrdinalIgnoreCase) ||
               status.Equals("Expired", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(int TerminatedWorkflows, int CancelledJobs)> TerminateBatchCoreAsync(
        string batchId,
        string reason,
        ControlPlaneDbContext db,
        IHubContext<JobLogHub, IJobClient> hubContext,
        ITemporalClient? temporalClient)
    {
        var terminatedWorkflows = 0;
        if (temporalClient != null)
        {
            var workflowId = $"rolling-upgrade-{batchId}";
            try
            {
                var handle = temporalClient.GetWorkflowHandle(workflowId);
                await handle.TerminateAsync(reason);
                terminatedWorkflows++;
            }
            catch
            {
            }
        }

        var cancelledJobs = await PersistBatchCancelledAsync(batchId, reason, db, hubContext, temporalClient, terminateChildren: true);
        return (terminatedWorkflows, cancelledJobs);
    }

    private static async Task<int> PersistBatchCancelledAsync(
        string batchId,
        string reason,
        ControlPlaneDbContext db,
        IHubContext<JobLogHub, IJobClient> hubContext,
        ITemporalClient? temporalClient,
        bool terminateChildren)
    {
        var key = $"rolling_batch:{batchId}";
        var setting = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == key);
        StoredRollingBatch? meta = null;

        if (setting != null)
        {
            try
            {
                meta = System.Text.Json.JsonSerializer.Deserialize<StoredRollingBatch>(setting.ValueJson);
                if (meta != null)
                {
                    var updated = meta with
                    {
                        LastKnownStatus = "Cancelled",
                        ActiveHostname = null,
                        IsPaused = false,
                        FinishedAt = meta.FinishedAt ?? DateTimeOffset.UtcNow
                    };
                    setting.ValueJson = System.Text.Json.JsonSerializer.Serialize(updated);
                }
            }
            catch
            {
            }
        }

        var cancelledJobs = 0;
        if (meta != null)
        {
            var hostGuids = meta.HostIds
                .Select(id => Guid.TryParse(id, out var g) ? g : Guid.Empty)
                .Where(g => g != Guid.Empty)
                .ToList();

            if (terminateChildren && temporalClient != null)
            {
                foreach (var hostGuid in hostGuids)
                {
                    try
                    {
                        var childHandle = temporalClient.GetWorkflowHandle($"host-upgrade-{hostGuid}-{meta.BatchId}");
                        await childHandle.TerminateAsync(reason);
                    }
                    catch
                    {
                    }
                }
            }

            if (hostGuids.Count > 0)
            {
                var activeStatuses = new[] { "Pending", "Running", "Verifying", "AwaitingReconnect", "AwaitingApproval" };
                var minStart = meta.StartedAt.AddMinutes(-1);
                var matchingJobs = (await db.UpdateJobs
                    .Where(j => hostGuids.Contains(j.TargetHostId)
                                && j.InitiatedBy == "RollingUpgradeWorkflow"
                                && activeStatuses.Contains(j.Status))
                    .ToListAsync())
                    .Where(j => j.StartedAt == null || j.StartedAt >= minStart)
                    .ToList();

                foreach (var job in matchingJobs)
                {
                    job.Status = UpdateJobState.Cancelled;
                    job.FailureReason = reason;
                    job.CompletedAt = DateTimeOffset.UtcNow;
                    cancelledJobs++;
                    _ = hubContext.Clients.Group(job.Id.ToString()).JobStatusChanged(job.Id, UpdateJobState.Cancelled, reason);
                }
            }
        }

        await db.SaveChangesAsync();
        return cancelledJobs;
    }
}
