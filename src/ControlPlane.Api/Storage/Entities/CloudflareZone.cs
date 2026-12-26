namespace ControlPlane.Api.Storage.Entities;

/// <summary>
/// Auto-discovered Cloudflare DNS zone and its cached status, metrics, and drift overrides.
/// </summary>
public class CloudflareZone
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string ZoneId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Status { get; set; } = "active";

    public string? PlanName { get; set; }

    public bool Enabled { get; set; } = true;

    public string? ExpectedTargetIpsJson { get; set; }

    public string? ExpectedExposureOverridesJson { get; set; }

    public string? SslMode { get; set; }

    public DateTimeOffset? CertExpiresAt { get; set; }

    public string? EdgeMetricsJson { get; set; }

    public DateTimeOffset? LastSyncedAt { get; set; }

    public string? LastSyncError { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<CloudflareSnapshot> Snapshots { get; set; } = [];
}
