using System.Net.Sockets;
using System.Security.Authentication;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Orchestration.Temporal.Activities.Models;
using Temporalio.Activities;

namespace ControlPlane.Api.Features.Orchestration.Temporal.Activities;

public class HealthProbeActivities : IHealthProbeActivities
{
    /// <summary>
    /// HTTP status codes that indicate a transient backend condition (e.g. service still
    /// settling after a reboot). Probes returning these are retried via the activity RetryPolicy.
    /// </summary>
    private static readonly HashSet<int> RetryableProbeStatusCodes = new() { 429, 502, 503, 504 };

    private readonly IAgentCommandExecutor _commandExecutor;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IWorkflowLogEmitter _logEmitter;
    private readonly ILogger<HealthProbeActivities> _logger;

    public HealthProbeActivities(
        IAgentCommandExecutor commandExecutor,
        IHttpClientFactory httpClientFactory,
        IWorkflowLogEmitter logEmitter,
        ILogger<HealthProbeActivities> logger)
    {
        _commandExecutor = commandExecutor;
        _httpClientFactory = httpClientFactory;
        _logEmitter = logEmitter;
        _logger = logger;
    }

    private static CancellationToken GetActivityCancellationToken() =>
        ActivityExecutionContext.HasCurrent
            ? ActivityExecutionContext.Current.CancellationToken
            : CancellationToken.None;

    private static int GetActivityAttempt() =>
        ActivityExecutionContext.HasCurrent
            ? ActivityExecutionContext.Current.Info.Attempt
            : 1;

    [Activity]
    public async Task<HealthProbeResult> RunHealthProbesAsync(HealthProbeInput input)
    {
        var activityCt = GetActivityCancellationToken();
        var attempt = GetActivityAttempt();
        var probeDetails = new List<string>();
        await _logEmitter.EmitLogAsync(input.JobId, "system", "[HEALTH] Starting post-flight health verification...", activityCt);

        // 1. Systemd Service Health Inspection
        var osFamily = input.OsFamily?.ToLowerInvariant() ?? "";
        if (!osFamily.Contains("windows"))
        {
            await _logEmitter.EmitLogAsync(input.JobId, "system", "[HEALTH] Inspecting systemd service unit health (systemctl --failed)...", activityCt);

            var checkScript = "units=$(systemctl --failed --no-legend 2>/dev/null | awk '{print $1}'); " +
                              "if [ -n \"$units\" ]; then echo \"Failed units: $units\"; exit 1; fi; exit 0";

            var cmdResult = await _commandExecutor.ExecuteCommandAsync(
                input.HostId,
                input.JobId,
                "sh",
                new[] { "-c", checkScript },
                activityCt
            );

            if (!cmdResult.Success)
            {
                if (IsTransientAgentConnectivityError(cmdResult))
                {
                    var transientMsg = $"Transient agent connectivity issue during health probe: {cmdResult.ErrorMessage}";
                    await _logEmitter.EmitLogAsync(input.JobId, "system", $"[HEALTH] {transientMsg}", activityCt);
                    throw new InvalidOperationException(transientMsg);
                }

                var errorDetail = cmdResult.ErrorMessage ?? "Detected one or more failed systemd units.";
                if (input.FailOnFailedServices)
                {
                    await _logEmitter.EmitLogAsync(input.JobId, "system", $"[HEALTH] Error: {errorDetail}", activityCt);
                    return new HealthProbeResult(false, $"Systemd unit health check failed: {errorDetail}", probeDetails);
                }

                await _logEmitter.EmitLogAsync(input.JobId, "system", $"[HEALTH] Warning: {errorDetail} (continuing per policy)", activityCt);
                probeDetails.Add($"Systemd warning: {errorDetail}");
            }
            else
            {
                await _logEmitter.EmitLogAsync(input.JobId, "system", "[HEALTH] Systemd health verified: 0 failed units.", activityCt);
                probeDetails.Add("Systemd: 0 failed units");
            }
        }

        // 2. Synthetic Endpoint Probes
        var effectiveUrls = input.ProbeUrls ?? new List<string>();
        if (effectiveUrls.Count > 0)
        {
            await _logEmitter.EmitLogAsync(input.JobId, "system", $"[HEALTH] Executing {effectiveUrls.Count} synthetic endpoint probe(s)...", activityCt);
            var httpClient = _httpClientFactory.CreateClient();
            var timeout = TimeSpan.FromSeconds(input.ProbeTimeoutSeconds);

            foreach (var rawUrl in effectiveUrls.Distinct())
            {
                // Validate the probe URL up front so deterministic configuration mistakes (missing
                // scheme, unsupported scheme, tcp:// without an explicit port, ...) fail fast with a
                // clear message instead of burning the full Temporal retry budget (~2.5 min) before
                // triggering a Saga rollback. Validation happens before any network I/O, so it is
                // also safe for tests and offline operators.
                var validationError = ValidateProbeUrl(rawUrl);
                if (validationError is not null)
                {
                    var msg = $"Probe to '{rawUrl}' failed: {validationError}";
                    await _logEmitter.EmitLogAsync(input.JobId, "system", $"[HEALTH] Error: {msg}", activityCt);
                    return new HealthProbeResult(false, $"Synthetic health probe error: {msg}", probeDetails);
                }

                try
                {
                    if (rawUrl.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
                    {
                        await ProbeTcpAsync(rawUrl, timeout, activityCt);
                        var msg = $"TCP probe to '{rawUrl}' succeeded.";
                        await _logEmitter.EmitLogAsync(input.JobId, "system", $"[HEALTH] {msg}", activityCt);
                        probeDetails.Add(msg);
                    }
                    else
                    {
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(activityCt);
                        cts.CancelAfter(timeout);

                        using var response = await httpClient.GetAsync(rawUrl, cts.Token);
                        if (!response.IsSuccessStatusCode)
                        {
                            var statusCode = (int)response.StatusCode;
                            var httpMsg = $"Endpoint '{rawUrl}' returned HTTP {statusCode} ({response.ReasonPhrase})";

                            if (RetryableProbeStatusCodes.Contains(statusCode))
                            {
                                // Transient backend condition (service still settling): throw so the
                                // Temporal RetryPolicy re-attempts instead of failing non-retryably.
                                var transientMsg = $"Probe to '{rawUrl}' failed transiently: {httpMsg}.";
                                _logger.LogWarning(
                                    "Post-flight health probe attempt {Attempt}: {Message}. Scheduling retry.",
                                    attempt,
                                    transientMsg);
                                await _logEmitter.EmitLogAsync(
                                    input.JobId,
                                    "system",
                                    $"[HEALTH] Warning (attempt {attempt}): {transientMsg} Retrying...",
                                    activityCt);
                                throw new TransientProbeException(transientMsg);
                            }

                            // Deterministic 4xx (401/403/404...): fail fast without wasting retries.
                            await _logEmitter.EmitLogAsync(input.JobId, "system", $"[HEALTH] Error: {httpMsg}", activityCt);
                            return new HealthProbeResult(false, $"Synthetic health probe failed: {httpMsg}", probeDetails);
                        }

                        var okMsg = $"HTTP probe to '{rawUrl}' returned {(int)response.StatusCode} OK.";
                        await _logEmitter.EmitLogAsync(input.JobId, "system", $"[HEALTH] {okMsg}", activityCt);
                        probeDetails.Add(okMsg);
                    }
                }
                catch (OperationCanceledException) when (activityCt.IsCancellationRequested)
                {
                    // Real workflow/activity cancellation: propagate without mislabeling it as a probe timeout.
                    throw;
                }
                catch (OperationCanceledException)
                {
                    // Local per-probe timeout expired (HTTP path): report the actual timeout, not
                    // "The operation was canceled.", and let the RetryPolicy re-attempt.
                    var timeoutEx = new TimeoutException($"Probe to '{rawUrl}' timed out after {timeout.TotalSeconds:0.#}s.");
                    _logger.LogWarning(timeoutEx,
                        "Post-flight health probe attempt {Attempt} to {Url} timed out. Scheduling retry.",
                        attempt,
                        rawUrl);
                    await _logEmitter.EmitLogAsync(
                        input.JobId,
                        "system",
                        $"[HEALTH] Warning (attempt {attempt}): {timeoutEx.Message} Retrying...",
                        activityCt);
                    throw timeoutEx;
                }
                catch (TimeoutException ex)
                {
                    // Local per-probe timeout expired (TCP path, already converted by ProbeTcpAsync).
                    _logger.LogWarning("Post-flight health probe attempt {Attempt}: {Message} Scheduling retry.",
                        attempt,
                        ex.Message);
                    await _logEmitter.EmitLogAsync(
                        input.JobId,
                        "system",
                        $"[HEALTH] Warning (attempt {attempt}): {ex.Message} Retrying...",
                        activityCt);
                    throw;
                }
                catch (Exception ex) when (ex is SocketException || (ex is HttpRequestException httpEx && !IsPermanentTlsFailure(httpEx)))
                {
                    // Transient network error (connection refused/reset while the host is still
                    // settling post-reboot): throw so the Temporal RetryPolicy re-attempts.
                    var transientMsg = $"Probe to '{rawUrl}' failed transiently: {ex.Message}";
                    _logger.LogWarning(ex,
                        "Post-flight health probe attempt {Attempt} to {Url} failed transiently. Scheduling retry.",
                        attempt,
                        rawUrl);
                    await _logEmitter.EmitLogAsync(
                        input.JobId,
                        "system",
                        $"[HEALTH] Warning (attempt {attempt}): {transientMsg} Retrying...",
                        activityCt);
                    throw new TransientProbeException(transientMsg, ex);
                }
                catch (Exception ex) when (ex is not TransientProbeException and not TimeoutException)
                {
                    // Deterministic failure (malformed URL, unsupported scheme, invalid port,
                    // permanent TLS validation failure, ...): fail fast with the underlying error
                    // instead of consuming the retry budget and triggering a rollback.
                    var msg = $"Probe to '{rawUrl}' failed: {ex.Message}";
                    await _logEmitter.EmitLogAsync(input.JobId, "system", $"[HEALTH] Error: {msg}", activityCt);
                    return new HealthProbeResult(false, $"Synthetic health probe error: {msg}", probeDetails);
                }
            }
        }

        var completionMsg = "All post-flight health verifications passed.";
        await _logEmitter.EmitLogAsync(input.JobId, "system", $"[HEALTH] {completionMsg}", activityCt);
        return new HealthProbeResult(true, completionMsg, probeDetails);
    }

    private static bool IsTransientAgentConnectivityError(AgentCommandResult result)
    {
        if (result.ExitCode != -1 || string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            return false;
        }

        return result.ErrorMessage.Contains("offline", StringComparison.OrdinalIgnoreCase)
            || result.ErrorMessage.Contains("Failed to dispatch", StringComparison.OrdinalIgnoreCase)
            || result.ErrorMessage.Contains("canceled", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task ProbeTcpAsync(string tcpUrl, TimeSpan timeout, CancellationToken activityCt)
    {
        var uri = new Uri(tcpUrl);
        using var tcpClient = new TcpClient();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(activityCt);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await tcpClient.ConnectAsync(uri.Host, uri.Port, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!activityCt.IsCancellationRequested)
        {
            // Local timeout fired while the workflow itself is still running: this is a probe
            // timeout, not a cancellation. Report it explicitly so logs and retry messages are accurate.
            throw new TimeoutException($"TCP probe to '{tcpUrl}' timed out after {timeout.TotalSeconds:0.#}s.");
        }
    }

    /// <summary>
    /// Signals a transient synthetic probe failure that the Temporal RetryPolicy should re-attempt.
    /// Derives from <see cref="InvalidOperationException"/> so existing error handling and tests
    /// remain compatible, but is a distinct type so the fail-fast catch-all in
    /// <see cref="RunHealthProbesAsync"/> never mistakes an intentional retry signal for a
    /// deterministic configuration error.
    /// </summary>
    private sealed class TransientProbeException : InvalidOperationException
    {
        public TransientProbeException(string message, Exception? innerException = null)
            : base(message, innerException)
        {
        }
    }

    /// <summary>
    /// Deterministically validates a synthetic probe URL before any network I/O is attempted.
    /// Returns null when the URL is well-formed, otherwise a human-readable error explaining why.
    /// </summary>
    private static string? ValidateProbeUrl(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return "URL is empty.";
        }

        Uri uri;
        try
        {
            uri = new Uri(rawUrl);
        }
        catch (Exception ex) when (ex is UriFormatException or InvalidOperationException)
        {
            return $"invalid URL ({ex.Message})";
        }

        if (string.IsNullOrEmpty(uri.Host))
        {
            return "URL is missing a host.";
        }

        if (rawUrl.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
        {
            // The tcp scheme has no well-known default port: require an explicit one. A missing
            // port otherwise surfaces as ArgumentOutOfRangeException deep inside ConnectAsync.
            if (uri.Port < 1 || uri.Port > 65535)
            {
                return "tcp:// probes must include an explicit port (e.g. tcp://192.168.1.50:22).";
            }

            return null;
        }

        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return $"unsupported scheme '{uri.Scheme}' (expected http, https, or tcp).";
        }

        return null;
    }

    private static bool IsPermanentTlsFailure(HttpRequestException ex)
    {
        // A TLS handshake/authentication failure (self-signed, expired, or untrusted certificate)
        // is a deterministic configuration problem, not a transient post-reboot condition:
        // retrying will never fix it, so it must not consume the retry budget.
        var inner = ex.InnerException;
        for (var depth = 0; inner is not null && depth < 10; depth++)
        {
            if (inner is AuthenticationException)
            {
                return true;
            }

            inner = inner.InnerException;
        }

        return false;
    }
}