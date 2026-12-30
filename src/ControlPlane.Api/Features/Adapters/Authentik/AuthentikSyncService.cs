using System.Text.Json;
using ControlPlane.Api.Features.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace ControlPlane.Api.Features.Adapters.Authentik;

public interface IAuthentikSyncService
{
    Task<AuthentikSnapshot> SyncNowAsync(string trigger = "scheduled", string? initiatedBy = null, CancellationToken ct = default);
    Task EnsureSelfProtectedRuleAsync(CancellationToken ct = default);
}

public class AuthentikSyncService : IAuthentikSyncService
{
    private readonly ControlPlaneDbContext _db;
    private readonly IAuthentikReadClient _readClient;
    private readonly ISecretEncryptionService _encryption;
    private readonly IAuthentikDriftCorrelationService _driftService;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AuthentikSyncService> _logger;

    public AuthentikSyncService(
        ControlPlaneDbContext db,
        IAuthentikReadClient readClient,
        ISecretEncryptionService encryption,
        IAuthentikDriftCorrelationService driftService,
        IConfiguration configuration,
        ILogger<AuthentikSyncService> logger)
    {
        _db = db;
        _readClient = readClient;
        _encryption = encryption;
        _driftService = driftService;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<AuthentikSnapshot> SyncNowAsync(
        string trigger = "scheduled",
        string? initiatedBy = null,
        CancellationToken ct = default)
    {
        var config = await _db.AuthentikConfigs.FirstOrDefaultAsync(c => c.Id == 1, ct);
        if (config == null || string.IsNullOrWhiteSpace(config.ReadTokenEncrypted))
        {
            return new AuthentikSnapshot
            {
                CapturedAt = DateTimeOffset.UtcNow,
                Trigger = trigger,
                InitiatedBy = initiatedBy,
                Status = "error",
                ErrorMessage = "Authentik is not configured."
            };
        }

        await EnsureSelfProtectedRuleAsync(ct);

        var token = _encryption.Decrypt(config.ReadTokenEncrypted);
        var now = DateTimeOffset.UtcNow;
        var snapshot = new AuthentikSnapshot
        {
            CapturedAt = now,
            Trigger = trigger,
            InitiatedBy = initiatedBy,
            Status = "ok"
        };

        try
        {
            var appsTask = _readClient.ListApplicationsAsync(config.BaseUrl, token, config.AllowSelfSignedCert, ct);
            var oauth2Task = _readClient.ListOAuth2ProvidersAsync(config.BaseUrl, token, config.AllowSelfSignedCert, ct);
            var proxyTask = _readClient.ListProxyProvidersAsync(config.BaseUrl, token, config.AllowSelfSignedCert, ct);
            var outpostsTask = _readClient.ListOutpostsAsync(config.BaseUrl, token, config.AllowSelfSignedCert, ct);
            var certsTask = _readClient.ListCertificateKeypairsAsync(config.BaseUrl, token, config.AllowSelfSignedCert, ct);
            var scopesTask = _readClient.ListScopeMappingsAsync(config.BaseUrl, token, config.AllowSelfSignedCert, ct);
            var bindingsTask = _readClient.ListPolicyBindingsAsync(config.BaseUrl, token, config.AllowSelfSignedCert, ct);
            var groupsTask = _readClient.ListGroupsAsync(config.BaseUrl, token, config.AllowSelfSignedCert, ct);
            var failedLoginsTask = _readClient.CountFailedLoginsSinceAsync(config.BaseUrl, token, config.AllowSelfSignedCert, now.AddHours(-24), ct);

            await Task.WhenAll(appsTask, oauth2Task, proxyTask, outpostsTask, certsTask, scopesTask, bindingsTask, groupsTask, failedLoginsTask);

            var apps = appsTask.Result;
            var oauth2ByPk = oauth2Task.Result.ToDictionary(p => p.Pk);
            var proxyByPk = proxyTask.Result.ToDictionary(p => p.Pk);
            var certByPk = certsTask.Result.ToDictionary(c => c.Pk, StringComparer.OrdinalIgnoreCase);
            var scopeByPk = scopesTask.Result.ToDictionary(s => s.Pk, s => s.ScopeName ?? s.Name, StringComparer.OrdinalIgnoreCase);
            var groupByPk = groupsTask.Result.ToDictionary(g => g.Pk, g => g.Name, StringComparer.OrdinalIgnoreCase);

            var protectedSlugs = (await _db.AuthentikDriftRules
                .AsNoTracking()
                .Where(r => r.RuleType == AuthentikConstants.RuleProtectedApp)
                .Select(r => r.MatchPattern)
                .ToListAsync(ct))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var outpostSummaries = outpostsTask.Result.Select(o => new AuthentikOutpostSummaryDto(
                o.Pk,
                o.Name,
                o.Type,
                "healthy")).ToList();

            var certSummaries = certsTask.Result.Select(c =>
            {
                int? days = c.CertExpiry.HasValue ? (int)Math.Floor((c.CertExpiry.Value - now).TotalDays) : null;
                var severity = days is null ? "info"
                    : days <= config.CertCriticalDays ? "critical"
                    : days <= config.CertWarnDays ? "warning"
                    : "ok";
                return new AuthentikCertSummaryDto(c.Pk, c.Name, c.CertExpiry, days, severity);
            }).ToList();

            var failedCount = failedLoginsTask.Result;
            var eventMetrics = new AuthentikEventMetricsDto(
                failedCount,
                config.FailedLoginThreshold,
                failedCount >= config.FailedLoginThreshold,
                now.AddHours(-24));

            snapshot.AppCount = apps.Count;
            snapshot.ProviderCount = oauth2ByPk.Count + proxyByPk.Count;
            snapshot.OutpostSummaryJson = JsonSerializer.Serialize(outpostSummaries);
            snapshot.CertSummaryJson = JsonSerializer.Serialize(certSummaries);
            snapshot.EventMetricsJson = JsonSerializer.Serialize(eventMetrics);

            _db.AuthentikSnapshots.Add(snapshot);
            await _db.SaveChangesAsync(ct);

            // Refresh apps cache atomically. AppSlug is the primary key: the stale rows
            // must be DELETED AND SAVED before the refreshed rows are added back,
            // otherwise EF Core throws a duplicate-tracked-key InvalidOperationException
            // on every sync after the first. The whole delete→re-add sequence runs inside
            // one transaction so a mid-refresh failure rolls back and can never leave
            // authentik_apps_cache empty until the next successful sync.
            //
            // PostgreSQL configures EnableRetryOnFailure (a retrying execution strategy),
            // so the transaction and every dependent operation must run through
            // Database.CreateExecutionStrategy().ExecuteAsync — the documented pattern
            // for transactions under a retrying execution strategy. It also gives
            // transient cluster failures (deadlocks, connection resets) a proper retry
            // instead of degrading the whole sync to an error snapshot.
            await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                // On a strategy retry, the previous attempt's cache changes are still
                // tracked; detach them so the re-run starts from a clean slate.
                foreach (var staleEntry in _db.ChangeTracker.Entries().ToList())
                {
                    if (staleEntry.Entity is AuthentikAppCache && staleEntry.State != EntityState.Detached)
                    {
                        staleEntry.State = EntityState.Detached;
                    }
                }

                await using var cacheTransaction = await _db.Database.BeginTransactionAsync(ct);

                var existingCache = await _db.AuthentikAppsCache.ToListAsync(ct);
                if (existingCache.Count > 0)
                {
                    _db.AuthentikAppsCache.RemoveRange(existingCache);
                    await _db.SaveChangesAsync(ct);
                }

                var bindingsByTarget = bindingsTask.Result
                    .Where(b => !string.IsNullOrEmpty(b.Target) && !string.IsNullOrEmpty(b.Group))
                    .GroupBy(b => b.Target!, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Select(b => groupByPk.TryGetValue(b.Group!, out var gn) ? gn : b.Group!).Distinct().ToList(), StringComparer.OrdinalIgnoreCase);

                foreach (var app in apps)
                {
                    string? providerType = null;
                    string? clientId = null;
                    string? clientType = null;
                    string? signingKeyName = null;
                    var redirectUris = new List<AuthentikRedirectUriItem>();
                    var scopeNames = new List<string>();

                    if (app.Provider.HasValue && oauth2ByPk.TryGetValue(app.Provider.Value, out var oauth))
                    {
                        providerType = "oauth2";
                        clientId = oauth.ClientId;
                        clientType = oauth.ClientType;
                        redirectUris = oauth.RedirectUris ?? [];
                        if (!string.IsNullOrEmpty(oauth.SigningKey) && certByPk.TryGetValue(oauth.SigningKey, out var ck))
                        {
                            signingKeyName = ck.Name;
                        }
                        if (oauth.PropertyMappings is { Count: > 0 })
                        {
                            scopeNames = oauth.PropertyMappings
                                .Select(pm => scopeByPk.TryGetValue(pm, out var sn) ? sn : pm)
                                .ToList();
                        }
                    }
                    else if (app.Provider.HasValue && proxyByPk.TryGetValue(app.Provider.Value, out _))
                    {
                        providerType = "proxy";
                    }
                    else if (app.Provider.HasValue)
                    {
                        providerType = "other";
                    }

                    var boundGroups = bindingsByTarget.TryGetValue(app.Pk, out var bg) ? bg : [];

                    _db.AuthentikAppsCache.Add(new AuthentikAppCache
                    {
                        AppSlug = app.Slug,
                        AppPk = app.Pk,
                        Name = app.Name,
                        LaunchUrl = app.MetaLaunchUrl,
                        Description = app.MetaDescription,
                        IconUrl = app.MetaIcon,
                        ProviderPk = app.Provider?.ToString(),
                        ProviderType = providerType,
                        ClientId = clientId,
                        ClientType = clientType,
                        RedirectUrisJson = JsonSerializer.Serialize(redirectUris),
                        SigningKeyName = signingKeyName,
                        ScopeNamesJson = JsonSerializer.Serialize(scopeNames),
                        BoundGroupsJson = JsonSerializer.Serialize(boundGroups),
                        IsProtected = protectedSlugs.Contains(app.Slug),
                        SnapshotId = snapshot.Id,
                        SyncedAt = now
                    });
                }

                await _db.SaveChangesAsync(ct);

                await cacheTransaction.CommitAsync(ct);
            });

            // Reconcile drift findings in unified network_drift_findings table
            await _driftService.ReconcileFindingsAsync(config, certSummaries, eventMetrics, ct);

            // Retain last 30 snapshots. SQLite cannot translate DateTimeOffset
            // ORDER BY (dual-topology invariant), and the table is bounded to
            // MaxSnapshots rows, so order in memory.
            var allSnapshots = await _db.AuthentikSnapshots.ToListAsync(ct);
            var oldSnapshots = allSnapshots
                .OrderByDescending(s => s.CapturedAt)
                .Skip(AuthentikConstants.MaxSnapshots)
                .ToList();
            if (oldSnapshots.Count > 0)
            {
                _db.AuthentikSnapshots.RemoveRange(oldSnapshots);
                await _db.SaveChangesAsync(ct);
            }

            _logger.LogInformation("Authentik sync completed: {Apps} apps, {Providers} providers, {FailedLogins} failed logins (24h).",
                snapshot.AppCount, snapshot.ProviderCount, failedCount);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Authentik sync failed.");
            snapshot.Status = "error";
            snapshot.ErrorMessage = ex.Message;

            // The failure may itself have been a SaveChanges error (e.g. a partial cache
            // refresh), which leaves failed entities tracked on the context. Detach
            // everything else so the error snapshot can still be persisted.
            try
            {
                foreach (var entry in _db.ChangeTracker.Entries().ToList())
                {
                    if (ReferenceEquals(entry.Entity, snapshot) || entry.State == EntityState.Detached)
                    {
                        continue;
                    }
                    entry.State = EntityState.Detached;
                }

                if (snapshot.Id == 0)
                {
                    _db.AuthentikSnapshots.Add(snapshot);
                }
                else
                {
                    // Snapshot row was already committed before the failure; update it in place.
                    _db.Entry(snapshot).State = EntityState.Modified;
                }

                await _db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception persistEx)
            {
                _logger.LogError(persistEx, "Failed to persist Authentik sync error snapshot.");
            }
        }

        return snapshot;
    }

    public async Task EnsureSelfProtectedRuleAsync(CancellationToken ct = default)
    {
        var authority = _configuration["Oidc:Authority"] ?? _configuration["Authentication:Authority"];
        var slug = AuthentikRedirectUriValidator.ExtractSlugFromAuthority(authority);
        if (string.IsNullOrWhiteSpace(slug))
        {
            return;
        }

        var normalizedSlug = slug.Trim().ToLowerInvariant();

        // Case-insensitive: MatchPattern is stored lowercase, but an existing rule seeded
        // with different casing must still count as present (no duplicate per sync).
        var protectedPatterns = (await _db.AuthentikDriftRules.AsNoTracking()
                .Where(r => r.RuleType == AuthentikConstants.RuleProtectedApp)
                .Select(r => r.MatchPattern)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (protectedPatterns.Contains(normalizedSlug))
        {
            return;
        }

        _db.AuthentikDriftRules.Add(new AuthentikDriftRule
        {
            RuleType = AuthentikConstants.RuleProtectedApp,
            MatchPattern = normalizedSlug,
            Reason = "Auto-seeded from Oidc:Authority to prevent accidental self-lockout.",
            CreatedBy = "System"
        });
        await _db.SaveChangesAsync(ct);
    }
}
