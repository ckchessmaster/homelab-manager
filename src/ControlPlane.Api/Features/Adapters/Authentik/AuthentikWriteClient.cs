using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ControlPlane.Api.Features.Adapters.Authentik;

public sealed record CreatedOAuth2ProviderResponse(
    [property: JsonPropertyName("pk")] int Pk,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("client_id")] string? ClientId,
    [property: JsonPropertyName("client_secret")] string? ClientSecret,
    [property: JsonPropertyName("client_type")] string? ClientType);

public sealed record CreatedApplicationResponse(
    [property: JsonPropertyName("pk")] string Pk,
    [property: JsonPropertyName("slug")] string Slug,
    [property: JsonPropertyName("name")] string Name);

public interface IAuthentikWriteClient
{
    Task<AuthentikTestConnectionResult> TestWriteTokenAsync(string baseUrl, string token, bool allowSelfSigned, CancellationToken ct = default);
    Task<CreatedOAuth2ProviderResponse> CreateOAuth2ProviderAsync(string baseUrl, string token, bool allowSelfSigned, object payload, CancellationToken ct = default);
    Task<CreatedApplicationResponse> CreateApplicationAsync(string baseUrl, string token, bool allowSelfSigned, object payload, CancellationToken ct = default);
    Task CreatePolicyBindingAsync(string baseUrl, string token, bool allowSelfSigned, object payload, CancellationToken ct = default);
    Task PatchOAuth2ProviderRedirectUrisAsync(string baseUrl, string token, bool allowSelfSigned, int providerPk, List<AuthentikRedirectUriItem> redirectUris, CancellationToken ct = default);
    Task DeleteOAuth2ProviderForRollbackAsync(string baseUrl, string token, bool allowSelfSigned, int providerPk, CancellationToken ct = default);
    Task DeleteApplicationForRollbackAsync(string baseUrl, string token, bool allowSelfSigned, string slug, CancellationToken ct = default);
}

public class AuthentikWriteClient : IAuthentikWriteClient
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AuthentikWriteClient> _logger;

    public AuthentikWriteClient(IHttpClientFactory httpClientFactory, ILogger<AuthentikWriteClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<AuthentikTestConnectionResult> TestWriteTokenAsync(
        string baseUrl,
        string token,
        bool allowSelfSigned,
        CancellationToken ct = default)
    {
        try
        {
            var client = CreateClient(allowSelfSigned);
            var url = $"{AuthentikRedirectUriValidator.NormalizeBaseUrl(baseUrl)}/api/v3/providers/oauth2/?page_size=1";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new AuthentikTestConnectionResult(false, $"Authentik returned {(int)resp.StatusCode} {resp.ReasonPhrase}.");
            }
            return new AuthentikTestConnectionResult(true, "Write token authenticated against Authentik OAuth2 providers API.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Authentik write token check failed.");
            return new AuthentikTestConnectionResult(false, ex.Message);
        }
    }

    public async Task<CreatedOAuth2ProviderResponse> CreateOAuth2ProviderAsync(
        string baseUrl,
        string token,
        bool allowSelfSigned,
        object payload,
        CancellationToken ct = default)
    {
        var client = CreateClient(allowSelfSigned);
        var url = $"{AuthentikRedirectUriValidator.NormalizeBaseUrl(baseUrl)}/api/v3/providers/oauth2/";
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(payload)
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Failed to create OAuth2 provider ({(int)resp.StatusCode} {resp.ReasonPhrase}).");
        }

        return await resp.Content.ReadFromJsonAsync<CreatedOAuth2ProviderResponse>(JsonOpts, ct)
               ?? throw new InvalidOperationException("Authentik returned empty response creating OAuth2 provider.");
    }

    public async Task<CreatedApplicationResponse> CreateApplicationAsync(
        string baseUrl,
        string token,
        bool allowSelfSigned,
        object payload,
        CancellationToken ct = default)
    {
        var client = CreateClient(allowSelfSigned);
        var url = $"{AuthentikRedirectUriValidator.NormalizeBaseUrl(baseUrl)}/api/v3/core/applications/";
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(payload)
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Failed to create Authentik application ({(int)resp.StatusCode} {resp.ReasonPhrase}).");
        }

        return await resp.Content.ReadFromJsonAsync<CreatedApplicationResponse>(JsonOpts, ct)
               ?? throw new InvalidOperationException("Authentik returned empty response creating application.");
    }

    public async Task CreatePolicyBindingAsync(
        string baseUrl,
        string token,
        bool allowSelfSigned,
        object payload,
        CancellationToken ct = default)
    {
        var client = CreateClient(allowSelfSigned);
        var url = $"{AuthentikRedirectUriValidator.NormalizeBaseUrl(baseUrl)}/api/v3/policies/bindings/";
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(payload)
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Failed to create policy binding ({(int)resp.StatusCode} {resp.ReasonPhrase}).");
        }
    }

    public async Task PatchOAuth2ProviderRedirectUrisAsync(
        string baseUrl,
        string token,
        bool allowSelfSigned,
        int providerPk,
        List<AuthentikRedirectUriItem> redirectUris,
        CancellationToken ct = default)
    {
        var client = CreateClient(allowSelfSigned);
        var url = $"{AuthentikRedirectUriValidator.NormalizeBaseUrl(baseUrl)}/api/v3/providers/oauth2/{providerPk}/";
        using var req = new HttpRequestMessage(HttpMethod.Patch, url)
        {
            Content = JsonContent.Create(new { redirect_uris = redirectUris })
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Failed to update redirect URIs ({(int)resp.StatusCode} {resp.ReasonPhrase}).");
        }
    }

    public async Task DeleteOAuth2ProviderForRollbackAsync(
        string baseUrl,
        string token,
        bool allowSelfSigned,
        int providerPk,
        CancellationToken ct = default)
    {
        var client = CreateClient(allowSelfSigned);
        var url = $"{AuthentikRedirectUriValidator.NormalizeBaseUrl(baseUrl)}/api/v3/providers/oauth2/{providerPk}/";
        using var req = new HttpRequestMessage(HttpMethod.Delete, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task DeleteApplicationForRollbackAsync(
        string baseUrl,
        string token,
        bool allowSelfSigned,
        string slug,
        CancellationToken ct = default)
    {
        var client = CreateClient(allowSelfSigned);
        var url = $"{AuthentikRedirectUriValidator.NormalizeBaseUrl(baseUrl)}/api/v3/core/applications/{Uri.EscapeDataString(slug)}/";
        using var req = new HttpRequestMessage(HttpMethod.Delete, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var resp = await client.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
    }

    private HttpClient CreateClient(bool allowSelfSigned) =>
        _httpClientFactory.CreateClient(
            allowSelfSigned ? AuthentikConstants.InsecureHttpClientName : AuthentikConstants.HttpClientName);
}
