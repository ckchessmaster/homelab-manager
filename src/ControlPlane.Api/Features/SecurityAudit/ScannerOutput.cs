namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// A raw vulnerability detection produced by a scanner before deduplication/persistence.
/// </summary>
public record RawSecurityFinding(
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
    string Source,
    string? MetadataJson = null,
    // --- Enrichment fields populated by VulnerabilityEnrichmentService ---
    string FindingType = SecurityFindingTypes.Vulnerability,
    bool IsKev = false,
    DateTime? KevDueDate = null,
    double? EpssScore = null,
    double? EpssPercentile = null,
    int RiskScore = 0,
    string? CvssSource = null,
    DateTimeOffset? EnrichedAt = null
);

/// <summary>
/// Aggregated result of one scanner pass: raw findings, the assets actually scanned
/// (used to auto-resolve stale findings), non-fatal diagnostics, optional per-asset-type
/// scanned ID sets for scanners that cover multiple asset types (e.g. workloads + Helm releases),
/// and optional per-asset sets of detection sources that completed a FULL scan pass for
/// that asset (asset-scoped sources like 'trivy_sbom'/'trivy_k8s' only auto-resolve their
/// findings when their source is listed, so a failed/disabled trivy pass never silently
/// resolves open findings it did not re-verify).
/// </summary>
public record ScannerOutput(
    IReadOnlyList<RawSecurityFinding> Findings,
    IReadOnlySet<string> ScannedAssetIds,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyDictionary<string, IReadOnlySet<string>>? ScannedAssetsByType = null,
    IReadOnlyDictionary<string, HashSet<string>>? CompletedSourcesByAsset = null
)
{
    public static ScannerOutput Empty { get; } = new(Array.Empty<RawSecurityFinding>(), new HashSet<string>(), Array.Empty<string>());
}