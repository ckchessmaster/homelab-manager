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
    string? MetadataJson = null
);

/// <summary>
/// Aggregated result of one scanner pass: raw findings, the assets actually scanned
/// (used to auto-resolve stale findings), non-fatal diagnostics, and optional per-asset-type
/// scanned ID sets for scanners that cover multiple asset types (e.g. workloads + Helm releases).
/// </summary>
public record ScannerOutput(
    IReadOnlyList<RawSecurityFinding> Findings,
    IReadOnlySet<string> ScannedAssetIds,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyDictionary<string, IReadOnlySet<string>>? ScannedAssetsByType = null
)
{
    public static ScannerOutput Empty { get; } = new(Array.Empty<RawSecurityFinding>(), new HashSet<string>(), Array.Empty<string>());
}