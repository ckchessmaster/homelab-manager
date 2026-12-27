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

    // ------------------------------------------------------------------
    // Trivy Security Scanning Enhancements (enrichment, exposure, suppression)
    // ------------------------------------------------------------------

    /// <summary>
    /// Finding classification: 'vulnerability' (default) or 'misconfiguration' (trivy k8s).
    /// </summary>
    public string FindingType { get; set; } = "vulnerability";

    /// <summary>
    /// True when the CVE is listed in the CISA Known Exploited Vulnerabilities catalog.
    /// </summary>
    public bool IsKev { get; set; }

    /// <summary>
    /// CISA KEV remediation due date (when the catalog entry provides one).
    /// </summary>
    public DateTime? KevDueDate { get; set; }

    /// <summary>
    /// FIRST.org EPSS exploitation probability (0.0-1.0), when available.
    /// </summary>
    public double? EpssScore { get; set; }

    /// <summary>
    /// FIRST.org EPSS percentile rank (0.0-1.0), when available.
    /// </summary>
    public double? EpssPercentile { get; set; }

    /// <summary>
    /// Composite TruRisk-style exploitability score (0-100): CVSS base + EPSS +
    /// KEV bonus + internet-exposure modifiers. Recomputed on every scan.
    /// </summary>
    public int RiskScore { get; set; }

    /// <summary>
    /// Origin of the persisted CVSS score: 'osv', 'trivy', 'nvd', 'msrc', or 'heuristic'.
    /// </summary>
    public string? CvssSource { get; set; }

    /// <summary>
    /// Timestamp of the last enrichment pass (KEV/EPSS/NVD/MSRC) for this finding.
    /// </summary>
    public DateTimeOffset? EnrichedAt { get; set; }

    /// <summary>
    /// True when the finding's asset correlates with a cached Cloudflare-proxied
    /// DNS record or public K8s Ingress hostname.
    /// </summary>
    public bool IsInternetFacing { get; set; }

    /// <summary>
    /// JSON array of public hostnames matched during exposure correlation.
    /// </summary>
    public string? ExposedHostnamesJson { get; set; }

    /// <summary>
    /// Active suppression rule that moved this finding to 'Ignored' (null for manual ignores).
    /// </summary>
    public Guid? SuppressedByRuleId { get; set; }

    /// <summary>
    /// Snapshot of the suppression/manual-ignore reason at the time the status changed.
    /// </summary>
    public string? SuppressionReason { get; set; }
}