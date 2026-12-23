using System.Net.Sockets;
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

                        var response = await httpClient.GetAsync(rawUrl, cts.Token);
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
                                throw new InvalidOperationException(transientMsg);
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
                catch (Exception ex) when (ex is SocketException or HttpRequestException)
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
                    throw new InvalidOperationException(transientMsg, ex);
                }
                catch (UriFormatException ex)
                {
                    // Deterministic configuration error (malformed probe URL): fail fast.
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
}