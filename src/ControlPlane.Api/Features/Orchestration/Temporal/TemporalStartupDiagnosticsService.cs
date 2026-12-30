using ControlPlane.Api.Features.Orchestration.Temporal.Auth;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Temporalio.Client;

namespace ControlPlane.Api.Features.Orchestration.Temporal;

/// <summary>
/// Hosted service that outputs diagnostic information during application startup regarding the
/// active Temporal server endpoint, target namespace, task queue, and OAuth2 authentication status,
/// and primes the active Temporal client with an initial OAuth2 M2M token if authentication is enabled.
/// </summary>
public class TemporalStartupDiagnosticsService : IHostedService
{
    private readonly IOptions<TemporalOptions> _options;
    private readonly ILogger<TemporalStartupDiagnosticsService> _logger;
    private readonly ITemporalTokenProvider? _tokenProvider;
    private readonly ITemporalClient? _client;
    private readonly TemporalAuthConfigDiagnostics? _authDiagnostics;

    public TemporalStartupDiagnosticsService(
        IOptions<TemporalOptions> options,
        ILogger<TemporalStartupDiagnosticsService> logger,
        ITemporalTokenProvider? tokenProvider = null,
        ITemporalClient? client = null,
        TemporalAuthConfigDiagnostics? authDiagnostics = null)
    {
        _options = options;
        _logger = logger;
        _tokenProvider = tokenProvider;
        _client = client;
        _authDiagnostics = authDiagnostics;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var opts = _options.Value;
        if (!opts.Enabled)
        {
            _logger.LogInformation("[Temporal Engine] Temporal orchestration is DISABLED.");
            return;
        }

        if (opts.Auth.Enabled && _authDiagnostics != null)
        {
            LogFallbackWarnings(_authDiagnostics);

            var missingKeys = new List<string>(3);
            if (string.IsNullOrWhiteSpace(opts.Auth.TokenUrl))
            {
                missingKeys.Add("Temporal:Auth:TokenUrl");
            }
            if (string.IsNullOrWhiteSpace(opts.Auth.ClientId))
            {
                missingKeys.Add("Temporal:Auth:ClientId");
            }
            if (!_authDiagnostics.ClientSecretPresent)
            {
                missingKeys.Add("Temporal:Auth:ClientSecret");
            }

            if (missingKeys.Count > 0)
            {
                _logger.LogWarning(
                    "[Temporal Engine] OAuth2 M2M auth is enabled but required setting(s) are missing or empty: {MissingSettings}.",
                    string.Join(", ", missingKeys));
            }
        }

        if (opts.Auth.Enabled && _tokenProvider != null && _client != null)
        {
            try
            {
                var initialToken = await _tokenProvider.GetAccessTokenAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(initialToken))
                {
                    _client.Connection.ApiKey = initialToken;
                    _logger.LogInformation("[Temporal Engine] Primed active Temporal connection with initial OAuth2 M2M token.");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Temporal Engine] Could not prime initial OAuth2 M2M token. Background refresh will retry.");
            }
        }

        var authStatus = opts.Auth.Enabled
            ? $"Enabled (OAuth2 M2M via {opts.Auth.TokenUrl}, ClientId: {opts.Auth.ClientId})"
            : "Disabled (Insecure / Dev)";

        if (opts.Auth.Enabled)
        {
            var tokenUrlSource = _authDiagnostics?.TokenUrlSourceKey ?? "none";
            var clientIdSource = _authDiagnostics?.ClientIdSourceKey ?? "none";
            var clientSecretPresent = _authDiagnostics?.ClientSecretPresent ?? !string.IsNullOrWhiteSpace(opts.Auth.ClientSecret);
            var clientSecretStatus = clientSecretPresent ? "present (non-empty)" : "missing/empty";
            var clientSecretSource = _authDiagnostics?.ClientSecretSourceKey ?? "none";

            _logger.LogInformation(
                "\n===============================================================\n" +
                "[Temporal Engine] Configuration Diagnostics:\n" +
                "  * Target Endpoint : {Endpoint}\n" +
                "  * Namespace       : {Namespace}\n" +
                "  * Task Queue      : {TaskQueue}\n" +
                "  * Authentication  : {AuthStatus}\n" +
                "  * TokenUrl Source : {TokenUrlSource}\n" +
                "  * ClientId Source : {ClientIdSource}\n" +
                "  * ClientSecret    : {ClientSecretStatus} (source: {ClientSecretSource})\n" +
                "===============================================================",
                opts.Endpoint, opts.Namespace, opts.TaskQueue, authStatus, tokenUrlSource, clientIdSource, clientSecretStatus, clientSecretSource);
        }
        else
        {
            _logger.LogInformation(
                "\n===============================================================\n" +
                "[Temporal Engine] Configuration Diagnostics:\n" +
                "  * Target Endpoint : {Endpoint}\n" +
                "  * Namespace       : {Namespace}\n" +
                "  * Task Queue      : {TaskQueue}\n" +
                "  * Authentication  : {AuthStatus}\n" +
                "===============================================================",
                opts.Endpoint, opts.Namespace, opts.TaskQueue, authStatus);
        }
    }

    private void LogFallbackWarnings(TemporalAuthConfigDiagnostics diagnostics)
    {
        if (diagnostics.TokenUrlUsedFallback && diagnostics.TokenUrlSourceKey != null)
        {
            _logger.LogWarning(
                "[Temporal Engine] Temporal Auth TokenUrl resolved from fallback key '{SourceKey}'. Prefer canonical 'Temporal:Auth:TokenUrl' / 'Temporal__Auth__TokenUrl'.",
                diagnostics.TokenUrlSourceKey);
        }

        if (diagnostics.ClientIdUsedFallback && diagnostics.ClientIdSourceKey != null)
        {
            _logger.LogWarning(
                "[Temporal Engine] Temporal Auth ClientId resolved from fallback key '{SourceKey}'. Prefer canonical 'Temporal:Auth:ClientId' / 'Temporal__Auth__ClientId'.",
                diagnostics.ClientIdSourceKey);
        }

        if (diagnostics.ClientSecretUsedFallback && diagnostics.ClientSecretSourceKey != null)
        {
            _logger.LogWarning(
                "[Temporal Engine] Temporal Auth ClientSecret resolved from fallback key '{SourceKey}'. Prefer canonical 'Temporal:Auth:ClientSecret' / 'Temporal__Auth__ClientSecret'.",
                diagnostics.ClientSecretSourceKey);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
