using System.Text.Json;
using System.Text.RegularExpressions;
using ControlPlane.Api.Features.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;

namespace ControlPlane.Api.Features.Adapters.Authentik;

public interface IAuthentikOnboardingService
{
    Task<OidcAppPreviewResponse> PreviewOidcAppAsync(OidcAppPreviewRequest request, CancellationToken ct = default);
    Task<OidcAppCreateResult> CreateOidcAppAsync(OidcAppPreviewRequest request, string initiatedBy, CancellationToken ct = default);
    Task<UpdateRedirectUrisResult> UpdateRedirectUrisAsync(int providerPk, UpdateRedirectUrisRequest request, string initiatedBy, CancellationToken ct = default);
}

public class AuthentikOnboardingService : IAuthentikOnboardingService
{
    private readonly ControlPlaneDbContext _db;
    private readonly IAuthentikReadClient _readClient;
    private readonly IAuthentikWriteClient _writeClient;
    private readonly IAuthentikSyncService _syncService;
    private readonly ISecretEncryptionService _encryption;
    private readonly ILogger<AuthentikOnboardingService> _logger;

    public AuthentikOnboardingService(
        ControlPlaneDbContext db,
        IAuthentikReadClient readClient,
        IAuthentikWriteClient writeClient,
        IAuthentikSyncService syncService,
        ISecretEncryptionService encryption,
        ILogger<AuthentikOnboardingService> logger)
    {
        _db = db;
        _readClient = readClient;
        _writeClient = writeClient;
        _syncService = syncService;
        _encryption = encryption;
        _logger = logger;
    }

    public async Task<OidcAppPreviewResponse> PreviewOidcAppAsync(OidcAppPreviewRequest request, CancellationToken ct = default)
    {
        var config = await _db.AuthentikConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Id == 1, ct);
        if (config == null)
        {
            return new OidcAppPreviewResponse(
                false,
                ["Authentik is not configured."],
                [],
                string.Empty,
                string.Empty,
                string.Empty,
                new { },
                new { },
                []);
        }

        var errors = new List<string>();
        var warnings = new List<string>();

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            errors.Add("Application name is required.");
        }

        var slug = NormalizeSlug(string.IsNullOrWhiteSpace(request.Slug) ? request.Name : request.Slug);
        if (string.IsNullOrWhiteSpace(slug))
        {
            errors.Add("A valid application slug is required.");
        }

        var clientType = string.Equals(request.ClientType, "public", StringComparison.OrdinalIgnoreCase)
            ? "public"
            : "confidential";

        var uriValidation = AuthentikRedirectUriValidator.Validate(request.RedirectUris, config.AllowWildcardRedirectUris);
        errors.AddRange(uriValidation.Errors);
        warnings.AddRange(uriValidation.Warnings);

        var providerName = $"{request.Name.Trim()} OIDC";
        var issuerUrl = AuthentikRedirectUriValidator.BuildIssuerUrl(config.IssuerUrlTemplate, config.BaseUrl, slug);

        // Duplicate slug / provider name check against cache
        var duplicateSlug = await _db.AuthentikAppsCache.AnyAsync(a => a.AppSlug == slug, ct);
        if (duplicateSlug)
        {
            errors.Add($"CONFLICT: An Authentik application with slug '{slug}' already exists.");
        }

        var scopeMappings = JsonSerializer.Deserialize<List<string>>(config.DefaultScopeMappingsJson) ?? [];
        var providerPayload = new
        {
            name = providerName,
            // Normalize defensively: an empty-string default (legacy data) must never be
            // sent to Authentik as authorization_flow / invalidation_flow / signing_key.
            authorization_flow = AuthentikOptionalRefs.Normalize(config.DefaultAuthFlowId),
            invalidation_flow = AuthentikOptionalRefs.Normalize(config.DefaultInvalFlowId),
            signing_key = AuthentikOptionalRefs.Normalize(config.DefaultSigningKeyId),
            client_type = clientType,
            redirect_uris = uriValidation.Normalized,
            property_mappings = scopeMappings
        };

        var applicationPayload = new
        {
            name = request.Name.Trim(),
            slug,
            provider = "<created_provider_pk>",
            meta_launch_url = request.LaunchUrl?.Trim() ?? string.Empty,
            meta_description = request.Description?.Trim() ?? string.Empty,
            meta_icon = request.IconUrl?.Trim() ?? string.Empty
        };

        var bindingPayloads = (request.AllowedGroupIds ?? [])
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Select((g, i) => (object)new
            {
                target = "<created_app_pk>",
                group = g.Trim(),
                order = i,
                enabled = true
            })
            .ToList();

        return new OidcAppPreviewResponse(
            errors.Count == 0,
            errors,
            warnings,
            slug,
            providerName,
            issuerUrl,
            providerPayload,
            applicationPayload,
            bindingPayloads);
    }

    public async Task<OidcAppCreateResult> CreateOidcAppAsync(
        OidcAppPreviewRequest request,
        string initiatedBy,
        CancellationToken ct = default)
    {
        var config = await _db.AuthentikConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Id == 1, ct);
        if (config == null || string.IsNullOrWhiteSpace(config.WriteTokenEncrypted))
        {
            return new OidcAppCreateResult(
                false, null, null, null, null, null,
                "Authentik scoped write token is not configured.",
                "validation", null, []);
        }

        var preview = await PreviewOidcAppAsync(request, ct);
        if (!preview.Valid)
        {
            return new OidcAppCreateResult(
                false, preview.Slug, null, null, null, preview.IssuerUrl,
                string.Join(" ", preview.Errors),
                "validation", null, []);
        }

        var writeToken = _encryption.Decrypt(config.WriteTokenEncrypted);
        var clientType = string.Equals(request.ClientType, "public", StringComparison.OrdinalIgnoreCase)
            ? "public"
            : "confidential";

        int? createdProviderPk = null;
        string? createdAppSlug = null;
        var orphans = new List<string>();

        // Step A: Create OAuth2 Provider
        CreatedOAuth2ProviderResponse provider;
        try
        {
            provider = await _writeClient.CreateOAuth2ProviderAsync(
                config.BaseUrl,
                writeToken,
                config.AllowSelfSignedCert,
                preview.ProviderPayload,
                ct);
            createdProviderPk = provider.Pk;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "OIDC wizard Step A (provider) failed for slug '{Slug}' (InitiatedBy={Actor}).", preview.Slug, initiatedBy);
            return new OidcAppCreateResult(
                false, preview.Slug, null, null, null, preview.IssuerUrl,
                ex.Message, "provider", "nothing_created", orphans);
        }

        // Step B: Create Application
        CreatedApplicationResponse app;
        try
        {
            var appPayload = new
            {
                name = request.Name.Trim(),
                slug = preview.Slug,
                provider = provider.Pk,
                meta_launch_url = request.LaunchUrl?.Trim() ?? string.Empty,
                meta_description = request.Description?.Trim() ?? string.Empty,
                meta_icon = request.IconUrl?.Trim() ?? string.Empty
            };

            app = await _writeClient.CreateApplicationAsync(
                config.BaseUrl,
                writeToken,
                config.AllowSelfSignedCert,
                appPayload,
                ct);
            createdAppSlug = app.Slug;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "OIDC wizard Step B (application) failed for slug '{Slug}'; rolling back provider {Pk}.", preview.Slug, createdProviderPk);
            var rollbackStatus = await TryRollbackProviderAsync(config, writeToken, createdProviderPk!.Value, orphans, ct);
            return new OidcAppCreateResult(
                false, preview.Slug, createdProviderPk, null, null, preview.IssuerUrl,
                ex.Message, "application", rollbackStatus, orphans);
        }

        // Step C: Create Policy/Group Bindings
        try
        {
            var groups = (request.AllowedGroupIds ?? []).Where(g => !string.IsNullOrWhiteSpace(g)).ToList();
            for (var i = 0; i < groups.Count; i++)
            {
                await _writeClient.CreatePolicyBindingAsync(
                    config.BaseUrl,
                    writeToken,
                    config.AllowSelfSignedCert,
                    new { target = app.Pk, group = groups[i].Trim(), order = i, enabled = true },
                    ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "OIDC wizard Step C (bindings) failed for slug '{Slug}'; rolling back app and provider.", createdAppSlug);
            var appStatus = await TryRollbackApplicationAsync(config, writeToken, createdAppSlug!, orphans, ct);
            var provStatus = await TryRollbackProviderAsync(config, writeToken, createdProviderPk!.Value, orphans, ct);
            var combined = (appStatus == "cleaned_up" && provStatus == "cleaned_up") ? "cleaned_up" : "partial_rollback";
            return new OidcAppCreateResult(
                false, createdAppSlug, createdProviderPk, null, null, preview.IssuerUrl,
                ex.Message, "policy_bindings", combined, orphans);
        }

        // Refresh cache immediately (best effort)
        try
        {
            await _syncService.SyncNowAsync(trigger: "manual", initiatedBy: initiatedBy, ct: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Post-create Authentik cache refresh failed.");
        }

        _logger.LogInformation("Created Authentik OIDC app '{Slug}' (providerPk={Pk}, clientType={Type}, InitiatedBy={Actor}).",
            app.Slug, provider.Pk, clientType, initiatedBy);

        return new OidcAppCreateResult(
            true,
            app.Slug,
            provider.Pk,
            provider.ClientId,
            clientType == "confidential" ? provider.ClientSecret : null,
            preview.IssuerUrl,
            null,
            null,
            null,
            [],
            clientType == "confidential"
                ? "Confidential client_secret is shown once in the browser UI wizard and never logged or stored by ControlPlane."
                : null);
    }

    public async Task<UpdateRedirectUrisResult> UpdateRedirectUrisAsync(
        int providerPk,
        UpdateRedirectUrisRequest request,
        string initiatedBy,
        CancellationToken ct = default)
    {
        var config = await _db.AuthentikConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Id == 1, ct);
        if (config == null || string.IsNullOrWhiteSpace(config.WriteTokenEncrypted))
        {
            return new UpdateRedirectUrisResult(false, false, null, null, ["Authentik scoped write token is not configured."], []);
        }

        var pkStr = providerPk.ToString();
        var cachedApp = await _db.AuthentikAppsCache.AsNoTracking().FirstOrDefaultAsync(a => a.ProviderPk == pkStr, ct);

        // Protected-app guardrail: compare patterns case-insensitively (slugs are stored
        // lowercase but rules may be seeded with mixed case) so protection can never be
        // silently bypassed by casing differences.
        var protectedPatterns = (await _db.AuthentikDriftRules.AsNoTracking()
                .Where(r => r.RuleType == AuthentikConstants.RuleProtectedApp)
                .Select(r => r.MatchPattern)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var isProtected = cachedApp != null &&
                          (cachedApp.IsProtected || protectedPatterns.Contains(cachedApp.AppSlug));

        if (isProtected && !request.ConfirmProtectedApp)
        {
            return new UpdateRedirectUrisResult(
                false,
                true,
                cachedApp?.AppSlug,
                $"Application '{cachedApp?.AppSlug}' is protected. Confirm modification to prevent self-lockout.",
                [],
                []);
        }

        if (cachedApp == null && !request.ConfirmProtectedApp)
        {
            // Fail closed: a provider missing from the local cache cannot be proven
            // unprotected (the cache may be stale or the app may be a protected SSO app).
            return new UpdateRedirectUrisResult(
                false,
                true,
                null,
                $"Provider {providerPk} is not in the local Authentik cache and may be protected. Run a sync, or confirm to proceed anyway.",
                [],
                []);
        }

        // Redirect-URI editing is only supported for OAuth2/OIDC providers: the write
        // client targets /api/v3/providers/oauth2/{pk}/, so proxy or other provider
        // types would 404 (or worse, target the wrong Authentik API surface).
        if (cachedApp != null && !string.Equals(cachedApp.ProviderType, "oauth2", StringComparison.OrdinalIgnoreCase))
        {
            return new UpdateRedirectUrisResult(
                false,
                false,
                cachedApp.AppSlug,
                null,
                [$"Provider {providerPk} is a '{cachedApp.ProviderType}' provider; redirect URIs can only be edited on OAuth2/OIDC providers."],
                []);
        }

        var validation = AuthentikRedirectUriValidator.Validate(request.RedirectUris, config.AllowWildcardRedirectUris);
        if (!validation.Valid)
        {
            return new UpdateRedirectUrisResult(false, false, cachedApp?.AppSlug, null, validation.Errors, []);
        }

        var writeToken = _encryption.Decrypt(config.WriteTokenEncrypted);
        await _writeClient.PatchOAuth2ProviderRedirectUrisAsync(
            config.BaseUrl,
            writeToken,
            config.AllowSelfSignedCert,
            providerPk,
            validation.Normalized,
            ct);

        // Update the local cache immediately so the UI and MCP read tools (which refetch
        // right after this mutation) never serve stale redirect URIs, then reconcile
        // everything else (drift findings, health, newly discovered providers) with a
        // best-effort full sync — the same pattern as the post-create refresh.
        if (cachedApp != null)
        {
            var tracked = await _db.AuthentikAppsCache.FirstOrDefaultAsync(a => a.AppSlug == cachedApp.AppSlug, ct);
            if (tracked != null)
            {
                tracked.RedirectUrisJson = JsonSerializer.Serialize(validation.Normalized);
                await _db.SaveChangesAsync(ct);
            }
        }

        try
        {
            await _syncService.SyncNowAsync(trigger: "manual", initiatedBy: initiatedBy, ct: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Authentik cache refresh failed after redirect URI update for provider {Pk}.", providerPk);
        }

        _logger.LogInformation("Updated redirect URIs for Authentik provider {Pk} (slug={Slug}, InitiatedBy={Actor}).",
            providerPk, cachedApp?.AppSlug ?? "unknown", initiatedBy);

        return new UpdateRedirectUrisResult(
            true,
            false,
            cachedApp?.AppSlug,
            validation.Warnings.Count > 0 ? string.Join(" ", validation.Warnings) : null,
            [],
            validation.Normalized);
    }

    private async Task<string> TryRollbackProviderAsync(AuthentikConfig config, string writeToken, int providerPk, List<string> orphans, CancellationToken ct)
    {
        try
        {
            await _writeClient.DeleteOAuth2ProviderForRollbackAsync(config.BaseUrl, writeToken, config.AllowSelfSignedCert, providerPk, ct);
            return "cleaned_up";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to roll back Authentik provider {Pk}.", providerPk);
            orphans.Add($"provider:{providerPk}");
            return "partial_rollback";
        }
    }

    private async Task<string> TryRollbackApplicationAsync(AuthentikConfig config, string writeToken, string slug, List<string> orphans, CancellationToken ct)
    {
        try
        {
            await _writeClient.DeleteApplicationForRollbackAsync(config.BaseUrl, writeToken, config.AllowSelfSignedCert, slug, ct);
            return "cleaned_up";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to roll back Authentik application '{Slug}'.", slug);
            orphans.Add($"application:{slug}");
            return "partial_rollback";
        }
    }

    private static string NormalizeSlug(string raw)
    {
        var lower = (raw ?? string.Empty).Trim().ToLowerInvariant();
        lower = Regex.Replace(lower, @"[^a-z0-9\-]+", "-");
        return lower.Trim('-');
    }
}
