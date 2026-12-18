namespace ControlPlane.Api.Storage.Entities;

/// <summary>
/// A single security vulnerability finding (CVE/advisory) affecting a managed asset.
/// Findings are upserted by <see cref="Fingerprint"/> on every scan run so lifecycle
/// (first detected / last seen / resolved) can be tracked across scans.
/// </summary>
public class SecurityFinding
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Scan run that last observed this finding (null for demo/seeded rows).
    /// </summary>
    public Guid? ScanRunId { get; set; }

    /// <summary>
    /// Asset classification: 'host', 'workload', 'helm_release', or 'appliance'.
    /// </summary>
    public string AssetType { get; set; } = string.Empty;

    /// <summary>
    /// Stable asset identifier: host GUID, workload composite 'clusterId/namespace/name',
    /// helm release composite, or adapter instance id.
    /// </summary>
    public string AssetId { get; set; } = string.Empty;

    public string AssetName { get; set; } = string.Empty;

    /// <summary>
    /// Normalized severity: 'Critical', 'High', 'Medium', 'Low', or 'Unknown'.
    /// </summary>
    public string Severity { get; set; } = "Unknown";

    public double? CvssScore { get; set; }

    public string? CveId { get; set; }

    public string? AdvisoryId { get; set; }

    public string Title { get; set; } = string.Empty;

    public string PackageName { get; set; } = string.Empty;

    public string? InstalledVersion { get; set; }

    public string? FixedVersion { get; set; }

    public bool FixAvailable { get; set; }

    /// <summary>
    /// Finding lifecycle: 'Open', 'Resolved', or 'Ignored'.
    /// </summary>
    public string Status { get; set; } = "Open";

    /// <summary>
    /// Detection source: 'agent_native', 'osv', 'trivy', 'trivy_operator',
    /// 'artifact_hub', 'opnsense_vuxml', or 'demo'.
    /// </summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>
    /// Deduplication key: '{assetType}|{assetId}|{cveId|advisoryId|title}|{packageName}'.
    /// </summary>
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>
    /// True when this finding was first detected by the most recent scan run
    /// (drives new-CVE alerting and the UI "NEW" badge).
    /// </summary>
    public bool IsNew { get; set; }

    public DateTimeOffset FirstDetectedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset LastSeenAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? ResolvedAt { get; set; }

    /// <summary>
    /// Serialized extra metadata (CVSS vector, registry digest, advisory references, etc.).
    /// </summary>
    public string? MetadataJson { get; set; }
}