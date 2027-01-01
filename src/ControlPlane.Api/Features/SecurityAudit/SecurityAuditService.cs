using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ControlPlane.Api.Features.Notifications;
using ControlPlane.Api.Features.Orchestration.Temporal.Scheduling;
using ControlPlane.Api.Features.SecurityAudit.Enrichment;
using ControlPlane.Api.Hubs;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.AspNetCore.SignalR;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;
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
        string? findingType = null,
        bool? isKev = null,
        bool? isInternetFacing = null,
        bool includeSuppressed = false,
        int page = 1,
        int pageSize = 50,
        string? cveId = null,
        CancellationToken ct = default);

    /// <summary>
    /// CVE → deduplicated affected hosts (host assets only), grouped by
    /// normalized OS with agent online/auth-health signals — the direct
    /// projection remediation staging uses instead of paginating findings.
    /// </summary>
    Task<CveAffectedHostsDto> GetCveAffectedHostsAsync(
        string cveId,
        string? osType = null,
        string status = "Open",
        CancellationToken ct = default);
    Task<List<SecurityAssetSummaryDto>> GetAssetSummariesAsync(string? assetType = null, CancellationToken ct = default);
    Task<List<SecurityScanRunDto>> GetRecentScansAsync(int take = 10, CancellationToken ct = default);
    Task<StartSecurityScanResponse?> StartScanAsync(string? scope = null, string triggeredBy = "Manual", CancellationToken ct = default);
    Task<SecurityFindingDto?> UpdateFindingStatusAsync(Guid id, string status, string? reason = null, CancellationToken ct = default);
    Task<SecurityAuditSettingsDto> GetSettingsAsync(CancellationToken ct = default);
    Task<SecurityAuditSettingsDto> UpdateSettingsAsync(UpdateSecurityAuditSettingsRequest request, CancellationToken ct = default);
    Task<SecurityScanRunDto?> GetRunAsync(Guid id, CancellationToken ct = default);

    // Suppression rules
    Task<List<SecuritySuppressionRuleDto>> GetSuppressionRulesAsync(bool includeInactive = false, CancellationToken ct = default);
    Task<SuppressionRuleApplyResultDto> CreateSuppressionRuleAsync(CreateSuppressionRuleRequest request, string createdBy, CancellationToken ct = default);
    Task<SecuritySuppressionRuleDto> UpdateSuppressionRuleAsync(Guid id, UpdateSuppressionRuleRequest request, CancellationToken ct = default);
    Task<int> DeleteSuppressionRuleAsync(Guid id, CancellationToken ct = default);
}

/// <summary>
/// Orchestrates security audit scans across hosts, Kubernetes workloads, and appliances;
/// persists unified findings with fingerprint-based lifecycle tracking; enriches findings
/// with CISA KEV / FIRST EPSS / NVD / MSRC CVRF exploitability data and a composite
/// TruRisk-style risk score; correlates findings against cached Cloudflare exposure;
/// applies operator suppression rules (with KEV auto-resurface); alerts on newly detected
/// Critical/High vulnerabilities via Web Push; and serves query APIs for the UI/MCP.
/// </summary>
public class SecurityAuditService : ISecurityAuditService
{
    internal const string ScanLockLeaseKey = "SECURITY_AUDIT_SCAN_LOCK";
    // Include a random per-process suffix: Kubernetes container restarts preserve
    // both pod hostname (MachineName) and PID 1, so "{MachineName}:{ProcessId}"
    // collided across OOMKill restarts and blocked startup orphan recovery.
    internal static readonly string ProcessInstanceId = Guid.NewGuid().ToString("N")[..12];
    internal static readonly string HolderIdentifier = $"{Environment.MachineName}:{Environment.ProcessId}:{ProcessInstanceId}";

    private static readonly JsonSerializerOptions SettingsJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SecurityAuditOptions _options;
    private readonly ITemporalScheduleService? _scheduleService;
    private readonly ILogger<SecurityAuditService> _logger;
    private readonly Features.Agents.AgentConnectionManager? _connectionManager;

    public SecurityAuditService(
        IServiceScopeFactory scopeFactory,
        ILogger<SecurityAuditService> logger,
        IOptions<SecurityAuditOptions>? options = null,
        ITemporalScheduleService? scheduleService = null,
        Features.Agents.AgentConnectionManager? connectionManager = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _options = options?.Value ?? new SecurityAuditOptions();
        _scheduleService = scheduleService;
        _connectionManager = connectionManager;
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
            .Select(f => new { f.Severity, f.IsNew, f.FixAvailable, f.AssetType, f.AssetId, f.IsKev, f.FindingType, f.IsInternetFacing })
            .ToListAsync(ct);

        var suppressedCount = await db.SecurityFindings
            .AsNoTracking()
            .CountAsync(f => f.Status == SecurityFindingStatuses.Ignored && f.SuppressedByRuleId != null, ct);

        var lastScan = await db.SecurityScanRuns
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
            KevCount: open.Count(f => f.IsKev),
            InternetFacingCount: open.Count(f => f.IsInternetFacing),
            MisconfigCount: open.Count(f => f.FindingType == SecurityFindingTypes.Misconfiguration),
            SuppressedCount: suppressedCount,
            LastScan: lastScan is null ? null : ToDto(lastScan));
    }

    public async Task<PagedSecurityFindingsDto> QueryFindingsAsync(
        string? assetType = null,
        string? severity = null,
        string? status = null,
        string? search = null,
        bool? fixAvailable = null,
        string? findingType = null,
        bool? isKev = null,
        bool? isInternetFacing = null,
        bool includeSuppressed = false,
        int page = 1,
        int pageSize = 50,
        string? cveId = null,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var query = db.SecurityFindings.AsNoTracking().AsQueryable();

        // Exact CVE filter (case-insensitive via ToLower — portable across
        // PostgreSQL and SQLite, unlike EF's provider-specific collations).
        if (!string.IsNullOrWhiteSpace(cveId))
        {
            var normalizedCve = cveId.Trim().ToLowerInvariant();
            query = query.Where(f => f.CveId != null && f.CveId.ToLower() == normalizedCve);
        }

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
        var effectiveStatus = string.IsNullOrWhiteSpace(status)
            ? SecurityFindingStatuses.Open
            : status;

        if (includeSuppressed)
        {
            // Include findings ignored by an active/expired suppression rule alongside
            // the requested status so triage views stay complete.
            query = query.Where(f => f.Status == effectiveStatus || f.SuppressedByRuleId != null);
        }
        else
        {
            query = query.Where(f => f.Status == effectiveStatus);
        }

        if (!string.IsNullOrWhiteSpace(findingType))
        {
            var normalizedType = findingType.Trim().ToLowerInvariant();
            query = query.Where(f => f.FindingType == normalizedType);
        }

        if (isKev.HasValue)
        {
            query = query.Where(f => f.IsKev == isKev.Value);
        }

        if (isInternetFacing.HasValue)
        {
            query = query.Where(f => f.IsInternetFacing == isInternetFacing.Value);
        }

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

        // Exploitability-first ordering (portable LINQ; translates to ORDER BY on
        // both PostgreSQL and SQLite): KEV first, then composite risk score, then
        // severity band, then fingerprint as a deterministic tiebreaker.
        // (LastSeenAt freshness was REPLACED by Fingerprint: SQLite cannot
        // ORDER BY DateTimeOffset columns — dual-topology invariant 1 — and a
        // string tiebreaker also keeps SQL pagination deterministic.)
        query = query
            .OrderByDescending(f => f.IsKev)
            .ThenByDescending(f => f.RiskScore)
            .ThenByDescending(f => f.Severity == SecuritySeverity.Critical ? 4
                : f.Severity == SecuritySeverity.High ? 3
                : f.Severity == SecuritySeverity.Medium ? 2
                : f.Severity == SecuritySeverity.Low ? 1
                : 0)
            .ThenBy(f => f.Fingerprint);

        var items = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return new PagedSecurityFindingsDto(
            Items: items.Select(ToDto).ToList(),
            TotalCount: totalCount,
            Page: page,
            PageSize: pageSize);
    }

    public async Task<CveAffectedHostsDto> GetCveAffectedHostsAsync(
        string cveId,
        string? osType = null,
        string status = "Open",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cveId))
        {
            throw new ArgumentException("cveId is required.", nameof(cveId));
        }

        var normalizedCve = cveId.Trim();
        var normalizedCveLower = normalizedCve.ToLowerInvariant();
        var effectiveStatus = string.IsNullOrWhiteSpace(status) ? SecurityFindingStatuses.Open : status.Trim();

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        // Host assets only, exact CVE match (case-insensitive, provider-portable).
        var findings = await db.SecurityFindings
            .AsNoTracking()
            .Where(f => f.AssetType == SecurityAssetTypes.Host
                        && f.Status == effectiveStatus
                        && f.CveId != null
                        && f.CveId.ToLower() == normalizedCveLower)
            .ToListAsync(ct);

        var hostFindingRows = findings
            .Where(f => Guid.TryParse(f.AssetId, out _))
            .ToList();

        var hostIds = hostFindingRows
            .Select(f => Guid.Parse(f.AssetId))
            .Distinct()
            .ToList();

        var hosts = hostIds.Count == 0
            ? new List<HostEntity>()
            : await db.Hosts
                .AsNoTracking()
                .Where(h => hostIds.Contains(h.Id))
                .Select(h => new HostEntity
                {
                    Id = h.Id,
                    Hostname = h.Hostname,
                    OsFamily = h.OsFamily,
                    Agent = h.Agent,
                })
                .ToListAsync(ct);

        var osFilter = string.IsNullOrWhiteSpace(osType) ? null : osType.Trim().ToLowerInvariant();
        var hostById = hosts.ToDictionary(h => h.Id);

        var now = DateTimeOffset.UtcNow;
        var result = hostIds
            .Where(id => hostById.TryGetValue(id, out _))
            .Select(id =>
            {
                var host = hostById[id];
                var hostFindings = hostFindingRows
                    .Where(f => f.AssetId == id.ToString())
                    .Select(f => new CveAffectedHostFindingDto(
                        FindingId: f.Id,
                        PackageName: f.PackageName,
                        InstalledVersion: f.InstalledVersion,
                        FixedVersion: f.FixedVersion,
                        FixAvailable: f.FixAvailable,
                        Severity: f.Severity))
                    .OrderBy(f => f.PackageName, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var normalizedOs = NormalizeOsType(host.OsFamily);
                var online = _connectionManager?.IsOnline(host.Id)
                             ?? (host.Agent.LastSeenAt is { } lastSeen && now - lastSeen < TimeSpan.FromMinutes(5));
                var authHealthy = host.Agent.AgentTokenRevokedAt is null
                                  && !host.Agent.AuthMismatchDetected
                                  && host.Agent.LastHttpUploadStatus != 401;

                return new CveAffectedHostDto(
                    HostId: host.Id,
                    Hostname: host.Hostname,
                    OsFamily: host.OsFamily,
                    OsType: normalizedOs,
                    AgentOnline: online,
                    AuthHealthy: authHealthy,
                    Findings: hostFindings);
            })
            .Where(h => osFilter is null || h.OsType == osFilter)
            .OrderBy(h => h.Hostname, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new CveAffectedHostsDto(
            CveId: normalizedCve,
            Status: effectiveStatus,
            TotalHosts: result.Count,
            WindowsHostCount: result.Count(h => h.OsType == "windows"),
            LinuxHostCount: result.Count(h => h.OsType == "linux"),
            Hosts: result);
    }

    /// <summary>
    /// Normalizes a Host.OsFamily value ('linux_debian', 'windows', ...) to the
    /// remediation osType vocabulary ('windows' | 'linux' | 'unknown').
    /// </summary>
    internal static string NormalizeOsType(string? osFamily)
    {
        if (string.IsNullOrWhiteSpace(osFamily))
        {
            return "unknown";
        }

        if (osFamily.StartsWith("windows", StringComparison.OrdinalIgnoreCase))
        {
            return "windows";
        }

        if (osFamily.StartsWith("linux", StringComparison.OrdinalIgnoreCase))
        {
            return "linux";
        }

        return "unknown";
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

        var runs = await db.SecurityScanRuns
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

    public async Task<SecurityFindingDto?> UpdateFindingStatusAsync(Guid id, string status, string? reason = null, CancellationToken ct = default)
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

        if (normalized == SecurityFindingStatuses.Ignored)
        {
            // Manual ignore records an optional reason and clears any rule linkage.
            finding.SuppressionReason = Truncate(reason, 500);
            finding.SuppressedByRuleId = null;
        }
        else if (normalized == SecurityFindingStatuses.Open)
        {
            finding.SuppressionReason = null;
            finding.SuppressedByRuleId = null;
        }

        await db.SaveChangesAsync(ct);

        _logger.LogInformation("Security finding {FindingId} ({Cve}) status changed to {Status}.",
            finding.Id, finding.CveId ?? finding.AdvisoryId ?? finding.Title, normalized);

        return ToDto(finding);
    }

    // ---------------------------------------------------------------------
    // Suppression rules
    // ---------------------------------------------------------------------

    public async Task<List<SecuritySuppressionRuleDto>> GetSuppressionRulesAsync(bool includeInactive = false, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var query = db.SecuritySuppressionRules.AsNoTracking().AsQueryable();
        if (!includeInactive)
        {
            query = query.Where(r => r.IsActive);
        }

        var rules = await query
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(ct);

        return rules.Select(ToDto).ToList();
    }

    public async Task<SuppressionRuleApplyResultDto> CreateSuppressionRuleAsync(
        CreateSuppressionRuleRequest request,
        string createdBy,
        CancellationToken ct = default)
    {
        var matchType = request.MatchType?.Trim().ToLowerInvariant();
        if (!SuppressionRuleEvaluator.IsValidMatchType(matchType))
        {
            throw new ArgumentException(
                $"Invalid matchType '{request.MatchType}'. Expected fingerprint, cve, advisory, or package.",
                nameof(request.MatchType));
        }

        var matchValue = request.MatchValue?.Trim();
        if (string.IsNullOrWhiteSpace(matchValue))
        {
            throw new ArgumentException("matchValue is required.", nameof(request.MatchValue));
        }

        if (matchValue.Length > 512)
        {
            throw new ArgumentException("matchValue must be 512 characters or fewer.", nameof(request.MatchValue));
        }

        var reason = request.Reason?.Trim();
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("A suppression reason is required (operator justification).", nameof(request.Reason));
        }

        if (reason.Length > 500)
        {
            throw new ArgumentException("reason must be 500 characters or fewer.", nameof(request.Reason));
        }

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var rule = new SecuritySuppressionRule
        {
            MatchType = matchType!,
            MatchValue = matchValue!,
            AssetId = string.IsNullOrWhiteSpace(request.AssetId) ? null : request.AssetId.Trim(),
            Reason = reason!,
            CreatedBy = string.IsNullOrWhiteSpace(createdBy) ? "Unknown" : createdBy.Trim(),
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = request.ExpiresAt,
            IsActive = true
        };

        db.SecuritySuppressionRules.Add(rule);
        await db.SaveChangesAsync(ct);

        // Apply immediately so the UI reflects the rule without waiting for the next scan.
        var (suppressed, _, _) = await ApplySuppressionRulesAsync(db, ct);

        _logger.LogInformation(
            "Suppression rule {RuleId} created ({MatchType}={MatchValue}, asset={AssetId}, expires={ExpiresAt}) suppressing {Count} open finding(s).",
            rule.Id, rule.MatchType, rule.MatchValue, rule.AssetId ?? "fleet-wide", rule.ExpiresAt?.ToString("O") ?? "never", suppressed);

        return new SuppressionRuleApplyResultDto(ToDto(rule), suppressed);
    }

    public async Task<SecuritySuppressionRuleDto> UpdateSuppressionRuleAsync(Guid id, UpdateSuppressionRuleRequest request, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var rule = await db.SecuritySuppressionRules.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (rule is null)
        {
            throw new KeyNotFoundException($"Suppression rule '{id}' not found.");
        }

        if (!string.IsNullOrWhiteSpace(request.Reason))
        {
            var reason = request.Reason.Trim();
            if (reason.Length > 500)
            {
                throw new ArgumentException("reason must be 500 characters or fewer.", nameof(request.Reason));
            }

            rule.Reason = reason;
        }

        // Expiry resolution: ClearExpiresAt=true removes the expiry (the UI sends this
        // when the operator blanks the date); an explicit ExpiresAt sets it; omitting
        // both leaves the current value untouched.
        rule.ExpiresAt = ResolveSuppressionExpiry(rule.ExpiresAt, request);

        if (request.IsActive.HasValue)
        {
            rule.IsActive = request.IsActive.Value;
        }

        await db.SaveChangesAsync(ct);

        // Re-evaluate findings: pausing/deleting coverage resurfaces previously
        // suppressed findings; reactivating suppresses new matches.
        await ApplySuppressionRulesAsync(db, ct);

        _logger.LogInformation("Suppression rule {RuleId} updated (IsActive={IsActive}, ExpiresAt={ExpiresAt}).",
            rule.Id, rule.IsActive, rule.ExpiresAt?.ToString("O") ?? "never");

        return ToDto(rule);
    }

    public async Task<int> DeleteSuppressionRuleAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var rule = await db.SecuritySuppressionRules.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (rule is null)
        {
            throw new KeyNotFoundException($"Suppression rule '{id}' not found.");
        }

        db.SecuritySuppressionRules.Remove(rule);

        // Reopen findings that were suppressed solely by this rule.
        var reopened = await db.SecurityFindings
            .Where(f => f.SuppressedByRuleId == id && f.Status == SecurityFindingStatuses.Ignored)
            .ToListAsync(ct);

        var now = DateTimeOffset.UtcNow;
        foreach (var finding in reopened)
        {
            finding.Status = SecurityFindingStatuses.Open;
            finding.ResolvedAt = null;
            finding.SuppressedByRuleId = null;
            finding.SuppressionReason = null;
        }

        await db.SaveChangesAsync(ct);

        _logger.LogInformation("Suppression rule {RuleId} deleted; {Count} finding(s) reopened.", id, reopened.Count);

        return reopened.Count;
    }

    /// <summary>
    /// Evaluates active suppression rules against open findings and resurfaces
    /// findings whose suppression no longer holds (rule deleted/inactive/expired,
    /// or KEV auto-resurface). Returns (suppressed, resurfacedOnKev, reopened).
    /// </summary>
    internal async Task<(int Suppressed, int ResurfacedOnKev, int Reopened)> ApplySuppressionRulesAsync(
        ControlPlaneDbContext db,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var settings = await LoadSettingsAsync(db, ct);

        var allRules = await db.SecuritySuppressionRules
            .AsNoTracking()
            .Where(r => r.IsActive)
            .ToListAsync(ct);

        var activeRules = allRules
            .Where(r => SuppressionRuleEvaluator.IsRuleActive(r, now))
            .ToList();

        var openFindings = await db.SecurityFindings
            .Where(f => f.Status == SecurityFindingStatuses.Open)
            .ToListAsync(ct);

        var suppressedFindings = await db.SecurityFindings
            .Where(f => f.Status == SecurityFindingStatuses.Ignored && f.SuppressedByRuleId != null)
            .ToListAsync(ct);

        var suppressedCount = 0;
        var resurfacedCount = 0;
        var reopenedCount = 0;
        var resurfacedFindings = new List<SecurityFinding>();

        // 1) Suppress matching open findings (never KEV when auto-resurface is on).
        foreach (var finding in openFindings)
        {
            var match = SuppressionRuleEvaluator.SelectBestMatch(finding, activeRules, now);
            if (match is null) continue;

            if (finding.IsKev && settings.AutoResurfaceSuppressedOnKev)
            {
                continue;
            }

            finding.Status = SecurityFindingStatuses.Ignored;
            finding.ResolvedAt = now;
            finding.IsNew = false;
            finding.SuppressedByRuleId = match.Id;
            finding.SuppressionReason = Truncate(match.Reason, 500);
            suppressedCount++;
        }

        // 2) KEV auto-resurface + 3) reopen findings whose rule no longer applies.
        foreach (var finding in suppressedFindings)
        {
            if (finding.IsKev && settings.AutoResurfaceSuppressedOnKev)
            {
                finding.Status = SecurityFindingStatuses.Open;
                finding.ResolvedAt = null;
                finding.SuppressedByRuleId = null;
                finding.SuppressionReason = null;
                resurfacedCount++;
                resurfacedFindings.Add(finding);
                continue;
            }

            var rule = allRules.FirstOrDefault(r => r.Id == finding.SuppressedByRuleId);
            if (rule is null || !SuppressionRuleEvaluator.IsRuleActive(rule, now))
            {
                finding.Status = SecurityFindingStatuses.Open;
                finding.ResolvedAt = null;
                finding.SuppressedByRuleId = null;
                finding.SuppressionReason = null;
                reopenedCount++;
            }
        }

        await db.SaveChangesAsync(ct);

        if (resurfacedFindings.Count > 0)
        {
            await NotifyKevResurfacedAsync(resurfacedFindings, ct);
        }

        if (suppressedCount > 0 || resurfacedCount > 0 || reopenedCount > 0)
        {
            _logger.LogInformation(
                "Suppression evaluation: {Suppressed} suppressed, {Resurfaced} resurfaced on KEV, {Reopened} reopened (rule inactive/expired/deleted).",
                suppressedCount, resurfacedCount, reopenedCount);
        }

        return (suppressedCount, resurfacedCount, reopenedCount);
    }

    private async Task NotifyKevResurfacedAsync(IReadOnlyList<SecurityFinding> findings, CancellationToken ct)
    {
        try
        {
            using var notifyScope = _scopeFactory.CreateScope();
            var pushService = notifyScope.ServiceProvider.GetService<IPushNotificationService>();
            if (pushService is null) return;

            var summary = string.Join(", ", findings
                .Take(3)
                .Select(f => $"{f.CveId ?? f.AdvisoryId ?? f.Title} on {f.AssetName}"));

            await pushService.NotifyAsync(
                PushNotificationCategory.CriticalSecurityFinding,
                new PushNotificationPayload(
                    Title: findings.Count == 1
                        ? "Suppressed finding resurfaced: now CISA KEV-listed"
                        : $"{findings.Count} suppressed findings resurfaced: now CISA KEV-listed",
                    Body: summary,
                    Url: "/?tab=security",
                    Tag: $"security-kev-resurface-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}"),
                ct);

            _logger.LogWarning("{Count} previously suppressed finding(s) resurfaced after entering the CISA KEV catalog.", findings.Count);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "KEV resurface push notification failed.");
        }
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

        if (request.EnableSbomScanning.HasValue) settings.EnableSbomScanning = request.EnableSbomScanning.Value;
        if (request.EnableK8sMisconfigScanning.HasValue) settings.EnableK8sMisconfigScanning = request.EnableK8sMisconfigScanning.Value;
        if (request.EnableNvdEnrichment.HasValue) settings.EnableNvdEnrichment = request.EnableNvdEnrichment.Value;
        if (request.EnableMsrcEnrichment.HasValue) settings.EnableMsrcEnrichment = request.EnableMsrcEnrichment.Value;
        if (request.AutoResurfaceSuppressedOnKev.HasValue) settings.AutoResurfaceSuppressedOnKev = request.AutoResurfaceSuppressedOnKev.Value;
        if (request.SbomScanTimeoutMinutes.HasValue)
        {
            // UNCAPPED timeout: 0 = unlimited (no wall-clock deadline; the
            // dispatcher heartbeat + StaleRunTimeoutMinutes reaper remain the
            // dead-pod detector), any integer >= 1 accepted with NO practical
            // upper bound, negative rejected with HTTP 400. The persisted value
            // is clamped to the TimeSpan-conversion ceiling so no extreme value
            // can ever throw OverflowException/ArgumentOutOfRangeException in
            // TimeSpan.FromMinutes downstream (dispatcher + reaper).
            if (request.SbomScanTimeoutMinutes.Value < 0)
            {
                throw new ArgumentException(
                    "sbomScanTimeoutMinutes must be 0 (unlimited) or a positive integer (minutes); no upper cap.");
            }

            settings.SbomScanTimeoutMinutes = Math.Min(
                request.SbomScanTimeoutMinutes.Value,
                SbomCollectionDispatcher.MaxSafeScanTimeoutMinutes);
        }
        if (request.SbomMaxConcurrentCollections.HasValue)
        {
            settings.SbomMaxConcurrentCollections = Math.Max(1, request.SbomMaxConcurrentCollections.Value);
        }
        if (request.SbomPerHostChunkConcurrency.HasValue)
        {
            settings.SbomPerHostChunkConcurrency = Math.Max(1, request.SbomPerHostChunkConcurrency.Value);
        }
        if (request.SbomSplitUserDirs.HasValue)
        {
            settings.SbomSplitUserDirs = request.SbomSplitUserDirs.Value;
        }
        if (request.SbomExtraExcludes is not null)
        {
            // Omitting the field leaves the persisted list untouched; an empty
            // list explicitly clears it. Invalid patterns throw ArgumentException
            // (the PUT endpoint maps it to HTTP 400 with the offending list).
            settings.SbomExtraExcludes = SbomExcludePatternValidator
                .ValidateOrThrow(request.SbomExtraExcludes, "global SBOM extra excludes")
                .ToList();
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

        // Reconcile the Temporal schedule immediately so schedule changes take effect
        // without an API restart (the startup reconciler alone would leave a stale
        // schedule until the next boot). The schedule fires on the fixed poll tick and
        // STAYS UNPAUSED regardless of the Enabled toggle: TryRunScheduledScanAsync
        // reaps stale ad-hoc SBOM jobs / stuck 'Collecting' host statuses on every tick
        // before the Enabled check (PR #36 invariant), and its internal checks gate both
        // the Enabled state and the scan interval itself.
        if (_scheduleService != null)
        {
            await _scheduleService.EnsureIntervalScheduleAsync(
                TemporalScheduleIds.SecurityAudit,
                nameof(Orchestration.Temporal.Scheduling.SecurityAuditWorkflow),
                [],
                RecurringSyncCadence.DueCheckPollTick,
                paused: false,
                ct);
        }

        _logger.LogInformation("Security audit settings updated: Enabled={Enabled}, IntervalHours={Interval}, Notify={Notify}, MinSeverity={Min}, Sbom={Sbom}, K8sMisconfig={Misconfig}, Nvd={Nvd}, Msrc={Msrc}, KevResurface={Resurface}, SbomTimeoutMin={SbomTimeoutMin}, SbomExcludes={SbomExcludes}",
            settings.Enabled, settings.IntervalHours, settings.NotifyCriticalHigh, settings.MinSeverityToReport,
            settings.EnableSbomScanning, settings.EnableK8sMisconfigScanning, settings.EnableNvdEnrichment,
            settings.EnableMsrcEnrichment, settings.AutoResurfaceSuppressedOnKev, settings.SbomScanTimeoutMinutes,
            settings.SbomExtraExcludes?.Count ?? 0);

        return ToDto(settings);
    }

    internal static SecurityAuditSettingsDto ToDto(SecurityAuditSettings settings) => new(
        Enabled: settings.Enabled,
        IntervalHours: settings.IntervalHours,
        NotifyCriticalHigh: settings.NotifyCriticalHigh,
        MinSeverityToReport: settings.MinSeverityToReport,
        EnableSbomScanning: settings.EnableSbomScanning,
        EnableK8sMisconfigScanning: settings.EnableK8sMisconfigScanning,
        EnableNvdEnrichment: settings.EnableNvdEnrichment,
        EnableMsrcEnrichment: settings.EnableMsrcEnrichment,
        AutoResurfaceSuppressedOnKev: settings.AutoResurfaceSuppressedOnKev,
        // UNCAPPED: 0 = unlimited, >= 1 accepted as-is. Legacy/hand-edited JSON
        // with negative values normalizes to the default (0 is now VALID).
        SbomScanTimeoutMinutes: settings.SbomScanTimeoutMinutes < 0
            ? SecurityAuditSettings.DefaultSbomScanTimeoutMinutes
            : settings.SbomScanTimeoutMinutes,
        // Legacy JSON rows predate the field: normalize null to an empty list.
        SbomExtraExcludes: settings.SbomExtraExcludes ?? new List<string>(),
        SbomMaxConcurrentCollections: Math.Max(1, settings.SbomMaxConcurrentCollections),
        SbomPerHostChunkConcurrency: Math.Max(1, settings.SbomPerHostChunkConcurrency),
        SbomSplitUserDirs: settings.SbomSplitUserDirs);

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
        await UpsertScanLeaseAsync(now, ct);
        await db.SaveChangesAsync(ct);

        _logger.LogInformation("Security audit scan {RunId} started (scope={Scope}, trigger={Trigger}).",
            run.Id, normalizedScope, triggeredBy);

        // Execute outside the caller's DI scope so request/worker lifetime never cancels the scan.
        var runId = run.Id;
        var staleTimeout = TimeSpan.FromMinutes(Math.Max(1, _options.StaleRunTimeoutMinutes));
        _ = Task.Run(async () =>
        {
            // Bound the scan by the stale-run timeout: a hung scan (e.g. a wedged
            // trivy child process) is cancelled here — killing any active trivy
            // process tree — and marked Failed with incremental progress, instead
            // of waiting for a later reaper pass to flag it stale.
            using var scanCts = new CancellationTokenSource(staleTimeout);
            try
            {
                await RunScanCoreAsync(runId, scanCts.Token);
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning(
                    "Security scan {RunId} was cancelled after exceeding the stale-run limit of {Minutes} minute(s).",
                    runId, _options.StaleRunTimeoutMinutes);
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

        // On startup, treat leftover 'Running' runs as orphaned if no valid lease exists
        // or if the lease belonged to a prior process on this same host (avoiding killing
        // an active scan on another K8s replica).
        var canRecoverOrphans = recoverOrphanedOnStartup && (
            lease is null
            || lease.ExpiresAt <= now
            || (lease.HolderIdentifier.StartsWith($"{Environment.MachineName}:", StringComparison.Ordinal)
                && !string.Equals(lease.HolderIdentifier, HolderIdentifier, StringComparison.Ordinal)));

        // Lease-expiry recovery works on EVERY tick (not just startup): a pod that was
        // evicted or SIGKILLed stops heartbeating, so its lease expires within
        // ScanLeaseTtlMinutes and any 'Running' row it left behind is reclaimed then.
        // Safe across replicas because a healthy sibling's active scan renews its lease
        // every ScanLeaseHeartbeatSeconds, so a live lease is never mistaken for dead.
        //
        // A MISSING lease row is deliberately NOT treated as expired. An evicted pod
        // always leaves its (now lapsed) lease row behind, because StartScanAsync
        // acquires the lease before the run starts; "no row" only means nothing ever
        // recorded a lock. Reaping on that signal would let a sibling replica — or a
        // second StartScanAsync call — kill a healthy in-flight scan and then start a
        // concurrent one. Lease-less rows still converge via the wall-clock ceiling.
        var leaseExpired = lease is not null && lease.ExpiresAt <= now;

        var reaped = 0;
        foreach (var run in runningRuns)
        {
            var isStale = run.StartedAt <= staleCutoff;
            if (!isStale && !canRecoverOrphans && !leaseExpired)
            {
                continue;
            }

            run.Status = "Failed";
            run.CompletedAt = now;
            run.DurationSeconds = Math.Max(0, (now - run.StartedAt).TotalSeconds);
            // Startup orphan recovery keeps its historical 'process restart' wording.
            // The lease-expiry message is reserved for the every-tick dead-pod path
            // (scheduled worker tick / manual StartScan), where it is the sharper
            // diagnosis: the lock lapsed rather than the process being restarted.
            run.Error = isStale
                ? $"Scan timed out after {_options.StaleRunTimeoutMinutes} minutes without completing."
                : leaseExpired && !canRecoverOrphans
                    ? "Scan lease expired (pod evicted or stopped heartbeating)."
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
            _logger.LogWarning(
                "Reaped {Count} stale/orphaned 'Running' security scan run(s) (previous holder: {Holder}, leaseExpired: {LeaseExpired}, recoverOrphanedOnStartup: {RecoverOrphans}).",
                reaped, lease?.HolderIdentifier ?? "none", leaseExpired, canRecoverOrphans);
        }

        return reaped;
    }

    /// <summary>
    /// Age-based reaper for the two row classes an API pod eviction/crash leaves
    /// behind mid-collection (e.g. the trivy-cache emptyDir evictions on
    /// controlplane-api): orphaned 'Running' ad-hoc command UpdateJobs (created
    /// by StepLogStreamConsumer for standalone collect_sbom/command frames) and
    /// hosts pinned to 'Collecting' SBOM status with no live dispatcher task.
    /// Orphaned 'Running' UpdateJobs also suppress HostOffline push alerts
    /// (AgentLivenessBackgroundService skips hosts with active jobs), so reaping
    /// them restores offline alerting too.
    /// </summary>
    /// <remarks>
    /// Strictly AGE-based (never a blind startup sweep): a newly started replica
    /// must not kill ad-hoc jobs or collections actively hosted on its healthy
    /// sibling. The cutoff is max(5, StaleRunTimeoutMinutes) — anchored ONLY to
    /// the heartbeat-staleness window, because the scan timeout is now uncapped
    /// (0 = unlimited): a legitimate 3-hour uncapped scan stays alive via the
    /// dispatcher's 60s heartbeat, while a crashed pod's orphan is reaped within
    /// StaleRunTimeoutMinutes. Pure LINQ — portable across PostgreSQL and SQLite.
    ///
    /// Liveness semantics: SbomCollectionDispatcher HEARTBEATS
    /// LastSbomCollectAttemptAt every 60s (and on dispatch-gate acquisition) for
    /// as long as a collection is queued OR running, so the age check below
    /// measures time since the last LIVENESS SIGNAL — not time since dispatch.
    /// A wave-2 host actively running past the cutoff, or a wave-3+ host queued
    /// behind stalled peers, keeps a fresh stamp and is never flipped to 'Failed'
    /// (which the dispatcher's post-gate status guard would then silently skip).
    /// Only rows whose dispatcher task died with the pod stop heartbeating and
    /// age past the cutoff.
    /// </remarks>
    internal async Task<(int JobsReaped, int HostStatusesReaped)> ReapStaleAdhocJobsAndSbomStatusesAsync(
        ControlPlaneDbContext db,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        // (Settings are no longer loaded here: the cutoff no longer depends on
        // the SBOM scan timeout, which is uncapped.)
        // Reaper cutoff anchored to the heartbeat-staleness window ONLY
        // (PR #36 liveness semantics): live collections refresh
        // LastSbomCollectAttemptAt every 60s via SbomCollectionDispatcher's
        // heartbeat REGARDLESS of the configured scan duration, so an uncapped
        // (0 = unlimited) or arbitrarily long collection never gets reaped while
        // its dispatcher task is alive, and a crashed pod's orphan is still reaped
        // within StaleRunTimeoutMinutes (floor 5m, well above the 60s heartbeat).
        // The old "SbomScanTimeoutMinutes + headroom" stretch is deliberately GONE:
        // the timeout is now uncapped, so stretching the cutoff by it could overflow
        // TimeSpan and would disable orphan detection for unlimited scans.
        var staleMinutes = Math.Max(5, _options.StaleRunTimeoutMinutes);
        var cutoff = now - TimeSpan.FromMinutes(staleMinutes);

        // 1) Orphaned ad-hoc command jobs (StepLogStreamConsumer's PipelineIds).
        // The EF Core SQLite provider cannot translate DateTimeOffset
        // column-vs-parameter comparisons, so (mirroring
        // ReapStaleRunningScansAsync) the status filter runs in SQL and the age
        // filter is applied in memory over the small 'Running' candidate set —
        // portable across PostgreSQL (cluster) and SQLite (standby CLI).
        var runningJobs = await db.UpdateJobs
            .Where(j => j.Status == "Running")
            .ToListAsync(ct);

        var staleJobs = runningJobs
            .Where(j => (j.PipelineId == "adhoc-command" || j.PipelineId == "command")
                && j.StartedAt.HasValue
                && j.StartedAt.Value <= cutoff)
            .ToList();

        foreach (var job in staleJobs)
        {
            job.Status = "Failed";
            job.CompletedAt = now;
            job.FailureReason = $"Ad-hoc job orphaned/timed out after {staleMinutes} minutes without completing.";
        }

        // 2) Hosts stuck in 'Collecting' whose dispatcher task died with the pod.
        // Live dispatcher tasks heartbeat LastSbomCollectAttemptAt every 60s while
        // queued/running, so anything past the cutoff here is a genuine orphan.
        var collectingHosts = await db.Hosts
            .Where(h => h.Agent.LastSbomCollectStatus == SbomCollectStatuses.Collecting)
            .ToListAsync(ct);

        var stuckHosts = collectingHosts
            .Where(h => h.Agent.LastSbomCollectAttemptAt == null
                || h.Agent.LastSbomCollectAttemptAt.Value <= cutoff)
            .ToList();

        foreach (var host in stuckHosts)
        {
            host.Agent.LastSbomCollectStatus = SbomCollectStatuses.Failed;
            host.Agent.LastSbomCollectError = $"SBOM collection orphaned/timed out after {staleMinutes} minutes without completing.";
            host.Agent.LastSbomCollectAttemptAt = now;
        }

        if (staleJobs.Count == 0 && stuckHosts.Count == 0)
        {
            return (0, 0);
        }

        await db.SaveChangesAsync(ct);
        _logger.LogWarning(
            "Reaped {Jobs} orphaned ad-hoc command job(s) and {Hosts} stuck 'Collecting' SBOM status(es) (age cutoff: {Minutes}m).",
            staleJobs.Count, stuckHosts.Count, staleMinutes);

        // Best-effort SignalR broadcast so open job detail views converge to
        // 'Failed' without a manual refresh. Resolved optionally via GetService:
        // the standby CLI topology registers no SignalR hubs.
        if (staleJobs.Count > 0)
        {
            try
            {
                using var hubScope = _scopeFactory.CreateScope();
                var hubContext = hubScope.ServiceProvider.GetService<IHubContext<JobLogHub, IJobClient>>();
                if (hubContext is not null)
                {
                    foreach (var job in staleJobs)
                    {
                        _ = hubContext.Clients.Group(job.Id.ToString()).JobStatusChanged(job.Id, "Failed", job.FailureReason);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Best-effort JobStatusChanged broadcast for reaped ad-hoc jobs failed.");
            }
        }

        return (staleJobs.Count, stuckHosts.Count);
    }

    private async Task UpsertScanLeaseAsync(DateTimeOffset now, CancellationToken ct)
    {
        // Short, heartbeat-renewed TTL (NOT StaleRunTimeoutMinutes): an evicted pod
        // stops renewing and the lease expires within ScanLeaseTtlMinutes, so the
        // orphaned 'Running' run is reaped quickly instead of blocking new scans for
        // the full wall-clock ceiling.
        // Best effort: the `alreadyRunning` guard in StartScanAsync is the primary
        // duplicate-run gate; this only records contention for diagnostics.
        //
        // Deliberately runs in its OWN scope/DbContext. TryAcquireOrRenewScanLeaseAsync
        // saves through the context it is given (and detaches the staged lease row on a
        // lost insert race), so handing it the CALLER's context would put StartScanAsync's
        // unsaved SecurityScanRun in the same SaveChanges/transaction — a lost lease race
        // would roll the run back or detach it, and the returned response would carry a
        // run id that was never persisted.
        using var scope = _scopeFactory.CreateScope();
        var leaseDb = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        if (!await TryAcquireOrRenewScanLeaseAsync(leaseDb, HolderIdentifier, now, GetScanLeaseTtl(), ct))
        {
            _logger.LogDebug("Security scan lease is held by another replica; starting anyway.");
        }
    }

    /// <summary>
    /// Effective lease lifetime, clamped so a misconfigured (or zero) value can never
    /// produce a lease shorter than the heartbeat interval or an instantly-expiring lock.
    /// </summary>
    internal TimeSpan GetScanLeaseTtl() => GetScanLeaseTtl(_options);

    /// <summary>
    /// Static form of <see cref="GetScanLeaseTtl"/> so the scheduled-scan worker and
    /// the scan service always agree on the same lease lifetime.
    /// </summary>
    internal static TimeSpan GetScanLeaseTtl(SecurityAuditOptions options) =>
        TimeSpan.FromMinutes(Math.Max(2, options.ScanLeaseTtlMinutes));

    /// <summary>
    /// Effective heartbeat interval, clamped to at least 15s and to less than half the
    /// lease TTL so a single missed renewal cannot expire the lock.
    /// </summary>
    internal TimeSpan GetScanLeaseHeartbeatInterval()
    {
        var ttl = GetScanLeaseTtl();
        var maxSeconds = Math.Max(1, (int)(ttl.TotalSeconds / 2) - 1);
        var seconds = Math.Clamp(_options.ScanLeaseHeartbeatSeconds, 15, maxSeconds);
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// Claims the <see cref="ScanLockLeaseKey"/> lease when it is free/expired, or
    /// renews it when it is already held by <paramref name="holderIdentifier"/>.
    /// Returns false when another holder owns a live lease.
    /// </summary>
    /// <remarks>
    /// Dual-topology safe (architectural invariant 1): PostgreSQL takes a single
    /// atomic conditional UPDATE so two replicas can never both observe an expired
    /// row and acquire simultaneously. SQLite cannot translate a
    /// <see cref="DateTimeOffset"/> column-vs-parameter comparison inside a LINQ
    /// WHERE clause, so the expiry test is evaluated in memory instead.
    /// </remarks>
    internal static async Task<bool> TryAcquireOrRenewScanLeaseAsync(
        ControlPlaneDbContext db,
        string holderIdentifier,
        DateTimeOffset now,
        TimeSpan ttl,
        CancellationToken ct)
    {
        var expiresAt = now.Add(ttl);
        // The lease row this call stages, so the failure path below can detach
        // exactly that entry instead of wiping the caller's whole change tracker.
        ClusterLease? stagedLease = null;

        if (db.Database.IsNpgsql())
        {
            var updated = await db.ClusterLeases
                .Where(l => l.LeaseKey == ScanLockLeaseKey &&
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
                .AnyAsync(l => l.LeaseKey == ScanLockLeaseKey, ct);
            if (exists)
            {
                return false;
            }

            // First ever tick: insert the row. A concurrent inserter wins the unique
            // constraint and surfaces as DbUpdateException below.
            stagedLease = new ClusterLease
            {
                LeaseKey = ScanLockLeaseKey,
                HolderIdentifier = holderIdentifier,
                AcquiredAt = now,
                ExpiresAt = expiresAt
            };
            db.ClusterLeases.Add(stagedLease);
        }
        else
        {
            // SQLite / standby runner: compare expiry in memory (see remarks above).
            var lease = await db.ClusterLeases
                .FirstOrDefaultAsync(l => l.LeaseKey == ScanLockLeaseKey, ct);

            if (lease is not null && lease.ExpiresAt > now &&
                !string.Equals(lease.HolderIdentifier, holderIdentifier, StringComparison.Ordinal))
            {
                return false;
            }

            if (lease is null)
            {
                lease = new ClusterLease { LeaseKey = ScanLockLeaseKey };
                db.ClusterLeases.Add(lease);
            }

            lease.HolderIdentifier = holderIdentifier;
            lease.AcquiredAt = now;
            lease.ExpiresAt = expiresAt;
            stagedLease = lease;
        }

        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            // Lost the insert race against a concurrent replica. Detach ONLY the lease
            // row staged above — never ChangeTracker.Clear(): callers may hand this
            // helper a context they also have pending work on (StartScanAsync shares
            // one with its new SecurityScanRun), and Clear() would silently drop that
            // run, turning a successful start into an unpersisted row whose id then
            // aborts inside RunScanCoreAsync.
            if (stagedLease is not null)
            {
                db.Entry(stagedLease).State = EntityState.Detached;
            }

            return false;
        }
    }

    /// <summary>
    /// Extends a lease this holder already owns. Returns false when the lease is
    /// gone or has been taken over by another holder (in which case the scan keeps
    /// running but a later reaper pass may reclaim its row).
    /// </summary>
    internal static async Task<bool> RenewScanLeaseAsync(
        ControlPlaneDbContext db,
        string holderIdentifier,
        DateTimeOffset now,
        TimeSpan ttl,
        CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
        {
            var updated = await db.ClusterLeases
                .Where(l => l.LeaseKey == ScanLockLeaseKey && l.HolderIdentifier == holderIdentifier)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.ExpiresAt, now.Add(ttl)), ct);

            return updated > 0;
        }

        var lease = await db.ClusterLeases
            .FirstOrDefaultAsync(l => l.LeaseKey == ScanLockLeaseKey, ct);

        if (lease is null || !string.Equals(lease.HolderIdentifier, holderIdentifier, StringComparison.Ordinal))
        {
            return false;
        }

        lease.ExpiresAt = now.Add(ttl);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Renews the scan lease every <see cref="GetScanLeaseHeartbeatInterval"/> for as
    /// long as the scan runs. Each tick uses a FRESH DI scope/DbContext (the scan's own
    /// context is busy for most of the run and is not thread-safe). Transient database
    /// failures are logged and retried on the next tick — a blip must never cancel or
    /// fail the scan itself.
    /// </summary>
    private async Task RenewScanLeaseHeartbeatAsync(CancellationToken ct)
    {
        var interval = GetScanLeaseHeartbeatInterval();
        var ttl = GetScanLeaseTtl();

        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var hbDb = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
                    await RenewScanLeaseAsync(hbDb, HolderIdentifier, DateTimeOffset.UtcNow, ttl, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Security scan lease renewal failed; retrying in {Interval}s (the scan continues).",
                        interval.TotalSeconds);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown of the heartbeat.
        }
    }

    private async Task ReleaseScanLeaseAsync(ControlPlaneDbContext db)
    {
        try
        {
            await ReleaseScanLeaseAsync(db, HolderIdentifier, CancellationToken.None, _logger);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Best-effort release of security scan lease failed.");
        }
    }

    /// <summary>
    /// Drops the <see cref="ScanLockLeaseKey"/> lease, but only while it is still held by
    /// <paramref name="holderIdentifier"/>. Best effort; never throws.
    /// </summary>
    /// <remarks>
    /// The scheduled-scan worker needs this: it claims the lease BEFORE deciding whether to
    /// start, and must hand it back when <c>StartScanAsync</c> reports that another replica
    /// is already scanning. Leaving it claimed strands a short-TTL lock over a HEALTHY
    /// in-flight scan owned by someone else — that scan's heartbeat cannot renew a lease held
    /// by a different holder, so the every-tick reaper would later mark it Failed as
    /// 'Scan lease expired' once the TTL lapses.
    /// </remarks>
    internal static async Task ReleaseScanLeaseAsync(
        ControlPlaneDbContext db,
        string holderIdentifier,
        CancellationToken ct,
        ILogger? logger = null)
    {
        try
        {
            var lease = await db.ClusterLeases
                .FirstOrDefaultAsync(l => l.LeaseKey == ScanLockLeaseKey, ct);

            if (lease is not null && string.Equals(lease.HolderIdentifier, holderIdentifier, StringComparison.Ordinal))
            {
                db.ClusterLeases.Remove(lease);
                await db.SaveChangesAsync(ct);
            }
        }
        catch (Exception ex)
        {
            // Best effort only: the lease TTL bounds how long a stranded lock matters.
            logger?.LogDebug(ex, "Best-effort release of security scan lease failed.");
        }
    }

    /// <summary>
    /// Executes a previously created scan run: invokes the requested scanners, enriches
    /// raw findings (MSRC KB expansion, KEV, EPSS, NVD, composite risk score), merges
    /// findings by fingerprint, auto-resolves stale findings, stamps cached Cloudflare
    /// exposure, applies suppression rules, updates run statistics, and raises push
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

        // Keep the scan lease alive for as long as this run is active. Without this a
        // scan running past ScanLeaseTtlMinutes would look orphaned to a sibling
        // replica's reaper pass; conversely, a pod evicted mid-scan stops renewing and
        // the lease expires within the TTL so the orphan is reaped in <= TTL instead of
        // waiting out StaleRunTimeoutMinutes.
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeat = Task.Run(() => RenewScanLeaseHeartbeatAsync(heartbeatCts.Token));

        var rawFindings = new List<RawSecurityFinding>();
        var scannedByType = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var completedSourcesByAsset = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var failureSummaries = new List<string>();

        void Merge(ScannerOutput output, string defaultAssetType, ref int scannedCount)
        {
            rawFindings.AddRange(output.Findings);
            diagnostics.AddRange(output.Diagnostics);

            if (output.FailureSummaries is { Count: > 0 })
            {
                failureSummaries.AddRange(output.FailureSummaries);
            }

            // Per-asset detection sources that completed a full scan pass this run;
            // asset-scoped sources (trivy_sbom/trivy_k8s) only auto-resolve their own
            // findings when listed here, so failed/disabled passes never resolve them.
            if (output.CompletedSourcesByAsset is { Count: > 0 })
            {
                foreach (var (assetId, sources) in output.CompletedSourcesByAsset)
                {
                    if (!completedSourcesByAsset.TryGetValue(assetId, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        completedSourcesByAsset[assetId] = set;
                    }

                    foreach (var source in sources)
                    {
                        set.Add(source);
                    }
                }
            }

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
                // 'sbom' rides the host scanner (central trivy sbom pass); 'misconfigs'
                // rides the Kubernetes scanner (trivy k8s pass). Both keep the single
                // daily 'all' schedule (Q6=C) while allowing targeted manual runs.
                var includeHosts = run.Scope is "all" or "hosts" or "sbom";
                var includeK8s = run.Scope is "all" or "kubernetes" or "misconfigs";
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
                // Any per-asset failure summaries collected before the failure are
                // appended so the run records what broke, not just the first error.
                run.Error = Truncate(ComposeRunError(ex.Message, failureSummaries), 2000);
                run.CompletedAt = DateTimeOffset.UtcNow;
                run.DurationSeconds = (DateTime.UtcNow - started).TotalSeconds;
                await db.SaveChangesAsync(CancellationToken.None);
                return;
            }

            if (diagnostics.Count > 0)
            {
                _logger.LogInformation("Security scan {RunId} diagnostics: {Diagnostics}", runId, string.Join(" | ", diagnostics.Take(10)));
            }

            // Enrichment stage: MSRC KB expansion, CISA KEV, FIRST EPSS, NVD CVSS
            // fill-in, and composite risk scoring (all feeds degrade gracefully).
            var enrichment = scope.ServiceProvider.GetService<IVulnerabilityEnrichmentService>();
            if (enrichment is not null)
            {
                try
                {
                    rawFindings = await enrichment.EnrichAsync(rawFindings, settings, diagnostics, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Security scan {RunId} enrichment stage failed; persisting unenriched findings.", runId);
                    diagnostics.Add($"Enrichment stage failed: {ex.Message}");
                }
            }

            var (newFindings, upserted, autoResolved) = await PersistFindingsAsync(db, run, rawFindings, scannedByType, completedSourcesByAsset, settings, ct);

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

            // Persist the merged findings (and host scan stamps) BEFORE the exposure and
            // suppression stages: both query security_findings from the database, so
            // findings first discovered by this scan must already be committed or they
            // would be missed on the discovery run.
            await db.SaveChangesAsync(ct);

            // Phase 4: cached Cloudflare/Ingress exposure correlation for workload &
            // helm findings (+10 internet-facing risk modifier). Never runs the live
            // drift audit; only cached DNS + read-only ingress lists.
            if (run.Scope is "all" or "kubernetes" or "misconfigs")
            {
                var exposure = scope.ServiceProvider.GetService<ICloudflareExposureSnapshotService>();
                if (exposure is not null)
                {
                    try
                    {
                        await exposure.StampExposureAsync(ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Security scan {RunId} exposure correlation failed; continuing.", runId);
                        diagnostics.Add($"Exposure correlation failed: {ex.Message}");
                    }
                }
            }

            // Suppression rules (including KEV auto-resurface) applied post-persist.
            try
            {
                await ApplySuppressionRulesAsync(db, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Security scan {RunId} suppression evaluation failed; continuing.", runId);
            }

            run.Status = "Completed";
            run.CompletedAt = DateTimeOffset.UtcNow;
            run.DurationSeconds = (DateTime.UtcNow - started).TotalSeconds;
            run.FindingsNew = newFindings;
            run.FindingsTotal = upserted;

            // Partial host failures/timeouts: record a concise summary on the run so
            // operators can see which assets failed without digging through pod logs
            // (no schema change; run.Error is already surfaced by the scan APIs).
            if (failureSummaries.Count > 0)
            {
                run.Error = Truncate(string.Join(" | ", failureSummaries), 2000);
            }

            await db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "Security scan {RunId} completed in {Duration:F1}s: {Total} findings upserted, {New} new, {Resolved} auto-resolved.",
                runId, run.DurationSeconds ?? 0, upserted, newFindings, autoResolved);

            await NotifyNewCriticalFindingsAsync(db, run, settings, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancellation during the enrichment/persistence/notify stages (the
            // scanner stage handles it above): mark the run Failed instead of
            // leaving it 'Running' for the reaper.
            _logger.LogWarning("Security scan {RunId} was cancelled during enrichment/persistence.", runId);

            // Discard every pending entity mutation FIRST: the persistence stage may
            // have mutated or added SecurityFinding entities (and stamped hosts) that
            // were never committed, and flushing them alongside the terminal status
            // would commit a partial findings state for a cancelled run. Clear the
            // change tracker, then re-attach only the run row for the terminal write.
            db.ChangeTracker.Clear();

            var trackedRun = await db.SecurityScanRuns.FirstOrDefaultAsync(r => r.Id == runId);
            if (trackedRun is not null && trackedRun.Status == "Running")
            {
                trackedRun.Status = "Failed";
                trackedRun.Error = "Scan cancelled.";
                trackedRun.CompletedAt = DateTimeOffset.UtcNow;
                trackedRun.DurationSeconds = (DateTime.UtcNow - started).TotalSeconds;
                await db.SaveChangesAsync(CancellationToken.None);
            }
        }
        finally
        {
            // Stop the heartbeat BEFORE releasing the lease: a late tick could
            // otherwise resurrect a lease we just dropped.
            heartbeatCts.Cancel();
            try
            {
                await heartbeat;
            }
            catch (OperationCanceledException)
            {
                // Expected on cancellation.
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Security scan lease heartbeat faulted during shutdown.");
            }

            await ReleaseScanLeaseAsync(db);

            // Best-effort trivy scan-cache reclaim after every trivy-touching run:
            // `trivy clean --scan-cache` drops the ephemeral fanal/image extraction
            // artifacts that pushed the size-limited trivy-cache emptyDir past its
            // eviction limit (exitCode 137 on controlplane-api), while KEEPING the
            // vulnerability + Java DBs so the next run does not re-download them.
            // CancellationToken.None so cancelled/timed-out scans also reclaim the
            // space; skipped when trivy is unavailable or the scope never invoked it
            // ('appliances' runs OPNsense only).
            var touchedTrivy = run.Scope is "all" or "hosts" or "kubernetes" or "sbom" or "misconfigs";
            if (touchedTrivy && KubernetesVulnerabilityScanner.IsTrivyAvailableStatic(_options.TrivyPath))
            {
                await TrivyProcessHelper.CleanScanCacheAsync(
                    _options.TrivyPath, _options.TrivyCacheDir, _logger, CancellationToken.None);
            }

            // Reclaim this run's scan-scoped trivy scratch directory. Per-invocation
            // scopes already delete themselves on subprocess exit; this catches any
            // directory a timed-out/cancelled run left behind. Best effort only.
            try
            {
                TrivyProcessHelper.CleanupRunWorkDir(runId, _logger);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Best-effort trivy scratch cleanup for scan {RunId} failed.", runId);
            }
        }
    }

    /// <summary>
    /// Composes the run.Error text for a failed scan: the primary exception message
    /// plus any per-asset failure summaries collected from the scanners that ran
    /// before the failure.
    /// </summary>
    private static string ComposeRunError(string primary, IReadOnlyList<string> failureSummaries)
    {
        if (failureSummaries.Count == 0) return primary;
        return $"{primary} | Failed assets: {string.Join(" | ", failureSummaries)}";
    }

    private async Task<(int NewFindings, int Upserted, int AutoResolved)> PersistFindingsAsync(
        ControlPlaneDbContext db,
        SecurityScanRun run,
        IReadOnlyList<RawSecurityFinding> rawFindings,
        IReadOnlyDictionary<string, HashSet<string>> scannedByType,
        IReadOnlyDictionary<string, HashSet<string>>? completedSourcesByAsset,
        SecurityAuditSettings settings,
        CancellationToken ct)
    {
        var minRank = SeverityRank(settings.MinSeverityToReport);
        var now = DateTimeOffset.UtcNow;

        // An 'sbom'-scoped run only re-verifies the central trivy_sbom pass: restrict
        // auto-resolve to trivy_sbom findings so agent_native/osv findings from earlier
        // full scans are never silently resolved by a targeted SBOM-only run (the native
        // and OSV detectors did not run, so they cannot vouch for those findings).
        var restrictAutoResolveToSbom = string.Equals(run.Scope, "sbom", StringComparison.OrdinalIgnoreCase);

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
                }

                existing.CvssScore = raw.CvssScore ?? existing.CvssScore;

                existing.FixedVersion = raw.FixedVersion ?? existing.FixedVersion;
                existing.FixAvailable = existing.FixAvailable || raw.FixAvailable;
                existing.InstalledVersion = raw.InstalledVersion ?? existing.InstalledVersion;

                // Enrichment fields: KEV is sticky (a transient feed outage must not
                // clear it); scores/sources/timestamps refresh when enrichment ran.
                if (!string.IsNullOrWhiteSpace(raw.FindingType))
                {
                    existing.FindingType = raw.FindingType;
                }

                existing.IsKev = existing.IsKev || raw.IsKev;
                existing.KevDueDate = raw.KevDueDate ?? existing.KevDueDate;
                existing.EpssScore = raw.EpssScore ?? existing.EpssScore;
                existing.EpssPercentile = raw.EpssPercentile ?? existing.EpssPercentile;
                existing.CvssSource = raw.CvssSource ?? existing.CvssSource;

                if (raw.EnrichedAt.HasValue)
                {
                    existing.EnrichedAt = raw.EnrichedAt;
                }

                // Recompute the composite score from the MERGED (sticky) enrichment state
                // rather than copying raw.RiskScore: a transient KEV/EPSS feed outage or
                // an unexposed rescan must never drop the KEV floor, previously earned
                // scores, or a standing internet-facing modifier. The exposure stage
                // re-stamps +10 afterwards for findings matched this pass.
                existing.RiskScore = RecomputeFindingRiskScore(existing);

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
                MetadataJson = raw.MetadataJson,
                FindingType = string.IsNullOrWhiteSpace(raw.FindingType) ? SecurityFindingTypes.Vulnerability : raw.FindingType,
                IsKev = raw.IsKev,
                KevDueDate = raw.KevDueDate,
                EpssScore = raw.EpssScore,
                EpssPercentile = raw.EpssPercentile,
                RiskScore = raw.RiskScore,
                CvssSource = raw.CvssSource,
                EnrichedAt = raw.EnrichedAt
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
            var assetScanned = scannedByType.TryGetValue(finding.AssetType, out var scannedIds) &&
                               scannedIds.Contains(finding.AssetId);

            if (!CanAutoResolveFinding(
                    finding.Source,
                    finding.AssetId,
                    assetScanned,
                    deduped.ContainsKey(finding.Fingerprint),
                    completedSourcesByAsset,
                    restrictAutoResolveToSbom))
            {
                continue;
            }

            finding.Status = SecurityFindingStatuses.Resolved;
            finding.ResolvedAt = now;
            finding.IsNew = false;
            autoResolved++;
        }

        return (newFindings, deduped.Count, autoResolved);
    }

    /// <summary>
    /// Detection sources whose findings are only auto-resolved when that source
    /// completed a successful scan pass for the asset this run. Without this
    /// scoping, a failed/disabled `trivy sbom` or `trivy k8s` pass would silently
    /// resolve every open finding it never re-verified (the asset is still marked
    /// scanned by the host/cluster passes).
    /// </summary>
    internal static readonly IReadOnlySet<string> SourceScopedDetectionSources =
        new HashSet<string>(StringComparer.Ordinal) { "trivy_sbom", "trivy_k8s" };

    /// <summary>
    /// Pure auto-resolve decision: the asset must have been scanned, the fingerprint
    /// must be absent from this run's deduplicated results, and source-scoped
    /// detections (trivy_sbom/trivy_k8s) additionally require their source to be
    /// listed as completed for the asset. When <paramref name="restrictToSbomSources"/>
    /// is set ('sbom'-scoped runs), only trivy_sbom findings may auto-resolve: the
    /// native/OSV/image detectors did not run, so they cannot vouch for their findings.
    /// </summary>
    internal static bool CanAutoResolveFinding(
        string source,
        string assetId,
        bool assetScanned,
        bool fingerprintPresent,
        IReadOnlyDictionary<string, HashSet<string>>? completedSourcesByAsset,
        bool restrictToSbomSources = false)
    {
        if (!assetScanned || fingerprintPresent) return false;

        if (restrictToSbomSources && source != "trivy_sbom") return false;

        if (!SourceScopedDetectionSources.Contains(source)) return true;

        return completedSourcesByAsset is not null &&
               completedSourcesByAsset.TryGetValue(assetId, out var completed) &&
               completed.Contains(source);
    }

    /// <summary>
    /// Recomputes a persisted finding's composite risk score from its merged entity
    /// state (sticky KEV/EPSS/CVSS/fix data + standing internet-facing stamp).
    /// </summary>
    internal static int RecomputeFindingRiskScore(SecurityFinding finding) =>
        VulnerabilityEnrichmentService.ComputeRiskScore(
            finding.CvssScore,
            finding.Severity,
            finding.EpssScore,
            finding.IsKev,
            finding.FixAvailable,
            finding.IsInternetFacing);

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
                        (f.Severity == SecuritySeverity.Critical || f.Severity == SecuritySeverity.High || f.IsKev))
            .ToListAsync(ct);

        if (allNewCriticalHigh.Count == 0) return;

        var totalNew = allNewCriticalHigh.Count;
        var criticalHigh = allNewCriticalHigh
            .OrderByDescending(f => f.IsKev)
            .ThenByDescending(f => SecuritySeverity.Rank(f.Severity))
            .ThenByDescending(f => f.LastSeenAt)
            .Take(5)
            .ToList();

        var summary = string.Join(", ", criticalHigh
            .Select(f => $"{(f.IsKev ? "KEV " : string.Empty)}{f.Severity}: {f.CveId ?? f.AdvisoryId ?? f.Title} on {f.AssetName}")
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
        return normalized is "hosts" or "kubernetes" or "appliances" or "sbom" or "misconfigs"
            ? normalized
            : "all";
    }

    internal static int SeverityRank(string severity) => SecuritySeverity.Rank(severity);

    /// <summary>
    /// Resolves the effective expiry for a suppression-rule update:
    /// ClearExpiresAt=true clears the current expiry; an explicit ExpiresAt sets it;
    /// otherwise the current value is preserved. Pure function exposed for unit tests.
    /// </summary>
    internal static DateTimeOffset? ResolveSuppressionExpiry(DateTimeOffset? current, UpdateSuppressionRuleRequest request)
    {
        if (request.ClearExpiresAt == true) return null;
        return request.ExpiresAt ?? current;
    }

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

    internal static SecuritySuppressionRuleDto ToDto(SecuritySuppressionRule rule) => new(
        rule.Id,
        rule.MatchType,
        rule.MatchValue,
        rule.AssetId,
        rule.Reason,
        rule.CreatedBy,
        rule.CreatedAt,
        rule.ExpiresAt,
        rule.IsActive);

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
        f.IsNew,
        FindingType: f.FindingType,
        IsKev: f.IsKev,
        KevDueDate: f.KevDueDate,
        EpssScore: f.EpssScore,
        EpssPercentile: f.EpssPercentile,
        RiskScore: f.RiskScore,
        CvssSource: f.CvssSource,
        EnrichedAt: f.EnrichedAt,
        IsInternetFacing: f.IsInternetFacing,
        ExposedHostnames: DeserializeHostnames(f.ExposedHostnamesJson),
        SuppressedByRuleId: f.SuppressedByRuleId,
        SuppressionReason: f.SuppressionReason,
        MetadataJson: f.MetadataJson);

    internal static List<string>? DeserializeHostnames(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json);
        }
        catch
        {
            return null;
        }
    }

    private static string Truncate(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) || value.Length <= max ? value ?? string.Empty : value[..max];
}