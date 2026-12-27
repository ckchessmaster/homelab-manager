using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace ControlPlane.Api.Features.Adapters.Cloudflare;

public class CloudflareClient : ICloudflareClient
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<CloudflareClient> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    public CloudflareClient(IHttpClientFactory httpClientFactory, ILogger<CloudflareClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    private HttpClient CreateClient() => _httpClientFactory.CreateClient(CloudflareConstants.HttpClientName);

    private static HttpRequestMessage CreateRequest(HttpMethod method, string relativeOrAbsoluteUrl, string apiToken, object? body = null)
    {
        var url = relativeOrAbsoluteUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? relativeOrAbsoluteUrl
            : $"{CloudflareConstants.BaseUrl}{relativeOrAbsoluteUrl.TrimStart('/')}";

        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (body != null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return req;
    }

    public async Task<CloudflareTestTokenResultDto> VerifyTokenAndListZonesAsync(string apiToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiToken))
        {
            return new CloudflareTestTokenResultDto(false, null, 0, [], [], "API token is required.");
        }

        var trimmedToken = apiToken.Trim();
        var isAccountPrefix = trimmedToken.StartsWith("cfat_", StringComparison.OrdinalIgnoreCase);

        try
        {
            var client = CreateClient();
            string? tokenStatus = null;
            var scopes = new List<string>();
            string? userVerifyError = null;

            // User API tokens verify against /user/tokens/verify; Account API tokens (cfat_*)
            // must be verified via /accounts/{account_id}/tokens/verify or by probing /zones.
            if (!isAccountPrefix)
            {
                using var verifyReq = CreateRequest(HttpMethod.Get, "user/tokens/verify", trimmedToken);
                using var verifyResp = await client.SendAsync(verifyReq, ct);
                var verifyBody = await verifyResp.Content.ReadAsStringAsync(ct);

                if (verifyResp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(verifyBody);
                    if (doc.RootElement.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object &&
                        res.TryGetProperty("status", out var st))
                    {
                        tokenStatus = st.GetString();
                    }

                    AppendScopesFromHeader(verifyResp, scopes);

                    var (userZones, _) = await ListZonesWithMetadataAsync(trimmedToken, ct);
                    return new CloudflareTestTokenResultDto(
                        Success: true,
                        TokenStatus: tokenStatus ?? "active",
                        DiscoveredZonesCount: userZones.Count,
                        ZoneNames: userZones.Select(z => z.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(),
                        TokenScopes: scopes,
                        Message: $"Token verified ({tokenStatus ?? "active"}). Discovered {userZones.Count} zone(s)."
                    );
                }

                userVerifyError = ExtractErrorMessage(verifyBody) ?? $"HTTP {(int)verifyResp.StatusCode} {verifyResp.ReasonPhrase}";
            }

            // Account API token fallback: discover zones directly (which also returns account.id),
            // then best-effort verify against /accounts/{accountId}/tokens/verify for status & scopes.
            try
            {
                var (zones, firstAccountId) = await ListZonesWithMetadataAsync(trimmedToken, ct);
                var accountId = firstAccountId ?? await TryGetFirstAccountIdAsync(client, trimmedToken, ct);
                if (!string.IsNullOrWhiteSpace(accountId))
                {
                    var (acctStatus, acctScopes) = await TryVerifyAccountTokenAsync(client, trimmedToken, accountId, ct);
                    if (!string.IsNullOrWhiteSpace(acctStatus))
                    {
                        tokenStatus = acctStatus;
                    }
                    if (acctScopes.Count > 0)
                    {
                        scopes.AddRange(acctScopes);
                    }
                }

                return new CloudflareTestTokenResultDto(
                    Success: true,
                    TokenStatus: tokenStatus ?? "active",
                    DiscoveredZonesCount: zones.Count,
                    ZoneNames: zones.Select(z => z.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(),
                    TokenScopes: scopes,
                    Message: $"Account token verified ({tokenStatus ?? "active"}). Discovered {zones.Count} zone(s)."
                );
            }
            catch (HttpRequestException zoneEx)
            {
                // If /zones failed (e.g., missing Zone:Read), check whether the account token itself is active.
                var fallbackAccountId = await TryGetFirstAccountIdAsync(client, trimmedToken, ct);
                if (!string.IsNullOrWhiteSpace(fallbackAccountId))
                {
                    var (acctStatus, acctScopes) = await TryVerifyAccountTokenAsync(client, trimmedToken, fallbackAccountId, ct);
                    if (string.Equals(acctStatus, "active", StringComparison.OrdinalIgnoreCase))
                    {
                        return new CloudflareTestTokenResultDto(
                            Success: false,
                            TokenStatus: acctStatus,
                            DiscoveredZonesCount: 0,
                            ZoneNames: [],
                            TokenScopes: acctScopes,
                            Message: $"Account API token is active, but listing zones failed ({zoneEx.Message}). Grant Zone:Read permission."
                        );
                    }
                }

                var err = userVerifyError ?? zoneEx.Message;
                return new CloudflareTestTokenResultDto(false, "invalid", 0, [], [], err);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Cloudflare token verification failed");
            return new CloudflareTestTokenResultDto(false, "error", 0, [], [], ex.Message);
        }
    }

    private static void AppendScopesFromHeader(HttpResponseMessage resp, List<string> scopes)
    {
        if (resp.Headers.TryGetValues("X-Auth-Scopes", out var scopeHeaders))
        {
            scopes.AddRange(scopeHeaders.SelectMany(h => h.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
        }
    }

    private static async Task<string?> TryGetFirstAccountIdAsync(HttpClient client, string apiToken, CancellationToken ct)
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Get, "accounts?page=1&per_page=1", apiToken);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("result", out var results) &&
                results.ValueKind == JsonValueKind.Array &&
                results.GetArrayLength() > 0 &&
                results[0].TryGetProperty("id", out var idProp) &&
                idProp.ValueKind == JsonValueKind.String)
            {
                return idProp.GetString();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort account discovery for account-scoped token verification.
        }
        return null;
    }

    private static async Task<(string? Status, List<string> Scopes)> TryVerifyAccountTokenAsync(
        HttpClient client, string apiToken, string accountId, CancellationToken ct)
    {
        var scopes = new List<string>();
        try
        {
            using var req = CreateRequest(HttpMethod.Get, $"accounts/{Uri.EscapeDataString(accountId)}/tokens/verify", apiToken);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return (null, scopes);
            }

            AppendScopesFromHeader(resp, scopes);
            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object &&
                res.TryGetProperty("status", out var st))
            {
                return (st.GetString(), scopes);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort status/scope enrichment.
        }
        return (null, scopes);
    }

    public async Task<List<CloudflareRemoteZone>> ListZonesAsync(string apiToken, CancellationToken ct = default)
    {
        var (zones, _) = await ListZonesWithMetadataAsync(apiToken.Trim(), ct);
        return zones;
    }

    private async Task<(List<CloudflareRemoteZone> Zones, string? FirstAccountId)> ListZonesWithMetadataAsync(string apiToken, CancellationToken ct = default)
    {
        var client = CreateClient();
        var zones = new List<CloudflareRemoteZone>();
        string? firstAccountId = null;
        var page = 1;
        const int perPage = 50;

        while (true)
        {
            using var req = CreateRequest(HttpMethod.Get, $"zones?page={page}&per_page={perPage}", apiToken);
            using var resp = await client.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Cloudflare list zones failed: {ExtractErrorMessage(body) ?? resp.ReasonPhrase}", null, resp.StatusCode);
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("result", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                break;
            }

            foreach (var z in results.EnumerateArray())
            {
                var id = z.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                var name = z.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                var status = z.TryGetProperty("status", out var stProp) ? stProp.GetString() ?? "active" : "active";
                if (firstAccountId == null &&
                    z.TryGetProperty("account", out var acctProp) && acctProp.ValueKind == JsonValueKind.Object &&
                    acctProp.TryGetProperty("id", out var acctIdProp) && acctIdProp.ValueKind == JsonValueKind.String)
                {
                    firstAccountId = acctIdProp.GetString();
                }
                string? planName = null;
                if (z.TryGetProperty("plan", out var planProp) && planProp.ValueKind == JsonValueKind.Object &&
                    planProp.TryGetProperty("name", out var pn))
                {
                    planName = pn.GetString();
                }

                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                {
                    zones.Add(new CloudflareRemoteZone(id, name, status, planName));
                }
            }

            if (!HasNextPage(doc.RootElement, page))
            {
                break;
            }
            page++;
        }

        return (zones, firstAccountId);
    }

    public async Task<List<CloudflareDnsRecordDto>> ListDnsRecordsAsync(string apiToken, string zoneId, CancellationToken ct = default)
    {
        var client = CreateClient();
        var records = new List<CloudflareDnsRecordDto>();
        var page = 1;
        const int perPage = 100;

        while (true)
        {
            using var req = CreateRequest(HttpMethod.Get, $"zones/{Uri.EscapeDataString(zoneId)}/dns_records?page={page}&per_page={perPage}", apiToken);
            using var resp = await client.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Cloudflare list DNS records failed: {ExtractErrorMessage(body) ?? resp.ReasonPhrase}", null, resp.StatusCode);
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("result", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                break;
            }

            foreach (var r in results.EnumerateArray())
            {
                records.Add(ParseDnsRecord(r));
            }

            if (!HasNextPage(doc.RootElement, page))
            {
                break;
            }
            page++;
        }

        return records;
    }

    public async Task<CloudflareDnsRecordDto> CreateDnsRecordAsync(string apiToken, string zoneId, UpsertCloudflareDnsRecordRequest request, CancellationToken ct = default)
    {
        var client = CreateClient();
        var payload = BuildDnsPayload(request);
        using var req = CreateRequest(HttpMethod.Post, $"zones/{Uri.EscapeDataString(zoneId)}/dns_records", apiToken, payload);
        using var resp = await client.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Cloudflare create DNS record failed: {ExtractErrorMessage(body) ?? resp.ReasonPhrase}", null, resp.StatusCode);
        }

        using var doc = JsonDocument.Parse(body);
        return ParseDnsRecord(doc.RootElement.GetProperty("result"));
    }

    public async Task<CloudflareDnsRecordDto> UpdateDnsRecordAsync(string apiToken, string zoneId, string recordId, UpsertCloudflareDnsRecordRequest request, CancellationToken ct = default)
    {
        var client = CreateClient();
        var payload = BuildDnsPayload(request);
        using var req = CreateRequest(HttpMethod.Put, $"zones/{Uri.EscapeDataString(zoneId)}/dns_records/{Uri.EscapeDataString(recordId)}", apiToken, payload);
        using var resp = await client.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Cloudflare update DNS record failed: {ExtractErrorMessage(body) ?? resp.ReasonPhrase}", null, resp.StatusCode);
        }

        using var doc = JsonDocument.Parse(body);
        return ParseDnsRecord(doc.RootElement.GetProperty("result"));
    }

    public async Task<bool> DeleteDnsRecordAsync(string apiToken, string zoneId, string recordId, CancellationToken ct = default)
    {
        var client = CreateClient();
        using var req = CreateRequest(HttpMethod.Delete, $"zones/{Uri.EscapeDataString(zoneId)}/dns_records/{Uri.EscapeDataString(recordId)}", apiToken);
        using var resp = await client.SendAsync(req, ct);

        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Cloudflare delete DNS record failed: {ExtractErrorMessage(body) ?? resp.ReasonPhrase}", null, resp.StatusCode);
        }

        return true;
    }

    public async Task<string?> GetSslModeAsync(string apiToken, string zoneId, CancellationToken ct = default)
    {
        try
        {
            var client = CreateClient();
            using var req = CreateRequest(HttpMethod.Get, $"zones/{Uri.EscapeDataString(zoneId)}/settings/ssl", apiToken);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("result", out var res) && res.TryGetProperty("value", out var val))
            {
                return val.GetString();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not fetch Cloudflare SSL mode for zone {ZoneId}", zoneId);
        }
        return null;
    }

    public async Task<DateTimeOffset?> GetEarliestCertExpiryAsync(string apiToken, string zoneId, CancellationToken ct = default)
    {
        try
        {
            var client = CreateClient();
            using var req = CreateRequest(HttpMethod.Get, $"zones/{Uri.EscapeDataString(zoneId)}/ssl/certificate_packs?status=all", apiToken);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("result", out var packs) || packs.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            DateTimeOffset? earliest = null;
            foreach (var pack in packs.EnumerateArray())
            {
                if (!pack.TryGetProperty("certificates", out var certs) || certs.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var cert in certs.EnumerateArray())
                {
                    if (cert.TryGetProperty("expires_on", out var exp) && exp.ValueKind == JsonValueKind.String &&
                        DateTimeOffset.TryParse(exp.GetString(), out var parsed))
                    {
                        if (!earliest.HasValue || parsed < earliest.Value)
                        {
                            earliest = parsed;
                        }
                    }
                }
            }

            return earliest;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not fetch Cloudflare certificate packs for zone {ZoneId}", zoneId);
            return null;
        }
    }

    public async Task<CloudflareEdgeMetricsDto> GetEdgeMetrics24hAsync(string apiToken, string zoneId, CancellationToken ct = default)
    {
        try
        {
            var client = CreateClient();
            var sinceDate = DateTimeOffset.UtcNow.AddDays(-1).ToString("yyyy-MM-dd");
            var query = new
            {
                query = "query ($zoneTag: string!, $since: Date!) { viewer { zones(filter: { zoneTag: $zoneTag }) { httpRequests1dGroups(limit: 2, filter: { date_geq: $since }) { sum { requests cachedRequests bytes cachedBytes threats } uniq { uniques } } } } }",
                variables = new { zoneTag = zoneId, since = sinceDate }
            };

            using var req = CreateRequest(HttpMethod.Post, CloudflareConstants.GraphQlUrl, apiToken, query);
            using var resp = await client.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                return new CloudflareEdgeMetricsDto(
                    CloudflareSourceStatus.Unavailable, null, null, null, null, null, null, null, "24h",
                    "Analytics scope not granted or restricted on current plan.");
            }
            if (!resp.IsSuccessStatusCode)
            {
                return new CloudflareEdgeMetricsDto(
                    CloudflareSourceStatus.Unavailable, null, null, null, null, null, null, null, "24h",
                    $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
            }

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0)
            {
                var firstMsg = errs[0].TryGetProperty("message", out var mp) ? mp.GetString() : "Analytics unavailable.";
                return new CloudflareEdgeMetricsDto(
                    CloudflareSourceStatus.Unavailable, null, null, null, null, null, null, null, "24h", firstMsg);
            }

            long requests = 0, cachedReq = 0, bytes = 0, cachedBytes = 0, threats = 0, uniques = 0;
            if (doc.RootElement.TryGetProperty("data", out var data) &&
                data.TryGetProperty("viewer", out var viewer) &&
                viewer.TryGetProperty("zones", out var zones) &&
                zones.ValueKind == JsonValueKind.Array &&
                zones.GetArrayLength() > 0)
            {
                var z0 = zones[0];
                if (z0.TryGetProperty("httpRequests1dGroups", out var groups) && groups.ValueKind == JsonValueKind.Array)
                {
                    foreach (var g in groups.EnumerateArray())
                    {
                        if (g.TryGetProperty("sum", out var sum))
                        {
                            requests += ReadLong(sum, "requests");
                            cachedReq += ReadLong(sum, "cachedRequests");
                            bytes += ReadLong(sum, "bytes");
                            cachedBytes += ReadLong(sum, "cachedBytes");
                            threats += ReadLong(sum, "threats");
                        }
                        if (g.TryGetProperty("uniq", out var uniq))
                        {
                            uniques += ReadLong(uniq, "uniques");
                        }
                    }
                }
            }

            double? hitPct = requests > 0 ? Math.Round((double)cachedReq / requests * 100.0, 1) : null;
            return new CloudflareEdgeMetricsDto(
                CloudflareSourceStatus.Ok, requests, cachedReq, hitPct, bytes, cachedBytes, threats, uniques, "24h");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not fetch Cloudflare GraphQL analytics for zone {ZoneId}", zoneId);
            return new CloudflareEdgeMetricsDto(
                CloudflareSourceStatus.Unavailable, null, null, null, null, null, null, null, "24h", ex.Message);
        }
    }

    public async Task<CloudflarePurgeCacheResultDto> PurgeCacheAsync(string apiToken, string zoneId, CloudflarePurgeCacheRequest request, CancellationToken ct = default)
    {
        if (request.PurgeEverything)
        {
            var (ok, err) = await SendPurgeRequestAsync(apiToken, zoneId, new { purge_everything = true }, ct);
            return ok
                ? new CloudflarePurgeCacheResultDto(true, "everything", 1, "Cache purge (everything) accepted by Cloudflare.")
                : new CloudflarePurgeCacheResultDto(false, "everything", 1, err);
        }

        var files = request.Files?
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => f.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList() ?? [];

        var hosts = request.Hosts?
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];

        if (files.Count == 0 && hosts.Count == 0)
        {
            return new CloudflarePurgeCacheResultDto(false, "none", 0, "Specify purgeEverything=true, files, or hosts.");
        }

        // Cloudflare's purge_cache endpoint accepts only one target type per request,
        // so submit separate requests when both URLs (files) and hostnames (hosts) are provided.
        if (files.Count > 0 && hosts.Count > 0)
        {
            var total = files.Count + hosts.Count;
            var (filesOk, filesErr) = await SendPurgeRequestAsync(apiToken, zoneId, new { files }, ct);
            var (hostsOk, hostsErr) = await SendPurgeRequestAsync(apiToken, zoneId, new { hosts }, ct);

            if (filesOk && hostsOk)
            {
                return new CloudflarePurgeCacheResultDto(true, "files+hosts", total,
                    $"Cache purge accepted for {files.Count} URL(s) and {hosts.Count} hostname(s).");
            }

            var parts = new List<string>();
            parts.Add(filesOk ? $"files ({files.Count}) accepted" : $"files failed: {filesErr}");
            parts.Add(hostsOk ? $"hosts ({hosts.Count}) accepted" : $"hosts failed: {hostsErr}");
            return new CloudflarePurgeCacheResultDto(false, "files+hosts", total, string.Join("; ", parts));
        }

        if (files.Count > 0)
        {
            var (ok, err) = await SendPurgeRequestAsync(apiToken, zoneId, new { files }, ct);
            return ok
                ? new CloudflarePurgeCacheResultDto(true, "files", files.Count, "Cache purge (files) accepted by Cloudflare.")
                : new CloudflarePurgeCacheResultDto(false, "files", files.Count, err);
        }

        var (onlyHostsOk, onlyHostsErr) = await SendPurgeRequestAsync(apiToken, zoneId, new { hosts }, ct);
        return onlyHostsOk
            ? new CloudflarePurgeCacheResultDto(true, "hosts", hosts.Count, "Cache purge (hosts) accepted by Cloudflare.")
            : new CloudflarePurgeCacheResultDto(false, "hosts", hosts.Count, onlyHostsErr);
    }

    private async Task<(bool Success, string? ErrorMessage)> SendPurgeRequestAsync(string apiToken, string zoneId, object payload, CancellationToken ct)
    {
        var client = CreateClient();
        using var req = CreateRequest(HttpMethod.Post, $"zones/{Uri.EscapeDataString(zoneId)}/purge_cache", apiToken, payload);
        using var resp = await client.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            var err = ExtractErrorMessage(body) ?? $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}";
            return (false, err);
        }

        return (true, null);
    }

    private static Dictionary<string, object?> BuildDnsPayload(UpsertCloudflareDnsRecordRequest request)
    {
        var type = request.Type.Trim().ToUpperInvariant();
        var proxiable = CloudflareConstants.ProxiableRecordTypes.Contains(type, StringComparer.OrdinalIgnoreCase);

        var payload = new Dictionary<string, object?>
        {
            ["type"] = type,
            ["name"] = request.Name.Trim(),
            ["content"] = request.Content.Trim(),
            ["ttl"] = request.Ttl <= 0 ? 1 : request.Ttl,
            ["proxied"] = proxiable && request.Proxied
        };

        if (request.Priority.HasValue && (type == "MX" || type == "SRV"))
        {
            payload["priority"] = request.Priority.Value;
        }

        if (request.Comment != null)
        {
            payload["comment"] = request.Comment.Trim();
        }

        return payload;
    }

    private static CloudflareDnsRecordDto ParseDnsRecord(JsonElement r)
    {
        var type = r.TryGetProperty("type", out var tProp) ? tProp.GetString() ?? "A" : "A";
        var proxiable = r.TryGetProperty("proxiable", out var pxb) && pxb.ValueKind == JsonValueKind.True;
        var proxied = r.TryGetProperty("proxied", out var px) && px.ValueKind == JsonValueKind.True;
        int ttl = 1;
        if (r.TryGetProperty("ttl", out var ttlProp) && ttlProp.TryGetInt32(out var ttlVal))
        {
            ttl = ttlVal;
        }
        int? priority = null;
        if (r.TryGetProperty("priority", out var prProp) && prProp.TryGetInt32(out var prVal))
        {
            priority = prVal;
        }
        DateTimeOffset? modified = null;
        if (r.TryGetProperty("modified_on", out var mProp) && mProp.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(mProp.GetString(), out var parsedMod))
        {
            modified = parsedMod;
        }

        return new CloudflareDnsRecordDto(
            Id: r.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? string.Empty : string.Empty,
            Name: r.TryGetProperty("name", out var nProp) ? nProp.GetString() ?? string.Empty : string.Empty,
            Type: type,
            Content: r.TryGetProperty("content", out var cProp) ? cProp.GetString() ?? string.Empty : string.Empty,
            Ttl: ttl,
            Proxied: proxied,
            Proxiable: proxiable,
            Priority: priority,
            Comment: r.TryGetProperty("comment", out var cmProp) && cmProp.ValueKind == JsonValueKind.String ? cmProp.GetString() : null,
            ModifiedOn: modified
        );
    }

    private static bool HasNextPage(JsonElement root, int currentPage)
    {
        if (!root.TryGetProperty("result_info", out var info) || info.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        if (info.TryGetProperty("total_pages", out var tp) && tp.TryGetInt32(out var totalPages))
        {
            return currentPage < totalPages;
        }
        return false;
    }

    private static long ReadLong(JsonElement elem, string propName)
    {
        if (elem.TryGetProperty(propName, out var prop) && prop.TryGetInt64(out var val))
        {
            return val;
        }
        return 0;
    }

    private static string? ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            {
                var msgs = new List<string>();
                foreach (var err in errors.EnumerateArray())
                {
                    if (err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                    {
                        msgs.Add(m.GetString()!);
                    }
                }
                if (msgs.Count > 0) return string.Join("; ", msgs);
            }
        }
        catch
        {
            // ignore non-JSON errors
        }
        return null;
    }
}
