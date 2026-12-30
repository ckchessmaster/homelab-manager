using System.Text.Json;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;

namespace ControlPlane.Api.Features.Adapters.Authentik;

public interface IAuthentikDriftCorrelationService
{
    Task<int> ReconcileFindingsAsync(
        AuthentikConfig config,
        List<AuthentikCertSummaryDto> certs,
        AuthentikEventMetricsDto eventMetrics,
        CancellationToken ct = default);
}

/// <summary>
/// Evaluates Authentik identity drift rules (cert expiry, failed login spikes,
/// redirect URI hygiene, orphaned OIDC apps) and reconciles rows in the unified
/// <c>controlplane.network_drift_findings</c> table with <c>source = 'authentik'</c>.
/// Preserves <c>FirstSeenAt</c> for existing finding IDs and removes resolved stale rows.
/// </summary>
public class AuthentikDriftCorrelationService : IAuthentikDriftCorrelationService
{
    private readonly ControlPlaneDbContext _db;
    private readonly ILogger<AuthentikDriftCorrelationService> _logger;

    public AuthentikDriftCorrelationService(
        ControlPlaneDbContext db,
        ILogger<AuthentikDriftCorrelationService> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task<int> ReconcileFindingsAsync(
        AuthentikConfig config,
        List<AuthentikCertSummaryDto> certs,
        AuthentikEventMetricsDto eventMetrics,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var rules = await _db.AuthentikDriftRules.AsNoTracking().ToListAsync(ct);
        var apps = await _db.AuthentikAppsCache.AsNoTracking().ToListAsync(ct);

        var publicAllowlist = rules
            .Where(r => r.RuleType == AuthentikConstants.RulePublicAllowlist)
            .Select(r => r.MatchPattern.ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var desired = new Dictionary<string, NetworkDriftFinding>(StringComparer.Ordinal);

        // 1. Signing certificate expiry warnings
        foreach (var cert in certs)
        {
            if (cert.DaysRemaining is null) continue;
            if (cert.DaysRemaining <= config.CertCriticalDays)
            {
                var id = $"authentik:cert_expiry:{cert.Pk}";
                desired[id] = new NetworkDriftFinding
                {
                    Id = id,
                    Source = "authentik",
                    Category = "cert_expiry_warning",
                    Severity = "critical",
                    Evidence = $"Signing certificate '{cert.Name}' expires in {cert.DaysRemaining} day(s).",
                    Recommendation = "Rotate the Authentik signing certificate immediately to prevent OIDC outages.",
                    FirstSeenAt = now,
                    LastSeenAt = now
                };
            }
            else if (cert.DaysRemaining <= config.CertWarnDays)
            {
                var id = $"authentik:cert_expiry:{cert.Pk}";
                desired[id] = new NetworkDriftFinding
                {
                    Id = id,
                    Source = "authentik",
                    Category = "cert_expiry_warning",
                    Severity = "warning",
                    Evidence = $"Signing certificate '{cert.Name}' expires in {cert.DaysRemaining} day(s).",
                    Recommendation = "Schedule certificate rotation in Authentik before expiry.",
                    FirstSeenAt = now,
                    LastSeenAt = now
                };
            }
        }

        // 2. Failed login spike (24h window)
        if (eventMetrics.SpikeDetected)
        {
            const string id = "authentik:failed_login_spike:24h";
            desired[id] = new NetworkDriftFinding
            {
                Id = id,
                Source = "authentik",
                Category = "failed_login_spike",
                Severity = eventMetrics.FailedLogins24h >= eventMetrics.Threshold * 2 ? "critical" : "warning",
                Evidence = $"{eventMetrics.FailedLogins24h} failed logins in the last 24h (threshold: {eventMetrics.Threshold}).",
                Recommendation = "Inspect Authentik event logs and verify rate-limiting/MFA policies.",
                FirstSeenAt = now,
                LastSeenAt = now
            };
        }

        // 3. Per-app checks: redirect URI hygiene & orphaned OIDC apps
        foreach (var app in apps)
        {
            if (publicAllowlist.Contains(app.AppSlug.ToLowerInvariant()))
            {
                continue;
            }

            if (string.Equals(app.ProviderType, "oauth2", StringComparison.OrdinalIgnoreCase))
            {
                var uris = JsonSerializer.Deserialize<List<AuthentikRedirectUriItem>>(app.RedirectUrisJson) ?? [];
                if (uris.Count == 0)
                {
                    var id = $"authentik:orphaned_oidc:{app.AppSlug}";
                    desired[id] = new NetworkDriftFinding
                    {
                        Id = id,
                        Source = "authentik",
                        Category = "orphaned_oidc_app",
                        Severity = "info",
                        AppSlug = app.AppSlug,
                        ProviderPk = app.ProviderPk,
                        Evidence = $"OIDC application '{app.Name}' ({app.AppSlug}) has no redirect URIs configured.",
                        Recommendation = "Configure strict HTTPS redirect URIs or remove unused provider bindings in Authentik.",
                        FirstSeenAt = now,
                        LastSeenAt = now
                    };
                }
                else
                {
                    foreach (var uri in uris)
                    {
                        if (uri.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            uri.Url.Contains('*'))
                        {
                            var id = $"authentik:redirect_uri:{app.AppSlug}";
                            desired[id] = new NetworkDriftFinding
                            {
                                Id = id,
                                Source = "authentik",
                                Category = "redirect_uri_mismatch",
                                Severity = "warning",
                                AppSlug = app.AppSlug,
                                ProviderPk = app.ProviderPk,
                                CurrentTarget = uri.Url,
                                Evidence = $"Application '{app.Name}' has non-strict redirect URI '{uri.Url}'.",
                                Recommendation = "Replace HTTP or wildcard redirect URIs with exact https:// URLs.",
                                FirstSeenAt = now,
                                LastSeenAt = now
                            };
                            break;
                        }
                    }
                }
            }
        }

        // Reconcile DB rows for source = 'authentik'
        var existing = await _db.NetworkDriftFindings
            .Where(f => f.Source == "authentik")
            .ToListAsync(ct);

        var existingById = existing.ToDictionary(f => f.Id, StringComparer.Ordinal);

        // Remove stale resolved findings
        foreach (var stale in existing.Where(e => !desired.ContainsKey(e.Id)))
        {
            _db.NetworkDriftFindings.Remove(stale);
        }

        // Upsert active findings preserving FirstSeenAt
        foreach (var (id, finding) in desired)
        {
            if (existingById.TryGetValue(id, out var current))
            {
                current.Category = finding.Category;
                current.Severity = finding.Severity;
                current.Hostname = finding.Hostname;
                current.AppSlug = finding.AppSlug;
                current.ProviderPk = finding.ProviderPk;
                current.CurrentTarget = finding.CurrentTarget;
                current.ExpectedTarget = finding.ExpectedTarget;
                current.Evidence = finding.Evidence;
                current.Recommendation = finding.Recommendation;
                current.LastSeenAt = now;
            }
            else
            {
                _db.NetworkDriftFindings.Add(finding);
            }
        }

        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Reconciled {Count} Authentik drift findings.", desired.Count);
        return desired.Count;
    }
}
