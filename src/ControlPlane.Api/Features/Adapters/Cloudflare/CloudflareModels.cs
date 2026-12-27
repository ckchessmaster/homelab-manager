namespace ControlPlane.Api.Features.Adapters.Cloudflare;

public static class CloudflareConstants
{
    public const string HttpClientName = "CloudflareApiClient";
    public const string BaseUrl = "https://api.cloudflare.com/client/v4/";
    public const string GraphQlUrl = "https://api.cloudflare.com/client/v4/graphql";
    public const string MaskedPlaceholder = "••••••••";
    public const int MaxSnapshotsPerZone = 30;
    public const string SyncLockLeaseKey = "CLOUDFLARE_SYNC_LOCK";

    public static readonly string[] SupportedRecordTypes =
    [
        "A", "AAAA", "CNAME", "TXT", "MX", "SRV", "CAA", "NS"
    ];

    public static readonly string[] ProxiableRecordTypes =
    [
        "A", "AAAA", "CNAME"
    ];

    public static readonly string[] ExposureModes =
    [
        "internal_only",
        "public_proxied",
        "public_dns_only_vpn",
        "external",
        "ignored"
    ];
}

public static class CloudflareSourceStatus
{
    public const string Ok = "ok";
    public const string Unavailable = "unavailable";
    public const string Unsupported = "unsupported";
}

public record CloudflareConfigDto(
    bool HasApiToken,
    string ApiTokenMasked,
    int SyncIntervalMinutes,
    DateTimeOffset? LastTokenCheckAt,
    List<string> TokenScopes,
    DateTimeOffset? UpdatedAt
);

public record SaveCloudflareConfigRequest(
    string? ApiToken,
    int SyncIntervalMinutes = 60
);

public record CloudflareTestTokenRequest(
    string? ApiToken
);

public record CloudflareTestTokenResultDto(
    bool Success,
    string? TokenStatus,
    int DiscoveredZonesCount,
    List<string> ZoneNames,
    List<string> TokenScopes,
    string? Message
);

public record CloudflareEdgeMetricsDto(
    string SourceStatus,
    long? Requests24h,
    long? CachedRequests24h,
    double? CacheHitPercent,
    long? BandwidthBytes24h,
    long? CachedBytes24h,
    long? Threats24h,
    long? UniqueVisitors24h,
    string? WindowLabel,
    string? Message = null
);

public record CloudflareZoneDto(
    Guid Id,
    string ZoneId,
    string Name,
    string Status,
    string? PlanName,
    bool Enabled,
    List<string> ExpectedTargetIps,
    Dictionary<string, string> ExpectedExposureOverrides,
    string? SslMode,
    DateTimeOffset? CertExpiresAt,
    CloudflareEdgeMetricsDto? EdgeMetrics,
    DateTimeOffset? LastSyncedAt,
    string? LastSyncError,
    int? RecordCount,
    int? ProxiedCount
);

public record UpdateCloudflareZoneRequest(
    bool? Enabled,
    List<string>? ExpectedTargetIps,
    Dictionary<string, string>? ExpectedExposureOverrides
);

public record CloudflareRemoteZone(
    string ZoneId,
    string Name,
    string Status,
    string? PlanName
);

public record CloudflareDnsRecordDto(
    string Id,
    string Name,
    string Type,
    string Content,
    int Ttl,
    bool Proxied,
    bool Proxiable,
    int? Priority,
    string? Comment,
    DateTimeOffset? ModifiedOn
);

public record UpsertCloudflareDnsRecordRequest(
    string Name,
    string Type,
    string Content,
    int Ttl = 1,
    bool Proxied = false,
    int? Priority = null,
    string? Comment = null
);

public record CloudflareZoneStateDto(
    string? SslMode,
    DateTimeOffset? CertExpiresAt,
    string? PlanName,
    string? Status
);

public record CloudflareZoneStatusDto(
    string ZoneId,
    string Name,
    string Status,
    string? PlanName,
    bool Enabled,
    string? SslMode,
    DateTimeOffset? CertExpiresAt,
    int? CertDaysRemaining,
    CloudflareEdgeMetricsDto? EdgeMetrics,
    int TotalRecords,
    int ProxiedRecords,
    int DnsOnlyRecords,
    DateTimeOffset? LastSyncedAt,
    string? LastSyncError
);

public record CloudflareSyncResultDto(
    string ZoneId,
    string ZoneName,
    int RecordCount,
    bool SnapshotCreated,
    bool Deduplicated,
    Guid? SnapshotId,
    string? SslMode,
    DateTimeOffset? CertExpiresAt,
    string SourceStatus,
    string? Message = null
);

public record CloudflareSnapshotSummaryDto(
    Guid Id,
    string ZoneId,
    string Trigger,
    string? InitiatedBy,
    DateTimeOffset CapturedAt,
    int RecordCount,
    string ContentHash,
    string? SslMode
);

public record CloudflareRecordFieldChange(
    string Field,
    string? Before,
    string? After
);

public record CloudflareRecordDiffItem(
    string RecordKey,
    string? RecordId,
    string Name,
    string Type,
    CloudflareDnsRecordDto? Before,
    CloudflareDnsRecordDto? After,
    List<CloudflareRecordFieldChange> Changes
);

public record CloudflareZoneStateDiff(
    string? SslModeBefore,
    string? SslModeAfter,
    DateTimeOffset? CertExpiresBefore,
    DateTimeOffset? CertExpiresAfter
);

public record CloudflareSnapshotDiffDto(
    string ZoneId,
    string FromLabel,
    string ToLabel,
    List<CloudflareRecordDiffItem> Added,
    List<CloudflareRecordDiffItem> Removed,
    List<CloudflareRecordDiffItem> Modified,
    CloudflareZoneStateDiff? ZoneStateDiff
);

public record CloudflareRestorePreviewDto(
    string ZoneId,
    Guid SnapshotId,
    DateTimeOffset SnapshotCapturedAt,
    CloudflareSnapshotDiffDto Diff,
    int TotalOperations
);

public record CloudflareRestoreRequest(
    List<string>? IncludeRecordKeys = null,
    bool DeleteAdditions = true
);

public record CloudflareRestoreResultDto(
    string ZoneId,
    Guid SnapshotId,
    Guid? PreChangeSnapshotId,
    int CreatedCount,
    int UpdatedCount,
    int DeletedCount,
    List<string> Errors,
    string InitiatedBy
);

public record CloudflarePurgeCacheRequest(
    bool PurgeEverything = false,
    List<string>? Files = null,
    List<string>? Hosts = null
);

public record CloudflarePurgeCacheResultDto(
    bool Success,
    string Scope,
    int ItemCount,
    string? Message
);

public record DriftSourceStatusDto(
    string Status,
    string? Message = null
);

public record DriftSourceStatusesDto(
    DriftSourceStatusDto Cloudflare,
    DriftSourceStatusDto OpnsenseWan,
    DriftSourceStatusDto OpnsenseFilterRules,
    DriftSourceStatusDto OpnsenseNat,
    DriftSourceStatusDto OpnsenseWireGuard,
    DriftSourceStatusDto Kubernetes
);

public record DriftFindingDto(
    string Id,
    string ZoneId,
    string ZoneName,
    string Category,
    string Severity,
    string Hostname,
    string? RecordType,
    string? CurrentTarget,
    string? ExpectedTarget,
    bool? Proxied,
    string Evidence,
    string Recommendation
);

public record CloudflareDriftAuditResultDto(
    DateTimeOffset GeneratedAt,
    string? DetectedWanIp,
    DriftSourceStatusesDto SourceStatuses,
    List<DriftFindingDto> Findings
);

public record NetworkOverviewLayerCardDto(
    string Layer,
    string Status,
    string Headline,
    Dictionary<string, string> Metrics
);

public record NetworkOverviewDto(
    NetworkOverviewLayerCardDto Cloudflare,
    NetworkOverviewLayerCardDto Opnsense,
    NetworkOverviewLayerCardDto ClusterAndUniFi,
    CloudflareDriftAuditResultDto DriftAudit
);
