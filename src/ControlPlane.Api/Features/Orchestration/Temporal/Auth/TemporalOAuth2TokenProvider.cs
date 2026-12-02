using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ControlPlane.Api.Features.Orchestration.Temporal.Auth;

public class TemporalOAuth2TokenProvider : ITemporalTokenProvider
{
    private readonly HttpClient _httpClient;
    private readonly IOptions<TemporalOptions> _options;
    private readonly ILogger<TemporalOAuth2TokenProvider> _logger;
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    private string? _cachedToken;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;
    private bool _useBasicAuth;

    public TemporalOAuth2TokenProvider(
        HttpClient httpClient,
        IOptions<TemporalOptions> options,
        ILogger<TemporalOAuth2TokenProvider> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<string?> GetAccessTokenAsync(CancellationToken ct = default)
    {
        var auth = _options.Value.Auth;
        if (!auth.Enabled)
        {
            return null;
        }

        // Return cached token if valid with at least 60s safety buffer
        if (!string.IsNullOrWhiteSpace(_cachedToken) && DateTimeOffset.UtcNow < _expiresAt.AddSeconds(-60))
        {
            return _cachedToken;
        }

        await _semaphore.WaitAsync(ct);
        try
        {
            // Double check inside lock
            if (!string.IsNullOrWhiteSpace(_cachedToken) && DateTimeOffset.UtcNow < _expiresAt.AddSeconds(-60))
            {
                return _cachedToken;
            }

            var tokenUrl = (auth.TokenUrl ?? string.Empty).Trim();
            var clientId = (auth.ClientId ?? string.Empty).Trim();
            var clientSecret = (auth.ClientSecret ?? string.Empty).Trim();
            var scopes = (auth.Scopes ?? string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(tokenUrl))
            {
                _logger.LogError("Temporal OAuth2 auth is enabled but Temporal__Auth__TokenUrl is missing or empty.");
                return null;
            }

            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            {
                var missing = new List<string>(2);
                if (string.IsNullOrWhiteSpace(clientId))
                {
                    missing.Add("Temporal__Auth__ClientId");
                }
                if (string.IsNullOrWhiteSpace(clientSecret))
                {
                    missing.Add("Temporal__Auth__ClientSecret");
                }

                _logger.LogError(
                    "Temporal OAuth2 auth is enabled but required credential(s) are missing or empty: {MissingCredentials}. Skipping token request.",
                    string.Join(", ", missing));
                return null;
            }

            var useBasicAuth = _useBasicAuth;
            _logger.LogInformation(
                "Requesting fresh M2M client credentials token from OAuth2 provider ({TokenUrl}) using {AuthMethod}...",
                tokenUrl,
                useBasicAuth ? "client_secret_basic" : "client_secret_post");

            HttpResponseMessage? response = null;
            try
            {
                using var initialRequest = BuildTokenRequest(tokenUrl, clientId, clientSecret, scopes, useBasicAuth);
                response = await _httpClient.SendAsync(initialRequest, ct);

                if (!response.IsSuccessStatusCode)
                {
                    var errorBody = await response.Content.ReadAsStringAsync(ct);
                    var isInvalidClient =
                        (response.StatusCode == HttpStatusCode.BadRequest || response.StatusCode == HttpStatusCode.Unauthorized)
                        && errorBody.Contains("invalid_client", StringComparison.OrdinalIgnoreCase);

                    if (!useBasicAuth && isInvalidClient)
                    {
                        _logger.LogWarning(
                            "OAuth2 token endpoint returned {StatusCode} (invalid_client) for client_secret_post; retrying with client_secret_basic (Authorization: Basic).",
                            response.StatusCode);

                        response.Dispose();
                        response = null;
                        useBasicAuth = true;

                        using var basicRequest = BuildTokenRequest(tokenUrl, clientId, clientSecret, scopes, useBasicAuth: true);
                        response = await _httpClient.SendAsync(basicRequest, ct);

                        if (!response.IsSuccessStatusCode)
                        {
                            var basicErrorBody = await response.Content.ReadAsStringAsync(ct);
                            _logger.LogError(
                                "Failed to obtain OAuth2 M2M token via client_secret_basic fallback. Status: {StatusCode}, Body: {Body}",
                                response.StatusCode,
                                basicErrorBody);
                            return null;
                        }
                    }
                    else
                    {
                        _logger.LogError(
                            "Failed to obtain OAuth2 M2M token. Status: {StatusCode}, Body: {Body}",
                            response.StatusCode,
                            errorBody);
                        return null;
                    }
                }

                var tokenResponse = await response.Content.ReadFromJsonAsync<TokenResponse>(ct);
                if (tokenResponse == null || string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
                {
                    _logger.LogError("OAuth2 token response did not contain an access_token.");
                    return null;
                }

                if (useBasicAuth && !_useBasicAuth)
                {
                    _useBasicAuth = true;
                    _logger.LogInformation("OAuth2 provider accepted client_secret_basic; subsequent token refreshes will use Authorization: Basic.");
                }

                _cachedToken = tokenResponse.AccessToken;
                var expiresIn = tokenResponse.ExpiresIn > 0 ? tokenResponse.ExpiresIn : 3600;
                _expiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);

                _logger.LogInformation("Successfully acquired OAuth2 M2M token for Temporal (expires in {ExpiresIn}s).", expiresIn);
                return _cachedToken;
            }
            finally
            {
                response?.Dispose();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error retrieving OAuth2 M2M token from {TokenUrl}", auth.TokenUrl);
            return null;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private static HttpRequestMessage BuildTokenRequest(
        string tokenUrl,
        string clientId,
        string clientSecret,
        string scopes,
        bool useBasicAuth)
    {
        var parameters = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials"
        };

        if (!useBasicAuth)
        {
            parameters["client_id"] = clientId;
            parameters["client_secret"] = clientSecret;
        }

        if (!string.IsNullOrWhiteSpace(scopes))
        {
            parameters["scope"] = scopes;
        }

        var request = new HttpRequestMessage(HttpMethod.Post, tokenUrl)
        {
            Content = new FormUrlEncodedContent(parameters)
        };

        if (useBasicAuth)
        {
            var basicCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicCredentials);
        }

        return request;
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("token_type")] string? TokenType
    );
}
