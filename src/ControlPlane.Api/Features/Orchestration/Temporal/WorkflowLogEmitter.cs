using System.Collections.Concurrent;
using ControlPlane.Api.Hubs;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

using ControlPlane.Api.Features.Agents.Messaging;
using ControlPlane.Api.Features.Notifications;

namespace ControlPlane.Api.Features.Orchestration.Temporal;

public interface IWorkflowLogEmitter
{
    Task EmitLogAsync(Guid jobId, string streamType, string logLine, CancellationToken ct = default);
    Task UpdateJobStatusAsync(Guid jobId, string status, string? activeStep, string? failureReason = null, CancellationToken ct = default);
    Task UpdateJobStatusAsync(Guid jobId, string status, string? activeStep, string? failureReason, Guid? hostId, CancellationToken ct = default)
        => UpdateJobStatusAsync(jobId, status, activeStep, failureReason, ct);
    Task SetSnapshotIdentifierAsync(Guid jobId, string? snapshotIdentifier, CancellationToken ct = default);
}

public class WorkflowLogEmitter : IWorkflowLogEmitter
{
    private readonly ConcurrentDictionary<Guid, long> _sequenceCounters = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _jobSequenceLocks = new();
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHubContext<JobLogHub, IJobClient> _hubContext;
    private readonly IAgentMessageBus? _messageBus;
    private readonly IPushNotificationService? _pushNotifications;
    private readonly ILogger<WorkflowLogEmitter> _logger;

    public WorkflowLogEmitter(
        IServiceScopeFactory scopeFactory,
        IHubContext<JobLogHub, IJobClient> hubContext,
        ILogger<WorkflowLogEmitter> logger,
        IAgentMessageBus? messageBus = null,
        IPushNotificationService? pushNotifications = null)
    {
        _scopeFactory = scopeFactory;
        _hubContext = hubContext;
        _logger = logger;
        _messageBus = messageBus;
        _pushNotifications = pushNotifications;
    }

    private async Task<long> GetNextSequenceIdAsync(Guid jobId, ControlPlaneDbContext db, CancellationToken ct)
    {
        var jobLock = _jobSequenceLocks.GetOrAdd(jobId, _ => new SemaphoreSlim(1, 1));
        await jobLock.WaitAsync(ct);
        try
        {
            if (!_sequenceCounters.TryGetValue(jobId, out var current))
            {
                var maxSeq = await db.StepLogs
                    .Where(l => l.JobId == jobId)
                    .MaxAsync(l => (long?)l.SequenceId, ct);
                current = maxSeq ?? 0;
            }

            var next = current + 1;
            _sequenceCounters[jobId] = next;
            return next;
        }
        finally
        {
            jobLock.Release();
        }
    }

    public async Task EmitLogAsync(Guid jobId, string streamType, string logLine, CancellationToken ct = default)
    {
        var timestamp = DateTimeOffset.UtcNow;

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

            var seq = await GetNextSequenceIdAsync(jobId, db, ct);

            var jobExists = await db.UpdateJobs.AnyAsync(j => j.Id == jobId, ct);
            if (jobExists)
            {
                var logEntry = new StepLog
                {
                    JobId = jobId,
                    SequenceId = seq,
                    StreamType = streamType,
                    LogLine = logLine,
                    Timestamp = timestamp
                };

                db.StepLogs.Add(logEntry);
                await db.SaveChangesAsync(ct);
            }
            else
            {
                _logger.LogDebug("Job {JobId} not found in update_jobs. Skipping DB step_logs persistence to avoid foreign key violation.", jobId);
            }

            await _hubContext.Clients.Group(jobId.ToString()).ReceiveLogLine(
                jobId,
                seq,
                streamType,
                logLine,
                timestamp
            );

            if (_messageBus != null)
            {
                _ = _messageBus.PublishJobLogAsync(jobId, seq, streamType, logLine, timestamp, ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to emit or persist log for job {JobId}: {LogLine}", jobId, logLine);
        }
    }

    public Task UpdateJobStatusAsync(
        Guid jobId,
        string status,
        string? activeStep,
        string? failureReason = null,
        CancellationToken ct = default)
        => UpdateJobStatusAsync(jobId, status, activeStep, failureReason, null, ct);

    public async Task UpdateJobStatusAsync(
        Guid jobId,
        string status,
        string? activeStep,
        string? failureReason,
        Guid? hostId,
        CancellationToken ct = default)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

            string? previousStatus = null;
            string? pipelineId = null;
            Guid? resolvedHostId = hostId;

            var job = await db.UpdateJobs
                .Include(j => j.TargetHost)
                .FirstOrDefaultAsync(j => j.Id == jobId, ct);

            string? hostDisplayName = job?.TargetHost?.FriendlyName ?? job?.TargetHost?.Hostname;

            if (job == null && hostId.HasValue && hostId.Value != Guid.Empty)
            {
                job = new UpdateJob
                {
                    Id = jobId,
                    TargetHostId = hostId.Value,
                    PipelineId = "temporal-host-upgrade",
                    InitiatedBy = "RollingUpgradeWorkflow",
                    Status = status,
                    ActiveStep = activeStep,
                    StartedAt = DateTimeOffset.UtcNow,
                    FailureReason = failureReason
                };
                pipelineId = job.PipelineId;
                db.UpdateJobs.Add(job);
                await db.SaveChangesAsync(ct);
            }
            else if (job != null)
            {
                previousStatus = job.Status;
                pipelineId = job.PipelineId;
                resolvedHostId ??= job.TargetHostId;
                job.Status = status;
                job.ActiveStep = activeStep;
                job.FailureReason = failureReason;

                if (status is "Completed" or "Failed" or "RolledBack")
                {
                    job.CompletedAt = DateTimeOffset.UtcNow;
                }

                await db.SaveChangesAsync(ct);
            }

            await _hubContext.Clients.Group(jobId.ToString()).JobStatusChanged(
                jobId,
                status,
                activeStep
            );

            if (_messageBus != null)
            {
                _ = _messageBus.PublishJobStatusAsync(jobId, status, activeStep, ct);
            }

            if (_pushNotifications != null && !string.Equals(previousStatus, status, StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(hostDisplayName) && resolvedHostId.HasValue && resolvedHostId.Value != Guid.Empty)
                {
                    hostDisplayName = await db.Hosts
                        .AsNoTracking()
                        .Where(h => h.Id == resolvedHostId.Value)
                        .Select(h => h.FriendlyName ?? h.Hostname)
                        .FirstOrDefaultAsync(ct);
                }

                JobPushNotificationHelper.DispatchJobStatusNotification(
                    _pushNotifications,
                    jobId,
                    resolvedHostId,
                    hostDisplayName,
                    pipelineId,
                    previousStatus,
                    status,
                    activeStep,
                    failureReason);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update job status for {JobId} to {Status}", jobId, status);
        }
    }

    public async Task SetSnapshotIdentifierAsync(Guid jobId, string? snapshotIdentifier, CancellationToken ct = default)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

            var job = await db.UpdateJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
            if (job != null)
            {
                job.SnapshotIdentifier = snapshotIdentifier;
                await db.SaveChangesAsync(ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist snapshot identifier for job {JobId}", jobId);
        }
    }
}
