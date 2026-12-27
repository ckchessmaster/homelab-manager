using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace ControlPlane.Api.Features.SecurityAudit.Enrichment;

/// <summary>
/// A CVSS base score resolved from the NVD API v2.
/// </summary>
/// <param name="Score">Base score (0.0-10.0).</param>
/// <param name="Vector">CVSS vector string (when published).</param>
/// <param name="Severity">NVD base severity label (when published).</param>
public record NvdCvssResult(double Score, string? Vector, string? Severity);

public interface INvdClient
{
    /// <summary>
    /// Looks up a single CVE in the NVD API v2 (24h cache, client-side rate limiting).
    /// Returns null when the CVE is unknown, rate-limited, or the API is unreachable.
    /// </summary>
    Task<NvdCvssResult?> GetCvssAsync(string cveId, List<string>? diagnostics = null, CancellationToken ct = default);
}

/// <summary>
/// NVD API v2 client (https://services.nvd.nist.gov/rest/json/cves/2.0).
/// Anonymous access is limited to ~5 requests/30s; an optional API key
/// (SecurityAuditOptions.NvdApiKey) raises that to ~50 requests/30s. Requests
/// are spaced by a minimum interval and results cached per CVE for 24 hours.
/// Metric preference: cvssMetricV31 -> cvssMetricV30 -> cvssMetricV40 -> cvssMetricV2.
/// </summary>
public class NvdClient : INvdClient
{
    public const string HttpClientName = "Nvd";

    private const string ApiUrl = "https://services.nvd.nist.gov/rest/json/cves/2.0";
    private const string NotFoundSentinel = "";

    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(24);
    private static readonly TimeSpan NotFoundCacheDuration = TimeSpan.FromHours(6);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(25);

    // Anonymous: 5 req/30s -> >=6s spacing. Keyed: 50 req/30s -> >=0.6s spacing.
    private static readonly TimeSpan AnonymousMinSpacing = TimeSpan.FromSeconds(6.2);
    private static readonly TimeSpan KeyedMinSpacing = TimeSpan.FromMilliseconds(650);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<NvdClient> _logger;
    private readonly SecurityAuditOptions _options;
    private readonly SemaphoreSlim _rateGate = new(1, 1);
    private DateTime _nextAllowedUtc = DateTime.MinValue;

    public NvdClient(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ILogger<NvdClient> logger,
        IOptions<SecurityAuditOptions>? options = null)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
        _options = options?.Value ?? new SecurityAuditOptions();
    }

    public async Task<NvdCvssResult?> GetCvssAsync(string cveId, List<string>? diagnostics = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cveId)) return null;

        var key = BuildCacheKey(cveId);
        if (_cache.TryGetValue(key, out NvdCvssResult? cached) && cached is not null)
        {
            return cached;
        }

        if (_cache.TryGetValue(key, out string? sentinel) && sentinel == NotFoundSentinel)
        {
            return null;
        }

        try
        {
            await WaitForRateSlotAsync(ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(RequestTimeout);

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiUrl}?cveId={Uri.EscapeDataString(cveId.Trim())}");
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("ControlPlane-HomelabManager/1.0");

            var apiKey = _options.NvdApiKey;
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                request.Headers.TryAddWithoutValidation("apiKey", apiKey.Trim());
            }

            using var response = await client.SendAsync(request, timeoutCts.Token);

            if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                response.StatusCode == HttpStatusCode.Forbidden)
            {
                // Rate-limited: back off before the next lookup and skip this CVE.
                await _rateGate.WaitAsync(ct);
                try
                {
                    _nextAllowedUtc = DateTime.UtcNow.Add(AnonymousMinSpacing);
                }
                finally
                {
                    _rateGate.Release();
                }

                _logger.LogWarning("NVD API rate-limited (HTTP {StatusCode}); backing off {Backoff:F1}s.",
                    (int)response.StatusCode, AnonymousMinSpacing.TotalSeconds);
                diagnostics?.Add($"NVD API rate-limited; remaining lookups deferred to the next scan.");
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("NVD API returned HTTP {StatusCode} for {CveId}.", (int)response.StatusCode, cveId);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            var result = ParseCvss(json);

            if (result is null)
            {
                // Unknown CVE (totalResults=0) or unparsable metrics: negative-cache briefly.
                _cache.Set(key, NotFoundSentinel, NotFoundCacheDuration);
                return null;
            }

            _cache.Set(key, result, CacheDuration);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "NVD API lookup failed for {CveId}.", cveId);
            return null;
        }
    }

    private async Task WaitForRateSlotAsync(CancellationToken ct)
    {
        await _rateGate.WaitAsync(ct);
        try
        {
            var hasKey = !string.IsNullOrWhiteSpace(_options.NvdApiKey);
            var minSpacing = hasKey ? KeyedMinSpacing : AnonymousMinSpacing;

            var now = DateTime.UtcNow;
            if (_nextAllowedUtc > now)
            {
                var delay = _nextAllowedUtc - now;
                await Task.Delay(delay, ct);
                now = DateTime.UtcNow;
            }

            _nextAllowedUtc = now + minSpacing;
        }
        finally
        {
            _rateGate.Release();
        }
    }

    /// <summary>
    /// Pure parser for the NVD cves/2.0 response; exposed for unit tests.
    /// Prefers cvssMetricV31, then V30, then V40, then V2.
    /// </summary>
    internal static NvdCvssResult? ParseCvss(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("vulnerabilities", out var vulns) ||
            vulns.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var wrapper in vulns.EnumerateArray())
        {
            if (!wrapper.TryGetProperty("cve", out var cve) || cve.ValueKind != JsonValueKind.Object) continue;

            if (!cve.TryGetProperty("metrics", out var metrics) || metrics.ValueKind != JsonValueKind.Object) continue;

            string[] preference = { "cvssMetricV31", "cvssMetricV30", "cvssMetricV40", "cvssMetricV2" };
            foreach (var metricName in preference)
            {
                if (!metrics.TryGetProperty(metricName, out var metricArray) ||
                    metricArray.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var metric in metricArray.EnumerateArray())
                {
                    if (!metric.TryGetProperty("cvssData", out var cvssData) ||
                        cvssData.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (!cvssData.TryGetProperty("baseScore", out var baseScore) ||
                        baseScore.ValueKind != JsonValueKind.Number)
                    {
                        continue;
                    }

                    var score = baseScore.GetDouble();
                    if (score < 0.0 || score > 10.0) continue;

                    var vector = cvssData.TryGetProperty("vectorString", out var v) ? v.GetString() : null;
                    var severity = cvssData.TryGetProperty("baseSeverity", out var s) ? s.GetString() : null;

                    return new NvdCvssResult(score, vector, severity);
                }
            }
        }

        return null;
    }

    private static string BuildCacheKey(string cveId) => $"nvd:{cveId.Trim().ToUpperInvariant()}";
}