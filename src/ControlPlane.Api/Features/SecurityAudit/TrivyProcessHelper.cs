using System.Diagnostics;

namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// Shared lifecycle helpers for the trivy child processes spawned by the host
/// SBOM scanner and the Kubernetes image scanner:
///  - guaranteed process-tree teardown on timeout/cancellation: orphaned trivy
///    processes on memory-constrained API pods keep burning CPU/RAM and can hold
///    the TRIVY_CACHE_DIR database lock, stalling every subsequent scan target;
///  - a once-per-run vulnerability/Java DB refresh (<see cref="TrivyRunDbRefresher"/>),
///    so per-target invocations run with --skip-db-update / --skip-java-db-update
///    instead of every target re-checking (and potentially contending on) the
///    vulnerability database update.
/// </summary>
internal static class TrivyProcessHelper
{
    /// <summary>
    /// Bounded timeout (seconds) for the once-per-run --download-db-only /
    /// --download-java-db-only refresh. The refresh is best effort: a failure or
    /// timeout degrades to a diagnostic and scans proceed with cached DBs.
    /// </summary>
    internal const int DbRefreshTimeoutSeconds = 120;

    /// <summary>
    /// Bounded timeout (seconds) for the post-run `trivy clean --scan-cache`
    /// reclaim pass. Cleanup is strictly best effort: a failure or timeout is
    /// logged and the (already completed) scan is never failed or retried.
    /// </summary>
    internal const int CacheCleanupTimeoutSeconds = 30;

    /// <summary>
    /// Best-effort termination of an entire trivy process tree. Never throws.
    /// </summary>
    internal static void KillTree(Process? process)
    {
        if (process is null) return;

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best effort only: the process may have exited between the check and
            // the kill, or the tree may already be gone.
        }
    }

    /// <summary>
    /// Runs a trivy subprocess to completion under a bounded timeout.
    /// On timeout the process tree is killed and a diagnostic error is returned
    /// (the caller continues with the next target). On caller cancellation the
    /// process tree is killed and the OperationCanceledException is rethrown so
    /// the scan run aborts cleanly instead of orphaning the child process.
    /// </summary>
    internal static async Task<(string? Stdout, string? Error)> RunAsync(
        ProcessStartInfo psi,
        int timeoutSeconds,
        string timeoutLabel,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));

        Process? process = null;
        try
        {
            process = Process.Start(psi);
            if (process is null)
            {
                return (null, "failed to start trivy process");
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            await process.WaitForExitAsync(timeoutCts.Token);
            var stdout = await stdoutTask;

            if (process.ExitCode != 0 && string.IsNullOrWhiteSpace(stdout))
            {
                var stderr = await stderrTask;
                return (null, Truncate(stderr, 400));
            }

            return (stdout, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Per-target timeout: kill the orphan and let the caller record a diagnostic.
            KillTree(process);
            return (null, $"{timeoutLabel} timed out after {timeoutSeconds}s");
        }
        catch (OperationCanceledException)
        {
            // Caller cancellation (e.g. the stale-run bound): kill the orphan and
            // propagate so the scan run aborts instead of continuing with the
            // next target behind a cancelled token.
            KillTree(process);
            throw;
        }
        catch (Exception ex)
        {
            KillTree(process);
            return (null, ex.Message);
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>
    /// Runs a trivy subprocess that writes its JSON report directly to
    /// <paramref name="outputFilePath"/> (via --output) under a bounded timeout,
    /// avoiding buffering multi-MB reports as UTF-16 strings inside the API pod.
    /// On timeout/failure/cancellation the process tree is killed and the partial
    /// output file is removed (best effort).
    /// </summary>
    internal static async Task<string?> RunToFileAsync(
        ProcessStartInfo psi,
        string outputFilePath,
        int timeoutSeconds,
        string timeoutLabel,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));

        Process? process = null;
        try
        {
            process = Process.Start(psi);
            if (process is null)
            {
                TryDeleteFile(outputFilePath);
                return "failed to start trivy process";
            }

            // Drain stdout/stderr concurrently so child pipes can never block even
            // though the JSON report goes to outputFilePath.
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            await process.WaitForExitAsync(timeoutCts.Token);
            await Task.WhenAll(stdoutTask, stderrTask);

            var hasOutput = File.Exists(outputFilePath) && new FileInfo(outputFilePath).Length > 0;
            if (process.ExitCode != 0 && !hasOutput)
            {
                var stderr = await stderrTask;
                var stdout = await stdoutTask;
                var diagnostic = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
                TryDeleteFile(outputFilePath);
                return string.IsNullOrWhiteSpace(diagnostic)
                    ? $"trivy exited with code {process.ExitCode}"
                    : Truncate(diagnostic, 400);
            }

            if (!hasOutput)
            {
                var stderr = await stderrTask;
                TryDeleteFile(outputFilePath);
                return string.IsNullOrWhiteSpace(stderr)
                    ? "trivy produced no output file"
                    : Truncate(stderr, 400);
            }

            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            KillTree(process);
            TryDeleteFile(outputFilePath);
            return $"{timeoutLabel} timed out after {timeoutSeconds}s";
        }
        catch (OperationCanceledException)
        {
            KillTree(process);
            TryDeleteFile(outputFilePath);
            throw;
        }
        catch (Exception ex)
        {
            KillTree(process);
            TryDeleteFile(outputFilePath);
            return ex.Message;
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    /// <summary>
    /// Best-effort refresh of the trivy vulnerability DB and the Java index DB
    /// (trivy's Java catalogue used for JAR analysis). Respects TRIVY_CACHE_DIR
    /// and runs under a bounded timeout. Returns null on success or a diagnostic
    /// message on failure/timeout so the caller can log it and continue scanning
    /// with cached DBs (graceful degradation for offline/air-gapped API pods).
    /// </summary>
    internal static async Task<string?> RefreshDatabasesAsync(
        string trivyPath,
        string? cacheDir,
        ILogger logger,
        CancellationToken ct)
    {
        string? firstFailure = null;

        foreach (var (flag, label) in new[]
        {
            ("--download-db-only", "vulnerability DB"),
            ("--download-java-db-only", "Java DB")
        })
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = trivyPath,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("image");
                psi.ArgumentList.Add(flag);
                psi.ArgumentList.Add("--quiet");

                if (!string.IsNullOrWhiteSpace(cacheDir))
                {
                    psi.Environment["TRIVY_CACHE_DIR"] = cacheDir;
                }

                var (_, error) = await RunAsync(psi, DbRefreshTimeoutSeconds, $"trivy {label} refresh", ct);
                if (error is not null)
                {
                    firstFailure ??= $"{label} refresh failed: {error}";
                    logger.LogWarning("Trivy {Label} refresh failed; continuing with cached DB. {Error}", label, error);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                firstFailure ??= $"{label} refresh failed: {ex.Message}";
                logger.LogWarning(ex, "Trivy {Label} refresh threw; continuing with cached DB.", label);
            }
        }

        return firstFailure;
    }

    /// <summary>
    /// Best-effort reclaim of the trivy SCAN cache (fanal extraction/analysis
    /// artifacts) after a scan run: `trivy clean --scan-cache --quiet` under
    /// <see cref="CacheCleanupTimeoutSeconds"/> with TRIVY_CACHE_DIR set. This
    /// keeps the size-limited trivy-cache emptyDir well under its eviction
    /// threshold between runs. The vulnerability DB and Java DB are NOT touched
    /// (only --scan-cache is cleaned), so the next scan does not re-download
    /// them. Never throws and never fails the caller's run: failures/timeouts
    /// are logged as warnings and swallowed.
    /// </summary>
    internal static async Task CleanScanCacheAsync(
        string trivyPath,
        string? cacheDir,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = trivyPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("clean");
            psi.ArgumentList.Add("--scan-cache");
            psi.ArgumentList.Add("--quiet");

            if (!string.IsNullOrWhiteSpace(cacheDir))
            {
                psi.Environment["TRIVY_CACHE_DIR"] = cacheDir;
            }

            var (_, error) = await RunAsync(psi, CacheCleanupTimeoutSeconds, "trivy scan-cache cleanup", ct);
            if (error is not null)
            {
                logger.LogWarning(
                    "Trivy scan-cache cleanup failed (best effort; cache left as-is). {Error}", error);
            }
            else
            {
                logger.LogInformation(
                    "Trivy scan cache cleaned (best effort); vulnerability/Java DBs retained.");
            }
        }
        catch (Exception ex)
        {
            // Includes caller cancellation surfacing through RunAsync: cleanup is
            // diagnostic-only and must never propagate.
            logger.LogWarning(ex, "Trivy scan-cache cleanup threw (best effort; cache left as-is).");
        }
    }

    internal static string Truncate(string value, int max) =>
        string.IsNullOrEmpty(value) || value.Length <= max ? value : value[..max] + "...";
}

/// <summary>
/// Once-per-run state for the trivy DB refresh shared by the host SBOM scanner
/// and the Kubernetes image scanner (one instance per scan run / scanner scope).
/// Guarantees the vulnerability + Java DB download is attempted at most once per
/// run and degrades gracefully to cached DBs when the download fails or times out.
/// </summary>
internal sealed class TrivyRunDbRefresher
{
    private readonly SecurityAuditOptions _options;
    private readonly ILogger _logger;
    private readonly Func<bool> _isTrivyAvailable;
    private bool _attempted;

    public TrivyRunDbRefresher(SecurityAuditOptions options, ILogger logger, Func<bool> isTrivyAvailable)
    {
        _options = options;
        _logger = logger;
        _isTrivyAvailable = isTrivyAvailable;
    }

    /// <summary>
    /// True once the run-level refresh has been attempted; per-target trivy
    /// invocations may then skip their own DB update checks.
    /// </summary>
    public bool RefreshAttempted => _attempted;

    /// <summary>
    /// Attempts the refresh at most once per run. Returns a diagnostic message on
    /// failure/timeout (null on success, or when the trivy binary is unavailable);
    /// never throws for non-cancellation errors.
    /// </summary>
    public async Task<string?> EnsureRefreshedAsync(string trivyPath, CancellationToken ct)
    {
        if (_attempted) return null;
        _attempted = true;

        if (!_isTrivyAvailable())
        {
            // Per-target scans surface the missing binary themselves.
            return null;
        }

        _logger.LogInformation(
            "Refreshing trivy vulnerability + Java DBs once for this scan run (cache: {CacheDir}).",
            _options.TrivyCacheDir);

        var diagnostic = await TrivyProcessHelper.RefreshDatabasesAsync(trivyPath, _options.TrivyCacheDir, _logger, ct);
        if (diagnostic is not null)
        {
            _logger.LogWarning(
                "Trivy DB refresh incomplete for this scan run; scans continue with cached DBs. {Diagnostic}",
                diagnostic);
        }

        return diagnostic;
    }
}