using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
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
    /// Non-fatal diagnostics (hydration caps, transient failures) are appended to
    /// <paramref name="diagnostics"/> when supplied.
    /// </summary>
    Task<List<List<OsvVulnerability>>> QueryBatchAsync(
        IReadOnlyList<OsvPackageQuery> queries,
        List<string>? diagnostics = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// OSV.dev (https://osv.dev) batch vulnerability lookup client with in-memory response caching.
/// Used to enrich agent-reported upgradable packages with CVE ids, severities, and fixed versions.
/// The querybatch endpoint returns minimal vulnerability stubs (id + modified); full records are
/// hydrated via cached GET /v1/vulns/{id} lookups bounded by a small concurrency semaphore.
/// </summary>
public class OsvClient : IOsvClient
{
    public const string HttpClientName = "OsvDev";

    private const string QueryBatchUrl = "https://api.osv.dev/v1/querybatch";
    private const string VulnDetailUrlPrefix = "https://api.osv.dev/v1/vulns/";
    private const int MaxBatchSize = 100;
    private const int MaxHydratedVulnsPerBatchCall = 200;
    private const int MaxHydrationConcurrency = 6;

    /// <summary>Sentinel cached for vulnerability ids that OSV.dev reports as 404 NotFound.</summary>
    private const string VulnNotFoundSentinel = "";

    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(12);
    private static readonly TimeSpan VulnCacheDuration = TimeSpan.FromHours(24);
    private static readonly TimeSpan VulnNotFoundCacheDuration = TimeSpan.FromHours(1);
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Test seam: overrides the per-request timeout when set.</summary>
    internal TimeSpan? RequestTimeoutOverride { get; set; }

    private TimeSpan RequestTimeout => RequestTimeoutOverride ?? DefaultRequestTimeout;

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
    /// Maps an agent-reported OS distribution to the OSV.dev package ecosystem, optionally
    /// release-qualified from the agent-reported OS version (e.g. Debian:13, Ubuntu:24.04,
    /// Alpine:v3.20, Rocky Linux:9). Falls back to the bare ecosystem name when no version
    /// qualifier can be parsed. Returns null when the distro has no OSV ecosystem
    /// (e.g. windows, fedora/rhel use native advisories).
    /// </summary>
    public static string? MapDistroToEcosystem(string? distro, string? osVersion = null)
    {
        if (string.IsNullOrWhiteSpace(distro)) return null;

        return distro.Trim().ToLowerInvariant() switch
        {
            "ubuntu" => QualifyEcosystem("Ubuntu", osVersion, majorOnly: false, prefixV: false),
            "debian" => QualifyEcosystem("Debian", osVersion, majorOnly: true, prefixV: false),
            "rocky" or "rocky linux" => QualifyEcosystem("Rocky Linux", osVersion, majorOnly: true, prefixV: false),
            "alpine" => QualifyEcosystem("Alpine", osVersion, majorOnly: false, prefixV: true),
            _ => null
        };
    }

    private static string QualifyEcosystem(string ecosystem, string? osVersion, bool majorOnly, bool prefixV)
    {
        var qualifier = ExtractVersionQualifier(osVersion, majorOnly, prefixV);
        return qualifier is null ? ecosystem : $"{ecosystem}:{qualifier}";
    }

    /// <summary>
    /// Extracts a release qualifier from an agent-reported OS version string.
    /// majorOnly=true keeps just the major component (Debian:13, Rocky Linux:9); otherwise
    /// major.minor is kept (Ubuntu:24.04, Alpine:v3.20). prefixV prepends "v" for Alpine-style
    /// ecosystems. Returns null when no clean numeric qualifier can be parsed.
    /// </summary>
    internal static string? ExtractVersionQualifier(string? osVersion, bool majorOnly, bool prefixV = false)
    {
        if (string.IsNullOrWhiteSpace(osVersion)) return null;

        var value = osVersion.Trim();
        if (prefixV && value.StartsWith('v'))
        {
            value = value[1..];
        }

        var parts = value.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;

        if (majorOnly)
        {
            return int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var major) && major > 0
                ? major.ToString(CultureInfo.InvariantCulture)
                : null;
        }

        if (parts.Length < 2 ||
            !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var maj) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var min))
        {
            return null;
        }

        var qualifier = $"{maj}.{min:00}";
        return prefixV ? $"v{qualifier}" : qualifier;
    }

    public async Task<List<List<OsvVulnerability>>> QueryBatchAsync(
        IReadOnlyList<OsvPackageQuery> queries,
        List<string>? diagnostics = null,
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
            var outcome = await QueryChunkWithHydrationAsync(batch, diagnostics, cancellationToken);
            for (var j = 0; j < batch.Count; j++)
            {
                var idx = pendingIndexes[offset + j];
                results[idx] = outcome.Results[j];

                // Only cache complete results: a failed querybatch, a transient hydration
                // failure, or a truncation by the hydration cap must be retried next scan.
                if (outcome.Cacheable[j])
                {
                    _cache.Set(BuildCacheKey(batch[j]), outcome.Results[j], CacheDuration);
                }
            }
        }

        return results.Select(r => r ?? new List<OsvVulnerability>()).ToList();
    }

    private sealed record ChunkOutcome(List<List<OsvVulnerability>> Results, bool[] Cacheable);

    private async Task<ChunkOutcome> QueryChunkWithHydrationAsync(
        IReadOnlyList<OsvPackageQuery> queries,
        List<string>? diagnostics,
        CancellationToken ct)
    {
        var results = Enumerable.Range(0, queries.Count).Select(_ => new List<OsvVulnerability>()).ToList();
        var cacheable = Enumerable.Repeat(false, queries.Count).ToArray();
        if (queries.Count == 0) return new ChunkOutcome(results, cacheable);

        // Minimal stubs returned by querybatch that still need GET /v1/vulns/{id} hydration.
        var stubs = new List<(int QueryIndex, string VulnId)>();
        var batchSucceeded = false;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(RequestTimeout);

            var client = _httpClientFactory.CreateClient(HttpClientName);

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

            using var response = await client.SendAsync(request, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("OSV.dev querybatch returned HTTP {StatusCode}; skipping enrichment for {Count} packages.",
                    (int)response.StatusCode, queries.Count);
                return new ChunkOutcome(results, cacheable);
            }

            var json = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var resultsProp) ||
                resultsProp.ValueKind != JsonValueKind.Array)
            {
                return new ChunkOutcome(results, cacheable);
            }

            batchSucceeded = true;
            var index = 0;
            foreach (var resultEl in resultsProp.EnumerateArray())
            {
                var query = index < queries.Count ? queries[index] : null;

                if (query is not null &&
                    resultEl.TryGetProperty("vulns", out var vulnsProp) &&
                    vulnsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var vulnEl in vulnsProp.EnumerateArray())
                    {
                        if (vulnEl.ValueKind != JsonValueKind.Object) continue;

                        if (vulnEl.TryGetProperty("affected", out _))
                        {
                            // Full payload returned inline (e.g. cached proxies or future API behavior).
                            var vuln = TryParseVulnerability(vulnEl, query);
                            if (vuln is not null)
                            {
                                results[index].Add(vuln);
                            }
                        }
                        else if (vulnEl.TryGetProperty("id", out var idProp) &&
                                 idProp.GetString() is { } vulnId &&
                                 !string.IsNullOrWhiteSpace(vulnId))
                        {
                            // Minimal stub: { id, modified } - hydrate below.
                            stubs.Add((index, vulnId.Trim()));
                        }
                    }
                }

                index++;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A linked-timeout TaskCanceledException (outer token not cancelled) must degrade
            // to an empty, non-cached result like any other transient failure instead of
            // aborting the entire scan run. Genuine caller cancellation still propagates.
            _logger.LogWarning(ex, "OSV.dev querybatch failed; host enrichment degrades to native advisory data only.");
            return new ChunkOutcome(results, cacheable);
        }

        if (!batchSucceeded)
        {
            return new ChunkOutcome(results, cacheable);
        }

        await HydrateStubsAsync(queries, stubs, results, cacheable, diagnostics, ct);
        return new ChunkOutcome(results, cacheable);
    }

    private async Task HydrateStubsAsync(
        IReadOnlyList<OsvPackageQuery> queries,
        List<(int QueryIndex, string VulnId)> stubs,
        List<List<OsvVulnerability>> results,
        bool[] cacheable,
        List<string>? diagnostics,
        CancellationToken ct)
    {
        // Split stub ids into pre-cached vs. needing a GET /v1/vulns/{id} fetch.
        var uniqueStubIds = stubs.Select(s => s.VulnId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var preCachedJson = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var missingIds = new List<string>();

        foreach (var id in uniqueStubIds)
        {
            if (_cache.TryGetValue(BuildVulnCacheKey(id), out string? cachedJson) && cachedJson is not null)
            {
                preCachedJson[id] = cachedJson;
            }
            else
            {
                missingIds.Add(id);
            }
        }

        var skippedByCap = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (missingIds.Count > MaxHydratedVulnsPerBatchCall)
        {
            var total = missingIds.Count;
            foreach (var id in missingIds.Skip(MaxHydratedVulnsPerBatchCall))
            {
                skippedByCap.Add(id);
            }

            missingIds = missingIds.Take(MaxHydratedVulnsPerBatchCall).ToList();
            var message = $"OSV.dev hydration capped at {MaxHydratedVulnsPerBatchCall} of {total} unique vulnerability ids; " +
                          $"{total - MaxHydratedVulnsPerBatchCall} skipped and will be retried on the next scan.";
            _logger.LogInformation(message);
            diagnostics?.Add(message);
        }

        // Fetch missing vulnerability details with bounded concurrency.
        var fetchedJson = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hydrationFailed = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        using var hydrationThrottle = new SemaphoreSlim(MaxHydrationConcurrency);

        var fetchTasks = missingIds.Select(async id =>
        {
            await hydrationThrottle.WaitAsync(ct);
            try
            {
                var detailJson = await FetchVulnDetailAsync(id, ct);
                switch (detailJson)
                {
                    case null:
                        // Transient failure: do not cache so the next scan retries.
                        hydrationFailed.TryAdd(id, 0);
                        break;
                    case VulnNotFoundSentinel:
                        // Negative-cache 404s briefly so vanished ids are not re-fetched every scan.
                        _cache.Set(BuildVulnCacheKey(id), VulnNotFoundSentinel, VulnNotFoundCacheDuration);
                        fetchedJson[id] = VulnNotFoundSentinel;
                        break;
                    default:
                        _cache.Set(BuildVulnCacheKey(id), detailJson, VulnCacheDuration);
                        fetchedJson[id] = detailJson;
                        break;
                }
            }
            finally
            {
                hydrationThrottle.Release();
            }
        });
        await Task.WhenAll(fetchTasks);

        // Resolve each stub against its owning package query.
        var incompleteQueries = new HashSet<int>();
        var transientFailureCount = 0;

        foreach (var (queryIndex, vulnId) in stubs)
        {
            if (skippedByCap.Contains(vulnId))
            {
                incompleteQueries.Add(queryIndex);
                continue;
            }

            string? detailJson;
            if (preCachedJson.TryGetValue(vulnId, out var preCached))
            {
                detailJson = preCached;
            }
            else if (fetchedJson.TryGetValue(vulnId, out var fetched))
            {
                detailJson = fetched;
            }
            else if (hydrationFailed.ContainsKey(vulnId))
            {
                transientFailureCount++;
                incompleteQueries.Add(queryIndex);
                continue;
            }
            else
            {
                continue;
            }

            // NotFound sentinel or corrupt cache entry: nothing to parse, but the package
            // result is complete (the vulnerability simply no longer exists in OSV.dev).
            if (string.IsNullOrEmpty(detailJson)) continue;

            try
            {
                using var vulnDoc = JsonDocument.Parse(detailJson);
                var vuln = TryParseVulnerability(vulnDoc.RootElement, queries[queryIndex]);
                if (vuln is not null)
                {
                    results[queryIndex].Add(vuln);
                }
            }
            catch (JsonException)
            {
                _logger.LogWarning("Cached OSV.dev vulnerability {VulnId} is not valid JSON; evicting cache entry.", vulnId);
                _cache.Remove(BuildVulnCacheKey(vulnId));
            }
        }

        if (transientFailureCount > 0)
        {
            var message = $"OSV.dev vulnerability hydration hit {transientFailureCount} transient failure(s); " +
                          "affected packages will be retried on the next scan.";
            _logger.LogWarning(message);
            diagnostics?.Add(message);
        }

        for (var i = 0; i < cacheable.Length; i++)
        {
            cacheable[i] = !incompleteQueries.Contains(i);
        }
    }

    /// <summary>
    /// Fetches a full vulnerability record from GET /v1/vulns/{id}.
    /// Returns the raw JSON on success, the NotFound sentinel on 404, or null on transient failure.
    /// </summary>
    private async Task<string?> FetchVulnDetailAsync(string vulnId, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(RequestTimeout);

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, VulnDetailUrlPrefix + Uri.EscapeDataString(vulnId));
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("ControlPlane-HomelabManager/1.0");

            using var response = await client.SendAsync(request, timeoutCts.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return VulnNotFoundSentinel;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("OSV.dev vuln detail for {VulnId} returned HTTP {StatusCode}; not caching the failure.",
                    vulnId, (int)response.StatusCode);
                return null;
            }

            return await response.Content.ReadAsStringAsync(timeoutCts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Linked-timeout TaskCanceledException degrades to a transient (non-cached)
            // failure; genuine caller cancellation still propagates.
            _logger.LogWarning(ex, "OSV.dev vuln detail fetch failed for {VulnId}; not caching the failure.", vulnId);
            return null;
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

        // Debian/Ubuntu OSV records nest the distro severity signal inside the matching
        // affected[] entry: affected[i].ecosystem_specific.urgency. Capture it while we
        // know which entry matched the queried package.
        string? affectedUrgency = null;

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

                if (affectedUrgency is null &&
                    affected.TryGetProperty("ecosystem_specific", out var affectedEco) &&
                    affectedEco.ValueKind == JsonValueKind.Object &&
                    affectedEco.TryGetProperty("urgency", out var affectedUrgencyProp))
                {
                    affectedUrgency = affectedUrgencyProp.GetString();
                }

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

        // Severity resolution order:
        //  1. database_specific.severity (explicit ecosystem label)
        //  2. numeric CVSS score from the severity[] array (CVSS_V3 vector or
        //     CVSS_V4 numeric) or database_specific.cvss_score — the score is
        //     always extracted even when a textual severity already won.
        //  3. Debian/Ubuntu ecosystem_specific.urgency ("not yet assigned" is
        //     left Unknown so NVD enrichment can fill the gap).
        string severity = SecuritySeverity.Unknown;
        double? cvssScore = null;

        if (vulnEl.TryGetProperty("database_specific", out var dbSpecific) && dbSpecific.ValueKind == JsonValueKind.Object)
        {
            if (dbSpecific.TryGetProperty("severity", out var dbSeverity))
            {
                var normalized = SecuritySeverity.Normalize(dbSeverity.GetString());
                if (normalized != SecuritySeverity.Unknown)
                {
                    severity = normalized;
                }
            }

            if (dbSpecific.TryGetProperty("cvss_score", out var dbCvss) && dbCvss.ValueKind == JsonValueKind.Number)
            {
                var parsed = dbCvss.GetDouble();
                if (parsed is >= 0.0 and <= 10.0)
                {
                    cvssScore = parsed;
                }
            }
        }

        if (vulnEl.TryGetProperty("severity", out var severityProp) && severityProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var sev in severityProp.EnumerateArray())
            {
                var type = sev.TryGetProperty("type", out var t) ? t.GetString() : null;
                var score = sev.TryGetProperty("score", out var s) ? s.GetString() : null;
                if (string.IsNullOrWhiteSpace(score)) continue;

                double? parsedScore = null;
                if (string.Equals(type, "CVSS_V3", StringComparison.OrdinalIgnoreCase))
                {
                    parsedScore = CvssV3Calculator.ComputeBaseScore(score);
                }
                else if (string.Equals(type, "CVSS_V4", StringComparison.OrdinalIgnoreCase) &&
                         double.TryParse(score, NumberStyles.Float, CultureInfo.InvariantCulture, out var v4) &&
                         v4 is >= 0.0 and <= 10.0)
                {
                    // OSV publishes CVSS v4 as a vector string; a full v4 base-score
                    // calculator is out of scope, so accept numeric scores when present
                    // and leave vector-only records for NVD enrichment.
                    parsedScore = v4;
                }

                if (parsedScore is null) continue;

                cvssScore ??= parsedScore;

                if (severity == SecuritySeverity.Unknown)
                {
                    var band = SecuritySeverity.FromCvss(parsedScore);
                    if (band != SecuritySeverity.Unknown)
                    {
                        severity = band;
                        break;
                    }
                }
            }
        }

        if (severity == SecuritySeverity.Unknown)
        {
            // Prefer the urgency carried by the matched affected[] entry (real Debian/
            // Ubuntu OSV shape); fall back to a root-level ecosystem_specific for
            // records that surface urgency there.
            var urgency = affectedUrgency;
            if (urgency is null &&
                vulnEl.TryGetProperty("ecosystem_specific", out var ecoSpecific) && ecoSpecific.ValueKind == JsonValueKind.Object &&
                ecoSpecific.TryGetProperty("urgency", out var urgencyProp))
            {
                urgency = urgencyProp.GetString();
            }

            if (urgency is not null)
            {
                severity = MapDistroUrgency(urgency);
            }
        }

        // Last resort: derive the band from any extracted numeric score so findings
        // are not silently dropped by the minimum-severity filter.
        if (severity == SecuritySeverity.Unknown && cvssScore.HasValue)
        {
            severity = SecuritySeverity.FromCvss(cvssScore);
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

    /// <summary>
    /// Maps Debian/Ubuntu OSV ecosystem_specific.urgency onto normalized severities.
    /// Covers both Debian ('unimportant'…'end-of-life') and Ubuntu ('negligible'…
    /// 'critical') scales. 'not yet assigned' (and unknown values) stay Unknown so
    /// NVD enrichment can fill the gap on a later pass.
    /// </summary>
    internal static string MapDistroUrgency(string? urgency) =>
        urgency?.Trim().ToLowerInvariant() switch
        {
            "critical" => SecuritySeverity.Critical,
            "high" => SecuritySeverity.High,
            "end-of-life" => SecuritySeverity.High,
            "medium" => SecuritySeverity.Medium,
            "low" => SecuritySeverity.Low,
            "unimportant" => SecuritySeverity.Low,
            "negligible" => SecuritySeverity.Low,
            _ => SecuritySeverity.Unknown
        };

    private static string BuildCacheKey(OsvPackageQuery query) =>
        $"osv:{query.Ecosystem.Trim().ToLowerInvariant()}:{query.Name.Trim().ToLowerInvariant()}:{query.Version.Trim().ToLowerInvariant()}";

    private static string BuildVulnCacheKey(string vulnId) =>
        $"osv:vuln:{vulnId.Trim().ToUpperInvariant()}";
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