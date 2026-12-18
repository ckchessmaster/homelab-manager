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
/// Normalized finding lifecycle states.
/// </summary>
public static class SecurityFindingStatuses
{
    public const string Open = "Open";
    public const string Resolved = "Resolved";
    public const string Ignored = "Ignored";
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
    bool IsNew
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
    SecurityScanRunDto? LastScan
);

public record StartSecurityScanRequest(
    [property: JsonPropertyName("scope")] string? Scope = null
);

public record StartSecurityScanResponse(SecurityScanRunDto Run, string Message);

public record UpdateSecurityFindingStatusRequest(string Status);

public record SecurityAuditSettingsDto(
    bool Enabled,
    int IntervalHours,
    bool NotifyCriticalHigh,
    string MinSeverityToReport
);

public record UpdateSecurityAuditSettingsRequest(
    bool? Enabled = null,
    int? IntervalHours = null,
    bool? NotifyCriticalHigh = null,
    string? MinSeverityToReport = null
);