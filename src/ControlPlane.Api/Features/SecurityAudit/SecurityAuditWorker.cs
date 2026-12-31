using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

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
        // Sweep scratch directories left behind by a previous pod (crash/eviction,
        // where no `finally` block ran). Best effort and never blocks startup.
        try
        {
            TrivyProcessHelper.SweepStaleWorkDirs(_logger);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Best-effort trivy scratch startup sweep failed.");
        }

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
        var now = DateTimeOffset.UtcNow;

        // Age-based reaping of orphaned ad-hoc SBOM command jobs and stuck
        // 'Collecting' host statuses runs EVERY tick, BEFORE the Enabled check:
        // these rows suppress HostOffline push alerts and pin hosts to 'Collecting'
        // forever when an API pod is evicted mid-collection, and must converge even
        // when scheduled security scans are disabled. Strictly age-based, so it is
        // safe across concurrent replicas (a fresh pod never kills a sibling's
        // active work).
        if (auditService is SecurityAuditService reaper)
        {
            await reaper.ReapStaleAdhocJobsAndSbomStatusesAsync(db, now, ct);

            // Stalled-scan recovery also runs BEFORE the Enabled check: a pod evicted
            // mid-scan leaves a 'Running' SecurityScanRun whose heartbeat stopped, so
            // its SECURITY_AUDIT_SCAN_LOCK lease expires within ScanLeaseTtlMinutes.
            // Reaping here converges that orphan even when scheduled scanning is off,
            // and must happen before the lease check below so this tick can claim it.
            await reaper.ReapStaleRunningScansAsync(db, now, recoverOrphanedOnStartup: false, ct);
        }

        if (!settings.Enabled)
        {
            _logger.LogDebug("Scheduled security audit is disabled via settings.");
            return;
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

        // Same holder identifier, TTL, and dual-provider-safe acquisition path as
        // SecurityAuditService, so a scheduled tick and a manual start on different
        // replicas can never both win the lock.
        // SecurityAuditOptions is not explicitly Configure<>d anywhere (the service
        // takes it as an optional dependency), so fall back to the defaults rather
        // than making the scheduled tick fail on options resolution.
        var options = scope.ServiceProvider.GetService<IOptions<SecurityAuditOptions>>()?.Value
                      ?? new SecurityAuditOptions();
        var leaseTtl = SecurityAuditService.GetScanLeaseTtl(options);

        if (!await SecurityAuditService.TryAcquireOrRenewScanLeaseAsync(
                db, SecurityAuditService.HolderIdentifier, now, leaseTtl, ct))
        {
            _logger.LogDebug("Security audit lease held by another replica; skipping tick.");
            return;
        }

        var started = await auditService.StartScanAsync(scope: "all", triggeredBy: "Scheduled", ct: ct);
        if (started is null)
        {
            // Another replica won the race between our lease claim and StartScanAsync's
            // alreadyRunning check. Hand the lease straight back: a short-TTL lock we
            // never renew would lapse over the OTHER replica's healthy in-flight scan,
            // whose heartbeat cannot renew a lease held by a different holder — and the
            // every-tick reaper would then mark that scan Failed as 'Scan lease expired'.
            await SecurityAuditService.ReleaseScanLeaseAsync(
                db, SecurityAuditService.HolderIdentifier, ct, _logger);
            _logger.LogDebug("Scheduled security audit skipped: a scan is already running.");
            return;
        }

        _logger.LogInformation("Scheduled security audit triggered (interval: {Interval}h).", settings.IntervalHours);
    }
}
