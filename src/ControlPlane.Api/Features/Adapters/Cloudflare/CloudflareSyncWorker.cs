using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ControlPlane.Api.Features.Adapters.Cloudflare;

/// <summary>
/// Executes scheduled Cloudflare zone syncs. The periodic trigger is owned by the
/// Temporal schedule <c>cloudflare-sync-schedule</c> (see
/// <see cref="Orchestration.Temporal.Scheduling.TemporalScheduleReconciler"/>); this
/// class no longer runs its own <c>BackgroundService</c> polling loop. The
/// <c>CLOUDFLARE_SYNC_LOCK</c> cluster lease is retained as a lightweight duplicate-run
/// guard for concurrent replicas.
/// </summary>
public class CloudflareSyncWorker
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(10);
    private static readonly string HolderIdentifier = $"{Environment.MachineName}:{Environment.ProcessId}";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<CloudflareSyncWorker> _logger;

    public CloudflareSyncWorker(IServiceScopeFactory scopeFactory, ILogger<CloudflareSyncWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task TryRunScheduledSyncAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var cfService = scope.ServiceProvider.GetRequiredService<ICloudflareService>();

        var config = await db.CloudflareConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Id == 1, ct);
        if (config == null || string.IsNullOrWhiteSpace(config.EncryptedApiToken))
        {
            return;
        }

        var intervalMinutes = Math.Clamp(config.SyncIntervalMinutes, 15, 1440);
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddMinutes(-intervalMinutes);

        var dueZones = await db.CloudflareZones
            .AsNoTracking()
            .Where(z => z.Enabled && (z.LastSyncedAt == null || z.LastSyncedAt <= cutoff))
            .Select(z => z.ZoneId)
            .ToListAsync(ct);

        if (dueZones.Count == 0)
        {
            return;
        }

        if (!await TryAcquireLeaseAsync(db, HolderIdentifier, now, ct))
        {
            _logger.LogDebug("Cloudflare sync lease held by another replica; skipping scheduled sync.");
            return;
        }

        foreach (var zoneId in dueZones)
        {
            if (ct.IsCancellationRequested) break;
            await cfService.SyncZoneAsync(zoneId, trigger: "scheduled", initiatedBy: "Scheduled", ct: ct);
        }
    }

    public static async Task<bool> TryAcquireLeaseAsync(
        ControlPlaneDbContext db,
        string holderIdentifier,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var expiresAt = now.Add(LeaseDuration);

        // Atomically claim an expired lease or renew our own lease via a single conditional UPDATE
        // so concurrent replicas cannot both observe an expired row and acquire simultaneously.
        var updated = await db.ClusterLeases
            .Where(l => l.LeaseKey == CloudflareConstants.SyncLockLeaseKey &&
                        (l.ExpiresAt <= now || l.HolderIdentifier == holderIdentifier))
            .ExecuteUpdateAsync(s => s
                .SetProperty(l => l.HolderIdentifier, holderIdentifier)
                .SetProperty(l => l.AcquiredAt, now)
                .SetProperty(l => l.ExpiresAt, expiresAt), ct);

        if (updated > 0)
        {
            return true;
        }

        var exists = await db.ClusterLeases
            .AsNoTracking()
            .AnyAsync(l => l.LeaseKey == CloudflareConstants.SyncLockLeaseKey, ct);
        if (exists)
        {
            return false;
        }

        db.ClusterLeases.Add(new ClusterLease
        {
            LeaseKey = CloudflareConstants.SyncLockLeaseKey,
            HolderIdentifier = holderIdentifier,
            AcquiredAt = now,
            ExpiresAt = expiresAt
        });

        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }
}