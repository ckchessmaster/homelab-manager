using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace ControlPlane.Api.Features.SecurityAudit.Enrichment;

/// <summary>
/// One CISA Known Exploited Vulnerabilities catalog entry.
/// </summary>
/// <param name="CveId">Canonical CVE identifier.</param>
/// <param name="DateAdded">Date the CVE was added to the catalog.</param>
/// <param name="DueDate">Federal remediation due date (null when the entry omits one).</param>
/// <param name="KnownRansomwareCampaignUse">True when CISA links the CVE to ransomware campaigns.</param>
public record KevCatalogEntry(
    string CveId,
    DateTimeOffset? DateAdded,
    DateTime? DueDate,
    bool KnownRansomwareCampaignUse
);

public interface ICisaKevClient
{
    /// <summary>
    /// Returns the cached KEV catalog keyed by CVE id (case-insensitive).
    /// Degrades gracefully: on fetch failure the previously known catalog is
    /// returned when available, otherwise an empty dictionary.
    /// </summary>
    Task<Dictionary<string, KevCatalogEntry>> GetCatalogAsync(CancellationToken ct = default);
}

/// <summary>
/// CISA KEV catalog client (https://www.cisa.gov/known-exploited-vulnerabilities-catalog).
/// The JSON feed is fetched at most once per 12 hours and cached in IMemoryCache;
/// a last-known-good in-memory copy serves stale fallbacks during outages.
/// </summary>
public class CisaKevClient : ICisaKevClient
{
    public const string HttpClientName = "CisaKev";

    private const string FeedUrl = "https://www.cisa.gov/sites/default/files/feeds/known_exploited_vulnerabilities.json";
    private const string CacheKey = "kev:catalog";

    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(12);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<CisaKevClient> _logger;

    /// <summary>Stale-while-error fallback retained across cache expiry/outages.</summary>
    private volatile Dictionary<string, KevCatalogEntry>? _lastGoodCatalog;

    public CisaKevClient(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ILogger<CisaKevClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
    }

    public async Task<Dictionary<string, KevCatalogEntry>> GetCatalogAsync(CancellationToken ct = default)
    {
        if (_cache.TryGetValue(CacheKey, out Dictionary<string, KevCatalogEntry>? cached) && cached is not null)
        {
            _lastGoodCatalog = cached;
            return cached;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(RequestTimeout);

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, FeedUrl);
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("ControlPlane-HomelabManager/1.0");

            using var response = await client.SendAsync(request, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("CISA KEV feed returned HTTP {StatusCode}; using stale catalog fallback.", (int)response.StatusCode);
                return _lastGoodCatalog ?? new Dictionary<string, KevCatalogEntry>(StringComparer.OrdinalIgnoreCase);
            }

            var json = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            var catalog = ParseCatalog(json);

            _cache.Set(CacheKey, catalog, CacheDuration);
            _lastGoodCatalog = catalog;

            _logger.LogInformation("CISA KEV catalog loaded: {Count} entries.", catalog.Count);
            return catalog;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "CISA KEV feed fetch failed; using stale catalog fallback.");
            return _lastGoodCatalog ?? new Dictionary<string, KevCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Pure parser for the KEV feed JSON; exposed for unit tests.
    /// </summary>
    internal static Dictionary<string, KevCatalogEntry> ParseCatalog(string json)
    {
        var catalog = new Dictionary<string, KevCatalogEntry>(StringComparer.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("vulnerabilities", out var vulns) ||
            vulns.ValueKind != JsonValueKind.Array)
        {
            return catalog;
        }

        foreach (var vuln in vulns.EnumerateArray())
        {
            if (vuln.ValueKind != JsonValueKind.Object) continue;

            var cveId = vuln.TryGetProperty("cveID", out var cveProp) ? cveProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(cveId) || !cveId.StartsWith("CVE-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            DateTimeOffset? dateAdded = null;
            if (vuln.TryGetProperty("dateAdded", out var addedProp))
            {
                dateAdded = ParseKeDateString(addedProp.GetString());
            }

            // KevDueDate persists to a PostgreSQL 'timestamp with time zone' column,
            // so the DateTime must carry DateTimeKind.Utc (Npgsql rejects Unspecified).
            DateTime? dueDate = null;
            if (vuln.TryGetProperty("dueDate", out var dueProp))
            {
                dueDate = ParseKeDueDate(dueProp.GetString());
            }

            var ransomware = false;
            if (vuln.TryGetProperty("knownRansomwareCampaignUse", out var rwProp))
            {
                ransomware = string.Equals(rwProp.GetString(), "Known", StringComparison.OrdinalIgnoreCase);
            }

            catalog[cveId.Trim()] = new KevCatalogEntry(
                CveId: cveId.Trim(),
                DateAdded: dateAdded,
                DueDate: dueDate,
                KnownRansomwareCampaignUse: ransomware);
        }

        return catalog;
    }

    private static DateTimeOffset? ParseKeDateString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        if (DateTimeOffset.TryParseExact(raw.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var exact))
        {
            return exact;
        }

        return DateTimeOffset.TryParse(raw.Trim(), CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var parsed)
            ? parsed
            : null;
    }

    /// <summary>
    /// Parses a KEV date-only field into a <see cref="DateTimeKind.Utc"/> <see cref="DateTime"/>.
    /// Npgsql requires Utc (or Local) kind for 'timestamp with time zone' columns; date-only
    /// strings parsed with DateTimeStyles.None would yield Unspecified and throw on save.
    /// </summary>
    internal static DateTime? ParseKeDueDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var trimmed = raw.Trim();

        if (DateTimeOffset.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var exact))
        {
            return exact.UtcDateTime; // Kind=Utc
        }

        return DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.UtcDateTime // Kind=Utc
            : null;
    }
}