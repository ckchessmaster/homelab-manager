using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace ControlPlane.Api.Features.SecurityAudit.Enrichment;

/// <summary>
/// FIRST.org EPSS exploitation probability for one CVE.
/// </summary>
/// <param name="Score">Probability of exploitation in the next 30 days (0.0-1.0).</param>
/// <param name="Percentile">Percentile rank among all scored CVEs (0.0-1.0).</param>
public record EpssScore(double Score, double Percentile);

public interface IEpssClient
{
    /// <summary>
    /// Returns EPSS scores for the requested CVE ids (case-insensitive keys).
    /// CVEs without data, or when the API is unreachable, are simply absent.
    /// </summary>
    Task<Dictionary<string, EpssScore>> GetScoresAsync(
        IReadOnlyList<string> cveIds,
        List<string>? diagnostics = null,
        CancellationToken ct = default);
}

/// <summary>
/// FIRST.org EPSS API client (https://api.first.org/data/v1/epss).
/// Batches up to 100 CVE ids per request with per-CVE 24h caching; transient
/// failures are not cached so the next scan retries them.
/// </summary>
public class EpssClient : IEpssClient
{
    public const string HttpClientName = "EpssFirst";

    private const string ApiUrl = "https://api.first.org/data/v1/epss";
    private const int MaxBatchSize = 100;

    /// <summary>Sentinel cached for CVE ids the API reports without data.</summary>
    private const string NoDataSentinel = "";

    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(24);
    private static readonly TimeSpan NoDataCacheDuration = TimeSpan.FromHours(6);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<EpssClient> _logger;

    public EpssClient(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ILogger<EpssClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
    }

    public async Task<Dictionary<string, EpssScore>> GetScoresAsync(
        IReadOnlyList<string> cveIds,
        List<string>? diagnostics = null,
        CancellationToken ct = default)
    {
        var results = new Dictionary<string, EpssScore>(StringComparer.OrdinalIgnoreCase);
        if (cveIds.Count == 0) return results;

        var missing = new List<string>();
        foreach (var cveId in cveIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (_cache.TryGetValue(BuildCacheKey(cveId), out EpssScore? cached) && cached is not null)
            {
                results[cveId] = cached;
            }
            else if (_cache.TryGetValue(BuildCacheKey(cveId), out string? sentinel) && sentinel == NoDataSentinel)
            {
                // Known-no-data: skip without a network call.
            }
            else
            {
                missing.Add(cveId);
            }
        }

        foreach (var batch in Chunk(missing, MaxBatchSize))
        {
            await FetchBatchAsync(batch, results, diagnostics, ct);
        }

        return results;
    }

    private async Task FetchBatchAsync(
        IReadOnlyList<string> batch,
        Dictionary<string, EpssScore> results,
        List<string>? diagnostics,
        CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(RequestTimeout);

            var client = _httpClientFactory.CreateClient(HttpClientName);
            var url = $"{ApiUrl}?cve={string.Join(",", batch.Select(Uri.EscapeDataString))}";

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("ControlPlane-HomelabManager/1.0");

            using var response = await client.SendAsync(request, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("EPSS API returned HTTP {StatusCode} for batch of {Count}; not caching the failure.",
                    (int)response.StatusCode, batch.Count);
                diagnostics?.Add($"EPSS API returned HTTP {(int)response.StatusCode}; {batch.Count} CVE(s) skipped this scan.");
                return;
            }

            var json = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            var parsed = ParseResponse(json);

            foreach (var cveId in batch)
            {
                if (parsed.TryGetValue(cveId, out var score))
                {
                    results[cveId] = score;
                    _cache.Set(BuildCacheKey(cveId), score, CacheDuration);
                }
                else
                {
                    // Negative-cache briefly so unscored CVEs are not re-queried every batch.
                    _cache.Set(BuildCacheKey(cveId), NoDataSentinel, NoDataCacheDuration);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "EPSS API batch fetch failed; scores degrade gracefully.");
            diagnostics?.Add($"EPSS API fetch failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Pure parser for the EPSS API response; exposed for unit tests.
    /// </summary>
    internal static Dictionary<string, EpssScore> ParseResponse(string json)
    {
        var results = new Dictionary<string, EpssScore>(StringComparer.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            var cve = item.TryGetProperty("cve", out var cveProp) ? cveProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(cve)) continue;

            double? score = null;
            double? percentile = null;

            if (item.TryGetProperty("epss", out var epssProp))
            {
                score = ParseLooseDouble(epssProp);
            }

            if (item.TryGetProperty("percentile", out var pctProp))
            {
                percentile = ParseLooseDouble(pctProp);
            }

            if (score is null || score < 0.0 || score > 1.0) continue;

            results[cve.Trim()] = new EpssScore(score.Value, percentile ?? 0.0);
        }

        return results;
    }

    /// <summary>
    /// The EPSS API returns numeric fields as JSON strings ("0.00288"); tolerate
    /// both string and number encodings.
    /// </summary>
    private static double? ParseLooseDouble(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Number)
        {
            return element.GetDouble();
        }

        if (element.ValueKind == JsonValueKind.String &&
            double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static IEnumerable<List<string>> Chunk(IReadOnlyList<string> items, int size)
    {
        for (var i = 0; i < items.Count; i += size)
        {
            yield return items.Skip(i).Take(size).ToList();
        }
    }

    private static string BuildCacheKey(string cveId) => $"epss:{cveId.Trim().ToUpperInvariant()}";
}