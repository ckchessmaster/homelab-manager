namespace ControlPlane.Api.Storage.Entities;

/// <summary>
/// Latest gzipped CycloneDX SBOM uploaded by a managed host's controlplane-agent
/// (via the scoped `syft` collector). The API runs the pinned `trivy sbom`
/// scanner centrally against the stored payload, so hosts never need a local
/// vulnerability database. One row per host (upserted on each upload).
/// </summary>
public class HostSbom
{
    /// <summary>
    /// Host that produced the SBOM (primary key + cascade delete with the host).
    /// </summary>
    public Guid HostId { get; set; }

    public Host Host { get; set; } = null!;

    /// <summary>
    /// SBOM document format; only 'cyclonedx-json' is supported today.
    /// </summary>
    public string Format { get; set; } = "cyclonedx-json";

    /// <summary>
    /// Generator banner reported by the agent (e.g. 'syft 1.4.1').
    /// </summary>
    public string? Generator { get; set; }

    /// <summary>
    /// Gzipped SBOM payload (capped at SecurityAuditOptions.MaxSbomUploadBytes compressed).
    /// </summary>
    public byte[] ContentGzip { get; set; } = Array.Empty<byte>();

    /// <summary>
    /// Inflated size in bytes reported by the uploader; validated against the
    /// gzip-bomb cap before decompression at scan time.
    /// </summary>
    public long UncompressedBytes { get; set; }

    /// <summary>
    /// Number of CycloneDX components parsed during ingestion (badge count).
    /// </summary>
    public int PackageCount { get; set; }

    /// <summary>
    /// Hex SHA-256 of the compressed payload for change detection.
    /// </summary>
    public string Sha256 { get; set; } = string.Empty;

    public DateTimeOffset UploadedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Last time the central `trivy sbom` scan processed this payload.
    /// </summary>
    public DateTimeOffset? LastScannedAt { get; set; }
}