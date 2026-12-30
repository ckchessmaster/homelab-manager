using System.Text.Json.Serialization;

namespace ControlPlane.Api.Features.Adapters.Authentik;

public static class AuthentikConstants
{
    public const string HttpClientName = "authentik-standard";
    public const string InsecureHttpClientName = "authentik-insecure";
    public const string SyncScheduleId = "authentik-sync-schedule";
    public const int MaxSnapshots = 30;
    public const string MaskedPlaceholder = "••••••••";

    public const string RulePublicAllowlist = "public_allowlist";
    public const string RuleExternalApp = "external_app";
    public const string RuleProtectedApp = "protected_app";
}

/// <summary>
/// Normalization for optional Authentik object references (flow / signing-key PKs).
/// Empty or whitespace values collapse to null so '' is never persisted as a default
/// and never sent to Authentik as authorization_flow / invalidation_flow / signing_key.
/// </summary>
public static class AuthentikOptionalRefs
{
    public static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// Allowlist validation for Authentik drift rule types. Shared by the REST API and
/// future MCP tools so arbitrary rule types can never be persisted.
/// </summary>
public static class AuthentikDriftRuleValidator
{
    public static readonly IReadOnlyList<string> AllowedRuleTypes =
    [
        AuthentikConstants.RulePublicAllowlist,
        AuthentikConstants.RuleExternalApp,
        AuthentikConstants.RuleProtectedApp
    ];

    public static bool IsAllowedRuleType(string? ruleType) =>
        !string.IsNullOrWhiteSpace(ruleType) &&
        AllowedRuleTypes.Contains(ruleType.Trim(), StringComparer.Ordinal);
}

/// <summary>
/// Authentik 2024.10+ redirect_uris object schema.
/// </summary>
public sealed record AuthentikRedirectUriItem(
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("matching_mode")] string MatchingMode = "strict",
    [property: JsonPropertyName("redirect_uri_type")] string RedirectUriType = "authorization");

// Raw deserialization DTOs from Authentik REST API v3.
// IMPORTANT: AuthentikOAuth2ProviderRaw intentionally omits client_secret so it is
// never deserialized, buffered, cached, or logged by the read-only client.

public sealed record AuthentikPagination(
    [property: JsonPropertyName("next")] int? Next,
    [property: JsonPropertyName("count")] int Count);

public sealed record AuthentikPagedResponse<T>(
    [property: JsonPropertyName("pagination")] AuthentikPagination? Pagination,
    [property: JsonPropertyName("results")] List<T> Results);

public sealed record AuthentikApplicationRaw(
    [property: JsonPropertyName("pk")] string Pk,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("slug")] string Slug,
    [property: JsonPropertyName("provider")] int? Provider,
    [property: JsonPropertyName("meta_launch_url")] string? MetaLaunchUrl,
    [property: JsonPropertyName("meta_description")] string? MetaDescription,
    [property: JsonPropertyName("meta_icon")] string? MetaIcon);

public sealed record AuthentikOAuth2ProviderRaw(
    [property: JsonPropertyName("pk")] int Pk,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("client_id")] string? ClientId,
    [property: JsonPropertyName("client_type")] string? ClientType,
    [property: JsonPropertyName("redirect_uris")] List<AuthentikRedirectUriItem>? RedirectUris,
    [property: JsonPropertyName("signing_key")] string? SigningKey,
    [property: JsonPropertyName("property_mappings")] List<string>? PropertyMappings);

public sealed record AuthentikProxyProviderRaw(
    [property: JsonPropertyName("pk")] int Pk,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("external_host")] string? ExternalHost,
    [property: JsonPropertyName("internal_host")] string? InternalHost,
    [property: JsonPropertyName("mode")] string? Mode);

public sealed record AuthentikOutpostRaw(
    [property: JsonPropertyName("pk")] string Pk,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("managed")] string? Managed,
    [property: JsonPropertyName("config")] Dictionary<string, object>? Config);

public sealed record AuthentikCertKeypairRaw(
    [property: JsonPropertyName("pk")] string Pk,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("cert_expiry")] DateTimeOffset? CertExpiry,
    [property: JsonPropertyName("cert_subject")] string? CertSubject,
    [property: JsonPropertyName("fingerprint_sha256")] string? FingerprintSha256);

public sealed record AuthentikGroupRaw(
    [property: JsonPropertyName("pk")] string Pk,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("is_superuser")] bool IsSuperuser);

public sealed record AuthentikFlowRaw(
    [property: JsonPropertyName("pk")] string Pk,
    [property: JsonPropertyName("slug")] string Slug,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("designation")] string? Designation);

public sealed record AuthentikScopeMappingRaw(
    [property: JsonPropertyName("pk")] string Pk,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("scope_name")] string? ScopeName);

public sealed record AuthentikPolicyBindingRaw(
    [property: JsonPropertyName("pk")] string Pk,
    [property: JsonPropertyName("target")] string? Target,
    [property: JsonPropertyName("group")] string? Group,
    [property: JsonPropertyName("enabled")] bool Enabled);

/// <summary>
/// Minimal event payload read solely for in-memory aggregation; raw user/IP fields
/// are intentionally omitted and never stored or logged.
/// </summary>
public sealed record AuthentikEventMinimalRaw(
    [property: JsonPropertyName("action")] string? Action,
    [property: JsonPropertyName("created")] DateTimeOffset Created);

// API / UI DTOs

public sealed record AuthentikConfigDto(
    bool Configured,
    string BaseUrl,
    string IssuerUrlTemplate,
    bool AllowSelfSignedCert,
    bool AllowWildcardRedirectUris,
    bool HasReadToken,
    bool HasWriteToken,
    string? ReadTokenMasked,
    string? WriteTokenMasked,
    string? DefaultAuthFlowId,
    string? DefaultInvalFlowId,
    string? DefaultSigningKeyId,
    List<string> DefaultScopeMappings,
    int SyncIntervalMinutes,
    int CertWarnDays,
    int CertCriticalDays,
    int FailedLoginThreshold,
    DateTimeOffset? LastReadTokenCheckAt,
    DateTimeOffset? LastWriteTokenCheckAt,
    DateTimeOffset? UpdatedAt);

public sealed record AuthentikConfigRequest(
    string BaseUrl,
    string? IssuerUrlTemplate,
    bool AllowSelfSignedCert,
    string? ReadToken,
    int SyncIntervalMinutes = 60,
    int CertWarnDays = 30,
    int CertCriticalDays = 7,
    int FailedLoginThreshold = 25);

public sealed record AuthentikDefaultsPatchRequest(
    string? WriteToken,
    string? DefaultAuthFlowId,
    string? DefaultInvalFlowId,
    string? DefaultSigningKeyId,
    List<string>? DefaultScopeMappings,
    bool? AllowWildcardRedirectUris);

public sealed record AuthentikTestConnectionRequest(
    string BaseUrl,
    string Token,
    bool AllowSelfSignedCert);

public sealed record AuthentikTestConnectionResult(
    bool Ok,
    string Message,
    int? AppCount = null);

public sealed record AuthentikOutpostSummaryDto(
    string Pk,
    string Name,
    string? Type,
    string Status);

public sealed record AuthentikCertSummaryDto(
    string Pk,
    string Name,
    DateTimeOffset? CertExpiry,
    int? DaysRemaining,
    string Severity);

public sealed record AuthentikEventMetricsDto(
    int FailedLogins24h,
    int Threshold,
    bool SpikeDetected,
    DateTimeOffset WindowStart);

public sealed record AuthentikHealthDto(
    bool Configured,
    DateTimeOffset? LastSyncAt,
    string? LastSyncStatus,
    string? LastError,
    int AppCount,
    int ProviderCount,
    List<AuthentikOutpostSummaryDto> Outposts,
    List<AuthentikCertSummaryDto> Certificates,
    AuthentikEventMetricsDto? Events,
    int DriftCount);

public sealed record AuthentikAppDto(
    string AppSlug,
    string AppPk,
    string Name,
    string? LaunchUrl,
    string? Description,
    string? IconUrl,
    string? ProviderPk,
    string? ProviderType,
    string? ClientId,
    string? ClientType,
    List<AuthentikRedirectUriItem> RedirectUris,
    string? SigningKeyName,
    List<string> ScopeNames,
    List<string> BoundGroups,
    bool IsProtected,
    DateTimeOffset SyncedAt);

public sealed record AuthentikDriftRuleDto(
    long Id,
    string RuleType,
    string MatchPattern,
    string? Reason,
    string? CreatedBy,
    DateTimeOffset CreatedAt);

public sealed record AuthentikDriftRuleRequest(
    string RuleType,
    string MatchPattern,
    string? Reason);

public sealed record AuthentikDefaultsOptionsDto(
    List<AuthentikFlowRaw> Flows,
    List<AuthentikCertKeypairRaw> SigningKeys,
    List<AuthentikScopeMappingRaw> ScopeMappings);

public sealed record RedirectUriValidationResult(
    bool Valid,
    List<string> Errors,
    List<string> Warnings,
    List<AuthentikRedirectUriItem> Normalized);

public static class AuthentikRedirectUriValidator
{
    public static RedirectUriValidationResult Validate(
        IEnumerable<string> uris,
        bool allowWildcards = false)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var normalized = new List<AuthentikRedirectUriItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in uris)
        {
            var trimmed = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            if (trimmed.Contains('#'))
            {
                errors.Add($"Redirect URI '{trimmed}' must not contain a fragment ('#').");
                continue;
            }

            if (trimmed.Contains('*') && !allowWildcards)
            {
                errors.Add($"Redirect URI '{trimmed}' contains a wildcard ('*'), which is disabled by policy.");
                continue;
            }

            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed) ||
                !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Redirect URI '{trimmed}' must be an absolute https:// URI.");
                continue;
            }

            if (trimmed.EndsWith('/'))
            {
                warnings.Add($"Redirect URI '{trimmed}' has a trailing slash; verify the client does not expect '{trimmed.TrimEnd('/')}'.");
            }
            else if (parsed.AbsolutePath.Length > 1 && !parsed.AbsolutePath.EndsWith('/'))
            {
                // Non-blocking informational check for duplicate trailing-slash ambiguity
                if (seen.Contains(trimmed + "/"))
                {
                    warnings.Add($"Both '{trimmed}' and '{trimmed}/' are present.");
                }
            }

            if (seen.Add(trimmed))
            {
                normalized.Add(new AuthentikRedirectUriItem(trimmed, "strict", "authorization"));
            }
        }

        if (normalized.Count == 0 && errors.Count == 0)
        {
            errors.Add("At least one valid https:// redirect URI is required.");
        }

        return new RedirectUriValidationResult(errors.Count == 0, errors, warnings, normalized);
    }

    public static string NormalizeBaseUrl(string baseUrl) =>
        (baseUrl ?? string.Empty).Trim().TrimEnd('/');

    public static string BuildIssuerUrl(string template, string baseUrl, string slug)
    {
        var t = string.IsNullOrWhiteSpace(template)
            ? $"{NormalizeBaseUrl(baseUrl)}/application/o/{{slug}}/"
            : template.Trim();
        return t.Replace("{slug}", slug, StringComparison.OrdinalIgnoreCase)
            .Replace("{baseUrl}", NormalizeBaseUrl(baseUrl), StringComparison.OrdinalIgnoreCase);
    }

    public static string? ExtractSlugFromAuthority(string? authority)
    {
        if (string.IsNullOrWhiteSpace(authority)) return null;
        var marker = "/application/o/";
        var idx = authority.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var rest = authority[(idx + marker.Length)..].Trim('/');
        if (string.IsNullOrWhiteSpace(rest)) return null;
        var slash = rest.IndexOf('/');
        return slash >= 0 ? rest[..slash] : rest;
    }
}

public sealed record OidcAppPreviewRequest(
    string Name,
    string? Slug,
    string? LaunchUrl,
    string? Description,
    string? IconUrl,
    List<string> RedirectUris,
    List<string> AllowedGroupIds,
    string ClientType = "confidential");

public sealed record OidcAppPreviewResponse(
    bool Valid,
    List<string> Errors,
    List<string> Warnings,
    string Slug,
    string ProviderName,
    string IssuerUrl,
    object ProviderPayload,
    object ApplicationPayload,
    List<object> PolicyBindingPayloads);

public sealed record OidcAppCreateResult(
    bool Success,
    string? AppSlug,
    int? ProviderPk,
    string? ClientId,
    string? ClientSecret,
    string? IssuerUrl,
    string? Error,
    string? FailedStep,
    string? RollbackStatus,
    List<string> OrphanedResources,
    string? SecretHandoffNote = null);

public sealed record UpdateRedirectUrisRequest(
    List<string> RedirectUris,
    bool ConfirmProtectedApp = false);

public sealed record UpdateRedirectUrisResult(
    bool Success,
    bool RequiresProtectedConfirmation,
    string? AppSlug,
    string? Warning,
    List<string> Errors,
    List<AuthentikRedirectUriItem> RedirectUris);
