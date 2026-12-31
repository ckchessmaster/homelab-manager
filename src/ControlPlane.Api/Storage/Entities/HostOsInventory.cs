namespace ControlPlane.Api.Storage.Entities;

/// <summary>
/// Tier 1 fast native OS installed-software inventory, decoupled from both the
/// 10s WebSocket heartbeat (pending updates only) and the deep chunked syft scan
/// (Tier 2). One row per host (upserted on each agent inventory upload): Windows
/// Registry Uninstall (+ best-effort winget), Linux dpkg-query / rpm -qa / apk.
/// </summary>
public class HostOsInventory
{
    /// <summary>
    /// Host that produced the inventory (primary key + cascade delete with the host).
    /// </summary>
    public Guid HostId { get; set; }

    public Host Host { get; set; } = null!;

    /// <summary>
    /// When the agent collected the snapshot (agent clock, reported in the payload).
    /// </summary>
    public DateTimeOffset CollectedAt { get; set; }

    /// <summary>
    /// Server receive timestamp (used for staleness display alongside CollectedAt).
    /// </summary>
    public DateTimeOffset ReceivedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// JSON array of inventory sources, e.g. '["registry","winget"]', '["dpkg"]'.
    /// </summary>
    public string SourcesJson { get; set; } = "[]";

    public int PackageCount { get; set; }

    public string? OsDistro { get; set; }

    public string? OsVersion { get; set; }

    public string? OsCodename { get; set; }

    /// <summary>
    /// Gzipped JSON array of { name, version, publisher, architecture, source,
    /// installDate } entries; bounded by SecurityAuditOptions.MaxOsInventoryUploadBytes.
    /// </summary>
    public byte[] PayloadGzip { get; set; } = Array.Empty<byte>();

    /// <summary>
    /// Hex SHA-256 of <see cref="PayloadGzip"/> for change detection.
    /// </summary>
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>
    /// Bounded JSON array of non-fatal collection warnings (e.g. 'winget unavailable
    /// while Registry succeeded').
    /// </summary>
    public string? WarningsJson { get; set; }
}