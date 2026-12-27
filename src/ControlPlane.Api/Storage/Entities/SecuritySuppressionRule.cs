namespace ControlPlane.Api.Storage.Entities;

/// <summary>
/// Operator-authored suppression rule that auto-ignores matching open security
/// findings (e.g. unfixable distro advisories with no available upgrade path).
/// Rules may be fleet-wide (null <see cref="AssetId"/>) or scoped to one asset,
/// may expire, and never suppress CISA KEV findings when auto-resurface is on.
/// </summary>
public class SecuritySuppressionRule
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Match dimension: 'cve', 'advisory', 'package', or 'fingerprint'.
    /// </summary>
    public string MatchType { get; set; } = "cve";

    /// <summary>
    /// Exact (case-insensitive) value matched against the finding's CVE id,
    /// advisory id, package name, or computed fingerprint depending on
    /// <see cref="MatchType"/>.
    /// </summary>
    public string MatchValue { get; set; } = string.Empty;

    /// <summary>
    /// Optional asset scope (host GUID, composite workload id, ...). Null = fleet-wide rule.
    /// </summary>
    public string? AssetId { get; set; }

    /// <summary>
    /// Required operator justification shown in the UI and audit trail.
    /// </summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>
    /// Authenticated user or MCP agent that created the rule.
    /// </summary>
    public string CreatedBy { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Optional expiry; null = never expires. Expired rules stop suppressing
    /// (and previously suppressed findings resurface on the next evaluation).
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    public bool IsActive { get; set; } = true;
}