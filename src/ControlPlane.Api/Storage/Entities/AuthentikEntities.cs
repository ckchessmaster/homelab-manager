namespace ControlPlane.Api.Storage.Entities;

/// <summary>
/// Singleton Authentik configuration and OIDC onboarding defaults.
/// Tokens are stored encrypted with AES-256-GCM via ISecretEncryptionService.
/// No client_secret column exists anywhere in ControlPlane's database.
/// </summary>
public class AuthentikConfig
{
    public int Id { get; set; } = 1;
    public string BaseUrl { get; set; } = string.Empty;
    public string IssuerUrlTemplate { get; set; } = string.Empty;
    public bool AllowSelfSignedCert { get; set; }
    public bool AllowWildcardRedirectUris { get; set; }
    public string ReadTokenEncrypted { get; set; } = string.Empty;
    public string? WriteTokenEncrypted { get; set; }
    public string? DefaultAuthFlowId { get; set; }
    public string? DefaultInvalFlowId { get; set; }
    public string? DefaultSigningKeyId { get; set; }
    public string DefaultScopeMappingsJson { get; set; } = "[]";
    public int SyncIntervalMinutes { get; set; } = 60;
    public int CertWarnDays { get; set; } = 30;
    public int CertCriticalDays { get; set; } = 7;
    public int FailedLoginThreshold { get; set; } = 25;
    public DateTimeOffset? LastReadTokenCheckAt { get; set; }
    public DateTimeOffset? LastWriteTokenCheckAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Periodic read-only snapshot metadata and summary metrics (retain last 30).
/// </summary>
public class AuthentikSnapshot
{
    public long Id { get; set; }
    public DateTimeOffset CapturedAt { get; set; } = DateTimeOffset.UtcNow;
    public string Trigger { get; set; } = "scheduled";
    public string? InitiatedBy { get; set; }
    public string Status { get; set; } = "ok";
    public string? ErrorMessage { get; set; }
    public int AppCount { get; set; }
    public int ProviderCount { get; set; }
    public string OutpostSummaryJson { get; set; } = "[]";
    public string CertSummaryJson { get; set; } = "[]";
    public string EventMetricsJson { get; set; } = "{}";
}

/// <summary>
/// Cached read-only projection of Authentik applications and OAuth2/OIDC/Proxy providers.
/// Never stores client_secret.
/// </summary>
public class AuthentikAppCache
{
    public string AppSlug { get; set; } = string.Empty;
    public string AppPk { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? LaunchUrl { get; set; }
    public string? Description { get; set; }
    public string? IconUrl { get; set; }
    public string? ProviderPk { get; set; }
    public string? ProviderType { get; set; }
    public string? ClientId { get; set; }
    public string? ClientType { get; set; }
    public string RedirectUrisJson { get; set; } = "[]";
    public string? SigningKeyName { get; set; }
    public string ScopeNamesJson { get; set; } = "[]";
    public string BoundGroupsJson { get; set; } = "[]";
    public bool IsProtected { get; set; }
    public long? SnapshotId { get; set; }
    public DateTimeOffset SyncedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Allowlists, exceptions, and protected-app rules for Authentik drift correlation.
/// </summary>
public class AuthentikDriftRule
{
    public long Id { get; set; }
    public string RuleType { get; set; } = string.Empty;
    public string MatchPattern { get; set; } = string.Empty;
    public string? Reason { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Unified cross-layer drift findings table storing both Cloudflare and Authentik findings.
/// </summary>
public class NetworkDriftFinding
{
    public string Id { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Severity { get; set; } = string.Empty;
    public string? Hostname { get; set; }
    public string? ZoneId { get; set; }
    public string? ZoneName { get; set; }
    public string? AppSlug { get; set; }
    public string? ProviderPk { get; set; }
    public string? RecordType { get; set; }
    public string? CurrentTarget { get; set; }
    public string? ExpectedTarget { get; set; }
    public bool? Proxied { get; set; }
    public string Evidence { get; set; } = string.Empty;
    public string Recommendation { get; set; } = string.Empty;
    public DateTimeOffset FirstSeenAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenAt { get; set; } = DateTimeOffset.UtcNow;
}
