using ControlPlane.Api.Features.Adapters.Proxmox;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.SecurityAudit;
using ControlPlane.Api.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ControlPlane.Api.Features.Orchestration.Temporal.Scheduling;

/// <summary>
/// Deterministic schedule identifiers for recurring ControlPlane jobs.
/// </summary>
public static class TemporalScheduleIds
{
    public const string CloudflareSync = "cloudflare-sync-schedule";
    public const string SecurityAudit = "security-audit-schedule";
    public const string SnapshotRetention = "snapshot-retention-schedule";
    public const string AgentBinarySync = "agent-binary-sync-schedule";
    public const string AuthentikSync = "authentik-sync-schedule";
}

/// <summary>
/// Shared cadence policy for recurring schedules and in-process workers.
/// </summary>
public static class RecurringSyncCadence
{
    /// <summary>
    /// Fixed poll tick for due-check style workers (Cloudflare sync, security audit).
    /// Schedules fire at this interval and the worker's internal cutoff/interval checks
    /// decide what is actually due. Scheduling these jobs at their exact due interval
    /// (SyncIntervalMinutes / IntervalHours) instead makes the cutoff check skip every
    /// other trigger under timer jitter or a preceding manual run, stretching the
    /// effective period to ~2x the configured value.
    /// </summary>
    public static readonly TimeSpan DueCheckPollTick = TimeSpan.FromMinutes(15);
}

/// <summary>
/// Runs once on startup to reconcile all recurring Temporal Schedules against current
/// database and appsettings configuration. Safe no-op when Temporal is disabled.
/// </summary>
public class TemporalScheduleReconciler : IHostedService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ITemporalScheduleService _scheduleService;
    private readonly IOptions<SnapshotRetentionOptions> _snapshotOptions;
    private readonly IOptions<AgentBinarySyncOptions> _agentBinaryOptions;
    private readonly ILogger<TemporalScheduleReconciler> _logger;

    public TemporalScheduleReconciler(
        IServiceScopeFactory scopeFactory,
        ITemporalScheduleService scheduleService,
        IOptions<SnapshotRetentionOptions> snapshotOptions,
        IOptions<AgentBinarySyncOptions> agentBinaryOptions,
        ILogger<TemporalScheduleReconciler> logger)
    {
        _scopeFactory = scopeFactory;
        _scheduleService = scheduleService;
        _snapshotOptions = snapshotOptions;
        _agentBinaryOptions = agentBinaryOptions;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

            // 1. Cloudflare sync schedule. Fixed poll tick: CloudflareSyncWorker applies
            // its own per-zone cutoff (LastSyncedAt <= now - SyncIntervalMinutes), so the
            // schedule must fire faster than the configured interval or the cutoff check
            // skips every other trigger (~2x effective period). Only the paused state
            // depends on configuration.
            var cfConfig = await db.CloudflareConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Id == 1, cancellationToken);
            var cfPaused = cfConfig == null || string.IsNullOrWhiteSpace(cfConfig.EncryptedApiToken);
            await _scheduleService.EnsureIntervalScheduleAsync(
                TemporalScheduleIds.CloudflareSync,
                nameof(CloudflareSyncWorkflow),
                [],
                RecurringSyncCadence.DueCheckPollTick,
                cfPaused,
                cancellationToken);

            // 2. Security audit schedule. Fixed poll tick for the same reason:
            // TryRunScheduledScanAsync skips when lastRun + IntervalHours has not elapsed,
            // so an exact-interval schedule double-stretches scans.
            // The schedule must stay UNPAUSED even when scheduled scans are disabled:
            // TryRunScheduledScanAsync reaps stale ad-hoc SBOM command jobs and stuck
            // 'Collecting' host statuses on EVERY tick before the Enabled check (PR #36
            // invariant — those rows suppress HostOffline alerts), and the worker's
            // internal Enabled check gates the scan itself. Pausing the schedule here
            // would strand orphaned jobs/host statuses until the next API restart.
            await _scheduleService.EnsureIntervalScheduleAsync(
                TemporalScheduleIds.SecurityAudit,
                nameof(SecurityAuditWorkflow),
                [],
                RecurringSyncCadence.DueCheckPollTick,
                paused: false,
                cancellationToken);

            // 3. Proxmox snapshot retention schedule
            var snap = _snapshotOptions.Value;
            await _scheduleService.EnsureIntervalScheduleAsync(
                TemporalScheduleIds.SnapshotRetention,
                nameof(SnapshotRetentionWorkflow),
                [],
                TimeSpan.FromMinutes(Math.Max(1, snap.ScanIntervalMinutes)),
                !snap.Enabled,
                cancellationToken);

            // 4. Agent binary sync schedule
            var agent = _agentBinaryOptions.Value;
            await _scheduleService.EnsureIntervalScheduleAsync(
                TemporalScheduleIds.AgentBinarySync,
                nameof(AgentBinarySyncWorkflow),
                [],
                TimeSpan.FromHours(Math.Max(1, agent.SyncIntervalHours)),
                !agent.Enabled,
                cancellationToken);

            // 5. Authentik sync schedule: active when configured with a read token,
            // removed entirely when Authentik is not configured (POST/DELETE /config
            // manage the same schedule, so startup reconciliation must match).
            var authentikConfig = await db.AuthentikConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Id == 1, cancellationToken);
            if (authentikConfig != null && !string.IsNullOrWhiteSpace(authentikConfig.ReadTokenEncrypted))
            {
                await _scheduleService.EnsureIntervalScheduleAsync(
                    TemporalScheduleIds.AuthentikSync,
                    nameof(AuthentikSyncWorkflow),
                    [],
                    TimeSpan.FromMinutes(Math.Clamp(authentikConfig.SyncIntervalMinutes, 15, 1440)),
                    paused: false,
                    cancellationToken);
            }
            else
            {
                await _scheduleService.DeleteScheduleAsync(TemporalScheduleIds.AuthentikSync, cancellationToken);
            }

            _logger.LogInformation("Temporal schedule reconciliation completed.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Ignore shutdown cancellation
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Temporal schedule reconciliation encountered an error during startup.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
