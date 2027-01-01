using System.Collections.Concurrent;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.SecurityAudit;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ControlPlane.Api.Features.Remediation;

/// <summary>
/// Drives approved remediation script runs: canary-first staged rollout with
/// bounded concurrency, per-host DB leases, AuthFailed/Offline/OS pre-dispatch
/// checks, bounded UTF-8 preview capture, in-flight process-tree cancellation
/// (CANCEL_COMMAND), agent-side timeout enforcement, and targeted post-run SBOM
/// re-scans. Registered as a singleton + IHostedService (startup orphan recovery
/// + periodic lease-expiry sweep), matching SbomCollectionDispatcher conventions.
/// </summary>
public interface IRemediationExecutionDispatcher
{
    /// <summary>Hands an Approved run to this pod's processing loop (idempotent).</summary>
    void Enqueue(Guid runId);

    /// <summary>Aborts the local processing loop for a run (peer cancels converge via the DB).</summary>
    void RequestCancel(Guid runId);
}

public class RemediationExecutionDispatcher : IRemediationExecutionDispatcher, IHostedService
{
    // Include a random per-process suffix: container restarts preserve both pod
    // hostname (MachineName) and PID 1, so "{MachineName}:{ProcessId}" collided
    // across OOMKill restarts (same rationale as SecurityAuditService).
    internal static readonly string ProcessInstanceId = Guid.NewGuid().ToString("N")[..12];
    internal static readonly string HolderIdentifier =
        $"{Environment.MachineName}:{Environment.ProcessId}:{ProcessInstanceId}";

    internal const string RunLeaseKeyPrefix = "REMEDIATION_RUN:";
    internal const string HostLeaseKeyPrefix = "REMEDIATION_HOST:";
    internal static readonly TimeSpan LeaseTtl = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Per-host lease holder for one specific run: the process identifier plus
    /// the run id. The per-host lease MUST distinguish two concurrent runs on
    /// the SAME pod targeting the same host — with the process-scoped
    /// <see cref="HolderIdentifier"/> both acquisitions would see
    /// "my own" live lease (acquire/renew/release all match on holder), so
    /// both runs would execute the script simultaneously and the first one's
    /// release would delete the other's lease. The run-ownership lease
    /// (REMEDIATION_RUN:{runId}) intentionally keeps the process-scoped
    /// holder: there the holder identifies the POD that owns the run.
    /// </summary>
    internal static string HostLeaseHolder(Guid runId) => $"{HolderIdentifier}:run:{runId:D}";
    internal static readonly TimeSpan LeaseRenewInterval = TimeSpan.FromSeconds(30);

    /// <summary>Host heartbeat cadence while executing (script_run_hosts.last_heartbeat_at).</summary>
    internal static readonly TimeSpan HostHeartbeatInterval = TimeSpan.FromSeconds(30);

    /// <summary>Wall-clock grace added on top of the per-host timeout before the backend cancels.</summary>
    internal static readonly TimeSpan DispatchGracePeriod = TimeSpan.FromSeconds(30);

    /// <summary>Poll cadence for in-flight script jobs.</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// <summary>RPC timeout for a single detached poll call.</summary>
    internal static readonly TimeSpan PollRpcTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Consecutive poll RPC failures tolerated before the host converges to Failed.</summary>
    internal const int MaxConsecutivePollFailures = 5;

    /// <summary>Command name carried on CANCEL_COMMAND envelopes for remediation jobs.</summary>
    internal const string CancelCommandName = "remediation_script";

    /// <summary>Periodic sweep that reclaims runs orphaned by pod crashes (lease expiry).</summary>
    internal static readonly TimeSpan RecoverySweepInterval = TimeSpan.FromMinutes(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IAgentCommandExecutor _commandExecutor;
    private readonly AgentConnectionManager? _connectionManager;
    private readonly ISbomCollectionDispatcher? _sbomDispatcher;
    private readonly RemediationOptions _options;
    private readonly ILogger<RemediationExecutionDispatcher> _logger;

    private readonly ConcurrentDictionary<Guid, ActiveRemediationRun> _active = new();
    private CancellationTokenSource? _sweepCts;
    private Task? _sweepTask;

    public RemediationExecutionDispatcher(
        IServiceScopeFactory scopeFactory,
        IAgentCommandExecutor commandExecutor,
        ILogger<RemediationExecutionDispatcher> logger,
        AgentConnectionManager? connectionManager = null,
        ISbomCollectionDispatcher? sbomDispatcher = null,
        IOptions<RemediationOptions>? options = null)
    {
        _scopeFactory = scopeFactory;
        _commandExecutor = commandExecutor;
        _logger = logger;
        _connectionManager = connectionManager;
        _sbomDispatcher = sbomDispatcher;
        _options = options?.Value ?? new RemediationOptions();
    }

    /// <summary>One locally hosted run: cancel intent + abort token.</summary>
    private sealed class ActiveRemediationRun
    {
        public CancellationTokenSource Cts { get; } = new();

        private int _cancelRequested;

        public bool CancelRequested => Volatile.Read(ref _cancelRequested) != 0;

        public void RequestCancel() => Interlocked.Exchange(ref _cancelRequested, 1);
    }

    /// <summary>Immutable run snapshot handed to per-host execution tasks (no shared DbContext).</summary>
    internal sealed record RunSnapshot(
        Guid Id,
        string OsType,
        string Shell,
        string ScriptBody,
        string ScriptSha256,
        int TimeoutSeconds,
        int MaxConcurrency,
        bool CanaryFirst,
        int StopOnFailureThreshold,
        bool TriggerPostScan);

    /// <summary>Immutable host row snapshot for one execution slot.</summary>
    internal sealed record HostSlot(Guid Id, Guid HostId, string HostnameSnapshot, int ExecutionOrder);

    // ------------------------------------------------------------------
    // IHostedService
    // ------------------------------------------------------------------

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Startup orphan recovery + periodic lease-expiry sweep. Both are
        // best-effort: a failing sweep never crashes the host.
        _ = Task.Run(() => SafeRecoverAsync(), cancellationToken);

        _sweepCts = new CancellationTokenSource();
        _sweepTask = Task.Run(() => SweepLoopAsync(_sweepCts.Token), cancellationToken);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        // Idempotent + disposal-safe: WebApplicationFactory test teardown (and
        // any re-entered Host.StopAsync) can invoke StopAsync more than once —
        // or concurrently — and a second Cancel()/Dispose() on the already-
        // disposed sweep CTS throws ObjectDisposedException (CI failure in
        // OidcAuthAndRbacTests). Interlocked.Exchange takes ownership of the
        // CTS exactly once; later callers observe null and no-op.
        var cts = Interlocked.Exchange(ref _sweepCts, null);
        if (cts is null)
        {
            return Task.CompletedTask;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed by a racing stop: treat as stopped.
        }

        try
        {
            _sweepTask?.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Best-effort shutdown.
        }

        cts.Dispose();
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------
    // IRemediationExecutionDispatcher
    // ------------------------------------------------------------------

    public void Enqueue(Guid runId)
    {
        var entry = new ActiveRemediationRun();
        if (!_active.TryAdd(runId, entry))
        {
            _logger.LogDebug("Remediation run {RunId} is already hosted by this pod; ignoring duplicate enqueue.", runId);
            return;
        }

        _ = Task.Run(() => RunAsync(runId, entry));
    }

    public void RequestCancel(Guid runId)
    {
        if (_active.TryGetValue(runId, out var entry))
        {
            entry.RequestCancel();
            try
            {
                entry.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The run task already finished and disposed the CTS.
            }
        }
    }

    // ------------------------------------------------------------------
    // Run processing
    // ------------------------------------------------------------------

    private async Task RunAsync(Guid runId, ActiveRemediationRun entry)
    {
        try
        {
            // Run-level ownership lease: exactly one pod processes a run at a
            // time. Acquired in its OWN scope (the helper detaches the staged
            // lease row on a lost insert race — never the caller's context).
            var leaseKey = RunLeaseKeyPrefix + runId;
            using (var leaseScope = _scopeFactory.CreateScope())
            {
                var leaseDb = leaseScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
                if (!await TryAcquireOrRenewLeaseAsync(leaseDb, leaseKey, HolderIdentifier, LeaseTtl, entry.Cts.Token))
                {
                    _logger.LogInformation(
                        "Remediation run {RunId} lease is held by another pod; skipping local processing.", runId);
                    return;
                }
            }

            using var renewCts = CancellationTokenSource.CreateLinkedTokenSource(entry.Cts.Token);
            var renewTask = RenewLeaseLoopAsync(RunLeaseKeyPrefix + runId, HolderIdentifier, renewCts.Token);
            try
            {
                await ProcessRunAsync(runId, entry);
            }
            finally
            {
                renewCts.Cancel();
                try
                {
                    await renewTask;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Run lease renewal task for {RunId} ended unexpectedly.", runId);
                }

                await ReleaseLeaseAsync(RunLeaseKeyPrefix + runId, HolderIdentifier);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Remediation run {RunId} processing aborted (cancel/shutdown).", runId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Remediation run {RunId} crashed; converging to Failed.", runId);
            await ConvergeCrashedRunAsync(runId, ex.Message);
        }
        finally
        {
            _active.TryRemove(runId, out _);
            entry.Cts.Dispose();
        }
    }

    private async Task ProcessRunAsync(Guid runId, ActiveRemediationRun entry)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var runRow = await db.ScriptRuns
            .AsNoTracking()
            .Where(r => r.Id == runId)
            .Select(r => new
            {
                r.Status,
                r.OsType,
                r.Shell,
                r.ScriptBody,
                r.ScriptSha256,
                r.TimeoutSeconds,
                r.MaxConcurrency,
                r.CanaryFirst,
                r.StopOnFailureThreshold,
                r.TriggerPostScan,
            })
            .FirstOrDefaultAsync(entry.Cts.Token);

        if (runRow is null)
        {
            return;
        }

        if (runRow.Status == ScriptRunStatuses.Cancelled)
        {
            return; // Cancelled before dispatch: nothing to do.
        }

        if (runRow.Status is not (ScriptRunStatuses.Approved or ScriptRunStatuses.Running))
        {
            // PendingApproval (never approved) or terminal: the dispatcher only
            // ever starts from Approved (or resumes Running after a crash).
            return;
        }

        if (runRow.Status == ScriptRunStatuses.Approved)
        {
            await db.ScriptRuns
                .Where(r => r.Id == runId && r.Status == ScriptRunStatuses.Approved)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, ScriptRunStatuses.Running)
                    .SetProperty(r => r.StartedAt, DateTimeOffset.UtcNow), entry.Cts.Token);
        }

        var snapshot = new RunSnapshot(
            runId,
            runRow.OsType,
            runRow.Shell,
            runRow.ScriptBody,
            runRow.ScriptSha256,
            runRow.TimeoutSeconds,
            runRow.MaxConcurrency,
            runRow.CanaryFirst,
            runRow.StopOnFailureThreshold,
            runRow.TriggerPostScan);

        var canaryFirst = snapshot.CanaryFirst;
        var canaryDone = false;

        while (true)
        {
            if (entry.CancelRequested)
            {
                break;
            }

            // Fresh host status snapshot every iteration (per-host tasks write
            // through their own scopes; peer pods may cancel concurrently).
            var hostRows = await db.ScriptRunHosts
                .AsNoTracking()
                .Where(h => h.ScriptRunId == runId)
                .OrderBy(h => h.ExecutionOrder)
                .Select(h => new HostSlot(h.Id, h.HostId, h.HostnameSnapshot, h.ExecutionOrder))
                .ToListAsync(entry.Cts.Token);

            var statuses = await db.ScriptRunHosts
                .AsNoTracking()
                .Where(h => h.ScriptRunId == runId)
                .Select(h => new { h.Id, h.Status, h.IsCanary })
                .ToListAsync(entry.Cts.Token);

            var statusById = statuses.ToDictionary(s => s.Id, s => s.Status);

            var pending = hostRows
                .Where(h => statusById.TryGetValue(h.Id, out var st) && st == ScriptRunHostStatuses.Pending)
                .ToList();

            if (pending.Count == 0)
            {
                break;
            }

            var failures = statuses.Count(s => s.Status is ScriptRunHostStatuses.Failed
                or ScriptRunHostStatuses.TimedOut
                or ScriptRunHostStatuses.Offline
                or ScriptRunHostStatuses.AuthFailed);

            if (failures >= snapshot.StopOnFailureThreshold)
            {
                await MarkPendingCancelledAsync(db, runId,
                    "Stopped after reaching the failure threshold.", entry.Cts.Token);
                break;
            }

            // Canary phase: dispatch the single canary first and require exit 0.
            var canarySlot = canaryFirst && hostRows.Count > 1
                ? hostRows.FirstOrDefault(h => statuses.Any(s => s.Id == h.Id && s.IsCanary))
                : null;

            if (canarySlot is not null && !canaryDone)
            {
                if (statusById[canarySlot.Id] == ScriptRunHostStatuses.Pending)
                {
                    await ExecuteHostAsync(snapshot, new HostSlot(canarySlot.Id, canarySlot.HostId, canarySlot.HostnameSnapshot, canarySlot.ExecutionOrder), entry);
                }

                canaryDone = true;

                // Re-read the canary verdict: statusById predates execution (the
                // host task writes through its own scope), so a stale 'Pending'
                // must never be mistaken for a canary failure.
                var canaryVerdict = await db.ScriptRunHosts
                    .AsNoTracking()
                    .Where(h => h.Id == canarySlot.Id)
                    .Select(h => h.Status)
                    .FirstOrDefaultAsync(entry.Cts.Token);

                if (canaryVerdict != ScriptRunHostStatuses.Succeeded)
                {
                    // Canary failed: never touch the remaining hosts.
                    await MarkPendingCancelledAsync(db, runId,
                        "Canary host did not succeed; rollout stopped before the remaining hosts.", entry.Cts.Token);
                    break;
                }

                continue;
            }

            // Normal wave: up to MaxConcurrency pending hosts in parallel.
            var batch = pending.Take(Math.Max(1, snapshot.MaxConcurrency)).ToList();
            var tasks = batch.Select(slot => ExecuteHostAsync(snapshot, slot, entry)).ToList();
            await Task.WhenAll(tasks);
        }

        await ConvergeRunStatusAsync(db, runId);
    }

    // ------------------------------------------------------------------
    // Per-host execution (fresh DI scope per host — never shares a DbContext)
    // ------------------------------------------------------------------

    private async Task ExecuteHostAsync(RunSnapshot run, HostSlot slot, ActiveRemediationRun entry)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var hostLeaseKey = HostLeaseKeyPrefix + slot.HostId;
        var leaseAcquired = false;
        CancellationTokenSource? renewCts = null;
        Task? renewTask = null;
        var startedAt = DateTimeOffset.UtcNow;

        // Per-run holder: distinct from any other run's holder even on this
        // same pod, so concurrent runs targeting the same host contend on the
        // lease instead of silently sharing it (see HostLeaseHolder).
        var hostLeaseHolder = HostLeaseHolder(run.Id);

        // Fresh per-execution agent job id (dispatch + CANCEL_COMMAND targeting).
        // Hoisted above the try so EVERY cancel path below can reach it.
        var agentJobId = Guid.NewGuid();

        try
        {
            // 1) Per-host lease: mutual exclusion across concurrent runs/pods.
            leaseAcquired = await TryAcquireOrRenewLeaseAsync(db, hostLeaseKey, hostLeaseHolder, LeaseTtl, entry.Cts.Token);
            if (!leaseAcquired)
            {
                await SetHostTerminalAsync(db, slot.Id, ScriptRunHostStatuses.Failed, startedAt,
                    errorMessage: "Another remediation run holds this host's lease (REMEDIATION_HOST); retry after it completes.",
                    durationFrom: startedAt);
                return;
            }

            // Renew the host lease while this host executes (same per-run holder).
            renewCts = CancellationTokenSource.CreateLinkedTokenSource(entry.Cts.Token);
            renewTask = RenewLeaseLoopAsync(hostLeaseKey, hostLeaseHolder, renewCts.Token);

            // 2) Pre-dispatch host checks (fail closed, never hang).
            var host = await db.Hosts
                .AsNoTracking()
                .Where(h => h.Id == slot.HostId)
                .Select(h => new { h.Id, h.Hostname, h.OsFamily, h.Agent })
                .FirstOrDefaultAsync(entry.Cts.Token);

            if (host is null)
            {
                await SetHostTerminalAsync(db, slot.Id, ScriptRunHostStatuses.Failed, startedAt,
                    errorMessage: "Host no longer exists.", durationFrom: startedAt);
                return;
            }

            if (!RemediationScriptService.OsFamilyMatches(host.OsFamily, run.OsType))
            {
                await SetHostTerminalAsync(db, slot.Id, ScriptRunHostStatuses.Failed, startedAt,
                    errorMessage: $"OS mismatch at dispatch: host reports '{host.OsFamily}', run targets '{run.OsType}'.",
                    durationFrom: startedAt);
                return;
            }

            if (RemediationAuthHealth.IsUnhealthy(host.Agent))
            {
                await SetHostTerminalAsync(db, slot.Id, ScriptRunHostStatuses.AuthFailed, startedAt,
                    errorMessage: RemediationAuthHealth.AuthFailedHint, durationFrom: startedAt);
                return;
            }

            if (_connectionManager is not null && !_connectionManager.IsOnline(host.Id))
            {
                await SetHostTerminalAsync(db, slot.Id, ScriptRunHostStatuses.Offline, startedAt,
                    errorMessage: "Agent offline at dispatch (no active /agent-hub session).", durationFrom: startedAt);
                return;
            }

            // Cross-pod cancel guard: re-check right before dispatch.
            if (entry.CancelRequested || await GetRunStatusAsync(db, run.Id) == ScriptRunStatuses.Cancelled)
            {
                await SetHostTerminalAsync(db, slot.Id, ScriptRunHostStatuses.Cancelled, startedAt, durationFrom: startedAt);
                return;
            }

            // 3) Mark Running — GUARDED on Pending (review blocker #3): a
            // concurrent CancelRunAsync (any pod) committing between the guard
            // above and this update converges the row to Cancelled, and the
            // conditional update then affects 0 rows. An unguarded overwrite
            // would resurrect the cancelled row AND dispatch a script for an
            // already-cancelled run.
            if (!await TryMarkHostRunningAsync(db, slot.Id, agentJobId, startedAt, entry.Cts.Token))
            {
                _logger.LogInformation(
                    "Remediation host row {RunHostId} (run {RunId}) is no longer Pending (concurrent cancel converged it); aborting dispatch.",
                    slot.Id, run.Id);
                return;
            }

            // Dispatch the detached script.
            AgentDetachedCommandResponse dispatch;
            try
            {
                dispatch = await _commandExecutor.StartDetachedScriptAsync(
                    host.Id, agentJobId, slot.Id,
                    run.ScriptBody, run.ScriptSha256, run.OsType, run.Shell, run.TimeoutSeconds,
                    entry.Cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Cancel landed WHILE dispatching: the script may or may not
                // have started on the agent. Re-issue CANCEL_COMMAND (idempotent
                // — the agent no-ops when the job does not exist) so the process
                // tree never outlives the run, then converge.
                await TryCancelOnAgentAsync(host.Id, agentJobId);
                await SafeSetHostStatusAsync(db, slot.Id, ScriptRunHostStatuses.Cancelled, startedAt,
                    errorMessage: "Cancelled during dispatch.", durationFrom: startedAt);
                return;
            }
            catch (Exception ex)
            {
                await SetHostTerminalAsync(db, slot.Id, ScriptRunHostStatuses.Failed, startedAt,
                    errorMessage: $"Detached script dispatch failed: {ex.Message}", durationFrom: startedAt);
                return;
            }

            if (!dispatch.Accepted)
            {
                await SetHostTerminalAsync(db, slot.Id, ScriptRunHostStatuses.Failed, startedAt,
                    errorMessage: dispatch.Error ?? "Detached script dispatch was rejected by the agent.",
                    durationFrom: startedAt);
                return;
            }

            // Post-dispatch cancel re-check: a cancel that committed between the
            // pre-dispatch guard and the dispatch would have sent CANCEL_COMMAND
            // for a job the agent did not have YET (lost on arrival — the agent
            // no-ops cancels for unknown jobs). The script exists now, so
            // re-issue the cancel to actually kill the tree.
            if (entry.CancelRequested || await GetRunStatusAsync(db, run.Id) == ScriptRunStatuses.Cancelled)
            {
                await TryCancelOnAgentAsync(host.Id, agentJobId);
                await SafeSetHostStatusAsync(db, slot.Id, ScriptRunHostStatuses.Cancelled, startedAt,
                    errorMessage: "Cancelled before completion.", durationFrom: startedAt);
                return;
            }

            // 4) Poll loop with bounded preview accumulation.
            await PollAndConvergeAsync(db, run, slot, host.Id, agentJobId, startedAt, entry);
        }
        catch (OperationCanceledException)
        {
            // Cancel/shutdown mid-execution: the script may already be running
            // on the agent (dispatch or a poll cycle in flight). Re-issue
            // CANCEL_COMMAND (idempotent — the agent no-ops when the job does
            // not exist) so the process tree never outlives the run, then
            // converge (the guarded write never overwrites a peer's terminal verdict).
            await TryCancelOnAgentAsync(slot.HostId, agentJobId);
            await SafeSetHostStatusAsync(db, slot.Id, ScriptRunHostStatuses.Cancelled, startedAt,
                errorMessage: "Cancelled before completion.", durationFrom: startedAt);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Remediation host execution crashed for host {HostId} (run {RunId}).", slot.HostId, run.Id);
            await SafeSetHostStatusAsync(db, slot.Id, ScriptRunHostStatuses.Failed, startedAt,
                errorMessage: TruncateError(ex.Message), durationFrom: startedAt);
        }
        finally
        {
            if (renewCts is not null)
            {
                renewCts.Cancel();
                if (renewTask is not null)
                {
                    try
                    {
                        await renewTask;
                    }
                    catch
                    {
                        // Best-effort teardown.
                    }
                }

                renewCts.Dispose();
            }

            if (leaseAcquired)
            {
                await ReleaseLeaseAsync(hostLeaseKey, hostLeaseHolder);
            }
        }
    }

    private async Task PollAndConvergeAsync(
        ControlPlaneDbContext db,
        RunSnapshot run,
        HostSlot slot,
        Guid hostId,
        Guid agentJobId,
        DateTimeOffset startedAt,
        ActiveRemediationRun entry)
    {
        var headBytes = Math.Max(1024, _options.PreviewHeadBytes);
        var tailBytes = Math.Max(1024, _options.PreviewTailBytes);
        var stdoutAcc = new BoundedOutputAccumulator(headBytes, tailBytes);
        var stderrAcc = new BoundedOutputAccumulator(headBytes, tailBytes);
        var cursors = new PollCursors();
        var lastHeartbeat = DateTimeOffset.UtcNow;
        var consecutivePollFailures = 0;

        var deadline = startedAt + TimeSpan.FromSeconds(run.TimeoutSeconds) + DispatchGracePeriod;

        string finalStatus = ScriptRunHostStatuses.Failed;
        int? exitCode = null;
        string? errorMessage = null;

        while (true)
        {
            if (entry.CancelRequested)
            {
                await TryCancelOnAgentAsync(hostId, agentJobId);
                finalStatus = ScriptRunHostStatuses.Cancelled;
                break;
            }

            if (await GetRunStatusAsync(db, run.Id) == ScriptRunStatuses.Cancelled)
            {
                await TryCancelOnAgentAsync(hostId, agentJobId);
                finalStatus = ScriptRunHostStatuses.Cancelled;
                break;
            }

            AgentDetachedCommandResponse poll;
            try
            {
                poll = await _commandExecutor.PollDetachedScriptAsync(
                    hostId, agentJobId, cursors.StdoutOffset, cursors.StderrOffset,
                    maxBytes: 4096, timeout: PollRpcTimeout, cancellationToken: entry.Cts.Token);
                consecutivePollFailures = 0;
            }
            catch (Exception ex) when (ex is TimeoutException or HttpRequestException)
            {
                consecutivePollFailures++;
                if (consecutivePollFailures >= MaxConsecutivePollFailures)
                {
                    await TryCancelOnAgentAsync(hostId, agentJobId);
                    finalStatus = ScriptRunHostStatuses.Failed;
                    errorMessage = $"Lost contact with the agent during execution ({consecutivePollFailures} consecutive poll failures: {ex.Message}).";
                    break;
                }

                await Task.Delay(PollInterval, entry.Cts.Token);
                continue;
            }

            if (!poll.Accepted && poll.State == "not_found")
            {
                finalStatus = ScriptRunHostStatuses.Failed;
                errorMessage = "Agent no longer tracks the detached job (agent restart or job cleanup).";
                break;
            }

            // Accumulate bounded previews (rune-safe head/tail + exact totals).
            if (poll.StdoutLines is { Count: > 0 })
            {
                foreach (var line in poll.StdoutLines)
                {
                    stdoutAcc.AppendLine(line);
                }
            }

            if (poll.StderrLines is { Count: > 0 })
            {
                foreach (var line in poll.StderrLines)
                {
                    stderrAcc.AppendLine(line);
                }
            }

            cursors.StdoutOffset = Math.Max(cursors.StdoutOffset, poll.NextStdoutOffset);
            cursors.StderrOffset = Math.Max(cursors.StderrOffset, poll.NextStderrOffset);
            if (poll.StdoutBytes > 0) cursors.StdoutAgentBytes = poll.StdoutBytes;
            if (poll.StderrBytes > 0) cursors.StderrAgentBytes = poll.StderrBytes;

            // Liveness heartbeat so the orphan reaper measures liveness, not queue time.
            var now = DateTimeOffset.UtcNow;
            if (now - lastHeartbeat >= HostHeartbeatInterval)
            {
                await TouchHostHeartbeatAsync(db, slot.Id);
                lastHeartbeat = now;
            }

            switch (poll.State)
            {
                case "completed":
                    finalStatus = ScriptRunHostStatuses.Succeeded;
                    exitCode = poll.ExitCode ?? 0;
                    break;
                case "cancelled":
                    finalStatus = ScriptRunHostStatuses.Cancelled;
                    exitCode = poll.ExitCode ?? 130;
                    break;
                case "failed":
                    finalStatus = poll.TimedOut ? ScriptRunHostStatuses.TimedOut : ScriptRunHostStatuses.Failed;
                    exitCode = poll.ExitCode;
                    errorMessage = poll.TimedOut
                        ? $"Script exceeded the {run.TimeoutSeconds}s execution budget (agent watchdog, exit 124)."
                        : TruncateError(poll.Error);
                    break;
                default: // "running"
                    if (poll.Canceled)
                    {
                        finalStatus = ScriptRunHostStatuses.Cancelled;
                        exitCode = poll.ExitCode ?? 130;
                        break;
                    }

                    break;
            }

            var isTerminal = poll.State is "completed" or "failed" or "cancelled" || poll.Canceled;
            if (isTerminal)
            {
                // Drain any remaining buffered output (terminal chunks are capped
                // at maxBytes per poll) before converging the preview.
                await DrainRemainingOutputAsync(hostId, agentJobId, cursors, stdoutAcc, stderrAcc, entry.Cts.Token);
                break;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                // Backend deadline exceeded: cancel the agent-side tree and converge to TimedOut.
                await TryCancelOnAgentAsync(hostId, agentJobId);
                finalStatus = ScriptRunHostStatuses.TimedOut;
                errorMessage = $"Script exceeded the {run.TimeoutSeconds}s execution budget (+{DispatchGracePeriod.TotalSeconds:0}s grace).";
                break;
            }

            await Task.Delay(PollInterval, entry.Cts.Token);
        }

        // Converge the host row (guarded: never overwrite a peer's Cancelled verdict).
        var stdoutPreview = stdoutAcc.BuildPreview();
        var stderrPreview = stderrAcc.BuildPreview();
        var duration = DateTimeOffset.UtcNow - startedAt;

        await db.ScriptRunHosts
            .Where(h => h.Id == slot.Id && h.Status != ScriptRunHostStatuses.Cancelled)
            .ExecuteUpdateAsync(s => s
                .SetProperty(h => h.Status, finalStatus)
                .SetProperty(h => h.ExitCode, exitCode)
                .SetProperty(h => h.DurationMs, (long)duration.TotalMilliseconds)
                .SetProperty(h => h.Stdout, stdoutPreview.Preview)
                .SetProperty(h => h.Stderr, stderrPreview.Preview)
                .SetProperty(h => h.StdoutTruncated, stdoutPreview.Truncated)
                .SetProperty(h => h.StderrTruncated, stderrPreview.Truncated)
                .SetProperty(h => h.StdoutTotalBytes, Math.Max(cursors.StdoutAgentBytes, stdoutPreview.TotalBytes))
                .SetProperty(h => h.StderrTotalBytes, Math.Max(cursors.StderrAgentBytes, stderrPreview.TotalBytes))
                .SetProperty(h => h.ErrorMessage, errorMessage)
                .SetProperty(h => h.LastHeartbeatAt, DateTimeOffset.UtcNow)
                .SetProperty(h => h.CompletedAt, DateTimeOffset.UtcNow));

        // Post-run verification: targeted SBOM re-scan on hosts exiting 0.
        if (run.TriggerPostScan && finalStatus == ScriptRunHostStatuses.Succeeded && _sbomDispatcher is not null)
        {
            var postScanRunId = Guid.NewGuid();
            var dispatched = _sbomDispatcher.TryDispatch(
                slot.HostId, slot.HostnameSnapshot, "RemediationPostScan",
                new SbomCollectOptions { RunId = postScanRunId });

            if (dispatched)
            {
                await db.ScriptRunHosts
                    .Where(h => h.Id == slot.Id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(h => h.PostScanTriggered, true)
                        .SetProperty(h => h.PostScanRunId, postScanRunId));
            }
        }
    }

    /// <summary>
    /// Mutable poll cursors for one host execution (async methods cannot take
    /// ref parameters, so the drain loop mutates this holder).
    /// </summary>
    private sealed class PollCursors
    {
        public long StdoutOffset;
        public long StderrOffset;
        public long StdoutAgentBytes;
        public long StderrAgentBytes;
    }

    /// <summary>
    /// After a terminal agent state, keeps polling (wider chunks) until both
    /// stream offsets stop advancing so the final buffered output lands in the
    /// bounded preview. Best-effort and bounded: transport failures end the
    /// drain immediately (the full logs still archive via the agent upload).
    /// </summary>
    private async Task DrainRemainingOutputAsync(
        Guid hostId,
        Guid agentJobId,
        PollCursors cursors,
        BoundedOutputAccumulator stdoutAcc,
        BoundedOutputAccumulator stderrAcc,
        CancellationToken ct)
    {
        const int drainMaxBytes = 65_536;
        const int maxDrainRounds = 10;

        for (var round = 0; round < maxDrainRounds; round++)
        {
            AgentDetachedCommandResponse poll;
            try
            {
                poll = await _commandExecutor.PollDetachedScriptAsync(
                    hostId, agentJobId, cursors.StdoutOffset, cursors.StderrOffset,
                    maxBytes: drainMaxBytes, timeout: PollRpcTimeout, cancellationToken: ct);
            }
            catch (Exception ex) when (ex is TimeoutException or HttpRequestException or OperationCanceledException)
            {
                return;
            }

            if (poll.StdoutLines is { Count: > 0 })
            {
                foreach (var line in poll.StdoutLines)
                {
                    stdoutAcc.AppendLine(line);
                }
            }

            if (poll.StderrLines is { Count: > 0 })
            {
                foreach (var line in poll.StderrLines)
                {
                    stderrAcc.AppendLine(line);
                }
            }

            var nextStdout = Math.Max(cursors.StdoutOffset, poll.NextStdoutOffset);
            var nextStderr = Math.Max(cursors.StderrOffset, poll.NextStderrOffset);
            if (poll.StdoutBytes > 0) cursors.StdoutAgentBytes = poll.StdoutBytes;
            if (poll.StderrBytes > 0) cursors.StderrAgentBytes = poll.StderrBytes;

            var advanced = nextStdout != cursors.StdoutOffset || nextStderr != cursors.StderrOffset;
            cursors.StdoutOffset = nextStdout;
            cursors.StderrOffset = nextStderr;

            if (!advanced)
            {
                return;
            }
        }
    }

    // ------------------------------------------------------------------
    // Run convergence / recovery
    // ------------------------------------------------------------------

    private async Task ConvergeRunStatusAsync(ControlPlaneDbContext db, Guid runId)
    {
        var statuses = await db.ScriptRunHosts
            .AsNoTracking()
            .Where(h => h.ScriptRunId == runId)
            .Select(h => h.Status)
            .ToListAsync();

        var runStatus = await GetRunStatusAsync(db, runId);
        string final;
        if (runStatus == ScriptRunStatuses.Cancelled)
        {
            final = ScriptRunStatuses.Cancelled;
        }
        else
        {
            var succeeded = statuses.Count(s => s == ScriptRunHostStatuses.Succeeded);
            var failedLike = statuses.Count(s => s is ScriptRunHostStatuses.Failed
                or ScriptRunHostStatuses.TimedOut
                or ScriptRunHostStatuses.Offline
                or ScriptRunHostStatuses.AuthFailed
                or ScriptRunHostStatuses.Cancelled);

            if (succeeded == 0)
            {
                final = ScriptRunStatuses.Failed;
            }
            else if (failedLike > 0)
            {
                final = ScriptRunStatuses.CompletedWithErrors;
            }
            else
            {
                final = ScriptRunStatuses.Completed;
            }
        }

        await db.ScriptRuns
            .Where(r => r.Id == runId && r.Status != ScriptRunStatuses.Cancelled)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, final)
                .SetProperty(r => r.CompletedAt, DateTimeOffset.UtcNow));
    }

    private async Task ConvergeCrashedRunAsync(Guid runId, string error)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

            await db.ScriptRunHosts
                .Where(h => h.ScriptRunId == runId && h.Status == ScriptRunHostStatuses.Running)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(h => h.Status, ScriptRunHostStatuses.Failed)
                    .SetProperty(h => h.ErrorMessage, TruncateError($"Dispatcher crashed while this host was executing: {error}"))
                    .SetProperty(h => h.CompletedAt, DateTimeOffset.UtcNow));

            await db.ScriptRunHosts
                .Where(h => h.ScriptRunId == runId && h.Status == ScriptRunHostStatuses.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(h => h.Status, ScriptRunHostStatuses.Cancelled)
                    .SetProperty(h => h.ErrorMessage, TruncateError($"Run aborted: dispatcher crashed ({error})."))
                    .SetProperty(h => h.CompletedAt, DateTimeOffset.UtcNow));

            await db.ScriptRuns
                .Where(r => r.Id == runId && r.Status != ScriptRunStatuses.Cancelled)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, ScriptRunStatuses.Failed)
                    .SetProperty(r => r.CompletedAt, DateTimeOffset.UtcNow));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not converge crashed remediation run {RunId}.", runId);
        }
    }

    private async Task MarkPendingCancelledAsync(ControlPlaneDbContext db, Guid runId, string reason, CancellationToken ct)
    {
        await db.ScriptRunHosts
            .Where(h => h.ScriptRunId == runId && h.Status == ScriptRunHostStatuses.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(h => h.Status, ScriptRunHostStatuses.Cancelled)
                .SetProperty(h => h.ErrorMessage, reason)
                .SetProperty(h => h.CompletedAt, DateTimeOffset.UtcNow), ct);
    }

    private async Task SafeRecoverAsync()
    {
        try
        {
            await RecoverOrphanedRunsAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Remediation orphan recovery pass failed.");
        }
    }

    private async Task SweepLoopAsync(CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await Task.Delay(RecoverySweepInterval, ct);
                await RecoverOrphanedRunsAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                // The owning StopAsync already disposed the CTS (sweep stuck
                // past the 5s shutdown grace): stop sweeping quietly.
                return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Remediation recovery sweep iteration failed.");
            }
        }
    }

    /// <summary>
    /// Reclaims runs orphaned by pod crashes: any Approved/Running run whose
    /// run-level lease is missing or expired has no live owner (leases renew
    /// every 30s with a 2-minute TTL), so its Running host rows are converged
    /// to Failed and any still-Pending hosts are resumed locally (the lease
    /// guards against double processing across pods).
    /// </summary>
    internal async Task RecoverOrphanedRunsAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var staleRuns = await db.ScriptRuns
            .AsNoTracking()
            .Where(r => r.Status == ScriptRunStatuses.Approved || r.Status == ScriptRunStatuses.Running)
            .Select(r => new { r.Id, r.Status })
            .ToListAsync(ct);

        var now = DateTimeOffset.UtcNow;
        foreach (var stale in staleRuns)
        {
            if (_active.ContainsKey(stale.Id))
            {
                continue; // Hosted by this pod right now.
            }

            var leaseKey = RunLeaseKeyPrefix + stale.Id;
            var lease = await db.ClusterLeases
                .AsNoTracking()
                .FirstOrDefaultAsync(l => l.LeaseKey == leaseKey, ct);

            if (lease is not null && lease.ExpiresAt > now)
            {
                continue; // A live pod owns it (renewed within the TTL).
            }

            _logger.LogInformation(
                "Recovering remediation run {RunId} (status {Status}, lease {LeaseState}).",
                stale.Id, stale.Status, lease is null ? "missing" : "expired");

            // Every Running host row of an orphaned run is dead with its owner.
            await db.ScriptRunHosts
                .Where(h => h.ScriptRunId == stale.Id && h.Status == ScriptRunHostStatuses.Running)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(h => h.Status, ScriptRunHostStatuses.Failed)
                    .SetProperty(h => h.ErrorMessage, "Orphaned: the executing pod stopped renewing its lease (restart/crash). Use 'retry failed hosts' to re-run.")
                    .SetProperty(h => h.CompletedAt, DateTimeOffset.UtcNow), ct);

            var hasPending = await db.ScriptRunHosts
                .AnyAsync(h => h.ScriptRunId == stale.Id && h.Status == ScriptRunHostStatuses.Pending, ct);

            if (hasPending)
            {
                Enqueue(stale.Id);
            }
            else
            {
                // All hosts converged — just finalize the run verdict.
                await ConvergeRunStatusAsync(db, stale.Id);
            }
        }
    }

    // ------------------------------------------------------------------
    // Host status helpers (guarded writes)
    // ------------------------------------------------------------------

    private async Task SetHostTerminalAsync(
        ControlPlaneDbContext db,
        Guid runHostId,
        string status,
        DateTimeOffset startedAt,
        string? errorMessage = null,
        int? exitCode = null,
        DateTimeOffset? durationFrom = null)
    {
        var duration = durationFrom is { } from ? (long?)(DateTimeOffset.UtcNow - from).TotalMilliseconds : null;

        await db.ScriptRunHosts
            .Where(h => h.Id == runHostId && h.Status != ScriptRunHostStatuses.Cancelled)
            .ExecuteUpdateAsync(s => s
                .SetProperty(h => h.Status, status)
                .SetProperty(h => h.ExitCode, exitCode)
                .SetProperty(h => h.DurationMs, duration)
                .SetProperty(h => h.ErrorMessage, errorMessage)
                .SetProperty(h => h.CompletedAt, DateTimeOffset.UtcNow));
    }

    private async Task SafeSetHostStatusAsync(
        ControlPlaneDbContext db,
        Guid runHostId,
        string status,
        DateTimeOffset startedAt,
        string? errorMessage = null,
        DateTimeOffset? durationFrom = null)
    {
        try
        {
            await SetHostTerminalAsync(db, runHostId, status, startedAt, errorMessage, durationFrom: durationFrom);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not persist host status '{Status}' for run host {RunHostId}.", status, runHostId);
        }
    }

    private async Task TouchHostHeartbeatAsync(ControlPlaneDbContext db, Guid runHostId)
    {
        try
        {
            await db.ScriptRunHosts
                .Where(h => h.Id == runHostId && h.Status == ScriptRunHostStatuses.Running)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(h => h.LastHeartbeatAt, DateTimeOffset.UtcNow));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not refresh remediation heartbeat for run host {RunHostId}.", runHostId);
        }
    }

    private async Task<string?> GetRunStatusAsync(ControlPlaneDbContext db, Guid runId) =>
        await db.ScriptRuns
            .AsNoTracking()
            .Where(r => r.Id == runId)
            .Select(r => r.Status)
            .FirstOrDefaultAsync();

    private async Task TryCancelOnAgentAsync(Guid hostId, Guid agentJobId)
    {
        try
        {
            await _commandExecutor.CancelCommandAsync(hostId, agentJobId, CancelCommandName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CANCEL_COMMAND delivery failed for host {HostId} job {JobId}.", hostId, agentJobId);
        }
    }

    // ------------------------------------------------------------------
    // Lease helpers (dual-topology portable; own scope per acquisition)
    // ------------------------------------------------------------------

    /// <summary>
    /// Conditionally marks a host row Running — Pending -> Running ONLY
    /// (review blocker #3). Returns false when the row is no longer Pending,
    /// i.e. a concurrent CancelRunAsync (any pod) converged it to Cancelled
    /// while this task was passing its pre-dispatch checks: the caller MUST
    /// then NOT dispatch the script. An unguarded Pending -> Running overwrite
    /// would resurrect the cancelled row and orphan the script on the agent.
    /// </summary>
    internal static async Task<bool> TryMarkHostRunningAsync(
        ControlPlaneDbContext db,
        Guid runHostId,
        Guid agentJobId,
        DateTimeOffset startedAt,
        CancellationToken ct)
    {
        var marked = await db.ScriptRunHosts
            .Where(h => h.Id == runHostId && h.Status == ScriptRunHostStatuses.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(h => h.Status, ScriptRunHostStatuses.Running)
                .SetProperty(h => h.AgentJobId, agentJobId)
                .SetProperty(h => h.StartedAt, startedAt)
                .SetProperty(h => h.LastHeartbeatAt, startedAt), ct);

        return marked > 0;
    }

    /// <summary>
    /// Claims <paramref name="leaseKey"/> when free/expired or renews it when
    /// already held by <paramref name="holderIdentifier"/>. Returns false when
    /// another holder owns a live lease. Mirrors
    /// SecurityAuditService.TryAcquireOrRenewScanLeaseAsync: PostgreSQL takes a
    /// single atomic conditional UPDATE; SQLite compares expiry in memory
    /// (DateTimeOffset column-vs-parameter comparisons are not translatable),
    /// and a lost insert race detaches ONLY the staged lease row.
    /// </summary>
    internal static async Task<bool> TryAcquireOrRenewLeaseAsync(
        ControlPlaneDbContext db,
        string leaseKey,
        string holderIdentifier,
        TimeSpan ttl,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.Add(ttl);
        ClusterLease? stagedLease = null;

        if (db.Database.IsNpgsql())
        {
            var updated = await db.ClusterLeases
                .Where(l => l.LeaseKey == leaseKey &&
                            (l.ExpiresAt <= now || l.HolderIdentifier == holderIdentifier))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(l => l.HolderIdentifier, holderIdentifier)
                    .SetProperty(l => l.AcquiredAt, now)
                    .SetProperty(l => l.ExpiresAt, expiresAt), ct);

            if (updated > 0)
            {
                return true;
            }

            var exists = await db.ClusterLeases
                .AsNoTracking()
                .AnyAsync(l => l.LeaseKey == leaseKey, ct);
            if (exists)
            {
                return false;
            }

            stagedLease = new ClusterLease
            {
                LeaseKey = leaseKey,
                HolderIdentifier = holderIdentifier,
                AcquiredAt = now,
                ExpiresAt = expiresAt,
            };
            db.ClusterLeases.Add(stagedLease);
        }
        else
        {
            var lease = await db.ClusterLeases
                .FirstOrDefaultAsync(l => l.LeaseKey == leaseKey, ct);

            if (lease is not null && lease.ExpiresAt > now &&
                !string.Equals(lease.HolderIdentifier, holderIdentifier, StringComparison.Ordinal))
            {
                return false;
            }

            if (lease is null)
            {
                lease = new ClusterLease { LeaseKey = leaseKey };
                db.ClusterLeases.Add(lease);
            }

            lease.HolderIdentifier = holderIdentifier;
            lease.AcquiredAt = now;
            lease.ExpiresAt = expiresAt;
            stagedLease = lease;
        }

        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            // Lost the insert race: detach ONLY the staged lease row (never
            // ChangeTracker.Clear()).
            if (stagedLease is not null)
            {
                db.Entry(stagedLease).State = EntityState.Detached;
            }

            return false;
        }
    }

    private async Task ReleaseLeaseAsync(string leaseKey, string holderIdentifier)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            await db.ClusterLeases
                .Where(l => l.LeaseKey == leaseKey && l.HolderIdentifier == holderIdentifier)
                .ExecuteDeleteAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not release lease {LeaseKey} (TTL expiry is the fallback).", leaseKey);
        }
    }

    /// <summary>
    /// Renews <paramref name="leaseKey"/> every <see cref="LeaseRenewInterval"/>
    /// using the SAME holder that acquired it (process-scoped for run-ownership
    /// leases, per-run for per-host leases) — renewing under a different holder
    /// would fail against the live lease and let it expire mid-execution.
    /// </summary>
    private async Task RenewLeaseLoopAsync(string leaseKey, string holderIdentifier, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await Task.Delay(LeaseRenewInterval, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
                await TryAcquireOrRenewLeaseAsync(db, leaseKey, holderIdentifier, LeaseTtl, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // Transient DB hiccup: keep the loop alive; the TTL expiry is
                // the fallback if renewals stop entirely.
                _logger.LogDebug(ex, "Lease renewal for {LeaseKey} failed; retrying.", leaseKey);
            }
        }
    }

    internal static string? TruncateError(string? value) =>
        string.IsNullOrEmpty(value) ? null : value.Length <= 2000 ? value : value[..2000];
}