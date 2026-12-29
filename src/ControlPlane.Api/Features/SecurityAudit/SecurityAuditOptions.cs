namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// Configuration for the security audit engine (appsettings section 'SecurityAudit').
/// Most runtime-tunable values (schedule, enabled, alerting) live in the
/// 'security_audit' SystemSetting; these options cover environment/binary-level concerns.
/// </summary>
public class SecurityAuditOptions
{
    public const string SectionName = "SecurityAudit";

    /// <summary>
    /// Path to the trivy CLI binary. When the binary is missing, container image
    /// scanning degrades gracefully with a diagnostic message.
    /// </summary>
    public string TrivyPath { get; set; } = "trivy";

    /// <summary>
    /// Directory for the trivy vulnerability database cache (mounted volume in-cluster).
    /// </summary>
    public string TrivyCacheDir { get; set; } = "/app/trivy-cache";

    /// <summary>
    /// Per-image timeout for trivy scans in seconds.
    /// </summary>
    public int TrivyTimeoutSeconds { get; set; } = 240;

    /// <summary>
    /// Per-host timeout (seconds) for the central `trivy sbom` scan against stored
    /// SBOM payloads. SBOMs are typically far smaller than container image layers,
    /// so this defaults well below <see cref="TrivyTimeoutSeconds"/>; a value of 0
    /// falls back to TrivyTimeoutSeconds. The scan run kills the trivy process tree
    /// when this bound is exceeded instead of orphaning the child process.
    /// </summary>
    public int SbomTrivyTimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// Maximum unique container images scanned per run (bounds resource usage).
    /// </summary>
    public int MaxImagesPerScan { get; set; } = 40;

    /// <summary>
    /// Maximum concurrent trivy invocations.
    /// </summary>
    public int TrivyMaxParallelism { get; set; } = 2;

    /// <summary>
    /// Maximum helm releases enriched per run via Artifact Hub.
    /// </summary>
    public int MaxHelmReleasesPerScan { get; set; } = 25;

    /// <summary>
    /// Minimum severity persisted as a finding: 'Low', 'Medium', 'High', or 'Critical'.
    /// Environment-level floor; the DB-backed setting can only raise it.
    /// </summary>
    public string MinSeverityToReport { get; set; } = "Low";

    /// <summary>
    /// Maximum age in minutes before a 'Running' SecurityScanRun is considered stale/orphaned
    /// (e.g. after an unexpected pod restart) and automatically marked 'Failed'.
    /// </summary>
    public int StaleRunTimeoutMinutes { get; set; } = 30;

    // ------------------------------------------------------------------
    // Trivy Security Scanning Enhancements
    // ------------------------------------------------------------------

    /// <summary>
    /// Optional NVD API v2 key. When set, raises the NVD rate limit from
    /// 5 requests/30s to 50 requests/30s (faster enrichment scans).
    /// </summary>
    public string? NvdApiKey { get; set; }

    /// <summary>
    /// Maximum uncached NVD lookups per scan run (bounds scan duration on
    /// rate-limited anonymous access). Excess findings retry on the next scan.
    /// </summary>
    public int NvdMaxLookupsPerScan { get; set; } = 40;

    /// <summary>
    /// Maximum compressed SBOM upload size accepted from agents (bytes).
    /// </summary>
    public int MaxSbomUploadBytes { get; set; } = 25 * 1024 * 1024;

    /// <summary>
    /// Maximum inflated (decompressed) SBOM size (bytes); guards against gzip bombs.
    /// </summary>
    public long MaxSbomUncompressedBytes { get; set; } = 150L * 1024 * 1024;

    /// <summary>
    /// Enable the in-app `trivy k8s` misconfiguration scan for configured clusters.
    /// </summary>
    public bool TrivyK8sEnabled { get; set; } = true;

    /// <summary>
    /// Per-cluster timeout (seconds) for `trivy k8s` misconfiguration scans.
    /// </summary>
    public int TrivyK8sTimeoutSeconds { get; set; } = 180;

    // ------------------------------------------------------------------
    // Managed syft provisioning (SBOM collection companion binary)
    // ------------------------------------------------------------------

    /// <summary>
    /// Pinned anchore/syft release version downloaded, checksum-verified, cached,
    /// and served to agents from GET /api/v1/agents/tools/syft/{arch}. Must be a
    /// strict semantic version (X.Y.Z); supply-chain pin — never a floating tag.
    /// </summary>
    public string SyftVersion { get; set; } = "1.58.0";

    /// <summary>
    /// Directory where verified syft binaries are cached (dedicated writable
    /// volume in-cluster; separate from the size-limited agent-dist volume).
    /// </summary>
    public string SyftCacheDir { get; set; } = "/app/syft-cache";

    /// <summary>
    /// Base URL for anchore/syft GitHub release archives
    /// ({base}/v{version}/syft_{version}_{os}_{arch}.{tar.gz|zip}).
    /// </summary>
    public string SyftReleaseBaseUrl { get; set; } = "https://github.com/anchore/syft/releases/download";

    /// <summary>
    /// Timeout for upstream syft archive downloads (checksums + archive).
    /// </summary>
    public int SyftDownloadTimeoutSeconds { get; set; } = 180;
}