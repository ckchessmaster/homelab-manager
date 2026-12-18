using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// A single OSV.dev querybatch request entry.
/// </summary>
public record OsvPackageQuery(string Ecosystem, string Name, string Version);

/// <summary>
/// A normalized OSV vulnerability affecting a queried package.
/// </summary>
public record OsvVulnerability(
    string Id,
    IReadOnlyList<string> Aliases,
    string? Summary,
    string Severity,
    double? CvssScore,
    string? FixedVersion,
    IReadOnlyList<string> References
);

public interface IOsvClient
{
    /// <summary>
    /// Queries OSV.dev for vulnerabilities affecting the given packages.
    /// Returns one result list per query (same order), or an empty list when nothing matches.
    /// </summary>
    Task<List<List<OsvVulnerability>>> QueryBatchAsync(
        IReadOnlyList<OsvPackageQuery> queries,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// OSV.dev (https://osv.dev) batch vulnerability lookup client with in-memory response caching.
/// Used to enrich agent-reported upgradable packages with CVE ids, severities, and fixed versions.
/// </summary>
public class OsvClient : IOsvClient
{
    public const string HttpClientName = "OsvDev";

    private const string QueryBatchUrl = "https://api.osv.dev/v1/querybatch";
    private const int MaxBatchSize = 100;
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(12);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<OsvClient> _logger;

    public OsvClient(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ILogger<OsvClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// Maps an agent-reported OS distribution to the OSV.dev package ecosystem.
    /// Returns null when the distro has no OSV ecosystem (e.g. windows, fedora/rhel use native advisories).
    /// </summary>
    public static string? MapDistroToEcosystem(string? distro)
    {
        if (string.IsNullOrWhiteSpace(distro)) return null;

        return distro.Trim().ToLowerInvariant() switch
        {
            "ubuntu" => "Ubuntu",
            "debian" => "Debian",
            "rocky" or "rocky linux" => "Rocky Linux",
            "alpine" => "Alpine",
            _ => null
        };
    }

    public async Task<List<List<OsvVulnerability>>> QueryBatchAsync(
        IReadOnlyList<OsvPackageQuery> queries,
        CancellationToken cancellationToken = default)
    {
        var results = new List<OsvVulnerability>?[queries.Count];
        var pendingIndexes = new List<int>();
        var pendingQueries = new List<OsvPackageQuery>();

        // Serve as much as possible from cache.
        for (var i = 0; i < queries.Count; i++)
        {
            var cacheKey = BuildCacheKey(queries[i]);
            if (_cache.TryGetValue(cacheKey, out List<OsvVulnerability>? cached) && cached is not null)
            {
                results[i] = cached;
            }
            else
            {
                pendingIndexes.Add(i);
                pendingQueries.Add(queries[i]);
            }
        }

        for (var offset = 0; offset < pendingQueries.Count; offset += MaxBatchSize)
        {
            var batch = pendingQueries.GetRange(offset, Math.Min(MaxBatchSize, pendingQueries.Count - offset));
            var batchVulns = await QueryChunkAsync(batch, cancellationToken);
            for (var j = 0; j < batch.Count; j++)
            {
                var idx = pendingIndexes[offset + j];
                var vulns = j < batchVulns.Count ? batchVulns[j] : new List<OsvVulnerability>();
                results[idx] = vulns;
                _cache.Set(BuildCacheKey(batch[j]), vulns, CacheDuration);
            }
        }

        return results.Select(r => r ?? new List<OsvVulnerability>()).ToList();
    }

    private async Task<List<List<OsvVulnerability>>> QueryChunkAsync(
        IReadOnlyList<OsvPackageQuery> queries,
        CancellationToken ct)
    {
        var empty = Enumerable.Range(0, queries.Count).Select(_ => new List<OsvVulnerability>()).ToList();
        if (queries.Count == 0) return empty;

        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            client.Timeout = RequestTimeout;

            var payload = new
            {
                queries = queries.Select(q => new
                {
                    package = new { name = q.Name, ecosystem = q.Ecosystem },
                    version = q.Version
                }).ToArray()
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, QueryBatchUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json")
            };
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("ControlPlane-HomelabManager/1.0");

            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("OSV.dev querybatch returned HTTP {StatusCode}; skipping enrichment for {Count} packages.",
                    (int)response.StatusCode, queries.Count);
                return empty;
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var resultsProp) ||
                resultsProp.ValueKind != JsonValueKind.Array)
            {
                return empty;
            }

            var parsed = new List<List<OsvVulnerability>>();
            var index = 0;
            foreach (var resultEl in resultsProp.EnumerateArray())
            {
                var query = index < queries.Count ? queries[index] : null;
                var vulns = new List<OsvVulnerability>();

                if (query is not null &&
                    resultEl.TryGetProperty("vulns", out var vulnsProp) &&
                    vulnsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var vulnEl in vulnsProp.EnumerateArray())
                    {
                        var vuln = TryParseVulnerability(vulnEl, query);
                        if (vuln is not null)
                        {
                            vulns.Add(vuln);
                        }
                    }
                }

                parsed.Add(vulns);
                index++;
            }

            return parsed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "OSV.dev querybatch failed; host enrichment degrades to native advisory data only.");
            return empty;
        }
    }

    internal static OsvVulnerability? TryParseVulnerability(JsonElement vulnEl, OsvPackageQuery query)
    {
        if (vulnEl.ValueKind != JsonValueKind.Object) return null;

        var id = vulnEl.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(id)) return null;

        // Confirm the vulnerability actually affects the queried package.
        var affectsPackage = false;
        string? fixedVersion = null;
        if (vulnEl.TryGetProperty("affected", out var affectedProp) && affectedProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var affected in affectedProp.EnumerateArray())
            {
                var pkgName = affected.TryGetProperty("package", out var pkgProp) &&
                              pkgProp.TryGetProperty("name", out var pn) ? pn.GetString() : null;
                if (!string.Equals(pkgName, query.Name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                affectsPackage = true;

                if (fixedVersion is null &&
                    affected.TryGetProperty("ranges", out var rangesProp) &&
                    rangesProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var range in rangesProp.EnumerateArray())
                    {
                        if (!range.TryGetProperty("events", out var eventsProp) || eventsProp.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }

                        foreach (var evt in eventsProp.EnumerateArray())
                        {
                            if (evt.TryGetProperty("fixed", out var fixedProp))
                            {
                                var fv = fixedProp.GetString();
                                if (!string.IsNullOrWhiteSpace(fv))
                                {
                                    fixedVersion = fv;
                                    break;
                                }
                            }
                        }

                        if (fixedVersion is not null) break;
                    }
                }
            }
        }

        if (!affectsPackage) return null;

        var aliases = new List<string>();
        if (vulnEl.TryGetProperty("aliases", out var aliasesProp) && aliasesProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var alias in aliasesProp.EnumerateArray())
            {
                var a = alias.GetString();
                if (!string.IsNullOrWhiteSpace(a))
                {
                    aliases.Add(a);
                }
            }
        }

        var references = new List<string>();
        if (vulnEl.TryGetProperty("references", out var refsProp) && refsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var reference in refsProp.EnumerateArray())
            {
                if (reference.TryGetProperty("url", out var urlProp))
                {
                    var u = urlProp.GetString();
                    if (!string.IsNullOrWhiteSpace(u))
                    {
                        references.Add(u);
                    }
                }
            }
        }

        var summary = vulnEl.TryGetProperty("summary", out var sumProp) ? sumProp.GetString() : null;

        // Severity: prefer database_specific.severity, then compute from CVSS v3 vector.
        string severity = SecuritySeverity.Unknown;
        double? cvssScore = null;

        if (vulnEl.TryGetProperty("database_specific", out var dbSpecific) && dbSpecific.ValueKind == JsonValueKind.Object &&
            dbSpecific.TryGetProperty("severity", out var dbSeverity))
        {
            var normalized = SecuritySeverity.Normalize(dbSeverity.GetString());
            if (normalized != SecuritySeverity.Unknown)
            {
                severity = normalized;
            }
        }

        if (severity == SecuritySeverity.Unknown &&
            vulnEl.TryGetProperty("severity", out var severityProp) && severityProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var sev in severityProp.EnumerateArray())
            {
                var type = sev.TryGetProperty("type", out var t) ? t.GetString() : null;
                var score = sev.TryGetProperty("score", out var s) ? s.GetString() : null;
                if (string.Equals(type, "CVSS_V3", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(score))
                {
                    cvssScore = CvssV3Calculator.ComputeBaseScore(score);
                    var band = SecuritySeverity.FromCvss(cvssScore);
                    if (band != SecuritySeverity.Unknown)
                    {
                        severity = band;
                        break;
                    }
                }
            }
        }

        return new OsvVulnerability(
            Id: id,
            Aliases: aliases,
            Summary: summary,
            Severity: severity,
            CvssScore: cvssScore,
            FixedVersion: fixedVersion,
            References: references);
    }

    private static string BuildCacheKey(OsvPackageQuery query) =>
        $"osv:{query.Ecosystem}:{query.Name}:{query.Version}";
}

/// <summary>
/// Minimal CVSS v3.0/v3.1 base score calculator used to normalize OSV severity vectors.
/// </summary>
internal static class CvssV3Calculator
{
    public static double? ComputeBaseScore(string? vector)
    {
        if (string.IsNullOrWhiteSpace(vector)) return null;

        try
        {
            var parts = vector.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var metrics = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in parts)
            {
                var idx = part.IndexOf(':');
                if (idx <= 0) continue;
                metrics[part[..idx]] = part[(idx + 1)..];
            }

            if (!metrics.TryGetValue("AV", out var av) ||
                !metrics.TryGetValue("AC", out var ac) ||
                !metrics.TryGetValue("PR", out var pr) ||
                !metrics.TryGetValue("UI", out var ui) ||
                !metrics.TryGetValue("C", out var c) ||
                !metrics.TryGetValue("I", out var iScore) ||
                !metrics.TryGetValue("A", out var a))
            {
                return null;
            }

            var scopeChanged = metrics.TryGetValue("S", out var s) &&
                               string.Equals(s, "C", StringComparison.OrdinalIgnoreCase);

            double avScore = av.ToUpperInvariant() switch
            {
                "N" => 0.85,
                "A" => 0.62,
                "L" => 0.55,
                "P" => 0.20,
                _ => double.NaN
            };
            double acScore = ac.ToUpperInvariant() == "L" ? 0.77 : ac.ToUpperInvariant() == "H" ? 0.44 : double.NaN;
            double prScore = pr.ToUpperInvariant() switch
            {
                "N" => 0.85,
                "L" => scopeChanged ? 0.68 : 0.62,
                "H" => scopeChanged ? 0.50 : 0.27,
                _ => double.NaN
            };
            double uiScore = ui.ToUpperInvariant() == "N" ? 0.85 : ui.ToUpperInvariant() == "R" ? 0.62 : double.NaN;
            double cia(string v) => v.ToUpperInvariant() switch
            {
                "H" => 0.56,
                "L" => 0.22,
                "N" => 0.0,
                _ => double.NaN
            };

            double cScore = cia(c), iVal = cia(iScore), aVal = cia(a);
            if (double.IsNaN(avScore) || double.IsNaN(acScore) || double.IsNaN(prScore) ||
                double.IsNaN(uiScore) || double.IsNaN(cScore) || double.IsNaN(iVal) || double.IsNaN(aVal))
            {
                return null;
            }

            double iscBase = 1 - ((1 - cScore) * (1 - iVal) * (1 - aVal));
            double impact = scopeChanged
                ? 7.52 * (iscBase - 0.029) - 3.25 * Math.Pow(iscBase - 0.02, 15)
                : 6.42 * iscBase;

            if (impact <= 0) return 0.0;

            double exploitability = 8.22 * avScore * acScore * prScore * uiScore;

            double baseScore = scopeChanged
                ? Math.Min(1.08 * (impact + exploitability), 10)
                : Math.Min(impact + exploitability, 10);

            // CVSS roundup: round up to one decimal place.
            return Math.Ceiling(baseScore * 10) / 10.0;
        }
        catch
        {
            return null;
        }
    }
}