using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

namespace ControlPlane.Api.Features.SecurityAudit.Enrichment;

/// <summary>
/// One CVE mapped to a Windows KB article in the MSRC CVRF feed.
/// </summary>
/// <param name="CveId">Canonical CVE identifier.</param>
/// <param name="Title">MSRC vulnerability title (when published).</param>
/// <param name="CvssScore">CVSS base score from the CVRF document (when published).</param>
/// <param name="Severity">Normalized severity label (when published).</param>
public record MsrcKbVulnerability(string CveId, string? Title, double? CvssScore, string? Severity);

public interface IMsrcCvrfClient
{
    /// <summary>
    /// Expands a Windows KB article id (e.g. 'KB5143580' or '5143580') into the CVEs
    /// Microsoft associates with it via the CVRF v3.0 feed. Returns an empty list
    /// when the KB is not present in the recent monthly rollups, or null on a
    /// transient feed failure (callers distinguish "no data" from "feed down").
    /// </summary>
    Task<IReadOnlyList<MsrcKbVulnerability>?> ExpandKbAsync(
        string kbArticleId,
        List<string>? diagnostics = null,
        CancellationToken ct = default);
}

/// <summary>
/// Microsoft MSRC CVRF v3.0 client (https://api.msrc.microsoft.com/cvrf/v3.0).
/// Locates recent monthly rollup documents and builds a defensive KB-article ->
/// CVE index. The parser tolerates schema drift by scanning vulnerability nodes
/// for canonical 'CVE-....' and 'KB....' identifiers plus BaseScore numerics,
/// since property casing varies between feed revisions.
/// </summary>
public partial class MsrcCvrfClient : IMsrcCvrfClient
{
    public const string HttpClientName = "MsrcCvrf";

    private const string UpdatesUrl = "https://api.msrc.microsoft.com/cvrf/v3.0/updates";
    private const string CvrfDocumentUrl = "https://api.msrc.microsoft.com/cvrf/v3.0/cvrf/";

    /// <summary>Maximum CVRF documents fetched per expansion (recent rollups only).</summary>
    private const int MaxDocumentsPerExpansion = 3;

    /// <summary>How far back (months) to consider release documents.</summary>
    private const int DocumentLookbackMonths = 4;

    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(24);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    [GeneratedRegex(@"CVE-\d{4}-\d{4,7}", RegexOptions.IgnoreCase)]
    private static partial Regex CvePattern();

    [GeneratedRegex(@"KB\d{6,9}", RegexOptions.IgnoreCase)]
    private static partial Regex KbPattern();

    [GeneratedRegex("\"BaseScore\"\\s*:\\s*([0-9]+(?:\\.[0-9]+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex BaseScorePattern();

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MsrcCvrfClient> _logger;

    public MsrcCvrfClient(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ILogger<MsrcCvrfClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MsrcKbVulnerability>?> ExpandKbAsync(
        string kbArticleId,
        List<string>? diagnostics = null,
        CancellationToken ct = default)
    {
        var normalizedKb = NormalizeKbId(kbArticleId);
        if (normalizedKb is null) return Array.Empty<MsrcKbVulnerability>();

        var cacheKey = $"msrc:kb:{normalizedKb}";
        if (_cache.TryGetValue(cacheKey, out List<MsrcKbVulnerability>? cached) && cached is not null)
        {
            return cached;
        }

        try
        {
            var index = await BuildKbIndexAsync(diagnostics, ct);

            // Transient feed failure: do NOT negative-cache the KB (a cached empty result
            // would misclassify real Windows KB advisories as Medium heuristic for hours).
            if (index is null)
            {
                return null;
            }

            IReadOnlyList<MsrcKbVulnerability> matches;
            if (index.TryGetValue(normalizedKb, out var vulns))
            {
                matches = vulns;
            }
            else
            {
                // Not present in the recent rollups: cache the empty result briefly so
                // repeat KBs are not re-scanned every pass. NOTE: the cached value must
                // be a List<MsrcKbVulnerability> — IMemoryCache.TryGetValue<T> matches
                // the stored runtime type, so caching an array here would never be read.
                matches = new List<MsrcKbVulnerability>();
                _cache.Set(cacheKey, matches, TimeSpan.FromHours(6));
                return matches;
            }

            _cache.Set(cacheKey, matches, CacheDuration);
            return matches;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "MSRC CVRF expansion failed for {Kb}.", normalizedKb);
            diagnostics?.Add($"MSRC CVRF expansion failed for {normalizedKb}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Builds (and caches for 24h) the KB-article -> CVE index from the most recent
    /// monthly rollup documents. Returns null when the feed is unreachable.
    /// </summary>
    internal async Task<Dictionary<string, List<MsrcKbVulnerability>>?> BuildKbIndexAsync(
        List<string>? diagnostics,
        CancellationToken ct)
    {
        if (_cache.TryGetValue("msrc:kbindex", out Dictionary<string, List<MsrcKbVulnerability>>? cachedIndex) &&
            cachedIndex is not null)
        {
            return cachedIndex;
        }

        var documents = await FetchRecentDocumentIdsAsync(diagnostics, ct);
        if (documents is null)
        {
            return null;
        }

        var index = new Dictionary<string, List<MsrcKbVulnerability>>(StringComparer.OrdinalIgnoreCase);

        var fetchedDocs = 0;
        var failedDocs = 0;

        foreach (var documentId in documents)
        {
            var docJson = await FetchDocumentAsync(documentId, ct);
            if (docJson is null)
            {
                failedDocs++;
                continue;
            }

            fetchedDocs++;

            foreach (var vuln in ParseDocumentVulnerabilities(docJson))
            {
                foreach (var kb in vuln.KbArticleIds)
                {
                    if (!index.TryGetValue(kb, out var list))
                    {
                        list = new List<MsrcKbVulnerability>();
                        index[kb] = list;
                    }

                    // Avoid duplicate CVE rows per KB (documents may overlap).
                    if (list.Any(v => string.Equals(v.CveId, vuln.Vulnerability.CveId, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    list.Add(vuln.Vulnerability);
                }
            }
        }

        if (failedDocs > 0 && fetchedDocs > 0)
        {
            // ALWAYS surface partial rollup failures — including when at least one
            // document parsed successfully (index.Count > 0), where the incomplete
            // index would otherwise be cached silently and KBs from the failed
            // documents negative-cached as "unindexed" Medium heuristic.
            var message = $"MSRC CVRF: {failedDocs}/{documents.Count} rollup documents failed to fetch; the KB index may be incomplete.";
            _logger.LogWarning(message);
            diagnostics?.Add(message);
        }

        if (index.Count == 0 && documents.Count > 0)
        {
            if (fetchedDocs == 0)
            {
                // The updates feed was reachable but EVERY document fetch failed: treat
                // this as a transient failure (return null, cache nothing) so KB
                // expansions retry on the next scan instead of being misclassified as
                // "unindexed" Medium heuristic for hours.
                var message = $"MSRC CVRF: 0/{documents.Count} rollup documents could be fetched; KB expansion deferred to the next scan.";
                _logger.LogWarning(message);
                diagnostics?.Add(message);
                return null;
            }

            // Feed reachable and documents parsed, but no KB mappings found: cache the
            // empty index briefly so we do not re-download documents every scan.
            _cache.Set("msrc:kbindex", index, TimeSpan.FromHours(6));
            return index;
        }

        // A partial index (some documents failed) is cached only briefly so the next
        // scan retries the missing rollups instead of serving incomplete data for 24h.
        var indexCacheDuration = failedDocs > 0 ? TimeSpan.FromHours(6) : CacheDuration;
        _cache.Set("msrc:kbindex", index, indexCacheDuration);
        return index;
    }

    internal sealed record ParsedVulnerability(MsrcKbVulnerability Vulnerability, IReadOnlyList<string> KbArticleIds);

    private async Task<List<string>?> FetchRecentDocumentIdsAsync(List<string>? diagnostics, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(RequestTimeout);

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, UpdatesUrl);
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("ControlPlane-HomelabManager/1.0");

            using var response = await client.SendAsync(request, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("MSRC CVRF updates feed returned HTTP {StatusCode}.", (int)response.StatusCode);
                diagnostics?.Add($"MSRC CVRF updates feed returned HTTP {(int)response.StatusCode}.");
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            return ParseRecentDocumentIds(json, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "MSRC CVRF updates feed fetch failed.");
            diagnostics?.Add($"MSRC CVRF updates feed fetch failed: {ex.Message}");
            return null;
        }
    }

    private async Task<string?> FetchDocumentAsync(string documentId, CancellationToken ct)
    {
        var cacheKey = $"msrc:doc:{documentId}";
        if (_cache.TryGetValue(cacheKey, out string? cached) && cached is not null)
        {
            return cached;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(RequestTimeout);

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, CvrfDocumentUrl + Uri.EscapeDataString(documentId));
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("ControlPlane-HomelabManager/1.0");

            using var response = await client.SendAsync(request, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("MSRC CVRF document {DocumentId} returned HTTP {StatusCode}.",
                    documentId, (int)response.StatusCode);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            _cache.Set(cacheKey, json, CacheDuration);
            return json;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "MSRC CVRF document {DocumentId} fetch failed.", documentId);
            return null;
        }
    }

    /// <summary>
    /// Selects up to <see cref="MaxDocumentsPerExpansion"/> CVRF document ids released
    /// within the lookback window, newest first. Pure function exposed for tests.
    /// </summary>
    internal static List<string> ParseRecentDocumentIds(string json, DateTimeOffset now)
    {
        var documents = new List<(string Id, DateTimeOffset Released)>();

        using var doc = JsonDocument.Parse(json);
        JsonElement items;
        if (doc.RootElement.TryGetProperty("value", out var valueProp) && valueProp.ValueKind == JsonValueKind.Array)
        {
            items = valueProp;
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            items = doc.RootElement;
        }
        else
        {
            return documents.Select(d => d.Id).ToList();
        }

        var cutoff = now.AddMonths(-DocumentLookbackMonths);

        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            string? id = FirstString(item, "cvrf_id", "cvrfId", "CvrfId", "id", "Id");
            if (string.IsNullOrWhiteSpace(id)) continue;

            var releasedRaw = FirstString(item, "current_release_date", "currentReleaseDate", "CurrentReleaseDate", "release_date");
            DateTimeOffset released;
            if (!DateTimeOffset.TryParse(releasedRaw, CultureInfo.InvariantCulture, DateTimeStyles.None, out released))
            {
                released = DateTimeOffset.MinValue;
            }

            // Keep documents inside the lookback window (or undated ones, capped by order).
            if (released != DateTimeOffset.MinValue && released < cutoff) continue;

            documents.Add((id.Trim(), released));
        }

        return documents
            .OrderByDescending(d => d.Released)
            .ThenByDescending(d => d.Id, StringComparer.Ordinal)
            .Take(MaxDocumentsPerExpansion)
            .Select(d => d.Id)
            .ToList();
    }

    /// <summary>
    /// Defensively extracts (CVE, KB ids, score, severity) tuples from a CVRF document.
    /// Scans the vulnerability array (any casing) and each node's raw JSON text for
    /// canonical identifiers. Pure function exposed for tests.
    /// </summary>
    internal static List<ParsedVulnerability> ParseDocumentVulnerabilities(string json)
    {
        var results = new List<ParsedVulnerability>();

        using var doc = JsonDocument.Parse(json);
        JsonElement vulns;
        if (doc.RootElement.TryGetProperty("Vulnerabilities", out var v1) && v1.ValueKind == JsonValueKind.Array)
        {
            vulns = v1;
        }
        else if (doc.RootElement.TryGetProperty("vulnerabilities", out var v2) && v2.ValueKind == JsonValueKind.Array)
        {
            vulns = v2;
        }
        else
        {
            return results;
        }

        foreach (var node in vulns.EnumerateArray())
        {
            if (node.ValueKind != JsonValueKind.Object) continue;

            var raw = node.GetRawText();

            var cveMatch = CvePattern().Match(raw);
            if (!cveMatch.Success) continue;
            var cveId = cveMatch.Value;

            var kbIds = KbPattern().Matches(raw)
                .Select(m => NormalizeKbId(m.Value))
                .Where(kb => kb is not null)
                .Select(kb => kb!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            double? score = null;
            var scoreMatch = BaseScorePattern().Match(raw);
            if (scoreMatch.Success &&
                double.TryParse(scoreMatch.Groups[1].Value, CultureInfo.InvariantCulture, out var parsedScore) &&
                parsedScore is >= 0.0 and <= 10.0)
            {
                score = parsedScore;
            }

            var title = FirstString(node, "Title", "title", "Brief", "Description");
            var severityRaw = FirstString(node, "Severity", "severity");
            var severity = NormalizeSeverity(score, severityRaw);

            results.Add(new ParsedVulnerability(
                new MsrcKbVulnerability(cveId, Truncate(title, 300), score, severity),
                kbIds));
        }

        return results;
    }

    /// <summary>
    /// Prefers the CVSS-derived band when a score is present; otherwise normalizes
    /// the published severity label. Returns null only when neither yields a band.
    /// </summary>
    internal static string? NormalizeSeverity(double? score, string? severityRaw)
    {
        if (score.HasValue)
        {
            var band = SecuritySeverity.FromCvss(score);
            if (band != SecuritySeverity.Unknown) return band;
        }

        var normalized = SecuritySeverity.Normalize(severityRaw);
        return normalized == SecuritySeverity.Unknown ? null : normalized;
    }

    /// <summary>
    /// Normalizes a KB article reference to 'KB#######' form (accepts bare numbers).
    /// Returns null for anything that is not plausibly a KB article.
    /// </summary>
    internal static string? NormalizeKbId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var trimmed = raw.Trim();
        if (!KbPattern().IsMatch(trimmed))
        {
            // Allow bare numeric article ids from the Windows agent (KBArticleIDs).
            return Regex.IsMatch(trimmed, @"^\d{6,9}$") ? "KB" + trimmed : null;
        }

        var match = KbPattern().Match(trimmed);
        var value = match.Value;
        return value.StartsWith("KB", StringComparison.OrdinalIgnoreCase)
            ? "KB" + value[2..]
            : value;
    }

    /// <summary>
    /// Extracts the first KB article reference embedded in free text (e.g. a Windows
    /// Update title like '... - KB5143580 (Version ...)'). Returns null when absent.
    /// </summary>
    internal static string? FindKbInText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var match = KbPattern().Match(text);
        return match.Success ? NormalizeKbId(match.Value) : null;
    }

    private static string? FirstString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var value = prop.GetString();
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
        }

        return null;
    }

    private static string? Truncate(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) || value.Length <= max ? value : value[..max];
}