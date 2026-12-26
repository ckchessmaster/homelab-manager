namespace ControlPlane.Api.Storage.Entities;

/// <summary>
/// Point-in-time snapshot of a Cloudflare zone's DNS records, SSL/TLS state, and edge metrics.
/// Retained up to 30 snapshots per zone.
/// </summary>
public class CloudflareSnapshot
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string ZoneId { get; set; } = string.Empty;

    public string Trigger { get; set; } = "scheduled";

    public string? InitiatedBy { get; set; }

    public DateTimeOffset CapturedAt { get; set; } = DateTimeOffset.UtcNow;

    public string RecordsJson { get; set; } = "[]";

    public string ZoneStateJson { get; set; } = "{}";

    public string? EdgeMetricsJson { get; set; }

    public int RecordCount { get; set; }

    public string ContentHash { get; set; } = string.Empty;

    public CloudflareZone Zone { get; set; } = null!;
}
