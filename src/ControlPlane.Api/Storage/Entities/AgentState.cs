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
}
