using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ControlPlane.Api.Features.Notifications;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ControlPlane.Api.Features.SecurityAudit;

public interface ISecurityAuditService
{
    Task<SecuritySummaryDto> GetSummaryAsync(CancellationToken ct = default);
    Task<PagedSecurityFindingsDto> QueryFindingsAsync(
        string? assetType = null,
        string? severity = null,
        string? status = null,
        string? search = null,
        bool? fixAvailable = null,
        int page = 1,
        int pageSize = 50,
        CancellationToken ct = default);
    Task<List<SecurityAssetSummaryDto>> GetAssetSummariesAsync(string? assetType = null, CancellationToken ct = default);
    Task<List<SecurityScanRunDto>> GetRecentScansAsync(int take = 10, CancellationToken ct = default);
    Task<StartSecurityScanResponse?> StartScanAsync(string? scope = null, string triggeredBy = "Manual", CancellationToken ct = default);
    Task<SecurityFindingDto?> UpdateFindingStatusAsync(Guid id, string status, CancellationToken ct = default);
    Task<SecurityAuditSettingsDto> GetSettingsAsync(CancellationToken ct = default);
    Task<SecurityAuditSettingsDto> UpdateSettingsAsync(UpdateSecurityAuditSettingsRequest request, CancellationToken ct = default);
    Task<SecurityScanRunDto?> GetRunAsync(Guid id, CancellationToken ct = default);
}

/// <summary>
/// Orchestrates security audit scans across hosts, Kubernetes workloads, and appliances;
/// persists unified findings with fingerprint-based lifecycle tracking; alerts on newly
/// detected Critical/High vulnerabilities via Web Push; and serves query APIs for the UI/MCP.
/// </summary>
public class SecurityAuditService : ISecurityAuditService
{
    internal const string ScanLockLeaseKey = "SECURITY_AUDIT_SCAN_LOCK";
    internal static readonly string HolderIdentifier = $"{Environment.MachineName}:{Environment.ProcessId}";

    private static readonly JsonSerializerOptions SettingsJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SecurityAuditOptions _options;
    private readonly ILogger<SecurityAuditService> _logger;

    public SecurityAuditService(
        IServiceScopeFactory scopeFactory,
        ILogger<SecurityAuditService> logger,
        IOptions<SecurityAuditOptions>? options = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _options = options?.Value ?? new SecurityAuditOptions();
    }

    // ---------------------------------------------------------------------
    // Query APIs
    // ---------------------------------------------------------------------

    public async Task<SecuritySummaryDto> GetSummaryAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var open = await db.SecurityFindings
            .AsNoTracking()
            .Where(f => f.Status == SecurityFindingStatuses.Open)
            .Select(f => new { f.Severity, f.IsNew, f.FixAvailable, f.AssetType, f.AssetId })
            .ToListAsync(ct);

        var lastScan = db.Database.IsSqlite()
            ? (await db.SecurityScanRuns.AsNoTracking().ToListAsync(ct))
                .OrderByDescending(r => r.StartedAt)
                .FirstOrDefault()
            : await db.SecurityScanRuns
                .AsNoTracking()
                .OrderByDescending(r => r.StartedAt)
                .FirstOrDefaultAsync(ct);

        return new SecuritySummaryDto(
            CriticalCount: open.Count(f => f.Severity == SecuritySeverity.Critical),
            HighCount: open.Count(f => f.Severity == SecuritySeverity.High),
            MediumCount: open.Count(f => f.Severity == SecuritySeverity.Medium),
            LowCount: open.Count(f => f.Severity == SecuritySeverity.Low),
            UnknownCount: open.Count(f => f.Severity == SecuritySeverity.Unknown),
            TotalOpen: open.Count,
            NewSinceLastScan: open.Count(f => f.IsNew),
            AffectedAssets: open.Select(f => (f.AssetType, f.AssetId)).Distinct().Count(),
            FixAvailableCount: open.Count(f => f.FixAvailable),
            LastScan: lastScan is null ? null : ToDto(lastScan));
    }

    public async Task<PagedSecurityFindingsDto> QueryFindingsAsync(
        string? assetType = null,
        string? severity = null,
        string? status = null,
        string? search = null,
        bool? fixAvailable = null,
        int page = 1,
        int pageSize = 50,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var query = db.SecurityFindings.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(assetType))
        {
            query = query.Where(f => f.AssetType == assetType);
        }

        if (!string.IsNullOrWhiteSpace(severity))
        {
            var severities = severity.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(SecuritySeverity.Normalize)
                .ToList();
            if (severities.Count > 0)
            {
                query = query.Where(f => severities.Contains(f.Severity));
            }
        }

        // Default to open findings unless an explicit status filter is supplied.
        query = query.Where(f => f.Status == (string.IsNullOrWhiteSpace(status)
            ? SecurityFindingStatuses.Open
            : status));

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(f =>
                f.Title.Contains(term) ||
                f.PackageName.Contains(term) ||
                f.AssetName.Contains(term) ||
                (f.CveId != null && f.CveId.Contains(term)) ||
                (f.AdvisoryId != null && f.AdvisoryId.Contains(term)));
        }

        if (fixAvailable.HasValue)
        {
            query = query.Where(f => f.FixAvailable == fixAvailable.Value);
        }

        var totalCount = await query.CountAsync(ct);

        List<SecurityFinding> items;
        if (db.Database.IsSqlite())
        {
            var allMatched = await query.ToListAsync(ct);
            items = allMatched
                .OrderByDescending(f => SecuritySeverity.Rank(f.Severity))
                .ThenByDescending(f => f.LastSeenAt)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();
        }
        else
        {
            // Portable severity ranking (translates to CASE WHEN on PostgreSQL).
            query = query
                .OrderByDescending(f => f.Severity == SecuritySeverity.Critical ? 4
                    : f.Severity == SecuritySeverity.High ? 3
                    : f.Severity == SecuritySeverity.Medium ? 2
                    : f.Severity == SecuritySeverity.Low ? 1
                    : 0)
                .ThenByDescending(f => f.LastSeenAt);

            items = await query
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(ct);
        }

        return new PagedSecurityFindingsDto(
            Items: items.Select(ToDto).ToList(),
            TotalCount: totalCount,
            Page: page,
            PageSize: pageSize);
    }

    public async Task<List<SecurityAssetSummaryDto>> GetAssetSummariesAsync(string? assetType = null, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var query = db.SecurityFindings
            .AsNoTracking()
            .Where(f => f.Status == SecurityFindingStatuses.Open);

        if (!string.IsNullOrWhiteSpace(assetType))
        {
            query = query.Where(f => f.AssetType == assetType);
        }

        var rows = await query
            .Select(f => new
            {
                f.AssetType,
                f.AssetId,
                f.AssetName,
                f.Severity,
                f.FixAvailable,
                f.LastSeenAt
            })
            .ToListAsync(ct);

        return rows
            .GroupBy(r => (r.AssetType, r.AssetId))
            .Select(g =>
            {
                var first = g.First();
                return new SecurityAssetSummaryDto(
                    AssetType: g.Key.AssetType,
                    AssetId: g.Key.AssetId,
                    AssetName: first.AssetName,
                    CriticalCount: g.Count(r => r.Severity == SecuritySeverity.Critical),
                    HighCount: g.Count(r => r.Severity == SecuritySeverity.High),
                    MediumCount: g.Count(r => r.Severity == SecuritySeverity.Medium),
                    LowCount: g.Count(r => r.Severity == SecuritySeverity.Low),
                    TotalOpen: g.Count(),
                    FixAvailableCount: g.Count(r => r.FixAvailable),
                    LastScanAt: g.Max(r => r.LastSeenAt));
            })
            .OrderByDescending(a => a.CriticalCount)
            .ThenByDescending(a => a.HighCount)
            .ToList();
    }

    public async Task<List<SecurityScanRunDto>> GetRecentScansAsync(int take = 10, CancellationToken ct = default)
    {
        take = Math.Clamp(take, 1, 100);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var runs = db.Database.IsSqlite()
            ? (await db.SecurityScanRuns.AsNoTracking().ToListAsync(ct))
                .OrderByDescending(r => r.StartedAt)
                .Take(take)
                .ToList()
            : await db.SecurityScanRuns
                .AsNoTracking()
                .OrderByDescending(r => r.StartedAt)
                .Take(take)
                .ToListAsync(ct);

        return runs.Select(ToDto).ToList();
    }

    public async Task<SecurityScanRunDto?> GetRunAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var run = await db.SecurityScanRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
        return run is null ? null : ToDto(run);
    }

    public async Task<SecurityFindingDto?> UpdateFindingStatusAsync(Guid id, string status, CancellationToken ct = default)
    {
        var normalized = status?.Trim();
        if (normalized is not (SecurityFindingStatuses.Open or SecurityFindingStatuses.Resolved or SecurityFindingStatuses.Ignored))
        {
            throw new ArgumentException($"Invalid finding status '{status}'. Expected Open, Resolved, or Ignored.", nameof(status));
        }

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var finding = await db.SecurityFindings.FirstOrDefaultAsync(f => f.Id == id, ct);
        if (finding is null) return null;

        finding.Status = normalized;
        finding.ResolvedAt = normalized == SecurityFindingStatuses.Open ? null : DateTimeOffset.UtcNow;
        if (normalized != SecurityFindingStatuses.Open)
        {
            finding.IsNew = false;
        }

        await db.SaveChangesAsync(ct);

        _logger.LogInformation("Security finding {FindingId} ({Cve}) status changed to {Status}.",
            finding.Id, finding.CveId ?? finding.AdvisoryId ?? finding.Title, normalized);

        return ToDto(finding);
    }

    // ---------------------------------------------------------------------
    // Settings
    // ---------------------------------------------------------------------

    public async Task<SecurityAuditSettingsDto> GetSettingsAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        return ToDto(await LoadSettingsAsync(db, ct));
    }

    public async Task<SecurityAuditSettingsDto> UpdateSettingsAsync(UpdateSecurityAuditSettingsRequest request, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var settings = await LoadSettingsAsync(db, ct);

        if (request.Enabled.HasValue) settings.Enabled = request.Enabled.Value;
        if (request.IntervalHours.HasValue) settings.IntervalHours = Math.Clamp(request.IntervalHours.Value, 1, 720);
        if (request.NotifyCriticalHigh.HasValue) settings.NotifyCriticalHigh = request.NotifyCriticalHigh.Value;
        if (!string.IsNullOrWhiteSpace(request.MinSeverityToReport))
        {
            var normalizedSeverity = SecuritySeverity.Normalize(request.MinSeverityToReport);
            settings.MinSeverityToReport = normalizedSeverity == SecuritySeverity.Unknown
                ? SecuritySeverity.Low
                : normalizedSeverity;
        }

        var entity = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == SecurityAuditSettings.SettingKey, ct);
        if (entity is null)
        {
            entity = new SystemSetting { Key = SecurityAuditSettings.SettingKey };
            db.SystemSettings.Add(entity);
        }

        entity.ValueJson = JsonSerializer.Serialize(settings, SettingsJsonOptions);
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        _logger.LogInformation("Security audit settings updated: Enabled={Enabled}, IntervalHours={Interval}, Notify={Notify}, MinSeverity={Min}",
            settings.Enabled, settings.IntervalHours, settings.NotifyCriticalHigh, settings.MinSeverityToReport);

        return ToDto(settings);
    }

    internal static SecurityAuditSettingsDto ToDto(SecurityAuditSettings settings) => new(
        Enabled: settings.Enabled,
        IntervalHours: settings.IntervalHours,
        NotifyCriticalHigh: settings.NotifyCriticalHigh,
        MinSeverityToReport: settings.MinSeverityToReport);

    internal static async Task<SecurityAuditSettings> LoadSettingsAsync(ControlPlaneDbContext db, CancellationToken ct)
    {
        var entity = await db.SystemSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == SecurityAuditSettings.SettingKey, ct);

        if (entity is null || string.IsNullOrWhiteSpace(entity.ValueJson))
        {
            return new SecurityAuditSettings();
        }

        try
        {
            return JsonSerializer.Deserialize<SecurityAuditSettings>(entity.ValueJson, SettingsJsonOptions)
                   ?? new SecurityAuditSettings();
        }
        catch
        {
            return new SecurityAuditSettings();
        }
    }

    // ---------------------------------------------------------------------
    // Scan orchestration
    // ---------------------------------------------------------------------

    public async Task<StartSecurityScanResponse?> StartScanAsync(string? scope = null, string triggeredBy = "Manual", CancellationToken ct = default)
    {
        var normalizedScope = NormalizeScope(scope);

        using var checkScope = _scopeFactory.CreateScope();
        var db = checkScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var now = DateTimeOffset.UtcNow;
        await ReapStaleRunningScansAsync(db, now, recoverOrphanedOnStartup: false, ct);

        var alreadyRunning = await db.SecurityScanRuns.AnyAsync(r => r.Status == "Running", ct);
        if (alreadyRunning)
        {
            return null;
        }

        var run = new SecurityScanRun
        {
            StartedAt = now,
            Status = "Running",
            TriggeredBy = triggeredBy,
            Scope = normalizedScope
        };

        db.SecurityScanRuns.Add(run);
        await UpsertScanLeaseAsync(db, now, ct);
        await db.SaveChangesAsync(ct);

        _logger.LogInformation("Security audit scan {RunId} started (scope={Scope}, trigger={Trigger}).",
            run.Id, normalizedScope, triggeredBy);

        // Execute outside the caller's DI scope so request/worker lifetime never cancels the scan.
        var runId = run.Id;
        _ = Task.Run(async () =>
        {
            try
            {
                await RunScanCoreAsync(runId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error executing security scan {RunId}", runId);
            }
        });

        return new StartSecurityScanResponse(ToDto(run), $"Security scan started (scope: {normalizedScope}).");
    }

    /// <summary>
    /// Transitions any stale or orphaned 'Running' SecurityScanRuns to 'Failed' so an
    /// unexpected process restart or hang never deadlocks future scans.
    /// </summary>
    internal async Task<int> ReapStaleRunningScansAsync(
        ControlPlaneDbContext db,
        DateTimeOffset now,
        bool recoverOrphanedOnStartup = false,
        CancellationToken ct = default)
    {
        var runningRuns = await db.SecurityScanRuns
            .Where(r => r.Status == "Running")
            .ToListAsync(ct);

        if (runningRuns.Count == 0)
        {
            return 0;
        }

        var staleTimeout = TimeSpan.FromMinutes(Math.Max(1, _options.StaleRunTimeoutMinutes));
        var staleCutoff = now - staleTimeout;

        var lease = await db.ClusterLeases
            .FirstOrDefaultAsync(l => l.LeaseKey == ScanLockLeaseKey, ct);

        // On startup, treat leftover 'Running' runs as orphaned if we are in single-process
        // SQLite standby mode, if no valid lease exists, or if the lease belonged to a prior
        // process on this same host (avoiding killing an active scan on another K8s replica).
        var canRecoverOrphans = recoverOrphanedOnStartup && (
            db.Database.IsSqlite()
            || lease is null
            || lease.ExpiresAt <= now
            || (lease.HolderIdentifier.StartsWith($"{Environment.MachineName}:", StringComparison.Ordinal)
                && !string.Equals(lease.HolderIdentifier, HolderIdentifier, StringComparison.Ordinal)));

        var reaped = 0;
        foreach (var run in runningRuns)
        {
            var isStale = run.StartedAt <= staleCutoff;
            if (!isStale && !canRecoverOrphans)
            {
                continue;
            }

            run.Status = "Failed";
            run.CompletedAt = now;
            run.DurationSeconds = Math.Max(0, (now - run.StartedAt).TotalSeconds);
            run.Error = isStale
                ? $"Scan timed out after {_options.StaleRunTimeoutMinutes} minutes without completing."
                : "Scan interrupted by process restart.";
            reaped++;
        }

        if (reaped > 0)
        {
            if (lease is not null && (lease.ExpiresAt <= now || canRecoverOrphans))
            {
                db.ClusterLeases.Remove(lease);
            }

            await db.SaveChangesAsync(ct);
            _logger.LogWarning("Reaped {Count} stale/orphaned 'Running' security scan run(s).", reaped);
        }

        return reaped;
    }

    private async Task UpsertScanLeaseAsync(ControlPlaneDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var lease = await db.ClusterLeases
            .FirstOrDefaultAsync(l => l.LeaseKey == ScanLockLeaseKey, ct);

        if (lease is null)
        {
            lease = new ClusterLease { LeaseKey = ScanLockLeaseKey };
            db.ClusterLeases.Add(lease);
        }

        lease.HolderIdentifier = HolderIdentifier;
        lease.AcquiredAt = now;
        lease.ExpiresAt = now.AddMinutes(Math.Max(1, _options.StaleRunTimeoutMinutes));
    }

    private async Task ReleaseScanLeaseAsync(ControlPlaneDbContext db)
    {
        try
        {
            var lease = await db.ClusterLeases
                .FirstOrDefaultAsync(l => l.LeaseKey == ScanLockLeaseKey, CancellationToken.None);

            if (lease is not null && string.Equals(lease.HolderIdentifier, HolderIdentifier, StringComparison.Ordinal))
            {
                db.ClusterLeases.Remove(lease);
                await db.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Best-effort release of security scan lease failed.");
        }
    }

    /// <summary>
    /// Executes a previously created scan run: invokes the requested scanners, merges findings
    /// by fingerprint, auto-resolves stale findings, updates run statistics, and raises push
    /// alerts for newly detected Critical/High vulnerabilities.
    /// </summary>
    internal async Task RunScanCoreAsync(Guid runId, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var run = await db.SecurityScanRuns.FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null)
        {
            _logger.LogWarning("Security scan run {RunId} not found; aborting.", runId);
            return;
        }

        var settings = await LoadSettingsAsync(db, ct);
        var started = DateTime.UtcNow;
        var diagnostics = new List<string>();

        var rawFindings = new List<RawSecurityFinding>();
        var scannedByType = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        void Merge(ScannerOutput output, string defaultAssetType, ref int scannedCount)
        {
            rawFindings.AddRange(output.Findings);
            diagnostics.AddRange(output.Diagnostics);

            if (output.ScannedAssetsByType is { Count: > 0 })
            {
                var uniqueCount = 0;
                foreach (var (assetType, ids) in output.ScannedAssetsByType)
                {
                    if (!scannedByType.TryGetValue(assetType, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        scannedByType[assetType] = set;
                    }

                    foreach (var assetId in ids)
                    {
                        set.Add(assetId);
                    }

                    uniqueCount += ids.Count;
                }

                scannedCount += uniqueCount;
                return;
            }

            if (!scannedByType.TryGetValue(defaultAssetType, out var defaultSet))
            {
                defaultSet = new HashSet<string>(StringComparer.Ordinal);
                scannedByType[defaultAssetType] = defaultSet;
            }

            foreach (var assetId in output.ScannedAssetIds)
            {
                defaultSet.Add(assetId);
            }

            scannedCount += output.ScannedAssetIds.Count;
        }

        try
        {
            try
            {
                var includeHosts = run.Scope is "all" or "hosts";
                var includeK8s = run.Scope is "all" or "kubernetes";
                var includeAppliances = run.Scope is "all" or "appliances";

                if (includeHosts)
                {
                    var scanner = scope.ServiceProvider.GetRequiredService<IHostVulnerabilityScanner>();
                    var hostsScanned = 0;
                    Merge(await scanner.ScanAsync(run, settings, ct), SecurityAssetTypes.Host, ref hostsScanned);
                    run.HostsScanned = hostsScanned;
                }

                if (includeK8s)
                {
                    var scanner = scope.ServiceProvider.GetRequiredService<IKubernetesVulnerabilityScanner>();
                    var workloadsScanned = 0;
                    Merge(await scanner.ScanAsync(run, settings, ct), SecurityAssetTypes.Workload, ref workloadsScanned);
                    run.WorkloadsScanned = workloadsScanned;
                }

                if (includeAppliances)
                {
                    var scanner = scope.ServiceProvider.GetRequiredService<IOpnsenseVulnerabilityScanner>();
                    var appliancesScanned = 0;
                    Merge(await scanner.ScanAsync(run, settings, ct), SecurityAssetTypes.Appliance, ref appliancesScanned);
                    run.AppliancesScanned = appliancesScanned;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                run.Status = "Failed";
                run.Error = "Scan cancelled.";
                run.CompletedAt = DateTimeOffset.UtcNow;
                run.DurationSeconds = (DateTime.UtcNow - started).TotalSeconds;
                await db.SaveChangesAsync(CancellationToken.None);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Security scan {RunId} failed during scanner execution.", runId);
                run.Status = "Failed";
                run.Error = Truncate(ex.Message, 2000);
                run.CompletedAt = DateTimeOffset.UtcNow;
                run.DurationSeconds = (DateTime.UtcNow - started).TotalSeconds;
                await db.SaveChangesAsync(CancellationToken.None);
                return;
            }

            if (diagnostics.Count > 0)
            {
                _logger.LogInformation("Security scan {RunId} diagnostics: {Diagnostics}", runId, string.Join(" | ", diagnostics.Take(10)));
            }

            var (newFindings, upserted, autoResolved) = await PersistFindingsAsync(db, run, rawFindings, scannedByType, settings, ct);

            // Stamp hosts that were actively scanned this run.
            if (scannedByType.TryGetValue(SecurityAssetTypes.Host, out var scannedHostIds) && scannedHostIds.Count > 0)
            {
                var hostGuids = scannedHostIds
                    .Select(id => Guid.TryParse(id, out var g) ? g : (Guid?)null)
                    .Where(g => g.HasValue)
                    .Select(g => g!.Value)
                    .ToList();

                if (hostGuids.Count > 0)
                {
                    var hosts = await db.Hosts.Where(h => hostGuids.Contains(h.Id)).ToListAsync(ct);
                    foreach (var host in hosts)
                    {
                        host.Agent.LastSecurityScanAt = DateTimeOffset.UtcNow;
                    }
                }
            }

            run.Status = "Completed";
            run.CompletedAt = DateTimeOffset.UtcNow;
            run.DurationSeconds = (DateTime.UtcNow - started).TotalSeconds;
            run.FindingsNew = newFindings;
            run.FindingsTotal = upserted;

            await db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "Security scan {RunId} completed in {Duration:F1}s: {Total} findings upserted, {New} new, {Resolved} auto-resolved.",
                runId, run.DurationSeconds ?? 0, upserted, newFindings, autoResolved);

            await NotifyNewCriticalFindingsAsync(db, run, settings, ct);
        }
        finally
        {
            await ReleaseScanLeaseAsync(db);
        }
    }

    private async Task<(int NewFindings, int Upserted, int AutoResolved)> PersistFindingsAsync(
        ControlPlaneDbContext db,
        SecurityScanRun run,
        IReadOnlyList<RawSecurityFinding> rawFindings,
        IReadOnlyDictionary<string, HashSet<string>> scannedByType,
        SecurityAuditSettings settings,
        CancellationToken ct)
    {
        var minRank = SeverityRank(settings.MinSeverityToReport);
        var now = DateTimeOffset.UtcNow;

        // Filter by configured minimum severity (Unknown findings pass only at the default 'Low' floor).
        var filtered = rawFindings
            .Where(f => f.Severity == SecuritySeverity.Unknown
                ? string.Equals(settings.MinSeverityToReport, SecuritySeverity.Low, StringComparison.OrdinalIgnoreCase)
                : SecuritySeverity.Rank(f.Severity) >= minRank)
            .ToList();

        // Deduplicate by fingerprint, keeping the most severe observation.
        var deduped = new Dictionary<string, RawSecurityFinding>(StringComparer.Ordinal);
        foreach (var finding in filtered)
        {
            var fingerprint = ComputeFingerprint(finding);
            if (!deduped.TryGetValue(fingerprint, out var existing) ||
                SecuritySeverity.Rank(finding.Severity) > SecuritySeverity.Rank(existing.Severity))
            {
                deduped[fingerprint] = finding;
            }
        }

        var fingerprints = deduped.Keys.ToList();
        var existingFindings = await db.SecurityFindings
            .Where(f => fingerprints.Contains(f.Fingerprint))
            .ToListAsync(ct);

        var existingByFingerprint = existingFindings.ToDictionary(f => f.Fingerprint, StringComparer.Ordinal);
        var newFindings = 0;

        foreach (var (fingerprint, raw) in deduped)
        {
            if (existingByFingerprint.TryGetValue(fingerprint, out var existing))
            {
                existing.ScanRunId = run.Id;
                existing.LastSeenAt = now;
                existing.AssetName = raw.AssetName;
                existing.Title = Truncate(raw.Title, 512);
                existing.IsNew = false;

                // Refresh mutable detection data (severity can rise as sources refine it).
                if (SecuritySeverity.Rank(raw.Severity) >= SecuritySeverity.Rank(existing.Severity))
                {
                    existing.Severity = raw.Severity;
                    existing.CvssScore = raw.CvssScore ?? existing.CvssScore;
                }

                existing.FixedVersion = raw.FixedVersion ?? existing.FixedVersion;
                existing.FixAvailable = existing.FixAvailable || raw.FixAvailable;
                existing.InstalledVersion = raw.InstalledVersion ?? existing.InstalledVersion;

                // Re-open resolved findings that reappear; Ignored findings keep their status.
                if (existing.Status == SecurityFindingStatuses.Resolved)
                {
                    existing.Status = SecurityFindingStatuses.Open;
                    existing.ResolvedAt = null;
                }

                continue;
            }

            db.SecurityFindings.Add(new SecurityFinding
            {
                ScanRunId = run.Id,
                AssetType = raw.AssetType,
                AssetId = raw.AssetId,
                AssetName = Truncate(raw.AssetName, 255),
                Severity = raw.Severity,
                CvssScore = raw.CvssScore,
                CveId = raw.CveId,
                AdvisoryId = raw.AdvisoryId,
                Title = Truncate(raw.Title, 512),
                PackageName = Truncate(raw.PackageName, 255),
                InstalledVersion = raw.InstalledVersion,
                FixedVersion = raw.FixedVersion,
                FixAvailable = raw.FixAvailable,
                Status = SecurityFindingStatuses.Open,
                Source = raw.Source,
                Fingerprint = fingerprint,
                IsNew = true,
                FirstDetectedAt = now,
                LastSeenAt = now,
                MetadataJson = raw.MetadataJson
            });

            newFindings++;
        }

        // Auto-resolve stale open findings whose asset was actively scanned but not re-detected.
        var autoResolved = 0;
        var openFindings = await db.SecurityFindings
            .Where(f => f.Status == SecurityFindingStatuses.Open && f.ScanRunId != run.Id)
            .ToListAsync(ct);

        foreach (var finding in openFindings)
        {
            if (scannedByType.TryGetValue(finding.AssetType, out var scannedIds) &&
                scannedIds.Contains(finding.AssetId) &&
                !deduped.ContainsKey(finding.Fingerprint))
            {
                finding.Status = SecurityFindingStatuses.Resolved;
                finding.ResolvedAt = now;
                finding.IsNew = false;
                autoResolved++;
            }
        }

        return (newFindings, deduped.Count, autoResolved);
    }

    private async Task NotifyNewCriticalFindingsAsync(
        ControlPlaneDbContext db,
        SecurityScanRun run,
        SecurityAuditSettings settings,
        CancellationToken ct)
    {
        if (!settings.NotifyCriticalHigh) return;

        var allNewCriticalHigh = await db.SecurityFindings
            .AsNoTracking()
            .Where(f => f.IsNew &&
                        f.Status == SecurityFindingStatuses.Open &&
                        (f.Severity == SecuritySeverity.Critical || f.Severity == SecuritySeverity.High))
            .ToListAsync(ct);

        if (allNewCriticalHigh.Count == 0) return;

        var totalNew = allNewCriticalHigh.Count;
        var criticalHigh = allNewCriticalHigh
            .OrderByDescending(f => SecuritySeverity.Rank(f.Severity))
            .ThenByDescending(f => f.LastSeenAt)
            .Take(5)
            .ToList();

        var summary = string.Join(", ", criticalHigh
            .Select(f => $"{f.Severity}: {f.CveId ?? f.AdvisoryId ?? f.Title} on {f.AssetName}")
            .Take(3));

        using var notifyScope = _scopeFactory.CreateScope();
        var pushService = notifyScope.ServiceProvider.GetService<IPushNotificationService>();
        if (pushService is null) return;

        await pushService.NotifyAsync(
            PushNotificationCategory.CriticalSecurityFinding,
            new PushNotificationPayload(
                Title: totalNew == 1
                    ? "New critical security finding"
                    : $"{totalNew} new critical/high security findings",
                Body: summary,
                Url: "/?tab=security",
                Tag: $"security-scan-{run.Id}"),
            ct);

        _logger.LogInformation(
            "Security scan {RunId} raised alerts for {Total} new Critical/High findings.", run.Id, totalNew);
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    internal static string NormalizeScope(string? scope)
    {
        var normalized = scope?.Trim().ToLowerInvariant();
        return normalized is "hosts" or "kubernetes" or "appliances" ? normalized : "all";
    }

    internal static int SeverityRank(string severity) => SecuritySeverity.Rank(severity);

    internal static string ComputeFingerprint(RawSecurityFinding finding)
    {
        var key = string.Join("|",
            finding.AssetType,
            finding.AssetId,
            !string.IsNullOrWhiteSpace(finding.CveId) ? finding.CveId : finding.AdvisoryId ?? finding.Title,
            finding.PackageName);

        return key.Length <= 400
            ? key
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
    }

    internal static SecurityScanRunDto ToDto(SecurityScanRun run) => new(
        run.Id,
        run.StartedAt,
        run.CompletedAt,
        run.Status,
        run.TriggeredBy,
        run.Scope,
        run.HostsScanned,
        run.WorkloadsScanned,
        run.AppliancesScanned,
        run.FindingsNew,
        run.FindingsTotal,
        run.DurationSeconds,
        run.Error);

    internal static SecurityFindingDto ToDto(SecurityFinding f) => new(
        f.Id,
        f.ScanRunId,
        f.AssetType,
        f.AssetId,
        f.AssetName,
        f.Severity,
        f.CvssScore,
        f.CveId,
        f.AdvisoryId,
        f.Title,
        f.PackageName,
        f.InstalledVersion,
        f.FixedVersion,
        f.FixAvailable,
        f.Status,
        f.Source,
        f.FirstDetectedAt,
        f.LastSeenAt,
        f.ResolvedAt,
        f.IsNew);

    private static string Truncate(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) || value.Length <= max ? value ?? string.Empty : value[..max];
}