using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using ControlPlane.Api.Features.Agents;
using Microsoft.Extensions.DependencyInjection;

namespace ControlPlane.Api.Features.Orchestration;

/// <summary>
/// Executes post-flight health probes: verifies systemd unit statuses and probes configured service endpoints.
/// </summary>
public class PostFlightHealthProbeStep : IJobStep
{
    private readonly IReadOnlyList<string> _probeUrls;
    private readonly bool _failOnFailedServices;
    private readonly TimeSpan _probeTimeout;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly int _maxProbeAttempts;
    private readonly TimeSpan _probeRetryDelay;

    public string StepName => "Post-Flight Health Probes";

    public PostFlightHealthProbeStep(
        IEnumerable<string>? probeUrls = null,
        bool failOnFailedServices = true,
        TimeSpan? probeTimeout = null,
        IHttpClientFactory? httpClientFactory = null,
        int maxProbeAttempts = 4,
        TimeSpan? probeRetryDelay = null)
    {
        _probeUrls = probeUrls?.ToList() ?? new List<string>();
        _failOnFailedServices = failOnFailedServices;
        _probeTimeout = probeTimeout ?? TimeSpan.FromSeconds(15);
        _httpClientFactory = httpClientFactory;
        _maxProbeAttempts = Math.Max(1, maxProbeAttempts);
        _probeRetryDelay = probeRetryDelay ?? TimeSpan.FromSeconds(10);
    }

    public async Task<JobStepResult> ExecuteAsync(JobExecutionContext context, CancellationToken ct)
    {
        await context.EmitLogAsync("system", "[HEALTH] Starting post-flight health verification...", ct);

        // 1. Systemd Service Health Inspection
        var osFamily = context.TargetHost.OsFamily?.ToLowerInvariant() ?? "";
        if (!osFamily.Contains("windows"))
        {
            await context.EmitLogAsync("system", "[HEALTH] Inspecting systemd service unit health (systemctl --failed)...", ct);

            var checkScript = "units=$(systemctl --failed --no-legend 2>/dev/null | awk '{print $1}'); " +
                              "if [ -n \"$units\" ]; then echo \"Failed units: $units\"; exit 1; fi; exit 0";

            AgentCommandResult cmdResult = new(false, -1, "Health probe not executed.");
            const int maxAttempts = 3;
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                cmdResult = await context.CommandExecutor.ExecuteCommandAsync(
                    context.HostId,
                    context.JobId,
                    "sh",
                    new[] { "-c", checkScript },
                    ct
                );

                var isTransientOffline = !cmdResult.Success
                    && cmdResult.ExitCode == -1
                    && !string.IsNullOrWhiteSpace(cmdResult.ErrorMessage)
                    && (cmdResult.ErrorMessage.Contains("offline", StringComparison.OrdinalIgnoreCase)
                        || cmdResult.ErrorMessage.Contains("Failed to dispatch", StringComparison.OrdinalIgnoreCase)
                        || cmdResult.ErrorMessage.Contains("canceled", StringComparison.OrdinalIgnoreCase));

                if (!isTransientOffline || attempt == maxAttempts)
                {
                    break;
                }

                await context.EmitLogAsync(
                    "system",
                    $"[HEALTH] Agent transiently unreachable during post-flight probe (attempt {attempt}/{maxAttempts}): {cmdResult.ErrorMessage}. Retrying in 5s...",
                    ct);
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }

            if (!cmdResult.Success)
            {
                var errorDetail = cmdResult.ErrorMessage ?? "Detected one or more failed systemd units.";
                if (_failOnFailedServices)
                {
                    await context.EmitLogAsync("system", $"[HEALTH] Error: {errorDetail}", ct);
                    return JobStepResult.Failed($"Systemd unit health check failed: {errorDetail}");
                }

                await context.EmitLogAsync("system", $"[HEALTH] Warning: {errorDetail} (continuing per policy)", ct);
            }
            else
            {
                await context.EmitLogAsync("system", "[HEALTH] Systemd health verified: 0 failed units.", ct);
            }
        }

        // 2. Synthetic Endpoint Probes
        var effectiveUrls = new List<string>(_probeUrls);
        if (context.State.TryGetValue("ProbeUrls", out var ctxUrls) && ctxUrls is IEnumerable<string> urlEnum)
        {
            effectiveUrls.AddRange(urlEnum);
        }

        if (effectiveUrls.Count > 0)
        {
            await context.EmitLogAsync("system", $"[HEALTH] Executing {effectiveUrls.Count} synthetic endpoint probe(s)...", ct);

            var clientFactory = _httpClientFactory ?? ResolveHttpClientFactory(context);
            var httpClient = clientFactory?.CreateClient() ?? new HttpClient();

            foreach (var rawUrl in effectiveUrls.Distinct())
            {
                // Post-reboot hosts can transiently refuse/drop inbound connections while the
                // kernel, firewall and datapath settle. Retry transient probe failures within a
                // bounded window instead of failing the whole pipeline on attempt 1.
                for (var attempt = 1; ; attempt++)
                {
                    var isLastAttempt = attempt >= _maxProbeAttempts;

                    try
                    {
                        if (rawUrl.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
                        {
                            await ProbeTcpAsync(rawUrl, _probeTimeout, ct);
                            await context.EmitLogAsync("system", $"[HEALTH] TCP probe to '{rawUrl}' succeeded.", ct);
                        }
                        else
                        {
                            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            cts.CancelAfter(_probeTimeout);

                            HttpResponseMessage response;
                            try
                            {
                                response = await httpClient.GetAsync(rawUrl, cts.Token);
                            }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                            {
                                // Local per-probe timeout expired: report the actual timeout instead
                                // of the misleading "The operation was canceled."
                                throw new TimeoutException($"HTTP probe to '{rawUrl}' timed out after {_probeTimeout.TotalSeconds:0.#}s.");
                            }

                            // Dispose promptly so retried/failed responses don't hold sockets open
                            // until finalizer/GC pressure.
                            using (response)
                            {
                                if (!response.IsSuccessStatusCode)
                                {
                                    var httpMsg = $"Endpoint '{rawUrl}' returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase})";

                                    if (IsRetryableProbeStatusCode(response.StatusCode))
                                    {
                                        if (isLastAttempt)
                                        {
                                            await context.EmitLogAsync("system", $"[HEALTH] Error: {httpMsg}", ct);
                                            return JobStepResult.Failed($"Synthetic health probe failed: {httpMsg}");
                                        }

                                        await context.EmitLogAsync(
                                            "system",
                                            $"[HEALTH] Warning: Probe to '{rawUrl}' failed transiently (attempt {attempt}/{_maxProbeAttempts}): {httpMsg}. Retrying in {_probeRetryDelay.TotalSeconds:0}s...",
                                            ct);
                                        await Task.Delay(_probeRetryDelay, ct);
                                        continue;
                                    }

                                    // Deterministic 4xx (401/403/404...): fail fast without wasting retries.
                                    await context.EmitLogAsync("system", $"[HEALTH] Error: {httpMsg}", ct);
                                    return JobStepResult.Failed($"Synthetic health probe failed: {httpMsg}");
                                }

                                await context.EmitLogAsync("system", $"[HEALTH] HTTP probe to '{rawUrl}' returned {(int)response.StatusCode} OK.", ct);
                            }
                        }

                        break; // Probe succeeded
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // Caller cancelled the workflow: propagate without mislabeling it.
                        throw;
                    }
                    catch (Exception ex) when (IsTransientProbeException(ex) && !isLastAttempt)
                    {
                        await context.EmitLogAsync(
                            "system",
                            $"[HEALTH] Warning: Probe to '{rawUrl}' failed transiently (attempt {attempt}/{_maxProbeAttempts}): {ex.Message}. Retrying in {_probeRetryDelay.TotalSeconds:0}s...",
                            ct);
                        await Task.Delay(_probeRetryDelay, ct);
                    }
                    catch (Exception ex)
                    {
                        // Final attempt exhausted, or a deterministic failure (e.g. malformed URL):
                        // surface the underlying probe error rather than a generic message.
                        var msg = $"Probe to '{rawUrl}' failed: {ex.Message}";
                        await context.EmitLogAsync("system", $"[HEALTH] Error: {msg}", ct);
                        return JobStepResult.Failed($"Synthetic health probe error: {msg}", ex);
                    }
                }
            }
        }

        await context.EmitLogAsync("system", "[HEALTH] All post-flight health verifications passed.", ct);
        return JobStepResult.Succeeded("Post-flight health verification succeeded.", targetState: UpdateJobState.Completed);
    }

    public Task RollbackAsync(JobExecutionContext context, CancellationToken ct)
    {
        return Task.CompletedTask;
    }

    private static bool IsTransientProbeException(Exception ex) =>
        ex is TimeoutException or SocketException
        || (ex is HttpRequestException httpEx && !IsPermanentTlsFailure(httpEx));

    private static bool IsPermanentTlsFailure(HttpRequestException ex)
    {
        // A TLS handshake/authentication failure (self-signed, expired, or untrusted certificate)
        // is a deterministic configuration problem, not a transient post-reboot condition:
        // retrying will never fix it.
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

    private static bool IsRetryableProbeStatusCode(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.TooManyRequests
        || statusCode == HttpStatusCode.BadGateway
        || statusCode == HttpStatusCode.ServiceUnavailable
        || statusCode == HttpStatusCode.GatewayTimeout;

    private static async Task ProbeTcpAsync(string tcpUrl, TimeSpan timeout, CancellationToken ct)
    {
        var uri = new Uri(tcpUrl);
        using var tcpClient = new TcpClient();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(timeout);

        try
        {
            await tcpClient.ConnectAsync(uri.Host, uri.Port, linkedCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Local timeout fired while the caller is still running: this is a probe timeout, not
            // a cancellation. Report it explicitly for accurate logs and retry messages.
            throw new TimeoutException($"TCP probe to '{tcpUrl}' timed out after {timeout.TotalSeconds:0.#}s.");
        }
    }

    private static IHttpClientFactory? ResolveHttpClientFactory(JobExecutionContext context)
    {
        using var scope = context.ScopeFactory.CreateScope();
        return scope.ServiceProvider.GetService<IHttpClientFactory>();
    }
}