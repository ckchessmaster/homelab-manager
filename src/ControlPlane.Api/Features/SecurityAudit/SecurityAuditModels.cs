using System.Text.Json.Serialization;

namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// Asset classifications tracked by the security audit engine.
/// </summary>
public static class SecurityAssetTypes
{
    public const string Host = "host";
    public const string Workload = "workload";
    public const string HelmRelease = "helm_release";
    public const string Appliance = "appliance";
}

/// <summary>
/// Finding classification dimension (SecurityFinding.FindingType).
/// </summary>
public static class SecurityFindingTypes
{
    public const string Vulnerability = "vulnerability";
    public const string Misconfiguration = "misconfiguration";
}

/// <summary>
/// Normalized finding lifecycle states.
/// </summary>
public static class SecurityFindingStatuses
{
    public const string Open = "Open";
    public const string Resolved = "Resolved";
    public const string Ignored = "Ignored";
}

/// <summary>
/// CVSS score provenance recorded on enrichment (SecurityFinding.CvssSource).
/// </summary>
public static class CvssSources
{
    public const string Osv = "osv";
    public const string Trivy = "trivy";
    public const string Nvd = "nvd";
    public const string Msrc = "msrc";
    public const string Heuristic = "heuristic";
}

/// <summary>
/// Persisted security audit engine settings (SystemSettings key 'security_audit').
/// </summary>
public class SecurityAuditSettings
{
    public const string SettingKey = "security_audit";

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Hours between scheduled automated scans (minimum 1).
    /// </summary>
    public int IntervalHours { get; set; } = 24;

    /// <summary>
    /// Send Web Push alerts when newly detected Critical/High findings appear.
    /// </summary>
    public bool NotifyCriticalHigh { get; set; } = true;

    /// <summary>
    /// Minimum severity to persist as findings: 'Low', 'Medium', 'High', or 'Critical'.
    /// </summary>
    public string MinSeverityToReport { get; set; } = "Low";

    /// <summary>
    /// Collect scoped syft SBOMs from managed hosts and scan them centrally with `trivy sbom`.
    /// </summary>
    public bool EnableSbomScanning { get; set; } = true;

    /// <summary>
    /// Run `trivy k8s --scanners misconfig` against configured clusters during K8s scans.
    /// </summary>
    public bool EnableK8sMisconfigScanning { get; set; } = true;

    /// <summary>
    /// Query NVD API v2 for findings that still lack a CVSS score or report Unknown severity.
    /// </summary>
    public bool EnableNvdEnrichment { get; set; } = true;

    /// <summary>
    /// Expand Windows KB advisories via the Microsoft MSRC CVRF v3.0 feed.
    /// </summary>
    public bool EnableMsrcEnrichment { get; set; } = true;

    /// <summary>
    /// Never suppress CISA KEV findings; resurface previously rule-suppressed
    /// findings once their CVE enters the KEV catalog.
    /// </summary>
    public bool AutoResurfaceSuppressedOnKev { get; set; } = true;

    public const int DefaultSbomScanTimeoutMinutes = 15;
    public const int MinSbomScanTimeoutMinutes = 1;

    /// <summary>
    /// Default fleet-wide cap on simultaneously running agent-side SBOM collections
    /// (configurable at runtime via <see cref="SbomMaxConcurrentCollections"/>).
    /// </summary>
    public const int DefaultSbomMaxConcurrentCollections = 4;

    /// <summary>
    /// Per-host syft SBOM scan budget in minutes — UNCAPPED:
    /// 0 = unlimited (no wall-clock deadline; the dispatcher's 60s liveness
    /// heartbeat remains the dead-pod detector via StaleRunTimeoutMinutes),
    /// any integer >= 1 accepted with NO upper bound. Negative values are
    /// rejected with HTTP 400. The dispatcher adds fixed headroom on top of
    /// positive values for cold-cache syft download and upload retries.
    /// </summary>
    public int SbomScanTimeoutMinutes { get; set; } = DefaultSbomScanTimeoutMinutes;

    /// <summary>
    /// Fleet-wide maximum number of agent-side SBOM collections running
    /// simultaneously (minimum 1). Read on every dispatch so the gate can be
    /// resized without an API restart.
    /// </summary>
    public int SbomMaxConcurrentCollections { get; set; } = DefaultSbomMaxConcurrentCollections;

    /// <summary>
    /// Per-host chunk concurrency for the chunked syft runner (minimum 1): how
    /// many chunk roots one host scans in parallel. Forwarded to the agent as
    /// '--chunk-concurrency'.
    /// </summary>
    public int SbomPerHostChunkConcurrency { get; set; } = 1;

    /// <summary>
    /// Split Windows user profiles (C:\Users\*) into per-user chunks when the
    /// user subtree is large. Forwarded to the agent as '--split-user-dirs'.
    /// </summary>
    public bool SbomSplitUserDirs { get; set; }

    /// <summary>
    /// Operator-configured syft --exclude patterns applied to EVERY host on the
    /// next collect_sbom dispatch (merged with the agent's static per-OS
    /// excludes, Linux /proc/mounts excludes, and the target host's per-host
    /// patterns). Validated with <see cref="SbomExcludePatternValidator"/>:
    /// scan-root relative globs starting with './', '*/', or '**/'.
    /// </summary>
    public List<string> SbomExtraExcludes { get; set; } = new();
}

public record SecurityScanRunDto(
    Guid Id,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string Status,
    string TriggeredBy,
    string Scope,
    int HostsScanned,
    int WorkloadsScanned,
    int AppliancesScanned,
    int FindingsNew,
    int FindingsTotal,
    double? DurationSeconds,
    string? Error
);

public record SecurityFindingDto(
    Guid Id,
    Guid? ScanRunId,
    string AssetType,
    string AssetId,
    string AssetName,
    string Severity,
    double? CvssScore,
    string? CveId,
    string? AdvisoryId,
    string Title,
    string PackageName,
    string? InstalledVersion,
    string? FixedVersion,
    bool FixAvailable,
    string Status,
    string Source,
    DateTimeOffset FirstDetectedAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? ResolvedAt,
    bool IsNew,
    string FindingType = "vulnerability",
    bool IsKev = false,
    DateTime? KevDueDate = null,
    double? EpssScore = null,
    double? EpssPercentile = null,
    int RiskScore = 0,
    string? CvssSource = null,
    DateTimeOffset? EnrichedAt = null,
    bool IsInternetFacing = false,
    IReadOnlyList<string>? ExposedHostnames = null,
    Guid? SuppressedByRuleId = null,
    string? SuppressionReason = null,
    string? MetadataJson = null
);

public record PagedSecurityFindingsDto(
    List<SecurityFindingDto> Items,
    int TotalCount,
    int Page,
    int PageSize
);

public record SecurityAssetSummaryDto(
    string AssetType,
    string AssetId,
    string AssetName,
    int CriticalCount,
    int HighCount,
    int MediumCount,
    int LowCount,
    int TotalOpen,
    int FixAvailableCount,
    DateTimeOffset? LastScanAt
);

public record SecurityAssetSummariesDto(List<SecurityAssetSummaryDto> Assets);

public record SecuritySummaryDto(
    int CriticalCount,
    int HighCount,
    int MediumCount,
    int LowCount,
    int UnknownCount,
    int TotalOpen,
    int NewSinceLastScan,
    int AffectedAssets,
    int FixAvailableCount,
    int KevCount,
    int InternetFacingCount,
    int MisconfigCount,
    int SuppressedCount,
    SecurityScanRunDto? LastScan
);

public record StartSecurityScanRequest(
    [property: JsonPropertyName("scope")] string? Scope = null
);

public record StartSecurityScanResponse(SecurityScanRunDto Run, string Message);

public record UpdateSecurityFindingStatusRequest(string Status, string? Reason = null);

public record SecurityAuditSettingsDto(
    bool Enabled,
    int IntervalHours,
    bool NotifyCriticalHigh,
    string MinSeverityToReport,
    bool EnableSbomScanning = true,
    bool EnableK8sMisconfigScanning = true,
    bool EnableNvdEnrichment = true,
    bool EnableMsrcEnrichment = true,
    bool AutoResurfaceSuppressedOnKev = true,
    // 0 = unlimited (no wall-clock deadline); any integer >= 1 with NO upper cap.
    int SbomScanTimeoutMinutes = SecurityAuditSettings.DefaultSbomScanTimeoutMinutes,
    // Trailing optional fields keep existing constructor call sites source-compatible.
    IReadOnlyList<string>? SbomExtraExcludes = null,
    int SbomMaxConcurrentCollections = SecurityAuditSettings.DefaultSbomMaxConcurrentCollections,
    int SbomPerHostChunkConcurrency = 1,
    bool SbomSplitUserDirs = false
);

public record UpdateSecurityAuditSettingsRequest(
    bool? Enabled = null,
    int? IntervalHours = null,
    bool? NotifyCriticalHigh = null,
    string? MinSeverityToReport = null,
    bool? EnableSbomScanning = null,
    bool? EnableK8sMisconfigScanning = null,
    bool? EnableNvdEnrichment = null,
    bool? EnableMsrcEnrichment = null,
    bool? AutoResurfaceSuppressedOnKev = null,
    // 0 = unlimited; >= 1 uncapped; negative -> HTTP 400.
    int? SbomScanTimeoutMinutes = null,
    // Omitting SbomExtraExcludes leaves the persisted list untouched; sending
    // an EMPTY list explicitly clears it. Invalid patterns -> HTTP 400.
    List<string>? SbomExtraExcludes = null,
    int? SbomMaxConcurrentCollections = null,
    int? SbomPerHostChunkConcurrency = null,
    bool? SbomSplitUserDirs = null
);

/// <summary>
/// Overall rollup states of a chunked SBOM run, persisted on Host.Agent
/// (LastSbomOverallStatus) and surfaced by the chunks endpoint / UI / MCP.
/// </summary>
public static class SbomOverallStatuses
{
    public const string Collecting = "Collecting";
    public const string Completed = "Completed";
    public const string Partial = "Partial";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";
}

/// <summary>
/// Per-dispatch overrides for the chunked SBOM collector (optional JSON body on
/// POST /api/v1/security/sboms/{hostId}/collect). All fields optional; the
/// dispatcher forwards them to the agent as extra collect_sbom args and older
/// agents ignore unknown args (backward-compatible wire).
/// </summary>
public sealed record SbomCollectOptions
{
    /// <summary>Run id echoed to the agent (--run-id); generated when omitted.</summary>
    public Guid? RunId { get; init; }

    /// <summary>Restrict the run to these chunk roots (--root, repeatable).</summary>
    public IReadOnlyList<string>? Roots { get; init; }

    /// <summary>Restrict the run to these chunk ids (--chunk-id, repeatable).</summary>
    public IReadOnlyList<string>? ChunkIds { get; init; }

    /// <summary>Per-chunk timeout override in minutes (0 = unlimited, uncapped).</summary>
    public int? PerChunkTimeoutMinutes { get; init; }

    /// <summary>Per-host chunk concurrency override (--chunk-concurrency, min 1).</summary>
    public int? ChunkConcurrency { get; init; }

    /// <summary>Split C:\Users\* into per-user chunks for this run (--split-user-dirs).</summary>
    public bool? SplitUserDirs { get; init; }

    /// <summary>Run the Tier 1 fast OS inventory first for this run (--include-tier1).</summary>
    public bool? IncludeTier1Inventory { get; init; }
}

// ---------------------------------------------------------------------------
// Suppression rules
// ---------------------------------------------------------------------------

public record SecuritySuppressionRuleDto(
    Guid Id,
    string MatchType,
    string MatchValue,
    string? AssetId,
    string Reason,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    bool IsActive
);

public record CreateSuppressionRuleRequest(
    string MatchType,
    string MatchValue,
    string? AssetId = null,
    string? Reason = null,
    DateTimeOffset? ExpiresAt = null
);

/// <summary>
/// Partial update for a suppression rule. <see cref="ClearExpiresAt"/> exists because a
/// JSON null for ExpiresAt is indistinguishable from an omitted property: set it to true
/// to remove an existing expiry instead.
/// </summary>
public record UpdateSuppressionRuleRequest(
    string? Reason = null,
    DateTimeOffset? ExpiresAt = null,
    bool? IsActive = null,
    bool? ClearExpiresAt = null
);

public record SuppressionRuleApplyResultDto(
    SecuritySuppressionRuleDto Rule,
    int SuppressedFindings
);

// ---------------------------------------------------------------------------
// Host SBOMs
// ---------------------------------------------------------------------------

public record HostSbomStatusDto(
    Guid HostId,
    string Hostname,
    string? FriendlyName,
    bool SbomScanEnabled,
    string? SyftVersion,
    bool HasSbom,
    int PackageCount,
    long CompressedBytes,
    long UncompressedBytes,
    DateTimeOffset? UploadedAt,
    DateTimeOffset? LastScannedAt,
    string? Sha256,
    // Trailing optional fields keep existing constructor call sites source-compatible.
    DateTimeOffset? LastCollectAttemptAt = null,
    string? LastCollectStatus = null,
    string? LastCollectError = null,
    // Operator-configured per-host syft --exclude patterns (empty/null when
    // unset); merged with the global extra excludes at dispatch time.
    IReadOnlyList<string>? SbomExcludePatterns = null,
    // OS family used to select the matching built-in exclude defaults.
    string? OsFamily = null,
    // Compiled-in OS default exclude patterns matching this host's platform.
    IReadOnlyList<string>? DefaultExcludePatterns = null,
    // Dynamic /proc/mounts excludes reported on the last successful SBOM upload.
    IReadOnlyList<string>? DynamicExcludePatterns = null,
    // True when the last collection failed with an HTTP 401 stale-token error.
    bool HasAuthError = false,
    // --- Chunked SBOM rollup (Tier 2) trailing fields ---
    // Overall status of the most recent chunked run:
    // 'Collecting' | 'Completed' | 'Partial' | 'Failed' | 'Cancelled'.
    string? OverallStatus = null,
    int ChunksCompleted = 0,
    int ChunksFailed = 0,
    int ChunksTotal = 0,
    int SkippedPathsTotal = 0,
    int WarningsTotal = 0,
    // --- Unified agent auth telemetry (Option A) ---
    string? WsAuthMode = null,
    string? HttpAuthMode = null,
    bool AuthMismatchDetected = false,
    int? LastHttpUploadStatus = null,
    string? DefenderTempExclusionStatus = null,
    // --- Tier 1 fast OS inventory summary ---
    DateTimeOffset? LastOsInventoryAt = null,
    int OsInventoryPackageCount = 0
);

public record HostSbomListDto(List<HostSbomStatusDto> Hosts);

/// <summary>
/// Partial per-host SBOM settings update (Admin). Omitting <see cref="SbomScanEnabled"/>
/// leaves the toggle untouched; omitting <see cref="SbomExcludePatterns"/> leaves the
/// custom excludes untouched; passing an EMPTY exclude list explicitly clears them.
/// </summary>
public record UpdateHostSbomSettingsRequest(
    bool? SbomScanEnabled = null,
    List<string>? SbomExcludePatterns = null
);

public record CollectSbomResponse(bool Dispatched, string Message);

/// <summary>
/// One host excluded from a bulk SBOM collection, with the reason.
/// </summary>
public record CollectSbomSkipDto(Guid HostId, string Hostname, string Reason);

/// <summary>
/// Summary of a bulk (fleet-wide) SBOM collection dispatch.
/// </summary>
public record CollectSbomAllResponse(
    int Dispatched,
    int Skipped,
    IReadOnlyList<CollectSbomSkipDto> SkippedHosts,
    string Message);

public record SbomUploadAcceptedResponse(
    bool Received,
    int PackageCount,
    long CompressedBytes,
    string Sha256
);

/// <summary>
/// Result of canceling the in-progress/queued SBOM collection for one host.
/// </summary>
public record CancelSbomResponse(bool Cancelled, string Message);

/// <summary>
/// Result of canceling every in-progress/queued SBOM collection fleet-wide.
/// </summary>
public record CancelSbomAllResponse(int Cancelled, string Message);

/// <summary>
/// Optional JSON body for POST /api/v1/security/sboms/{hostId}/collect: targeted
/// chunk retries ({ chunkIds, roots }), timeout/concurrency overrides, and the
/// Tier 1 inventory toggle. Omitted entirely for the legacy full-host collect.
/// </summary>
public record CollectSbomRequest(
    IReadOnlyList<string>? Roots = null,
    IReadOnlyList<string>? ChunkIds = null,
    int? PerChunkTimeoutMinutes = null,
    int? ChunkConcurrency = null,
    bool? SplitUserDirs = null,
    bool? IncludeTier1Inventory = null
);

/// <summary>
/// Per-chunk telemetry row for the chunked SBOM collector (GET
/// /api/v1/security/sboms/{hostId}/chunks). Never contains the chunk payload.
/// </summary>
public record HostSbomChunkDto(
    Guid Id,
    string ChunkId,
    string RootPath,
    string Status,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    long DurationMs,
    long CompressedBytes,
    long UncompressedBytes,
    int ComponentCount,
    int SkippedPathsCount,
    int WarningCount,
    IReadOnlyList<string>? SampleWarnings,
    string? ErrorSummary,
    string? SyftVersion,
    bool IsLatestForChunk,
    string? DefenderExclusionStatus = null,
    Guid? RunId = null
);

/// <summary>
/// Chunk rollup for one host's most recent (or explicitly requested) chunked
/// SBOM run: overall status + per-chunk telemetry.
/// </summary>
public record HostSbomChunksDto(
    Guid HostId,
    string Hostname,
    Guid? RunId,
    string? OverallStatus,
    int ChunksCompleted,
    int ChunksFailed,
    int ChunksTotal,
    string? DefenderTempExclusionStatus,
    IReadOnlyList<HostSbomChunkDto> Chunks
);

/// <summary>
/// One installed package from the Tier 1 fast native OS inventory.
/// </summary>
public record OsInventoryPackageDto(
    string Name,
    string Version,
    string? Publisher,
    string? Architecture,
    string Source,
    string? InstallDate
);

/// <summary>
/// Tier 1 fast OS inventory detail for one host (metadata + optional paginated
/// package list). GET /api/v1/security/inventory/{hostId}.
/// </summary>
public record HostOsInventoryDto(
    Guid HostId,
    string Hostname,
    DateTimeOffset? LastInventoryAt,
    IReadOnlyList<string> Sources,
    int PackageCount,
    string? OsDistro,
    string? OsVersion,
    bool IsStale,
    IReadOnlyList<string>? Warnings,
    IReadOnlyList<OsInventoryPackageDto>? Items,
    int TotalCount = 0,
    int Page = 1,
    int PageSize = 50
);

/// <summary>
/// Fleet-wide Tier 1 inventory metadata (GET /api/v1/security/inventory).
/// </summary>
public record HostOsInventorySummaryDto(
    Guid HostId,
    string Hostname,
    string? FriendlyName,
    DateTimeOffset? LastInventoryAt,
    IReadOnlyList<string> Sources,
    int PackageCount,
    string? OsDistro,
    string? OsVersion,
    bool IsStale,
    int WarningCount
);

public record HostOsInventoryListDto(IReadOnlyList<HostOsInventorySummaryDto> Hosts);

/// <summary>
/// Response for the per-chunk SBOM upload endpoint (POST
/// /api/v1/agents/{hostId}/sbom/chunks).
/// </summary>
public record SbomChunkUploadAcceptedResponse(
    bool Received,
    string ChunkId,
    Guid RunId,
    string? OverallStatus,
    bool Merged,
    int? PackageCount
);
// ---------------------------------------------------------------------------
// CVE → affected-hosts projection (remediation staging helper)
// ---------------------------------------------------------------------------

/// <summary>
/// One package finding for a host within a CVE projection.
/// </summary>
public record CveAffectedHostFindingDto(
    Guid FindingId,
    string PackageName,
    string? InstalledVersion,
    string? FixedVersion,
    bool FixAvailable,
    string Severity);

/// <summary>
/// A deduplicated host affected by a CVE, with the agent health signals
/// remediation dispatch relies on (online + auth-healthy).
/// </summary>
public record CveAffectedHostDto(
    Guid HostId,
    string Hostname,
    string OsFamily,
    /// <summary>Normalized 'windows' | 'linux' | 'unknown'.</summary>
    string OsType,
    bool AgentOnline,
    bool AuthHealthy,
    IReadOnlyList<CveAffectedHostFindingDto> Findings);

/// <summary>
/// CVE → deduplicated affected hosts grouped by normalized OS, ready for
/// remediation staging without pagination guesswork.
/// </summary>
public record CveAffectedHostsDto(
    string CveId,
    string Status,
    int TotalHosts,
    int WindowsHostCount,
    int LinuxHostCount,
    IReadOnlyList<CveAffectedHostDto> Hosts);
