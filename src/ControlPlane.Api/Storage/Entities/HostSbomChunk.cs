namespace ControlPlane.Api.Storage.Entities;

/// <summary>
/// Per-chunk telemetry and latest successful payload for the chunked cross-platform
/// syft SBOM collection (Tier 2). One row per (Host, RunId, ChunkId); the
/// <see cref="IsLatestForChunk"/> flag marks the payload retained for the server-side
/// deterministic CycloneDX merge so a crash/timeout in chunk N never discards
/// chunks 1..N-1 and a re-merge never requires re-scanning succeeded chunks.
/// </summary>
public class HostSbomChunk
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Host that produced the chunk (cascade delete with the host).
    /// </summary>
    public Guid HostId { get; set; }

    public Host Host { get; set; } = null!;

    /// <summary>
    /// Chunked SBOM run id (GUID) echoed by the agent on every per-chunk upload.
    /// </summary>
    public Guid RunId { get; set; }

    /// <summary>
    /// Stable deterministic chunk slug, e.g. 'win-c-program-files', 'linux-usr'.
    /// </summary>
    public string ChunkId { get; set; } = string.Empty;

    /// <summary>
    /// Normalized chunk root path, e.g. 'C:\Program Files', '/usr'.
    /// </summary>
    public string RootPath { get; set; } = string.Empty;

    /// <summary>
    /// Chunk lifecycle state: 'Pending' | 'Running' | 'Completed' | 'Partial' |
    /// 'TimedOut' | 'Failed' | 'Skipped'.
    /// </summary>
    public string Status { get; set; } = "Pending";

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public long DurationMs { get; set; }

    /// <summary>
    /// Gzipped CycloneDX payload size in bytes (0 when the chunk produced no SBOM bytes).
    /// </summary>
    public long CompressedBytes { get; set; }

    /// <summary>
    /// Inflated CycloneDX payload size in bytes (0 when the chunk produced no SBOM bytes).
    /// </summary>
    public long UncompressedBytes { get; set; }

    /// <summary>
    /// CycloneDX components counted in this chunk's payload at ingestion time.
    /// </summary>
    public int ComponentCount { get; set; }

    /// <summary>
    /// Paths skipped by the agent pre-flight safety scan (reparse points, junctions,
    /// broken symlinks, OneDrive/cloud placeholders) — never a silent coverage drop.
    /// </summary>
    public int SkippedPathsCount { get; set; }

    /// <summary>
    /// syft stderr warning lines captured for this chunk (e.g. 'Access is denied').
    /// </summary>
    public int WarningCount { get; set; }

    /// <summary>
    /// Bounded JSON array (≤20 entries) of truncated warning samples.
    /// </summary>
    public string? SampleWarningsJson { get; set; }

    /// <summary>
    /// Truncated error summary when the chunk failed or timed out.
    /// </summary>
    public string? ErrorSummary { get; set; }

    public string? SyftVersion { get; set; }

    /// <summary>
    /// Dynamic excludes (/proc/mounts on Linux) reported for this chunk (JSON array string).
    /// </summary>
    public string? DynamicExcludesJson { get; set; }

    /// <summary>
    /// Defender temp-dir exclusion telemetry: 'Present' | 'Absent' | 'Unknown' | 'NotApplicable'.
    /// </summary>
    public string? DefenderExclusionStatus { get; set; }

    /// <summary>
    /// Gzipped CycloneDX payload retained for the LATEST successful upload of this
    /// ChunkId per host (IsLatestForChunk = true) so the deterministic merge can
    /// combine newly succeeded chunks without re-scanning. Capped by
    /// SecurityAuditOptions.MaxSbomUploadBytes; null for non-completed chunks.
    /// </summary>
    public byte[]? ContentGzip { get; set; }

    /// <summary>
    /// Hex SHA-256 of <see cref="ContentGzip"/> for change detection.
    /// </summary>
    public string? Sha256 { get; set; }

    /// <summary>
    /// Marks the row whose ContentGzip participates in the next merge for this
    /// (HostId, ChunkId). Exactly one completed row per chunk carries true.
    /// </summary>
    public bool IsLatestForChunk { get; set; }
}