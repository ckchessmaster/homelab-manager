using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;

namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// Periodically triggers scheduled security audit scans. Coordinates across API replicas
/// using the 'SECURITY_AUDIT_SCAN_LOCK' cluster lease and skips when a scan is already
/// running or the configured interval has not elapsed.
/// </summary>
public class SecurityAuditWorker : BackgroundService
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMinutes(15);
    private static readonly string HolderIdentifier =
        $"{Environment.MachineName}:{Environment.ProcessId}";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SecurityAuditWorker> _logger;

    public SecurityAuditWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<SecurityAuditWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Security audit background worker started (tick: {Tick}m, lease holder: {Holder}).",
            TickInterval.TotalMinutes, HolderIdentifier);

        try
        {
            await RecoverOrphanedRunsOnStartupAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error recovering orphaned security scan runs on startup");
        }

        using var timer = new PeriodicTimer(TickInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TryRunScheduledScanAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error in scheduled security audit tick");
            }

            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _logger.LogInformation("Security audit background worker stopped.");
    }

    internal async Task RecoverOrphanedRunsOnStartupAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var auditService = scope.ServiceProvider.GetRequiredService<ISecurityAuditService>();

        if (auditService is SecurityAuditService concrete)
        {
            await concrete.ReapStaleRunningScansAsync(db, DateTimeOffset.UtcNow, recoverOrphanedOnStartup: true, ct);

            // Age-based sweep (never a blind startup wipe): converges orphaned
            // ad-hoc SBOM command jobs and stuck 'Collecting' host statuses left
            // behind by a previous pod eviction/crash on THIS or any replica.
            await concrete.ReapStaleAdhocJobsAndSbomStatusesAsync(db, DateTimeOffset.UtcNow, ct);
        }
    }

    internal async Task TryRunScheduledScanAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var auditService = scope.ServiceProvider.GetRequiredService<ISecurityAuditService>();

        var settings = await SecurityAuditService.LoadSettingsAsync(db, ct);

        // Age-based reaping of orphaned ad-hoc SBOM command jobs and stuck
        // 'Collecting' host statuses runs EVERY tick, BEFORE the Enabled check:
        // these rows suppress HostOffline push alerts and pin hosts to 'Collecting'
        // forever when an API pod is evicted mid-collection, and must converge even
        // when scheduled security scans are disabled. Strictly age-based, so it is
        // safe across concurrent replicas (a fresh pod never kills a sibling's
        // active work).
        if (auditService is SecurityAuditService reaper)
        {
            await reaper.ReapStaleAdhocJobsAndSbomStatusesAsync(db, DateTimeOffset.UtcNow, ct);
        }

        if (!settings.Enabled)
        {
            _logger.LogDebug("Scheduled security audit is disabled via settings.");
            return;
        }

        var now = DateTimeOffset.UtcNow;

        if (auditService is SecurityAuditService concrete)
        {
            await concrete.ReapStaleRunningScansAsync(db, now, recoverOrphanedOnStartup: false, ct);
        }

        // Skip if another replica (or this one) already has a scan running.
        var running = await db.SecurityScanRuns.AnyAsync(r => r.Status == "Running", ct);
        if (running)
        {
            _logger.LogDebug("Security scan already running; skipping scheduled tick.");
            return;
        }

        // Skip if the last completed/failed run is newer than the configured interval.
        var lastRun = await db.SecurityScanRuns
            .AsNoTracking()
            .OrderByDescending(r => r.StartedAt)
            .FirstOrDefaultAsync(ct);
        if (lastRun is not null &&
            lastRun.StartedAt.AddHours(Math.Max(1, settings.IntervalHours)) > now)
        {
            return;
        }

        // Multi-replica coordination via cluster lease.
        if (!await TryAcquireLeaseAsync(db, now, ct))
        {
            _logger.LogDebug("Security audit lease held by another replica; skipping tick.");
            return;
        }

        _logger.LogInformation("Scheduled security audit triggered (interval: {Interval}h).", settings.IntervalHours);
        await auditService.StartScanAsync(scope: "all", triggeredBy: "Scheduled", ct: ct);
    }

    private static async Task<bool> TryAcquireLeaseAsync(ControlPlaneDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var lease = await db.ClusterLeases
            .FirstOrDefaultAsync(l => l.LeaseKey == SecurityAuditService.ScanLockLeaseKey, ct);

        if (lease is not null && lease.ExpiresAt > now &&
            !string.Equals(lease.HolderIdentifier, HolderIdentifier, StringComparison.Ordinal))
        {
            return false;
        }

        if (lease is null)
        {
            lease = new ClusterLease { LeaseKey = SecurityAuditService.ScanLockLeaseKey };
            db.ClusterLeases.Add(lease);
        }

        lease.HolderIdentifier = HolderIdentifier;
        lease.AcquiredAt = now;
        lease.ExpiresAt = now.Add(TimeSpan.FromMinutes(30));

        await db.SaveChangesAsync(ct);
        return true;
    }
}