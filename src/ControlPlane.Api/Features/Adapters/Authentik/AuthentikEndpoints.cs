using System.Text.Json;
using ControlPlane.Api.Features.Orchestration.Temporal;
using ControlPlane.Api.Features.Orchestration.Temporal.Scheduling;
using ControlPlane.Api.Features.Security;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Temporalio.Client;

namespace ControlPlane.Api.Features.Adapters.Authentik;

public static class AuthentikEndpoints
{
    public static IEndpointRouteBuilder MapAuthentikEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/security/authentik")
            .WithTags("Authentik")
            .RequireAuthorization();

        group.MapGet("/config", async (ControlPlaneDbContext db, CancellationToken ct) =>
        {
            var cfg = await db.AuthentikConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Id == 1, ct);
            if (cfg == null)
            {
                return Results.Ok(new AuthentikConfigDto(
                    false, string.Empty, string.Empty, false, false, false, false,
                    null, null, null, null, null, [], 60, 30, 7, 25, null, null, null));
            }

            var scopes = JsonSerializer.Deserialize<List<string>>(cfg.DefaultScopeMappingsJson) ?? [];
            return Results.Ok(new AuthentikConfigDto(
                true,
                cfg.BaseUrl,
                cfg.IssuerUrlTemplate,
                cfg.AllowSelfSignedCert,
                cfg.AllowWildcardRedirectUris,
                !string.IsNullOrWhiteSpace(cfg.ReadTokenEncrypted),
                !string.IsNullOrWhiteSpace(cfg.WriteTokenEncrypted),
                !string.IsNullOrWhiteSpace(cfg.ReadTokenEncrypted) ? AuthentikConstants.MaskedPlaceholder : null,
                !string.IsNullOrWhiteSpace(cfg.WriteTokenEncrypted) ? AuthentikConstants.MaskedPlaceholder : null,
                cfg.DefaultAuthFlowId,
                cfg.DefaultInvalFlowId,
                cfg.DefaultSigningKeyId,
                scopes,
                cfg.SyncIntervalMinutes,
                cfg.CertWarnDays,
                cfg.CertCriticalDays,
                cfg.FailedLoginThreshold,
                cfg.LastReadTokenCheckAt,
                cfg.LastWriteTokenCheckAt,
                cfg.UpdatedAt));
        }).RequireAuthorization(AuthConstants.RequireViewer);

        group.MapPost("/config/test-read", async (
            AuthentikTestConnectionRequest req,
            IAuthentikReadClient readClient,
            CancellationToken ct) =>
        {
            var result = await readClient.TestReadTokenAsync(req.BaseUrl, req.Token, req.AllowSelfSignedCert, ct);
            return Results.Ok(result);
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        group.MapPost("/config/test-write", async (
            AuthentikTestConnectionRequest req,
            IAuthentikWriteClient writeClient,
            CancellationToken ct) =>
        {
            var result = await writeClient.TestWriteTokenAsync(req.BaseUrl, req.Token, req.AllowSelfSignedCert, ct);
            return Results.Ok(result);
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        group.MapPost("/config", async (
            AuthentikConfigRequest req,
            ControlPlaneDbContext db,
            ISecretEncryptionService encryption,
            ITemporalScheduleService scheduleService,
            CancellationToken ct) =>
        {
            var cfg = await db.AuthentikConfigs.FirstOrDefaultAsync(c => c.Id == 1, ct);
            if (cfg == null)
            {
                if (string.IsNullOrWhiteSpace(req.ReadToken))
                {
                    return Results.BadRequest(new { error = "Read-only API token is required." });
                }

                cfg = new AuthentikConfig
                {
                    Id = 1,
                    ReadTokenEncrypted = encryption.Encrypt(req.ReadToken.Trim())
                };
                db.AuthentikConfigs.Add(cfg);
            }
            else if (!string.IsNullOrWhiteSpace(req.ReadToken) &&
                     !string.Equals(req.ReadToken.Trim(), AuthentikConstants.MaskedPlaceholder, StringComparison.Ordinal))
            {
                cfg.ReadTokenEncrypted = encryption.Encrypt(req.ReadToken.Trim());
            }

            cfg.BaseUrl = AuthentikRedirectUriValidator.NormalizeBaseUrl(req.BaseUrl);
            cfg.IssuerUrlTemplate = string.IsNullOrWhiteSpace(req.IssuerUrlTemplate)
                ? $"{cfg.BaseUrl}/application/o/{{slug}}/"
                : req.IssuerUrlTemplate.Trim();
            cfg.AllowSelfSignedCert = req.AllowSelfSignedCert;
            cfg.SyncIntervalMinutes = Math.Clamp(req.SyncIntervalMinutes, 15, 1440);
            cfg.CertWarnDays = Math.Clamp(req.CertWarnDays, 1, 365);
            cfg.CertCriticalDays = Math.Clamp(req.CertCriticalDays, 1, cfg.CertWarnDays);
            cfg.FailedLoginThreshold = Math.Clamp(req.FailedLoginThreshold, 1, 10000);
            cfg.UpdatedAt = DateTimeOffset.UtcNow;

            await db.SaveChangesAsync(ct);

            await scheduleService.EnsureIntervalScheduleAsync(
                TemporalScheduleIds.AuthentikSync,
                nameof(AuthentikSyncWorkflow),
                [],
                TimeSpan.FromMinutes(cfg.SyncIntervalMinutes),
                paused: false,
                ct);

            return Results.Ok(new { saved = true });
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        group.MapPatch("/config/defaults", async (
            AuthentikDefaultsPatchRequest req,
            ControlPlaneDbContext db,
            ISecretEncryptionService encryption,
            CancellationToken ct) =>
        {
            var cfg = await db.AuthentikConfigs.FirstOrDefaultAsync(c => c.Id == 1, ct);
            if (cfg == null)
            {
                return Results.BadRequest(new { error = "Configure Authentik base connection first." });
            }

            if (!string.IsNullOrWhiteSpace(req.WriteToken) &&
                !string.Equals(req.WriteToken.Trim(), AuthentikConstants.MaskedPlaceholder, StringComparison.Ordinal))
            {
                cfg.WriteTokenEncrypted = encryption.Encrypt(req.WriteToken.Trim());
            }

            // '' (UI "Not set") clears the saved default; whitespace normalizes to null
            // so an empty string is never persisted and never sent to Authentik as
            // authorization_flow / invalidation_flow / signing_key.
            if (req.DefaultAuthFlowId != null) cfg.DefaultAuthFlowId = AuthentikOptionalRefs.Normalize(req.DefaultAuthFlowId);
            if (req.DefaultInvalFlowId != null) cfg.DefaultInvalFlowId = AuthentikOptionalRefs.Normalize(req.DefaultInvalFlowId);
            if (req.DefaultSigningKeyId != null) cfg.DefaultSigningKeyId = AuthentikOptionalRefs.Normalize(req.DefaultSigningKeyId);
            if (req.DefaultScopeMappings != null) cfg.DefaultScopeMappingsJson = JsonSerializer.Serialize(req.DefaultScopeMappings);
            if (req.AllowWildcardRedirectUris.HasValue) cfg.AllowWildcardRedirectUris = req.AllowWildcardRedirectUris.Value;
            cfg.UpdatedAt = DateTimeOffset.UtcNow;

            await db.SaveChangesAsync(ct);
            return Results.Ok(new { saved = true });
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        group.MapDelete("/config", async (
            ControlPlaneDbContext db,
            ITemporalScheduleService scheduleService,
            CancellationToken ct) =>
        {
            var cfg = await db.AuthentikConfigs.FirstOrDefaultAsync(c => c.Id == 1, ct);
            if (cfg != null)
            {
                db.AuthentikConfigs.Remove(cfg);

                // Detaching Authentik must clear every cached projection of the previous
                // deployment (the UI promises cached data is cleared): apps cache rows,
                // Authentik drift findings, and snapshots. Cloudflare findings share the
                // unified table and must survive. Delete children before snapshots so the
                // SnapshotId FK (ON DELETE SET NULL) can never dangle.
                var cachedApps = await db.AuthentikAppsCache.ToListAsync(ct);
                if (cachedApps.Count > 0)
                {
                    db.AuthentikAppsCache.RemoveRange(cachedApps);
                }

                var authentikFindings = await db.NetworkDriftFindings
                    .Where(f => f.Source == "authentik")
                    .ToListAsync(ct);
                if (authentikFindings.Count > 0)
                {
                    db.NetworkDriftFindings.RemoveRange(authentikFindings);
                }

                await db.SaveChangesAsync(ct);

                var snapshots = await db.AuthentikSnapshots.ToListAsync(ct);
                if (snapshots.Count > 0)
                {
                    db.AuthentikSnapshots.RemoveRange(snapshots);
                }

                await db.SaveChangesAsync(ct);
            }

            await scheduleService.DeleteScheduleAsync(TemporalScheduleIds.AuthentikSync, ct);
            return Results.Ok(new { removed = true });
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        group.MapGet("/defaults/options", async (
            ControlPlaneDbContext db,
            IAuthentikReadClient readClient,
            ISecretEncryptionService encryption,
            CancellationToken ct) =>
        {
            var cfg = await db.AuthentikConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Id == 1, ct);
            if (cfg == null || string.IsNullOrWhiteSpace(cfg.ReadTokenEncrypted))
            {
                return Results.BadRequest(new { error = "Authentik is not configured." });
            }

            var token = encryption.Decrypt(cfg.ReadTokenEncrypted);
            var flows = await readClient.ListFlowsAsync(cfg.BaseUrl, token, cfg.AllowSelfSignedCert, ct);
            var keys = await readClient.ListCertificateKeypairsAsync(cfg.BaseUrl, token, cfg.AllowSelfSignedCert, ct);
            var scopes = await readClient.ListScopeMappingsAsync(cfg.BaseUrl, token, cfg.AllowSelfSignedCert, ct);

            return Results.Ok(new AuthentikDefaultsOptionsDto(flows, keys, scopes));
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        group.MapGet("/health", async (ControlPlaneDbContext db, CancellationToken ct) =>
        {
            var cfg = await db.AuthentikConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Id == 1, ct);
            if (cfg == null)
            {
                return Results.Ok(new AuthentikHealthDto(false, null, null, null, 0, 0, [], [], null, 0));
            }

            // SQLite cannot translate DateTimeOffset ORDER BY (dual-topology invariant);
            // snapshots are bounded to MaxSnapshots rows, so order in memory.
            var recentSnapshots = await db.AuthentikSnapshots.AsNoTracking().ToListAsync(ct);
            var latest = recentSnapshots.OrderByDescending(s => s.CapturedAt).FirstOrDefault();
            var driftCount = await db.NetworkDriftFindings.CountAsync(f => f.Source == "authentik", ct);

            if (latest == null)
            {
                return Results.Ok(new AuthentikHealthDto(true, null, null, null, 0, 0, [], [], null, driftCount));
            }

            var outposts = JsonSerializer.Deserialize<List<AuthentikOutpostSummaryDto>>(latest.OutpostSummaryJson) ?? [];
            var certs = JsonSerializer.Deserialize<List<AuthentikCertSummaryDto>>(latest.CertSummaryJson) ?? [];
            var events = JsonSerializer.Deserialize<AuthentikEventMetricsDto>(latest.EventMetricsJson);

            return Results.Ok(new AuthentikHealthDto(
                true,
                latest.CapturedAt,
                latest.Status,
                latest.ErrorMessage,
                latest.AppCount,
                latest.ProviderCount,
                outposts,
                certs,
                events,
                driftCount));
        }).RequireAuthorization(AuthConstants.RequireViewer);

        group.MapGet("/apps", async (ControlPlaneDbContext db, CancellationToken ct) =>
        {
            var rows = await db.AuthentikAppsCache.AsNoTracking().OrderBy(a => a.Name).ToListAsync(ct);
            var result = rows.Select(a => new AuthentikAppDto(
                a.AppSlug,
                a.AppPk,
                a.Name,
                a.LaunchUrl,
                a.Description,
                a.IconUrl,
                a.ProviderPk,
                a.ProviderType,
                a.ClientId,
                a.ClientType,
                JsonSerializer.Deserialize<List<AuthentikRedirectUriItem>>(a.RedirectUrisJson) ?? [],
                a.SigningKeyName,
                JsonSerializer.Deserialize<List<string>>(a.ScopeNamesJson) ?? [],
                JsonSerializer.Deserialize<List<string>>(a.BoundGroupsJson) ?? [],
                a.IsProtected,
                a.SyncedAt)).ToList();
            return Results.Ok(result);
        }).RequireAuthorization(AuthConstants.RequireViewer);

        group.MapGet("/providers", async (ControlPlaneDbContext db, CancellationToken ct) =>
        {
            var rows = await db.AuthentikAppsCache.AsNoTracking()
                .Where(a => a.ProviderPk != null)
                .OrderBy(a => a.Name)
                .ToListAsync(ct);
            return Results.Ok(rows.Select(a => new
            {
                providerPk = a.ProviderPk,
                providerType = a.ProviderType,
                appSlug = a.AppSlug,
                appName = a.Name,
                clientId = a.ClientId,
                clientType = a.ClientType,
                redirectUris = JsonSerializer.Deserialize<List<AuthentikRedirectUriItem>>(a.RedirectUrisJson) ?? [],
                signingKeyName = a.SigningKeyName,
                isProtected = a.IsProtected
            }));
        }).RequireAuthorization(AuthConstants.RequireViewer);

        group.MapGet("/groups", async (
            ControlPlaneDbContext db,
            IAuthentikReadClient readClient,
            ISecretEncryptionService encryption,
            CancellationToken ct) =>
        {
            var cfg = await db.AuthentikConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Id == 1, ct);
            if (cfg == null || string.IsNullOrWhiteSpace(cfg.ReadTokenEncrypted))
            {
                return Results.Ok(Array.Empty<AuthentikGroupRaw>());
            }

            var token = encryption.Decrypt(cfg.ReadTokenEncrypted);
            var groups = await readClient.ListGroupsAsync(cfg.BaseUrl, token, cfg.AllowSelfSignedCert, ct);
            return Results.Ok(groups);
        }).RequireAuthorization(AuthConstants.RequireViewer);

        group.MapGet("/drift-findings", async (ControlPlaneDbContext db, CancellationToken ct) =>
        {
            // SQLite cannot translate DateTimeOffset ORDER BY (dual-topology invariant);
            // authentik findings are bounded per sync, so order in memory.
            var findings = await db.NetworkDriftFindings.AsNoTracking()
                .Where(f => f.Source == "authentik")
                .ToListAsync(ct);
            return Results.Ok(findings.OrderByDescending(f => f.LastSeenAt).ToList());
        }).RequireAuthorization(AuthConstants.RequireViewer);

        group.MapPost("/sync", async (
            IAuthentikSyncService syncService,
            IOptions<TemporalOptions> temporalOptions,
            HttpContext http,
            CancellationToken ct,
            // [FromServices] + default so Minimal API never treats the Temporal client as a
            // body parameter, and stays null when Temporal:Enabled=false (no ITemporalClient registered).
            [FromServices] ITemporalClient? temporalClient = null) =>
        {
            var actor = http.User.Identity?.Name ?? "Operator";
            if (temporalClient != null && temporalOptions.Value.Enabled)
            {
                var workflowId = $"authentik-sync-manual-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
                await temporalClient.StartWorkflowAsync(
                    (AuthentikSyncWorkflow w) => w.RunAsync(),
                    new WorkflowOptions(workflowId, temporalOptions.Value.TaskQueue));
                return Results.Accepted(value: new { status = "started", workflowId });
            }

            var snapshot = await syncService.SyncNowAsync(trigger: "manual", initiatedBy: actor, ct: ct);
            return Results.Ok(snapshot);
        }).RequireAuthorization(AuthConstants.RequireOperator);

        group.MapGet("/rules", async (ControlPlaneDbContext db, CancellationToken ct) =>
        {
            var rules = await db.AuthentikDriftRules.AsNoTracking()
                .OrderBy(r => r.RuleType).ThenBy(r => r.MatchPattern)
                .Select(r => new AuthentikDriftRuleDto(r.Id, r.RuleType, r.MatchPattern, r.Reason, r.CreatedBy, r.CreatedAt))
                .ToListAsync(ct);
            return Results.Ok(rules);
        }).RequireAuthorization(AuthConstants.RequireViewer);

        group.MapPost("/rules", async (
            AuthentikDriftRuleRequest req,
            ControlPlaneDbContext db,
            HttpContext http,
            CancellationToken ct) =>
        {
            // Trim once and use the trimmed values for both validation and persistence so
            // the duplicate check can never disagree with what gets stored.
            var ruleType = req.RuleType?.Trim() ?? string.Empty;
            var pattern = req.MatchPattern?.Trim().ToLowerInvariant() ?? string.Empty;

            if (string.IsNullOrEmpty(ruleType) || string.IsNullOrEmpty(pattern))
            {
                return Results.BadRequest(new { error = "RuleType and MatchPattern are required." });
            }

            if (!AuthentikDriftRuleValidator.IsAllowedRuleType(ruleType))
            {
                return Results.BadRequest(new
                {
                    error = $"RuleType must be one of: {string.Join(", ", AuthentikDriftRuleValidator.AllowedRuleTypes)}."
                });
            }

            var exists = await db.AuthentikDriftRules.AnyAsync(r => r.RuleType == ruleType && r.MatchPattern == pattern, ct);
            if (exists)
            {
                return Results.Conflict(new { error = "Rule already exists." });
            }

            var rule = new AuthentikDriftRule
            {
                RuleType = ruleType,
                MatchPattern = pattern,
                Reason = req.Reason?.Trim(),
                CreatedBy = http.User.Identity?.Name ?? "Admin"
            };
            db.AuthentikDriftRules.Add(rule);
            await db.SaveChangesAsync(ct);

            return Results.Created($"/api/v1/security/authentik/rules/{rule.Id}",
                new AuthentikDriftRuleDto(rule.Id, rule.RuleType, rule.MatchPattern, rule.Reason, rule.CreatedBy, rule.CreatedAt));
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        group.MapDelete("/rules/{id:long}", async (
            long id,
            bool? confirmRemoveProtected,
            ControlPlaneDbContext db,
            CancellationToken ct) =>
        {
            var rule = await db.AuthentikDriftRules.FirstOrDefaultAsync(r => r.Id == id, ct);
            if (rule == null) return Results.NotFound();

            if (rule.RuleType == AuthentikConstants.RuleProtectedApp && confirmRemoveProtected != true)
            {
                return Results.Conflict(new
                {
                    requiresProtectedConfirmation = true,
                    message = $"Deleting protected_app rule '{rule.MatchPattern}' weakens self-lockout protection."
                });
            }

            db.AuthentikDriftRules.Remove(rule);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { deleted = true });
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        group.MapPost("/oidc-apps/preview", async (
            OidcAppPreviewRequest req,
            IAuthentikOnboardingService onboarding,
            CancellationToken ct) =>
        {
            var preview = await onboarding.PreviewOidcAppAsync(req, ct);
            if (preview.Errors.Any(e => e.StartsWith("CONFLICT:", StringComparison.Ordinal)))
            {
                return Results.Conflict(preview);
            }
            return Results.Ok(preview);
        }).RequireAuthorization(AuthConstants.RequireOperator);

        group.MapPost("/oidc-apps", async (
            OidcAppPreviewRequest req,
            IAuthentikOnboardingService onboarding,
            HttpContext http,
            CancellationToken ct) =>
        {
            // Never allow proxies/browsers to cache one-time client secrets.
            http.Response.Headers.CacheControl = "no-store";
            var actor = http.User.Identity?.Name ?? "Operator";
            var result = await onboarding.CreateOidcAppAsync(req, actor, ct);
            return result.Success ? Results.Ok(result) : Results.BadRequest(result);
        }).RequireAuthorization(AuthConstants.RequireOperator);

        group.MapPatch("/providers/{providerPk:int}/redirect-uris", async (
            int providerPk,
            UpdateRedirectUrisRequest req,
            IAuthentikOnboardingService onboarding,
            HttpContext http,
            CancellationToken ct) =>
        {
            var actor = http.User.Identity?.Name ?? "Operator";
            var result = await onboarding.UpdateRedirectUrisAsync(providerPk, req, actor, ct);
            if (result.RequiresProtectedConfirmation)
            {
                return Results.Conflict(result);
            }
            return result.Success ? Results.Ok(result) : Results.BadRequest(result);
        }).RequireAuthorization(AuthConstants.RequireOperator);

        return app;
    }
}
