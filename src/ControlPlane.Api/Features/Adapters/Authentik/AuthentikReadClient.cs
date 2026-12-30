using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace ControlPlane.Api.Features.Adapters.Authentik;

public interface IAuthentikReadClient
{
    Task<AuthentikTestConnectionResult> TestReadTokenAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default);
    Task<List<AuthentikApplicationRaw>> ListApplicationsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default);
    Task<List<AuthentikOAuth2ProviderRaw>> ListOAuth2ProvidersAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default);
    Task<List<AuthentikProxyProviderRaw>> ListProxyProvidersAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default);
    Task<List<AuthentikOutpostRaw>> ListOutpostsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default);
    Task<List<AuthentikCertKeypairRaw>> ListCertificateKeypairsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default);
    Task<List<AuthentikGroupRaw>> ListGroupsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default);
    Task<List<AuthentikFlowRaw>> ListFlowsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default);
    Task<List<AuthentikScopeMappingRaw>> ListScopeMappingsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default);
    Task<List<AuthentikPolicyBindingRaw>> ListPolicyBindingsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default);
    Task<int> CountFailedLoginsSinceAsync(string baseUrl, string token, bool allowSelfSigned, DateTimeOffset since, CancellationToken ct = default);
}

public class AuthentikReadClient : IAuthentikReadClient
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AuthentikReadClient> _logger;

    public AuthentikReadClient(IHttpClientFactory httpClientFactory, ILogger<AuthentikReadClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<AuthentikTestConnectionResult> TestReadTokenAsync(
        string baseUrl,
        string token,
        bool allowSelfSigned,
        CancellationToken ct = default)
    {
        try
        {
            var apps = await ListApplicationsAsync(baseUrl, token, allowSelfSigned, ct);
            return new AuthentikTestConnectionResult(true, $"Connected to Authentik ({apps.Count} applications visible).", apps.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Authentik read token check failed.");
            return new AuthentikTestConnectionResult(false, ex.Message);
        }
    }

    public Task<List<AuthentikApplicationRaw>> ListApplicationsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default) =>
        GetAllPagesAsync<AuthentikApplicationRaw>(baseUrl, token, allowSelfSigned, "/api/v3/core/applications/", ct);

    public Task<List<AuthentikOAuth2ProviderRaw>> ListOAuth2ProvidersAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default) =>
        GetAllPagesAsync<AuthentikOAuth2ProviderRaw>(baseUrl, token, allowSelfSigned, "/api/v3/providers/oauth2/", ct);

    public Task<List<AuthentikProxyProviderRaw>> ListProxyProvidersAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default) =>
        GetAllPagesAsync<AuthentikProxyProviderRaw>(baseUrl, token, allowSelfSigned, "/api/v3/providers/proxy/", ct);

    public Task<List<AuthentikOutpostRaw>> ListOutpostsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default) =>
        GetAllPagesAsync<AuthentikOutpostRaw>(baseUrl, token, allowSelfSigned, "/api/v3/outposts/instances/", ct);

    public Task<List<AuthentikCertKeypairRaw>> ListCertificateKeypairsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default) =>
        GetAllPagesAsync<AuthentikCertKeypairRaw>(baseUrl, token, allowSelfSigned, "/api/v3/crypto/certificatekeypairs/", ct);

    public Task<List<AuthentikGroupRaw>> ListGroupsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default) =>
        GetAllPagesAsync<AuthentikGroupRaw>(baseUrl, token, allowSelfSigned, "/api/v3/core/groups/", ct);

    public Task<List<AuthentikFlowRaw>> ListFlowsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default) =>
        GetAllPagesAsync<AuthentikFlowRaw>(baseUrl, token, allowSelfSigned, "/api/v3/flows/instances/", ct);

    public Task<List<AuthentikScopeMappingRaw>> ListScopeMappingsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default) =>
        GetAllPagesAsync<AuthentikScopeMappingRaw>(baseUrl, token, allowSelfSigned, "/api/v3/propertymappings/provider/scope/", ct);

    public Task<List<AuthentikPolicyBindingRaw>> ListPolicyBindingsAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default) =>
        GetAllPagesAsync<AuthentikPolicyBindingRaw>(baseUrl, token, allowSelfSigned, "/api/v3/policies/bindings/", ct);

    public async Task<int> CountFailedLoginsSinceAsync(
        string baseUrl,
        string token,
        bool allowSelfSigned,
        DateTimeOffset since,
        CancellationToken ct = default)
    {
        var iso = Uri.EscapeDataString(since.UtcDateTime.ToString("O"));
        var events = await GetAllPagesAsync<AuthentikEventMinimalRaw>(
            baseUrl,
            token,
            allowSelfSigned,
            $"/api/v3/events/events/?action=login_failed&created__gte={iso}",
            ct);
        // Only the integer count is returned; raw event objects are discarded immediately.
        return events.Count;
    }

    private async Task<List<T>> GetAllPagesAsync<T>(
        string baseUrl,
        string token,
        bool allowSelfSigned,
        string path,
        CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient(
            allowSelfSigned ? AuthentikConstants.InsecureHttpClientName : AuthentikConstants.HttpClientName);

        var normalizedBase = AuthentikRedirectUriValidator.NormalizeBaseUrl(baseUrl);
        var separator = path.Contains('?') ? "&" : "?";
        var results = new List<T>();
        var page = 1;

        while (page <= 20)
        {
            var url = $"{normalizedBase}{path}{separator}page={page}&page_size=100";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Authentik API GET {path} returned {(int)resp.StatusCode} {resp.ReasonPhrase}.");
            }

            var payload = await resp.Content.ReadFromJsonAsync<AuthentikPagedResponse<T>>(JsonOpts, ct);
            if (payload?.Results is { Count: > 0 })
            {
                results.AddRange(payload.Results);
            }

            if (payload?.Pagination?.Next is null || payload.Pagination.Next <= 0)
            {
                break;
            }

            page = payload.Pagination.Next.Value;
        }

        return results;
    }
}
