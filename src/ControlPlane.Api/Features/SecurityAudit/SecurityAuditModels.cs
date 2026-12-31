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
    public const int MaxSbomScanTimeoutMinutes = 120;

    /// <summary>
    /// Maximum minutes the agent-side syft SBOM scan may run per host (1–120).
    /// The dispatcher adds fixed headroom on top for cold-cache syft download
    /// and upload retries; takes effect on the next collect_sbom dispatch.
    /// </summary>
    public int SbomScanTimeoutMinutes { get; set; } = DefaultSbomScanTimeoutMinutes;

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
    int SbomScanTimeoutMinutes = SecurityAuditSettings.DefaultSbomScanTimeoutMinutes,
    // Trailing optional fields keep existing constructor call sites source-compatible.
    IReadOnlyList<string>? SbomExtraExcludes = null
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
    int? SbomScanTimeoutMinutes = null,
    // Omitting SbomExtraExcludes leaves the persisted list untouched; sending
    // an EMPTY list explicitly clears it. Invalid patterns -> HTTP 400.
    List<string>? SbomExtraExcludes = null
);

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
    bool HasAuthError = false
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