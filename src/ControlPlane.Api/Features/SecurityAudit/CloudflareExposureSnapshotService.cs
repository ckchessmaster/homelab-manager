using System.Text.Json;
using ControlPlane.Api.Features.Adapters.Cloudflare;
using ControlPlane.Api.Features.Adapters.Kubernetes;
using ControlPlane.Api.Features.SecurityAudit.Enrichment;
using ControlPlane.Api.Features.Workloads;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using k8s;
using k8s.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// Summary of one exposure correlation pass (persisted under the
/// 'cloudflare_exposure_snapshot' SystemSettings key).
/// </summary>
public record CloudflareExposureSnapshotDto(
    DateTimeOffset TakenAt,
    int PublicHostnameCount,
    int ExposedNamespaceCount,
    int MatchedFindings,
    int CriticalOrKevExposed
);

public interface ICloudflareExposureSnapshotService
{
    /// <summary>
    /// Correlates open workload/helm findings against cached Cloudflare DNS records
    /// and cluster Ingress hostnames, stamps IsInternetFacing/ExposedHostnamesJson
    /// (+10 risk modifier) on matched findings, and persists a summary snapshot.
    /// Never triggers a live drift audit; CF DNS comes from the synced cache and
    /// Ingress hostnames from read-only k8s list calls. Best-effort: any source
    /// failure degrades to a diagnostic without failing the scan.
    /// </summary>
    Task<CloudflareExposureSnapshotDto> StampExposureAsync(CancellationToken ct = default);
}

public class CloudflareExposureSnapshotService : ICloudflareExposureSnapshotService
{
    internal const string SnapshotSettingKey = "cloudflare_exposure_snapshot";

    private const int MaxExposedHostnamesPerFinding = 10;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly HashSet<string> PublicRecordTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "A", "AAAA", "CNAME"
    };

    private readonly ControlPlaneDbContext _db;
    private readonly ICloudflareService _cloudflareService;
    private readonly IWorkloadService _workloadService;
    private readonly IKubernetesClientFactory _kubernetesClientFactory;
    private readonly ILogger<CloudflareExposureSnapshotService> _logger;

    public CloudflareExposureSnapshotService(
        ControlPlaneDbContext db,
        ICloudflareService cloudflareService,
        IWorkloadService workloadService,
        IKubernetesClientFactory kubernetesClientFactory,
        ILogger<CloudflareExposureSnapshotService> logger)
    {
        _db = db;
        _cloudflareService = cloudflareService;
        _workloadService = workloadService;
        _kubernetesClientFactory = kubernetesClientFactory;
        _logger = logger;
    }

    public async Task<CloudflareExposureSnapshotDto> StampExposureAsync(CancellationToken ct = default)
    {
        var takenAt = DateTimeOffset.UtcNow;

        // 1) Cached Cloudflare DNS hostnames (exact + wildcard suffixes).
        var exactHostnames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wildcardSuffixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var zones = await _db.CloudflareZones
            .AsNoTracking()
            .Where(z => z.Enabled)
            .ToListAsync(ct);

        foreach (var zone in zones)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var records = await _cloudflareService.GetDnsRecordsAsync(zone.ZoneId, source: "cache", ct: ct);
                foreach (var record in records)
                {
                    if (string.IsNullOrWhiteSpace(record.Name)) continue;
                    if (!PublicRecordTypes.Contains(record.Type)) continue;

                    AddDnsRecordName(record.Name, exactHostnames, wildcardSuffixes);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Cloudflare cached DNS lookup failed for zone {ZoneId}.", zone.ZoneId);
            }
        }

        // 2) Kubernetes Ingress hostnames per (cluster, namespace) — read-only list calls.
        var exposedByNamespace = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        // Clusters whose ingress listing succeeded this pass. Exposure stamps are only
        // cleared for these clusters, so a transient k8s outage never wipes exposure data.
        var succeededClusterIds = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            var aggregated = await _workloadService.GetAggregatedWorkloadsAsync(null, null, includeAll: true, ct);
            foreach (var clusterId in aggregated.Clusters)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // IMPORTANT: use the raw Kubernetes client instead of
                    // IWorkloadService.ListIngressesAsync — the workload service (and the
                    // adapter behind it) swallow list failures and return empty lists,
                    // which would mark failed clusters as "succeeded" and let a transient
                    // k8s outage wipe every exposure stamp for that cluster. Raw client
                    // calls propagate exceptions, so succeededClusterIds stays truthful.
                    var client = await _kubernetesClientFactory.CreateClientAsync(clusterId, ct);
                    var ingresses = await client.NetworkingV1.ListIngressForAllNamespacesAsync(cancellationToken: ct);
                    succeededClusterIds.Add(clusterId);

                    foreach (var ingress in ingresses?.Items ?? Enumerable.Empty<V1Ingress>())
                    {
                        var ns = ingress.Metadata?.NamespaceProperty;
                        if (string.IsNullOrWhiteSpace(ns)) continue;

                        foreach (var host in EnumerateIngressHosts(ingress))
                        {
                            var normalized = host.Trim().ToLowerInvariant();
                            if (!IsPublicHostname(normalized, exactHostnames, wildcardSuffixes)) continue;

                            var key = BuildNamespaceKey(clusterId, ns);
                            if (!exposedByNamespace.TryGetValue(key, out var hostnames))
                            {
                                hostnames = new List<string>();
                                exposedByNamespace[key] = hostnames;
                            }

                            if (!hostnames.Contains(normalized))
                            {
                                hostnames.Add(normalized);
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Cluster ingress listing failed: do NOT record success — existing
                    // exposure stamps for this cluster are preserved untouched.
                    _logger.LogDebug(ex, "Ingress hostname collection failed for cluster {ClusterId}; its exposure stamps are preserved.", clusterId);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Workload aggregation failed; exposure correlation limited to Cloudflare DNS.");
        }

        // 3) Stamp/clear exposure on open workload/helm findings.
        var openFindings = await _db.SecurityFindings
            .Where(f => f.Status == SecurityFindingStatuses.Open &&
                        (f.AssetType == SecurityAssetTypes.Workload || f.AssetType == SecurityAssetTypes.HelmRelease))
            .ToListAsync(ct);

        var matched = 0;
        var cleared = 0;
        var criticalOrKevExposed = 0;

        foreach (var finding in openFindings)
        {
            if (exposedByNamespace.TryGetValue(GetNamespaceKeyForFinding(finding.AssetId), out var hostnames) &&
                hostnames.Count > 0)
            {
                var exposed = hostnames
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(MaxExposedHostnamesPerFinding)
                    .ToList();

                finding.IsInternetFacing = true;
                finding.ExposedHostnamesJson = JsonSerializer.Serialize(exposed, JsonOptions);

                // Deterministically recompute the risk score with the +10 internet-facing
                // modifier so it survives rescans: the enrichment stage recomputes the
                // base score WITHOUT exposure knowledge on every scan, and a transition
                // gate would drop the modifier once IsInternetFacing was already true.
                finding.RiskScore = VulnerabilityEnrichmentService.ComputeRiskScore(
                    finding.CvssScore,
                    finding.Severity,
                    finding.EpssScore,
                    finding.IsKev,
                    finding.FixAvailable,
                    isInternetFacing: true);

                matched++;
                if (finding.Severity == SecuritySeverity.Critical || finding.IsKev)
                {
                    criticalOrKevExposed++;
                }
            }
            else if (ShouldClearExposureStamp(
                         finding.AssetId,
                         finding.IsInternetFacing,
                         succeededClusterIds,
                         exposedByNamespace))
            {
                // Exposure was removed (ingress deleted / hostname no longer public) and
                // the owning cluster's ingress listing succeeded: clear the stamp and
                // recompute the score without the modifier.
                finding.IsInternetFacing = false;
                finding.ExposedHostnamesJson = null;
                finding.RiskScore = VulnerabilityEnrichmentService.ComputeRiskScore(
                    finding.CvssScore,
                    finding.Severity,
                    finding.EpssScore,
                    finding.IsKev,
                    finding.FixAvailable,
                    isInternetFacing: false);
                cleared++;
            }
        }

        if (matched > 0 || cleared > 0)
        {
            await _db.SaveChangesAsync(ct);
        }

        // 4) Persist the summary snapshot for the UI/diagnostics.
        var snapshot = new CloudflareExposureSnapshotDto(
            TakenAt: takenAt,
            PublicHostnameCount: exactHostnames.Count + wildcardSuffixes.Count,
            ExposedNamespaceCount: exposedByNamespace.Count,
            MatchedFindings: matched,
            CriticalOrKevExposed: criticalOrKevExposed);

        try
        {
            var entity = await _db.SystemSettings
                .FirstOrDefaultAsync(s => s.Key == SnapshotSettingKey, ct);

            if (entity is null)
            {
                entity = new SystemSetting { Key = SnapshotSettingKey };
                _db.SystemSettings.Add(entity);
            }

            entity.ValueJson = JsonSerializer.Serialize(snapshot, JsonOptions);
            entity.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Failed to persist Cloudflare exposure snapshot summary.");
        }

        _logger.LogInformation(
            "Exposure correlation stamped {Matched} finding(s) and cleared {Cleared} stale stamp(s) across {Namespaces} namespace(s) ({Hostnames} public hostnames, {CriticalOrKev} critical/KEV exposed).",
            matched, cleared, exposedByNamespace.Count, snapshot.PublicHostnameCount, criticalOrKevExposed);

        return snapshot;
    }

    /// <summary>
    /// Classifies one cached Cloudflare DNS record name: wildcard records ('*.zone.com')
    /// become suffixes ('.zone.com') matched against hostnames; all other records are
    /// stored as exact lowercased hostnames. Pure function exposed for unit tests.
    /// </summary>
    internal static void AddDnsRecordName(
        string rawName,
        HashSet<string> exactHostnames,
        HashSet<string> wildcardSuffixes)
    {
        var name = rawName.Trim().ToLowerInvariant();
        if (name.Length == 0) return;

        if (name.StartsWith("*."))
        {
            // "*.zone.com" -> ".zone.com" (strip only the leading '*'; the dot stays).
            wildcardSuffixes.Add(name[1..]);
        }
        else
        {
            exactHostnames.Add(name);
        }
    }

    /// <summary>
    /// Resolves the 'clusterId/namespace' exposure key for a finding asset id, or an
    /// empty string (which never matches a key) for non-composite ids.
    /// </summary>
    internal static string GetNamespaceKeyForFinding(string assetId)
    {
        var parts = SplitAssetId(assetId);
        return parts is null ? string.Empty : BuildNamespaceKey(parts.Value.ClusterId, parts.Value.Namespace);
    }

    /// <summary>
    /// Collects every hostname referenced by a Kubernetes Ingress (spec.rules hosts
    /// plus spec.tls hosts). Pure projection over the k8s model, exposed for tests.
    /// </summary>
    internal static IEnumerable<string> EnumerateIngressHosts(V1Ingress ingress)
    {
        var hosts = new List<string>();

        if (ingress.Spec?.Rules != null)
        {
            foreach (var rule in ingress.Spec.Rules)
            {
                if (!string.IsNullOrWhiteSpace(rule.Host)) hosts.Add(rule.Host);
            }
        }

        if (ingress.Spec?.Tls != null)
        {
            foreach (var tls in ingress.Spec.Tls)
            {
                if (tls.Hosts == null) continue;
                foreach (var host in tls.Hosts)
                {
                    if (!string.IsNullOrWhiteSpace(host)) hosts.Add(host);
                }
            }
        }

        return hosts;
    }

    /// <summary>
    /// Decides whether a previously internet-facing finding must have its exposure stamp
    /// cleared: the asset must be a composite workload/helm id, its cluster must have
    /// succeeded ingress listing this pass (a failed listing must never clear stamps),
    /// and its namespace must no longer carry any public hostname. Pure function exposed
    /// for unit tests.
    /// </summary>
    internal static bool ShouldClearExposureStamp(
        string assetId,
        bool currentlyInternetFacing,
        IReadOnlySet<string> succeededClusterIds,
        IReadOnlyDictionary<string, List<string>> exposedByNamespace)
    {
        if (!currentlyInternetFacing) return false;

        var parts = SplitAssetId(assetId);
        if (parts is null) return false;
        if (!succeededClusterIds.Contains(parts.Value.ClusterId)) return false;

        var key = BuildNamespaceKey(parts.Value.ClusterId, parts.Value.Namespace);
        return !exposedByNamespace.TryGetValue(key, out var hostnames) || hostnames.Count == 0;
    }

    internal static bool IsPublicHostname(
        string hostname,
        IReadOnlySet<string> exactHostnames,
        IReadOnlySet<string> wildcardSuffixes)
    {
        if (exactHostnames.Contains(hostname)) return true;

        foreach (var suffix in wildcardSuffixes)
        {
            if (hostname.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(hostname.TrimStart('.'), suffix.TrimStart('.'), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Splits a composite workload/helm asset id ('clusterId/namespace/name') into parts.
    /// Returns null for ids that are not three-segment composites.
    /// </summary>
    internal static (string ClusterId, string Namespace, string Name)? SplitAssetId(string assetId)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return null;

        var parts = assetId.Split('/', 3, StringSplitOptions.None);
        if (parts.Length != 3) return null;
        if (string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]) || string.IsNullOrWhiteSpace(parts[2]))
        {
            return null;
        }

        return (parts[0], parts[1], parts[2]);
    }

    private static string BuildNamespaceKey(string clusterId, string ns) => $"{clusterId}/{ns}";
}