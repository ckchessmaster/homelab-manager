using ControlPlane.Api.Features.Adapters.Cloudflare;
using ControlPlane.Api.Features.Adapters.Proxmox;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.SecurityAudit;
using Temporalio.Activities;

namespace ControlPlane.Api.Features.Orchestration.Temporal.Scheduling;

public interface ICloudflareActivities
{
    [Activity]
    Task RunCloudflareSyncAsync();
}

public class CloudflareActivities : ICloudflareActivities
{
    private readonly CloudflareSyncWorker _worker;

    public CloudflareActivities(CloudflareSyncWorker worker)
    {
        _worker = worker;
    }

    [Activity]
    public Task RunCloudflareSyncAsync() =>
        _worker.TryRunScheduledSyncAsync(ActivityExecutionContext.Current.CancellationToken);
}

public interface ISecurityAuditActivities
{
    [Activity]
    Task RunScheduledScanAsync();
}

public class SecurityAuditActivities : ISecurityAuditActivities
{
    private readonly SecurityAuditWorker _worker;

    public SecurityAuditActivities(SecurityAuditWorker worker)
    {
        _worker = worker;
    }

    [Activity]
    public Task RunScheduledScanAsync() =>
        _worker.TryRunScheduledScanAsync(ActivityExecutionContext.Current.CancellationToken);
}

public interface ISnapshotRetentionActivities
{
    [Activity]
    Task RunRetentionSweepAsync();
}

public class SnapshotRetentionActivities : ISnapshotRetentionActivities
{
    private readonly ISnapshotRetentionService _retentionService;
    private readonly ILogger<SnapshotRetentionActivities> _logger;

    public SnapshotRetentionActivities(
        ISnapshotRetentionService retentionService,
        ILogger<SnapshotRetentionActivities> logger)
    {
        _retentionService = retentionService;
        _logger = logger;
    }

    [Activity]
    public async Task RunRetentionSweepAsync()
    {
        var result = await _retentionService.PruneExpiredSnapshotsAsync(
            hostId: null,
            dryRun: false,
            ActivityExecutionContext.Current.CancellationToken);

        if (result.PrunedCount > 0 || result.Errors.Count > 0)
        {
            _logger.LogInformation(
                "Snapshot retention sweep completed: {Pruned} pruned, {Skipped} skipped, {Errors} errors.",
                result.PrunedCount, result.SkippedCount, result.Errors.Count);
        }
    }
}

public interface IAgentBinaryActivities
{
    [Activity]
    Task RunAgentBinarySyncAsync();
}

public class AgentBinaryActivities : IAgentBinaryActivities
{
    private readonly IAgentBinarySyncService _syncService;

    public AgentBinaryActivities(IAgentBinarySyncService syncService)
    {
        _syncService = syncService;
    }

    [Activity]
    public Task RunAgentBinarySyncAsync() =>
        _syncService.SyncBinariesAsync(force: false, ActivityExecutionContext.Current.CancellationToken);
}

public interface IAuthentikActivities
{
    [Activity]
    Task RunAuthentikSyncAsync();
}

public class AuthentikActivities : IAuthentikActivities
{
    private readonly ControlPlane.Api.Features.Adapters.Authentik.IAuthentikSyncService _syncService;

    public AuthentikActivities(ControlPlane.Api.Features.Adapters.Authentik.IAuthentikSyncService syncService)
    {
        _syncService = syncService;
    }

    [Activity]
    public Task RunAuthentikSyncAsync() =>
        _syncService.SyncNowAsync(trigger: "scheduled", initiatedBy: "Scheduled", ct: ActivityExecutionContext.Current.CancellationToken);
}
