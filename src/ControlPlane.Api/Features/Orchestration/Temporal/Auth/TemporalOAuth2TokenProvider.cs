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
    public const string HttpClientName = "TemporalOAuth2";

    private static readonly TimeSpan[] FailureBackoffSchedule =
    [
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromMinutes(60),
    ];

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptions<TemporalOptions> _options;
    private readonly ILogger<TemporalOAuth2TokenProvider> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    private string? _cachedToken;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;
    private bool _useBasicAuth;
    private int _consecutiveFailures;
    private DateTimeOffset _nextRetryAt = DateTimeOffset.MinValue;

    public TemporalOAuth2TokenProvider(
        IHttpClientFactory httpClientFactory,
        IOptions<TemporalOptions> options,
        ILogger<TemporalOAuth2TokenProvider> logger,
        TimeProvider? timeProvider = null)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<string?> GetAccessTokenAsync(CancellationToken ct = default)
    {
        var auth = _options.Value.Auth;
        if (!auth.Enabled)
        {
            return null;
        }

        var now = _timeProvider.GetUtcNow();

        // Return cached token if valid with at least 60s safety buffer
        if (!string.IsNullOrWhiteSpace(_cachedToken) && now < _expiresAt.AddSeconds(-60))
        {
            return _cachedToken;
        }

        // Skip outbound calls while inside failure backoff window
        if (_consecutiveFailures > 0 && now < _nextRetryAt)
        {
            _logger.LogDebug(
                "Skipping Temporal OAuth2 token acquisition during failure backoff (next retry at {NextRetryAt}, consecutive failures: {FailureCount}).",
                _nextRetryAt,
                _consecutiveFailures);
            return null;
        }

        await _semaphore.WaitAsync(ct);
        try
        {
            now = _timeProvider.GetUtcNow();

            // Double check inside lock
            if (!string.IsNullOrWhiteSpace(_cachedToken) && now < _expiresAt.AddSeconds(-60))
            {
                return _cachedToken;
            }

            if (_consecutiveFailures > 0 && now < _nextRetryAt)
            {
                _logger.LogDebug(
                    "Skipping Temporal OAuth2 token acquisition during failure backoff (next retry at {NextRetryAt}, consecutive failures: {FailureCount}).",
                    _nextRetryAt,
                    _consecutiveFailures);
                return null;
            }

            var tokenUrl = (auth.TokenUrl ?? string.Empty).Trim();
            var clientId = (auth.ClientId ?? string.Empty).Trim();
            var clientSecret = (auth.ClientSecret ?? string.Empty).Trim();
            var scopes = (auth.Scopes ?? string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(tokenUrl))
            {
                RecordFailure(now);
                _logger.LogError(
                    "Temporal OAuth2 auth is enabled but Temporal__Auth__TokenUrl is missing or empty. Next retry at {NextRetryAt}.",
                    _nextRetryAt);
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

                RecordFailure(now);
                _logger.LogError(
                    "Temporal OAuth2 auth is enabled but required credential(s) are missing or empty: {MissingCredentials}. Skipping token request (next retry at {NextRetryAt}).",
                    string.Join(", ", missing),
                    _nextRetryAt);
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
                using var httpClient = _httpClientFactory.CreateClient(HttpClientName);
                using var initialRequest = BuildTokenRequest(tokenUrl, clientId, clientSecret, scopes, useBasicAuth);
                response = await httpClient.SendAsync(initialRequest, ct);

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
                        response = await httpClient.SendAsync(basicRequest, ct);

                        if (!response.IsSuccessStatusCode)
                        {
                            var basicErrorBody = await response.Content.ReadAsStringAsync(ct);
                            RecordFailure(now);
                            _logger.LogError(
                                "Failed to obtain OAuth2 M2M token via client_secret_basic fallback. Status: {StatusCode}, Body: {Body}. Backing off until {NextRetryAt} (consecutive failures: {FailureCount}).",
                                response.StatusCode,
                                basicErrorBody,
                                _nextRetryAt,
                                _consecutiveFailures);
                            return null;
                        }
                    }
                    else
                    {
                        RecordFailure(now);
                        _logger.LogError(
                            "Failed to obtain OAuth2 M2M token. Status: {StatusCode}, Body: {Body}. Backing off until {NextRetryAt} (consecutive failures: {FailureCount}).",
                            response.StatusCode,
                            errorBody,
                            _nextRetryAt,
                            _consecutiveFailures);
                        return null;
                    }
                }

                var tokenResponse = await response.Content.ReadFromJsonAsync<TokenResponse>(ct);
                if (tokenResponse == null || string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
                {
                    RecordFailure(now);
                    _logger.LogError(
                        "OAuth2 token response did not contain an access_token. Backing off until {NextRetryAt} (consecutive failures: {FailureCount}).",
                        _nextRetryAt,
                        _consecutiveFailures);
                    return null;
                }

                if (useBasicAuth && !_useBasicAuth)
                {
                    _useBasicAuth = true;
                    _logger.LogInformation("OAuth2 provider accepted client_secret_basic; subsequent token refreshes will use Authorization: Basic.");
                }

                _cachedToken = tokenResponse.AccessToken;
                var expiresIn = tokenResponse.ExpiresIn > 0 ? tokenResponse.ExpiresIn : 3600;
                _expiresAt = _timeProvider.GetUtcNow().AddSeconds(expiresIn);
                _consecutiveFailures = 0;
                _nextRetryAt = DateTimeOffset.MinValue;

                _logger.LogInformation("Successfully acquired OAuth2 M2M token for Temporal (expires in {ExpiresIn}s).", expiresIn);
                return _cachedToken;
            }
            catch (Exception ex)
            {
                RecordFailure(_timeProvider.GetUtcNow());
                _logger.LogError(
                    ex,
                    "Unexpected error retrieving OAuth2 M2M token from {TokenUrl}. Backing off until {NextRetryAt} (consecutive failures: {FailureCount}).",
                    tokenUrl,
                    _nextRetryAt,
                    _consecutiveFailures);
                return null;
            }
            finally
            {
                response?.Dispose();
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private void RecordFailure(DateTimeOffset now)
    {
        var index = Math.Min(_consecutiveFailures, FailureBackoffSchedule.Length - 1);
        var delay = FailureBackoffSchedule[index];
        _consecutiveFailures++;
        _nextRetryAt = now.Add(delay);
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
            // RFC 6749 §2.3.1: URL-encode client_id and client_secret before Base64 encoding.
            var encodedClientId = Uri.EscapeDataString(clientId);
            var encodedClientSecret = Uri.EscapeDataString(clientSecret);
            var basicCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{encodedClientId}:{encodedClientSecret}"));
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
