namespace ControlPlane.Api.Storage.Entities;

/// <summary>
/// Runtime agent state and metrics reported by the node daemon.
/// </summary>
public class AgentState
{
    public bool Installed { get; set; }

    public string? Version { get; set; }

    public DateTimeOffset? LastSeenAt { get; set; }

    public bool PendingReboot { get; set; }

    public int UpgradablePackagesCount { get; set; }

    /// <summary>
    /// Number of upgradable packages flagged as security updates by the agent's package manager.
    /// </summary>
    public int SecurityPackagesCount { get; set; }

    /// <summary>
    /// Operating system distribution reported by the agent, e.g. 'ubuntu', 'debian', 'fedora', 'windows'.
    /// </summary>
    public string? OsDistro { get; set; }

    /// <summary>
    /// Operating system version reported by the agent, e.g. '24.04', '40', '10.0.26100'.
    /// </summary>
    public string? OsVersion { get; set; }

    /// <summary>
    /// Operating system codename reported by the agent, e.g. 'noble', 'bookworm'.
    /// </summary>
    public string? OsCodename { get; set; }

    /// <summary>
    /// Serialized snapshot of the agent-reported security/upgradable package details
    /// (List&lt;AgentSecurityPackage&gt; JSON) for backend CVE enrichment and offline viewing.
    /// </summary>
    public string? SecurityPackagesJson { get; set; }

    public DateTimeOffset? LastSecurityScanAt { get; set; }

    /// <summary>
    /// Per-host opt-out for scoped syft SBOM collection (default enabled).
    /// </summary>
    public bool SbomScanEnabled { get; set; } = true;

    /// <summary>
    /// Operator-configured syft --exclude patterns for THIS host only (JSON array
    /// string, e.g. '["./data/custom/**"]'; null when unset). The dispatcher
    /// merges them with the global SecurityAuditSettings.SbomExtraExcludes and
    /// the agent's static per-OS + /proc/mounts excludes at collect_sbom time.
    /// Stored as a JSON string column (not a provider-specific array type) so
    /// Cluster (PostgreSQL) and Standby (SQLite) modes share the schema.
    /// </summary>
    public string? SbomExcludePatternsJson { get; set; }

    /// <summary>
    /// syft version reported by the agent's last SBOM upload (null when never collected).
    /// </summary>
    public string? SyftVersion { get; set; }

    /// <summary>
    /// Timestamp of the most recent SBOM upload received from this host.
    /// </summary>
    public DateTimeOffset? LastSbomUploadedAt { get; set; }

    /// <summary>
    /// Timestamp of the most recent SBOM collection attempt dispatched to this host
    /// (null when never attempted).
    /// </summary>
    public DateTimeOffset? LastSbomCollectAttemptAt { get; set; }

    /// <summary>
    /// Lifecycle state of the most recent SBOM collection attempt:
    /// 'Collecting' | 'Succeeded' | 'Failed' (null when never attempted).
    /// </summary>
    public string? LastSbomCollectStatus { get; set; }

    /// <summary>
    /// Truncated diagnostic for the most recent FAILED SBOM collection attempt
    /// (null when the last attempt succeeded or was never made).
    /// </summary>
    public string? LastSbomCollectError { get; set; }

    /// <summary>
    /// Dynamic mount excludes (/proc/mounts) reported by the agent on its last
    /// successful SBOM upload (JSON string array; null when none reported).
    /// </summary>
    public string? LastSbomDynamicExcludesJson { get; set; }

    // ------------------------------------------------------------------
    // Per-host scoped auth token (Option A unified agent auth)
    // ------------------------------------------------------------------

    /// <summary>
    /// Hex SHA-256 hash of the per-host scoped agent token ('cpat_...' prefix).
    /// The RAW token is never stored, logged, or returned by any endpoint — only
    /// shown once at issuance time. Null when no token has been issued.
    /// </summary>
    public string? AgentTokenHash { get; set; }

    /// <summary>
    /// Hash of the PREVIOUS per-host token, retained only when a rotation was
    /// performed with revokeExisting=false (zero-downtime transition window):
    /// both the old and the new token authenticate until the next revoke/rotate
    /// clears it. Null in the default single-active-token mode.
    /// </summary>
    public string? AgentTokenPreviousHash { get; set; }

    /// <summary>
    /// Non-secret display prefix of the issued per-host token (e.g. 'cpat_9f2a')
    /// so operators can correlate which token is active without exposing secrets.
    /// </summary>
    public string? AgentTokenPrefix { get; set; }

    public DateTimeOffset? AgentTokenIssuedAt { get; set; }

    /// <summary>
    /// Set when the per-host token was revoked; revoked tokens never authenticate.
    /// </summary>
    public DateTimeOffset? AgentTokenRevokedAt { get; set; }

    /// <summary>
    /// Auth mode of the most recent WebSocket /agent-hub connection:
    /// 'HostToken' | 'ApiKey' | 'HostGuidLegacy' | 'Bypass' (null when never connected).
    /// </summary>
    public string? LastWsAuthMode { get; set; }

    /// <summary>
    /// Auth mode of the most recent agent HTTP upload (/sbom, /sbom/chunks, /inventory):
    /// 'HostToken' | 'ApiKey' | 'HostGuidLegacy' | 'Rejected' | 'Bypass'.
    /// </summary>
    public string? LastHttpAuthMode { get; set; }

    /// <summary>
    /// HTTP status of the most recent agent upload attempt (e.g. 200, 401, 413, 503).
    /// </summary>
    public int? LastHttpUploadStatus { get; set; }

    public DateTimeOffset? LastHttpUploadAt { get; set; }

    /// <summary>
    /// Truncated (secret-free) diagnostic for the most recent rejected/failed upload.
    /// </summary>
    public string? LastHttpUploadError { get; set; }

    /// <summary>
    /// True when the WS session and HTTP upload credentials disagree (e.g. a legacy
    /// GUID-only WebSocket connection while ApiKey is configured → HTTP 401 uploads).
    /// Surfaces the WIN-TITA-SERVER failure mode in the UI and MCP health alerts.
    /// </summary>
    public bool AuthMismatchDetected { get; set; }

    /// <summary>
    /// Read-only telemetry of whether the dedicated agent temp dir is excluded from
    /// Microsoft Defender scans: 'Present' | 'Absent' | 'Unknown' | 'NotApplicable'.
    /// Defender real-time protection always stays ENABLED; this only observes the
    /// opt-in temp-dir exclusion.
    /// </summary>
    public string? DefenderTempExclusionStatus { get; set; }

    // ------------------------------------------------------------------
    // Tier 1 fast OS inventory + Tier 2 chunked SBOM rollup
    // ------------------------------------------------------------------

    /// <summary>
    /// Timestamp of the most recent Tier 1 fast native OS inventory upload
    /// (null when never collected).
    /// </summary>
    public DateTimeOffset? LastOsInventoryAt { get; set; }

    /// <summary>
    /// Inventory sources reported on the last upload (e.g. 'registry+winget', 'dpkg', 'rpm', 'apk').
    /// </summary>
    public string? LastOsInventorySource { get; set; }

    /// <summary>
    /// Number of installed packages in the most recent Tier 1 inventory upload.
    /// </summary>
    public int LastOsInventoryCount { get; set; }

    /// <summary>
    /// Run id (GUID) of the most recent chunked SBOM collection, echoed by the agent
    /// on every per-chunk upload so chunks from different runs never interleave.
    /// </summary>
    public Guid? LastSbomRunId { get; set; }

    /// <summary>
    /// Overall rollup of the most recent chunked SBOM run:
    /// 'Collecting' | 'Completed' | 'Partial' | 'Failed' | 'Cancelled' (null when never run).
    /// </summary>
    public string? LastSbomOverallStatus { get; set; }
}
