using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;

namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// One-shot startup reaper that marks orphaned "Running" security scans as failed
/// when the API restarts and sweeps stale ad-hoc SBOM command jobs / stuck
/// 'Collecting' host statuses. The recurring scan trigger is owned by the Temporal
/// schedule <c>security-audit-schedule</c> (or <c>TemporalFallbackWorker</c> when
/// Temporal is disabled).
/// </summary>
public class SecurityAuditStartupReaper : IHostedService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SecurityAuditStartupReaper> _logger;

    public SecurityAuditStartupReaper(
        IServiceScopeFactory scopeFactory,
        ILogger<SecurityAuditStartupReaper> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var auditService = scope.ServiceProvider.GetRequiredService<ISecurityAuditService>();

            if (auditService is SecurityAuditService concrete)
            {
                await concrete.ReapStaleRunningScansAsync(db, DateTimeOffset.UtcNow, recoverOrphanedOnStartup: true, cancellationToken);

                // Age-based sweep (never a blind startup wipe): converges orphaned
                // ad-hoc SBOM command jobs and stuck 'Collecting' host statuses left
                // behind by a previous pod eviction/crash on THIS or any replica.
                await concrete.ReapStaleAdhocJobsAndSbomStatusesAsync(db, DateTimeOffset.UtcNow, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Ignore shutdown cancellation
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error recovering orphaned security scan runs on startup");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Executes scheduled security audit scans. Invoked by the Temporal schedule
/// <c>security-audit-schedule</c>; retains the <c>SECURITY_AUDIT_SCAN_LOCK</c> cluster
/// lease as a duplicate-run guard across concurrent replicas.
/// </summary>
public class SecurityAuditWorker
{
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

    public async Task TryRunScheduledScanAsync(CancellationToken ct)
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

        var running = await db.SecurityScanRuns.AnyAsync(r => r.Status == "Running", ct);
        if (running)
        {
            _logger.LogDebug("Security scan already running; skipping scheduled tick.");
            return;
        }

        var lastRun = await db.SecurityScanRuns
            .AsNoTracking()
            .OrderByDescending(r => r.StartedAt)
            .FirstOrDefaultAsync(ct);
        if (lastRun is not null &&
            lastRun.StartedAt.AddHours(Math.Max(1, settings.IntervalHours)) > now)
        {
            return;
        }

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
