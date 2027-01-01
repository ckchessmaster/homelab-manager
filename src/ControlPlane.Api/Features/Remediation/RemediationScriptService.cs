using System.Text.Json;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Features.Remediation;

/// <summary>409 — state conflict (wrong run status, SHA-256 mismatch, nothing to retry/cancel).</summary>
public class RemediationConflictException : Exception
{
    public RemediationConflictException(string message) : base(message) { }
}

/// <summary>403 — role insufficient for this action (e.g. Operator approving a runElevated run).</summary>
public class RemediationAuthorizationException : Exception
{
    public RemediationAuthorizationException(string message) : base(message) { }
}

/// <summary>
/// Auth-health classification shared by staging order, pre-dispatch checks, and
/// the CVE affected-hosts projection: a host is unhealthy when its per-host
/// token was revoked, the WS/HTTP credentials disagree, or the last HTTP upload
/// was rejected with 401. Remediation hint: inspect via get_host_auth_health and
/// rotate the per-host token — a revoked host is NEVER downgraded to legacy GUID auth.
/// </summary>
public static class RemediationAuthHealth
{
    public const string AuthFailedHint =
        "Host agent auth is unhealthy (revoked token, credential mismatch, or HTTP 401 uploads). " +
        "Inspect via get_host_auth_health and rotate the per-host token if revoked or mismatched; " +
        "never downgrade a revoked host to legacy GUID auth.";

    public static bool IsUnhealthy(HostEntity host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return IsUnhealthy(host.Agent);
    }

    public static bool IsUnhealthy(AgentState agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return agent.AgentTokenRevokedAt is not null
               || agent.AuthMismatchDetected
               || agent.LastHttpUploadStatus == 401;
    }
}

public interface IRemediationScriptService
{
    Task<StageScriptRunResponse> StageRunAsync(StageScriptRunRequest request, string createdBy, CancellationToken ct = default);

    Task<ScriptRunDetailDto> ApproveRunAsync(
        Guid runId,
        string expectedSha256,
        string approvedBy,
        bool callerIsAdmin,
        CancellationToken ct = default);

    Task<ScriptRunDetailDto> CancelRunAsync(Guid runId, string? reason, string cancelledBy, CancellationToken ct = default);

    Task<StageScriptRunResponse> StageRetryFailedHostsAsync(Guid runId, string? title, string createdBy, CancellationToken ct = default);

    Task<PagedScriptRunsDto> ListRunsAsync(ScriptRunListFilter filter, CancellationToken ct = default);

    Task<ScriptRunDetailDto?> GetRunAsync(Guid runId, CancellationToken ct = default);

    Task<int> GetPendingApprovalCountAsync(CancellationToken ct = default);
}

public record ScriptRunListFilter
{
    public string? Status { get; init; }
    public string? OsType { get; init; }
    public Guid? HostId { get; init; }
    public string? CveId { get; init; }
    public Guid? FindingId { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 25;
}

/// <summary>
/// Core domain service for multi-host remediation script runs: validation,
/// immutable staging (PendingApproval + SHA-256), RBAC-gated approval
/// (Admin when runElevated), cancellation with CANCEL_COMMAND routing,
/// retry-failed-hosts child runs, and list/detail queries.
///
/// Staged runs NEVER execute directly — the execution dispatcher only starts
/// from the Approved state, and approval verifies the caller presents the
/// exact staged digest. Linked finding/CVE ids are persisted as JSON string
/// columns (dual-topology invariant: no provider-specific jsonb).
/// </summary>
public class RemediationScriptService : IRemediationScriptService
{
    private static readonly JsonSerializerOptions LinkedIdsJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Non-blocking secret-pattern scan on staged script bodies (warnings only — never persisted, never echoed).</summary>
    private static readonly (string Pattern, string Label)[] SecretPatterns =
    [
        ("Bearer ", "bearer token"),
        ("-----BEGIN", "PEM private key block"),
        ("PRIVATE KEY-----", "PEM private key footer"),
        ("Password=", "inline Password= assignment"),
        ("cpat_", "per-host agent token (cpat_)"),
        ("AKIA", "AWS access key id (AKIA...)"),
    ];

    private readonly ControlPlaneDbContext _db;
    private readonly IAgentCommandExecutor _commandExecutor;
    private readonly IRemediationExecutionDispatcher _dispatcher;
    private readonly AgentConnectionManager? _connectionManager;

    public RemediationScriptService(
        ControlPlaneDbContext db,
        IAgentCommandExecutor commandExecutor,
        IRemediationExecutionDispatcher dispatcher,
        AgentConnectionManager? connectionManager = null)
    {
        _db = db;
        _commandExecutor = commandExecutor;
        _dispatcher = dispatcher;
        _connectionManager = connectionManager;
    }

    // ------------------------------------------------------------------
    // Staging
    // ------------------------------------------------------------------

    public async Task<StageScriptRunResponse> StageRunAsync(StageScriptRunRequest request, string createdBy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        ValidateCommon(request);

        var (normalizedScript, sha256) = RemediationScriptNormalizer.NormalizeAndHash(request.ScriptBody, request.OsType);

        var targetHosts = await ResolveTargetHostsAsync(request, ct);

        var (canaryHost, orderedHosts) = OrderTargets(targetHosts, request);

        var run = new ScriptRun
        {
            Title = request.Title.Trim(),
            Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
            OsType = request.OsType,
            Shell = request.Shell.ToLowerInvariant(),
            ScriptBody = normalizedScript,
            ScriptSha256 = sha256,
            RunElevated = request.RunElevated,
            TimeoutSeconds = request.TimeoutSeconds,
            MaxConcurrency = request.MaxConcurrency,
            CanaryFirst = request.CanaryFirst,
            CanaryHostId = request.CanaryHostId,
            StopOnFailureThreshold = request.StopOnFailureThreshold,
            TriggerPostScan = request.TriggerPostScan,
            Status = ScriptRunStatuses.PendingApproval,
            CreatedBy = string.IsNullOrWhiteSpace(createdBy) ? "Unknown" : createdBy,
            LinkedFindingIdsJson = SerializeIds(request.FindingIds),
            LinkedCveIdsJson = SerializeStrings(request.CveIds),
        };

        var order = 0;
        foreach (var host in orderedHosts)
        {
            run.Hosts.Add(new ScriptRunHost
            {
                HostId = host.Id,
                HostnameSnapshot = host.Hostname,
                OsTypeSnapshot = run.OsType,
                IsCanary = canaryHost is not null && host.Id == canaryHost.Id,
                ExecutionOrder = order++,
                Status = ScriptRunHostStatuses.Pending,
            });
        }

        _db.ScriptRuns.Add(run);
        await _db.SaveChangesAsync(ct);

        var secretWarnings = ScanForSecretPatterns(request.ScriptBody);
        var approvalNotice = BuildApprovalNotice(run);
        var detail = ToDetailDto(run, includeScript: true);

        return new StageScriptRunResponse(detail, secretWarnings, approvalNotice, ServiceIdentityNotice);
    }

    public async Task<StageScriptRunResponse> StageRetryFailedHostsAsync(Guid runId, string? title, string createdBy, CancellationToken ct = default)
    {
        var source = await _db.ScriptRuns
            .Include(r => r.Hosts)
            .FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (source is null)
        {
            throw new KeyNotFoundException($"Script run '{runId}' not found.");
        }

        var retryableHostIds = source.Hosts
            .Where(h => h.Status is ScriptRunHostStatuses.Failed
                or ScriptRunHostStatuses.TimedOut
                or ScriptRunHostStatuses.Offline
                or ScriptRunHostStatuses.AuthFailed)
            .Select(h => h.HostId)
            .Distinct()
            .ToList();

        if (retryableHostIds.Count == 0)
        {
            throw new RemediationConflictException(
                $"Script run '{runId}' has no failed, timed-out, offline, or auth-failed hosts to retry.");
        }

        var response = await StageRunAsync(new StageScriptRunRequest
        {
            Title = string.IsNullOrWhiteSpace(title) ? $"{source.Title} (retry)" : title.Trim(),
            Description = source.Description,
            OsType = source.OsType,
            Shell = source.Shell,
            ScriptBody = source.ScriptBody,
            HostIds = retryableHostIds,
            RunElevated = source.RunElevated,
            TimeoutSeconds = source.TimeoutSeconds,
            MaxConcurrency = source.MaxConcurrency,
            CanaryFirst = source.CanaryFirst,
            StopOnFailureThreshold = source.StopOnFailureThreshold,
            TriggerPostScan = source.TriggerPostScan,
        }, createdBy, ct);

        // Link the child run to its parent (approval gate is preserved: the child
        // is PendingApproval like any other staged run).
        var child = await _db.ScriptRuns.FirstOrDefaultAsync(r => r.Id == response.Run.Run.Id, ct);
        if (child is not null && child.ParentRunId is null)
        {
            child.ParentRunId = source.Id;
            await _db.SaveChangesAsync(ct);
            response = response with { Run = ToDetailDto(child, includeScript: true) };
        }

        return response;
    }

    // ------------------------------------------------------------------
    // Approval / cancellation
    // ------------------------------------------------------------------

    public async Task<ScriptRunDetailDto> ApproveRunAsync(
        Guid runId,
        string expectedSha256,
        string approvedBy,
        bool callerIsAdmin,
        CancellationToken ct = default)
    {
        var run = await _db.ScriptRuns
            .Include(r => r.Hosts)
            .FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null)
        {
            throw new KeyNotFoundException($"Script run '{runId}' not found.");
        }

        if (run.Status != ScriptRunStatuses.PendingApproval)
        {
            throw new RemediationConflictException(
                $"Script run '{runId}' is '{run.Status}' and can only be approved from 'PendingApproval'.");
        }

        // RBAC: elevated runs require Admin (v1 executes under the agent service
        // account regardless; runElevated is the audit/risk discriminator).
        if (run.RunElevated && !callerIsAdmin)
        {
            throw new RemediationAuthorizationException(
                "Approving an elevated (runElevated=true) remediation run requires the Admin role. " +
                "Note: in v1 ALL remediation scripts execute under the agent service account (LocalSystem / root).");
        }

        // Immutable-digest verification: approval MUST present the exact staged
        // SHA-256. Missing or mismatched digests fail closed (409).
        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            throw new RemediationConflictException(
                "Approval requires the expected SHA-256 digest of the staged script (fail-closed).");
        }

        if (!string.Equals(expectedSha256.Trim(), run.ScriptSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new RemediationConflictException(
                $"SHA-256 mismatch: approval digest '{expectedSha256.Trim()}' does not match the staged digest '{run.ScriptSha256}'. " +
                "The script may have been altered after staging; re-stage and re-approve.");
        }

        run.Status = ScriptRunStatuses.Approved;
        run.ApprovedBy = string.IsNullOrWhiteSpace(approvedBy) ? "Unknown" : approvedBy;
        run.ApprovedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        // Hand off to the execution dispatcher (canary-first, bounded concurrency,
        // per-host leases, AuthFailed/Offline pre-checks).
        _dispatcher.Enqueue(run.Id);

        return ToDetailDto(run, includeScript: true);
    }

    public async Task<ScriptRunDetailDto> CancelRunAsync(Guid runId, string? reason, string cancelledBy, CancellationToken ct = default)
    {
        var run = await _db.ScriptRuns
            .Include(r => r.Hosts)
            .FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null)
        {
            throw new KeyNotFoundException($"Script run '{runId}' not found.");
        }

        if (run.Status is not (ScriptRunStatuses.PendingApproval or ScriptRunStatuses.Approved or ScriptRunStatuses.Running))
        {
            throw new RemediationConflictException(
                $"Script run '{runId}' is '{run.Status}' and cannot be cancelled (terminal state).");
        }

        var now = DateTimeOffset.UtcNow;
        run.Status = ScriptRunStatuses.Cancelled;
        run.CancelledBy = string.IsNullOrWhiteSpace(cancelledBy) ? "Unknown" : cancelledBy;
        run.CancelledAt = now;
        run.CancelReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

        foreach (var host in run.Hosts)
        {
            if (host.Status is ScriptRunHostStatuses.Pending or ScriptRunHostStatuses.Running)
            {
                // Running hosts: route CANCEL_COMMAND so the agent kills the FULL
                // process tree (cross-replica safe). Delivery failures are logged
                // but never block the persisted cancel (the UI converges anyway).
                if (host.Status == ScriptRunHostStatuses.Running)
                {
                    try
                    {
                        await _commandExecutor.CancelCommandAsync(host.HostId, host.AgentJobId, "remediation_script", ct);
                    }
                    catch (Exception)
                    {
                        // Best-effort: the persisted Cancelled state is authoritative.
                    }
                }

                host.Status = ScriptRunHostStatuses.Cancelled;
                host.CompletedAt ??= now;
            }
        }

        await _db.SaveChangesAsync(ct);

        // Abort the local execution loop (if this pod hosts the run).
        _dispatcher.RequestCancel(runId);

        return ToDetailDto(run, includeScript: true);
    }

    // ------------------------------------------------------------------
    // Queries
    // ------------------------------------------------------------------

    public async Task<ScriptRunDetailDto?> GetRunAsync(Guid runId, CancellationToken ct = default)
    {
        var run = await _db.ScriptRuns
            .Include(r => r.Hosts)
            .FirstOrDefaultAsync(r => r.Id == runId, ct);

        return run is null ? null : ToDetailDto(run, includeScript: true);
    }

    public async Task<PagedScriptRunsDto> ListRunsAsync(ScriptRunListFilter filter, CancellationToken ct = default)
    {
        var page = Math.Max(1, filter.Page);
        var pageSize = Math.Clamp(filter.PageSize, 1, 200);

        // SQL-portable filters only (status/osType equality + host existence).
        // cveId/findingId filters live in JSON columns and are applied in memory
        // below — remediation runs are operator-created and low-volume, so the
        // candidate set stays small. (SQLite cannot ORDER BY DateTimeOffset —
        // dual-topology invariant — so ordering/paging happen in memory.)
        var query = _db.ScriptRuns.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(filter.Status))
        {
            var status = filter.Status.Trim();
            query = query.Where(r => r.Status == status);
        }

        if (!string.IsNullOrWhiteSpace(filter.OsType))
        {
            var osType = filter.OsType.Trim().ToLowerInvariant();
            query = query.Where(r => r.OsType == osType);
        }

        if (filter.HostId is { } hostId)
        {
            query = query.Where(r => r.Hosts.Any(h => h.HostId == hostId));
        }

        var candidates = await query.ToListAsync(ct);

        // Linked-id projections for in-memory filtering.
        var linkedFindings = candidates
            .ToDictionary(r => r.Id, r => DeserializeGuids(r.LinkedFindingIdsJson));
        var linkedCves = candidates
            .ToDictionary(r => r.Id, r => DeserializeStrings(r.LinkedCveIdsJson));

        IEnumerable<ScriptRun> filtered = candidates;

        if (filter.FindingId is { } findingId)
        {
            filtered = filtered.Where(r => linkedFindings[r.Id].Contains(findingId));
        }

        if (!string.IsNullOrWhiteSpace(filter.CveId))
        {
            var cve = filter.CveId.Trim();
            filtered = filtered.Where(r => linkedCves[r.Id].Any(
                existing => string.Equals(existing, cve, StringComparison.OrdinalIgnoreCase)));
        }

        var ordered = filtered
            .OrderByDescending(r => r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .ToList();

        var totalCount = ordered.Count;
        var pageItems = ordered.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        // Per-run host status counts for the page (single bounded query).
        var pageRunIds = pageItems.Select(r => r.Id).ToList();
        var hostStatusRows = await _db.ScriptRunHosts
            .AsNoTracking()
            .Where(h => pageRunIds.Contains(h.ScriptRunId))
            .Select(h => new { h.ScriptRunId, h.Status })
            .ToListAsync(ct);

        var statusesByRun = hostStatusRows
            .GroupBy(h => h.ScriptRunId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Status).ToList());

        var items = pageItems.Select(r =>
        {
            statusesByRun.TryGetValue(r.Id, out var hostStatuses);
            return ToSummaryDto(r, hostStatuses);
        }).ToList();

        var pendingApprovalCount = await _db.ScriptRuns
            .AsNoTracking()
            .CountAsync(s => s.Status == ScriptRunStatuses.PendingApproval, ct);

        return new PagedScriptRunsDto(items, totalCount, page, pageSize, pendingApprovalCount);
    }

    public async Task<int> GetPendingApprovalCountAsync(CancellationToken ct = default) =>
        await _db.ScriptRuns
            .AsNoTracking()
            .CountAsync(r => r.Status == ScriptRunStatuses.PendingApproval, ct);

    // ------------------------------------------------------------------
    // Validation / resolution helpers
    // ------------------------------------------------------------------

    internal static void ValidateCommon(StageScriptRunRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Title))
        {
            throw new ArgumentException("Title is required.");
        }

        if (request.Title.Length > 200)
        {
            throw new ArgumentException("Title must be 200 characters or fewer.");
        }

        if (request.Description is { Length: > 2000 })
        {
            throw new ArgumentException("Description must be 2000 characters or fewer.");
        }

        var osType = (request.OsType ?? string.Empty).Trim().ToLowerInvariant();
        if (osType is not ("windows" or "linux"))
        {
            throw new ArgumentException("OsType must be 'windows' or 'linux'.");
        }

        if (!ScriptRunShells.IsValid(osType, request.Shell))
        {
            throw new ArgumentException(
                $"Shell '{request.Shell}' is not valid for {osType} (expected: {string.Join(", ", ScriptRunShells.ShellsByOsType[osType])}).");
        }

        if (string.IsNullOrWhiteSpace(request.ScriptBody))
        {
            throw new ArgumentException("Script body is required.");
        }

        if (RemediationScriptNormalizer.MaxScriptBodyBytes > 0 &&
            System.Text.Encoding.UTF8.GetByteCount(request.ScriptBody) > RemediationScriptNormalizer.MaxScriptBodyBytes)
        {
            throw new ArgumentException(
                $"Script body exceeds the {RemediationScriptNormalizer.MaxScriptBodyBytes / 1024} KiB limit.");
        }

        if (request.TimeoutSeconds is < 10 or > 3600)
        {
            throw new ArgumentException("TimeoutSeconds must be between 10 and 3600.");
        }

        if (request.MaxConcurrency is < 1 or > 10)
        {
            throw new ArgumentException("MaxConcurrency must be between 1 and 10.");
        }

        if (request.StopOnFailureThreshold < 1)
        {
            throw new ArgumentException("StopOnFailureThreshold must be at least 1.");
        }
    }

    /// <summary>
    /// Resolves the immutable target snapshot: union of explicit host ids,
    /// finding-linked hosts, and CVE-linked hosts; when NO selector is given,
    /// every host whose OsFamily matches the run's OsType. Unknown ids and
    /// mixed-OS targets are rejected with grouped diagnostics.
    /// </summary>
    private async Task<List<HostEntity>> ResolveTargetHostsAsync(StageScriptRunRequest request, CancellationToken ct)
    {
        var osType = request.OsType.Trim().ToLowerInvariant();
        var candidateIds = new HashSet<Guid>();

        if (request.HostIds is { Count: > 0 })
        {
            foreach (var id in request.HostIds)
            {
                candidateIds.Add(id);
            }
        }

        if (request.FindingIds is { Count: > 0 })
        {
            var findingRows = await _db.SecurityFindings
                .AsNoTracking()
                .Where(f => request.FindingIds.Contains(f.Id))
                .Select(f => new { f.Id, f.AssetType, f.AssetId })
                .ToListAsync(ct);

            var foundIds = findingRows.Select(f => f.Id).ToHashSet();
            var missing = request.FindingIds.Where(id => !foundIds.Contains(id)).ToList();
            if (missing.Count > 0)
            {
                throw new ArgumentException($"Unknown security finding ids: {string.Join(", ", missing.Take(10))}.");
            }

            foreach (var row in findingRows.Where(f => f.AssetType == "host"))
            {
                if (Guid.TryParse(row.AssetId, out var parsed))
                {
                    candidateIds.Add(parsed);
                }
            }
        }

        if (request.CveIds is { Count: > 0 })
        {
            var normalizedCves = request.CveIds
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (normalizedCves.Count > 0)
            {
                // SQL-side case-insensitive IN filter (lower() is portable
                // across PostgreSQL/SQLite; EF cannot rely on column collations).
                var lowerCves = normalizedCves.Select(c => c.ToLowerInvariant()).ToList();
                var cveRows = await _db.SecurityFindings
                    .AsNoTracking()
                    .Where(f => f.AssetType == "host" && f.CveId != null && lowerCves.Contains(f.CveId.ToLower()))
                    .Select(f => new { f.CveId, f.AssetId })
                    .ToListAsync(ct);

                foreach (var cve in normalizedCves)
                {
                    var matched = cveRows.Where(r =>
                        string.Equals(r.CveId, cve, StringComparison.OrdinalIgnoreCase) &&
                        Guid.TryParse(r.AssetId, out _)).ToList();

                    if (matched.Count == 0)
                    {
                        throw new ArgumentException(
                            $"CVE '{cve}' has no open host findings; nothing to remediate.");
                    }

                    foreach (var row in matched)
                    {
                        if (Guid.TryParse(row.AssetId, out var parsed))
                        {
                            candidateIds.Add(parsed);
                        }
                    }
                }
            }
        }

        var hasExplicitSelector = (request.HostIds?.Count ?? 0) > 0
                                  || (request.FindingIds?.Count ?? 0) > 0
                                  || (request.CveIds?.Count ?? 0) > 0;

        List<HostEntity> hosts;
        if (hasExplicitSelector)
        {
            hosts = await _db.Hosts
                .Where(h => candidateIds.Contains(h.Id))
                .ToListAsync(ct);

            var foundIds = hosts.Select(h => h.Id).ToHashSet();
            var missingIds = candidateIds.Where(id => !foundIds.Contains(id)).ToList();
            if (missingIds.Count > 0)
            {
                throw new ArgumentException($"Unknown host ids: {string.Join(", ", missingIds.Take(10))}.");
            }
        }
        else
        {
            // osType filter: every host of the target OS.
            var allHosts = await _db.Hosts.ToListAsync(ct);
            hosts = allHosts.Where(h => OsFamilyMatches(h.OsFamily, osType)).ToList();
        }

        if (hosts.Count == 0)
        {
            throw new ArgumentException($"No hosts matched the target selection for osType '{osType}'.");
        }

        // Fail closed on mixed-OS or mismatched targets.
        var mismatches = hosts
            .Where(h => !OsFamilyMatches(h.OsFamily, osType))
            .GroupBy(h => h.OsFamily)
            .Select(g => $"{g.Key}: {string.Join(", ", g.Select(h => h.Hostname).Take(10))}")
            .ToList();
        if (mismatches.Count > 0)
        {
            throw new ArgumentException(
                $"Target set mixes operating systems — this run targets '{osType}' but these hosts do not match ({string.Join("; ", mismatches)}).");
        }

        if (request.CanaryHostId is { } canaryId && !hosts.Any(h => h.Id == canaryId))
        {
            throw new ArgumentException("CanaryHostId must be inside the resolved target set.");
        }

        return hosts;
    }

    /// <summary>
    /// Deterministic rollout ordering: canary first (explicit, else the first
    /// auth-healthy + online host by hostname ordinal), then the remainder by
    /// hostname ordinal. IsCanary is only set for multi-host canary-first runs.
    /// </summary>
    private (HostEntity? Canary, List<HostEntity> Ordered) OrderTargets(List<HostEntity> hosts, StageScriptRunRequest request)
    {
        var osType = request.OsType.Trim().ToLowerInvariant();
        var byHostname = hosts
            .OrderBy(h => h.Hostname, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!request.CanaryFirst || byHostname.Count <= 1)
        {
            return (null, byHostname);
        }

        var canary = request.CanaryHostId is { } explicitId
            ? byHostname.First(h => h.Id == explicitId)
            : byHostname
                .OrderBy(h => RemediationAuthHealth.IsUnhealthy(h) ? 1 : 0)
                .ThenBy(h => _connectionManager?.IsOnline(h.Id) == false ? 1 : 0)
                .ThenBy(h => h.Hostname, StringComparer.OrdinalIgnoreCase)
                .First();

        var ordered = new List<HostEntity>(byHostname.Count) { canary };
        ordered.AddRange(byHostname.Where(h => h.Id != canary.Id));
        return (canary, ordered);
    }

    internal static bool OsFamilyMatches(string? osFamily, string osType)
    {
        if (string.IsNullOrWhiteSpace(osFamily))
        {
            return false;
        }

        return osFamily.Equals(osType, StringComparison.OrdinalIgnoreCase)
               || osFamily.StartsWith(osType + "_", StringComparison.OrdinalIgnoreCase)
               || osFamily.StartsWith(osType + "-", StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    // Mapping helpers
    // ------------------------------------------------------------------

    internal const string ServiceIdentityNotice =
        "v1 executes every remediation script under the controlplane-agent service account " +
        "(LocalSystem on Windows / root on Linux). runElevated=false requires Operator approval " +
        "but does NOT drop OS privileges in v1 — OS privilege-drop sandboxing is deferred to v2.";

    internal static string BuildApprovalNotice(ScriptRun run)
    {
        var role = run.RunElevated ? "Admin" : "Operator";
        return "This run will NOT execute until a human approves it with the exact SHA-256 digest " +
               $"'{run.ScriptSha256}'. Approval requires the {role} role" +
               (run.RunElevated ? " (elevated run)." : ".");
    }

    internal static IReadOnlyList<string> ScanForSecretPatterns(string scriptBody)
    {
        var warnings = new List<string>();
        foreach (var (pattern, label) in SecretPatterns)
        {
            if (scriptBody.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"Script body contains a possible {label} — remove inline secrets from remediation scripts; " +
                            "the digest and logs must never carry credentials.");
            }
        }

        return warnings;
    }

    internal static string? SerializeIds(IEnumerable<Guid>? ids)
    {
        var list = ids?.Distinct().ToList();
        return list is null or { Count: 0 } ? null : JsonSerializer.Serialize(list, LinkedIdsJsonOptions);
    }

    internal static string? SerializeStrings(IEnumerable<string>? values)
    {
        var list = values?
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return list is null or { Count: 0 } ? null : JsonSerializer.Serialize(list, LinkedIdsJsonOptions);
    }

    internal static List<Guid> DeserializeGuids(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<Guid>>(json, LinkedIdsJsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static List<string> DeserializeStrings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, LinkedIdsJsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Maps a run to its list/detail summary. <paramref name="hostStatuses"/>
    /// overrides the host-status source (the list path loads bare status
    /// projections for the whole page in one bounded query instead of
    /// materializing every host row).
    /// </summary>
    internal ScriptRunSummaryDto ToSummaryDto(ScriptRun run, IReadOnlyList<string>? hostStatuses = null)
    {
        var statuses = hostStatuses ?? run.Hosts.Select(h => h.Status).ToList();

        int Count(string status) => statuses.Count(s => s == status);

        return new ScriptRunSummaryDto(
            Id: run.Id,
            Title: run.Title,
            Description: run.Description,
            OsType: run.OsType,
            Shell: run.Shell,
            ScriptSha256: run.ScriptSha256,
            RunElevated: run.RunElevated,
            Status: run.Status,
            TotalHosts: statuses.Count,
            SucceededHosts: Count(ScriptRunHostStatuses.Succeeded),
            FailedHosts: Count(ScriptRunHostStatuses.Failed),
            PendingHosts: Count(ScriptRunHostStatuses.Pending),
            RunningHosts: Count(ScriptRunHostStatuses.Running),
            OfflineHosts: Count(ScriptRunHostStatuses.Offline),
            AuthFailedHosts: Count(ScriptRunHostStatuses.AuthFailed),
            TimedOutHosts: Count(ScriptRunHostStatuses.TimedOut),
            CancelledHosts: Count(ScriptRunHostStatuses.Cancelled),
            TimeoutSeconds: run.TimeoutSeconds,
            MaxConcurrency: run.MaxConcurrency,
            CanaryFirst: run.CanaryFirst,
            CanaryHostId: run.CanaryHostId,
            StopOnFailureThreshold: run.StopOnFailureThreshold,
            TriggerPostScan: run.TriggerPostScan,
            ParentRunId: run.ParentRunId,
            CreatedBy: run.CreatedBy,
            ApprovedBy: run.ApprovedBy,
            ApprovedAt: run.ApprovedAt,
            CancelledBy: run.CancelledBy,
            CancelledAt: run.CancelledAt,
            CancelReason: run.CancelReason,
            LinkedFindingIds: DeserializeGuids(run.LinkedFindingIdsJson),
            LinkedCveIds: DeserializeStrings(run.LinkedCveIdsJson),
            CreatedAt: run.CreatedAt,
            StartedAt: run.StartedAt,
            CompletedAt: run.CompletedAt);
    }

    internal ScriptRunDetailDto ToDetailDto(ScriptRun run, bool includeScript)
    {
        var summary = ToSummaryDto(run);
        var hosts = run.Hosts
            .OrderBy(h => h.ExecutionOrder)
            .ThenBy(h => h.HostnameSnapshot, StringComparer.OrdinalIgnoreCase)
            .Select(ToHostDto)
            .ToList();

        return new ScriptRunDetailDto(summary, includeScript ? run.ScriptBody : string.Empty, hosts);
    }

    internal static ScriptRunHostDto ToHostDto(ScriptRunHost h) => new(
        Id: h.Id,
        HostId: h.HostId,
        HostnameSnapshot: h.HostnameSnapshot,
        OsTypeSnapshot: h.OsTypeSnapshot,
        IsCanary: h.IsCanary,
        ExecutionOrder: h.ExecutionOrder,
        Status: h.Status,
        ExitCode: h.ExitCode,
        DurationMs: h.DurationMs,
        AgentJobId: h.AgentJobId,
        Stdout: h.Stdout,
        Stderr: h.Stderr,
        StdoutTruncated: h.StdoutTruncated,
        StderrTruncated: h.StderrTruncated,
        StdoutTotalBytes: h.StdoutTotalBytes,
        StderrTotalBytes: h.StderrTotalBytes,
        LogArchiveStatus: h.LogArchiveStatus,
        LogArchiveProvider: h.LogArchiveProvider,
        StdoutArchiveKey: h.StdoutArchiveKey,
        StderrArchiveKey: h.StderrArchiveKey,
        StdoutArchiveSha256: h.StdoutArchiveSha256,
        StderrArchiveSha256: h.StderrArchiveSha256,
        StdoutArchiveBytes: h.StdoutArchiveBytes,
        StderrArchiveBytes: h.StderrArchiveBytes,
        LogArchiveError: h.LogArchiveError,
        PostScanTriggered: h.PostScanTriggered,
        PostScanRunId: h.PostScanRunId,
        ErrorMessage: h.ErrorMessage,
        LastHeartbeatAt: h.LastHeartbeatAt,
        StartedAt: h.StartedAt,
        CompletedAt: h.CompletedAt);
}