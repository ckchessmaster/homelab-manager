using System.Collections.Concurrent;
using System.Globalization;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// Lifecycle states of an SBOM collection attempt, persisted on Host.Agent
/// (LastSbomCollectStatus) so the Host SBOMs UI and scheduled-scan diagnostics
/// can surface failures instead of silently showing 'None'.
/// </summary>
public static class SbomCollectStatuses
{
    public const string Collecting = "Collecting";
    public const string Succeeded = "Succeeded";
    public const string Failed = "Failed";

    /// <summary>
    /// Operator-initiated cancellation (single host or fleet-wide). The column is
    /// already HasMaxLength(32), so this state requires no database migration.
    /// </summary>
    public const string Cancelled = "Cancelled";
}

public interface ISbomCollectionDispatcher
{
    /// <summary>
    /// Dispatches the agent-side 'collect_sbom' command for a host, recording the
    /// attempt as 'Collecting' and later resolving it to 'Succeeded'/'Failed'/'Cancelled'
    /// with a truncated error message. Concurrent dispatches for the same host are
    /// deduplicated; returns false when one is already in flight or queued.
    /// Dispatches beyond the configured fleet concurrency
    /// (<see cref="SecurityAuditSettings.SbomMaxConcurrentCollections"/>, default
    /// <see cref="SbomCollectionDispatcher.MaxConcurrentCollections"/>) are QUEUED
    /// behind the dispatch gate (never rejected for concurrency reasons).
    /// </summary>
    /// <param name="options">
    /// Optional per-dispatch overrides for the chunked collector (targeted
    /// roots/chunk ids, per-chunk timeout, chunk concurrency, user-dir split,
    /// Tier 1 inventory). Null keeps the legacy full-host behavior.
    /// </param>
    bool TryDispatch(Guid hostId, string hostname, string trigger, SbomCollectOptions? options = null);

    /// <summary>
    /// Cancels the in-progress or queued SBOM collection for one host: aborts the
    /// local task (if hosted by this instance), persists 'Cancelled', and best-effort
    /// routes a CANCEL_COMMAND to the agent (cross-replica safe via the agent message
    /// bus). Returns false when no collection is in progress/queued for the host.
    /// </summary>
    Task<bool> CancelAsync(Guid hostId, CancellationToken ct = default);

    /// <summary>
    /// Cancels every in-progress/queued SBOM collection (union of locally in-flight
    /// hosts and hosts whose persisted status is 'Collecting'); returns the number
    /// of hosts canceled.
    /// </summary>
    Task<int> CancelAllAsync(CancellationToken ct = default);
}

/// <summary>
/// Shared fire-and-forget SBOM collection dispatcher used by the on-demand
/// endpoint (POST /api/v1/security/sboms/{hostId}/collect), the fleet-wide
/// collect-all endpoint, the scheduled HostVulnerabilityScanner refresh path,
/// and the cancel endpoints (POST /api/v1/security/sboms/{hostId}/cancel,
/// POST /api/v1/security/sboms/cancel-all).
/// Replaces the previous duplicated Task.Run blocks that only logged at
/// Information level and left no trace of failed attempts for the UI.
///
/// The background task creates a FRESH DI scope per database write (the request
/// scope's DbContext would be disposed by the time the agent responds) and bounds
/// each running collection with a timeout derived from the global
/// <see cref="SecurityAuditSettings.SbomScanTimeoutMinutes"/> setting plus fixed
/// headroom (cold-cache syft download + upload retries), and forwards the merged
/// operator-configured excludes (global <see cref="SecurityAuditSettings.SbomExtraExcludes"/>
/// + per-host patterns) as '--exclude' args. Both settings are read AFTER the
/// dispatch gate is acquired, so queued hosts always pick up the latest tweaks.
///
/// Concurrency is bounded by a dispatch gate (<see cref="MaxConcurrentCollections"/>)
/// that is DECOUPLED from the SBOM upload throttle
/// (<see cref="HostSbomEndpoints.UploadThrottleConcurrency"/>): the agent's
/// two-phase collector buffers to a temp file and uploads only after the syft
/// scan completes, so a scan never reserves an upload slot. The gate exists to
/// keep at most N concurrent syft scans hammering the shared hypervisors'
/// CPU/IO, while the upload throttle separately bounds concurrent decompression
/// memory on the 1Gi API pods. Collections beyond the gate capacity are queued
/// here (per-host deduplication still applies) and run in waves as slots free up.
///
/// Cancellation is multi-replica safe: a cancel landing on a pod that does not
/// host the task still flips the persisted status to 'Cancelled' and routes a
/// CANCEL_COMMAND to the agent via AgentConnectionManager (which forwards across
/// pods through the agent message bus); queued hosts re-check their persisted
/// status after acquiring the dispatch gate and skip starting if a peer already
/// canceled them.
///
/// Liveness heartbeat: while an entry is in flight (QUEUED at the dispatch gate
/// or RUNNING), the dispatcher refreshes Host.Agent.LastSbomCollectAttemptAt
/// every <see cref="CollectionHeartbeatInterval"/> — and again immediately on
/// gate acquisition — so the age-based reaper
/// (SecurityAuditService.ReapStaleAdhocJobsAndSbomStatusesAsync) measures time
/// since the LAST LIVENESS SIGNAL, not time since dispatch. A wave-2 host still
/// actively running past the reaper cutoff, or a wave-3+ host legitimately queued
/// behind stalled peers, is never prematurely flipped to 'Failed' (which the
/// post-gate status guard would then silently skip); a collection orphaned by a
/// pod crash stops heartbeating and is reaped after the cutoff as before.
/// </summary>
public class SbomCollectionDispatcher : ISbomCollectionDispatcher
{
    /// <summary>
    /// Headroom added on top of the configured scan timeout for cold-cache syft
    /// download (2m) + upload retries (1m+ with backoff).
    /// </summary>
    internal static readonly TimeSpan CollectionHeadroom = TimeSpan.FromMinutes(4);

    /// <summary>
    /// Interval between liveness heartbeats that refresh
    /// <c>Host.Agent.LastSbomCollectAttemptAt</c> while a collection is queued or
    /// running. Must stay well below the reaper's minimum age cutoff
    /// (max(StaleRunTimeoutMinutes, SbomScanTimeoutMinutes floor 1 + 4m headroom)
    /// = 5m), so a live dispatcher task is never mistaken for an orphan.
    /// </summary>
    internal static readonly TimeSpan CollectionHeartbeatInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Per-instance heartbeat interval override (tests shorten it to exercise the
    /// loop quickly); defaults to <see cref="CollectionHeartbeatInterval"/>.
    /// </summary>
    internal TimeSpan HeartbeatInterval { get; init; } = CollectionHeartbeatInterval;

    /// <summary>
    /// Per-instance dispatcher wall-clock deadline override (tests shorten it to
    /// exercise the timeout-cancellation path quickly); null (the production
    /// default) uses <see cref="BuildCommandBudget"/>'s DispatcherTimeout.
    /// </summary>
    internal TimeSpan? DispatcherDeadlineOverride { get; init; }

    /// <summary>
    /// Computes the effective SBOM collection budget from the configured
    /// <see cref="SecurityAuditSettings.SbomScanTimeoutMinutes"/> value.
    ///
    /// UNCAPPED timeout semantics: 0 = unlimited (null ScanTimeout/
    /// DispatcherTimeout — the dispatcher CTS carries ONLY the operator-cancel
    /// token; PR #36's 60s liveness heartbeat + StaleRunTimeoutMinutes remain the
    /// dead-pod detector), any integer >= 1 is accepted with NO upper cap, and
    /// negative values fall back to the default. A per-dispatch
    /// <see cref="SbomCollectOptions.PerChunkTimeoutMinutes"/> override (>= 0)
    /// replaces the agent-side '--timeout-seconds' value; the dispatcher wall-clock
    /// deadline is dropped whenever either the global or the effective per-chunk
    /// budget is unlimited, so a legitimate multi-hour uncapped run is never
    /// killed by a stale budget.
    ///
    /// CHUNKED vs LEGACY deadline contract: when <paramref name="runId"/> is
    /// provided the run is CHUNKED — the agent enforces '--timeout-seconds'
    /// PER CHUNK, so the dispatcher must NOT impose a whole-run wall-clock
    /// deadline (DispatcherTimeout = null): a single chunk's timeout window
    /// says nothing about the total multi-chunk run, and a stale whole-run
    /// budget would kill healthy multi-chunk hosts mid-run. Chunked-run
    /// liveness is enforced by the 60s heartbeat + StaleRunTimeoutMinutes
    /// orphan reaper + explicit operator cancel instead. Legacy non-chunked
    /// calls (runId == null) keep the (scanTimeout, scanTimeout +
    /// CollectionHeadroom) whole-run contract.
    ///
    /// Builds the agent-side '--timeout-seconds' args, repeatable
    /// '--exclude &lt;pattern&gt;' args for the merged operator-configured excludes
    /// (global + per-host, already validated/deduplicated by the caller), and —
    /// when <paramref name="options"/> is provided — the chunked-collector args
    /// ('--run-id', '--chunk-concurrency', repeatable '--root'/'--chunk-id',
    /// '--split-user-dirs', '--include-tier1'). Older agents ignore unknown args
    /// and keep their compiled-in excludes/timeout (backward compatible wire).
    /// </summary>
    internal static (TimeSpan? ScanTimeout, TimeSpan? DispatcherTimeout, string[] Args) BuildCommandBudget(
        int configuredMinutes,
        IEnumerable<string>? extraExcludes = null,
        SbomCollectOptions? options = null,
        Guid? runId = null)
    {
        // Normalize the global budget: negative -> default; 0 -> unlimited; >= 1 uncapped.
        var minutes = configuredMinutes < 0
            ? SecurityAuditSettings.DefaultSbomScanTimeoutMinutes
            : configuredMinutes;

        // A per-dispatch per-chunk override (>= 0) wins for the agent-side budget.
        if (options?.PerChunkTimeoutMinutes is { } overrideMinutes && overrideMinutes >= 0)
        {
            minutes = overrideMinutes;
        }

        var unlimited = minutes == 0;
        var args = new List<string>
        {
            "--timeout-seconds",
            (unlimited ? 0L : (long)minutes * 60L).ToString(CultureInfo.InvariantCulture),
        };

        foreach (var pattern in extraExcludes ?? Enumerable.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }
            args.Add("--exclude");
            args.Add(pattern);
        }

        if (runId is not null)
        {
            args.Add("--run-id");
            args.Add(runId.Value.ToString("D"));
        }

        if (options is not null)
        {
            if (options.ChunkConcurrency is { } chunkConcurrency && chunkConcurrency >= 1)
            {
                args.Add("--chunk-concurrency");
                args.Add(chunkConcurrency.ToString(CultureInfo.InvariantCulture));
            }

            foreach (var root in options.Roots ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    continue;
                }
                args.Add("--root");
                args.Add(root);
            }

            foreach (var chunkId in options.ChunkIds ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(chunkId))
                {
                    continue;
                }
                args.Add("--chunk-id");
                args.Add(chunkId);
            }

            if (options.SplitUserDirs == true)
            {
                args.Add("--split-user-dirs");
            }

            if (options.IncludeTier1Inventory == true)
            {
                args.Add("--include-tier1");
            }
        }

        if (unlimited)
        {
            // No wall-clock deadline anywhere: cancellation comes solely from the
            // operator (entry.Cts) and dead pods from the heartbeat reaper.
            return (null, null, args.ToArray());
        }

        // TimeSpan.FromMinutes overflows (ArgumentOutOfRangeException) beyond
        // ~1.5e11 minutes; int.MaxValue minutes (~2.1e9) is representable but
        // the +headroom sum and downstream TimeSpan arithmetic get uncomfortably
        // close to TimeSpan.MaxValue. Clamp to a decade-scale ceiling (still far
        // beyond any legitimate scan) so no configured value can throw.
        var safeMinutes = Math.Min(minutes, MaxSafeScanTimeoutMinutes);
        var scanTimeout = TimeSpan.FromMinutes(safeMinutes);

        // Chunked runs enforce '--timeout-seconds' PER CHUNK on the agent; a
        // single whole-run wall-clock deadline on the dispatcher would kill
        // healthy multi-chunk hosts mid-run (observed live: multi-chunk Windows
        // runs aborted at scanTimeout + headroom while chunks were still
        // uploading). Rely on the 60s liveness heartbeat + reaper and operator
        // cancel for chunked runs; legacy non-chunked calls keep the whole-run
        // deadline.
        var dispatcherTimeout = runId is not null ? (TimeSpan?)null : scanTimeout + CollectionHeadroom;
        return (scanTimeout, dispatcherTimeout, args.ToArray());
    }

    /// <summary>
    /// Ceiling applied when CONVERTING minutes to a TimeSpan (~68 years): the
    /// configured budget stays semantically uncapped (any int >= 1 is accepted),
    /// but TimeSpan.FromMinutes(minutes) can never overflow for extreme values.
    /// </summary>
    internal const int MaxSafeScanTimeoutMinutes = 35_791_393;

    /// <summary>
    /// DEFAULT fleet-wide number of agent-side syft scans running simultaneously.
    /// The live gate is a <see cref="DynamicConcurrencyGate"/> resized at runtime
    /// from <see cref="SecurityAuditSettings.SbomMaxConcurrentCollections"/>
    /// (minimum 1); this constant is the initial/default capacity only.
    /// Decoupled from <see cref="HostSbomEndpoints.UploadThrottleConcurrency"/> because
    /// the two-phase collector buffers to a temp file before uploading; scans no longer
    /// hold upload slots open, so concurrent scans prevent a stalled host from
    /// monopolizing the queue while upload decompression stays capped at 2 to
    /// protect the 1Gi API pod memory limit.
    /// </summary>
    internal const int MaxConcurrentCollections = SecurityAuditSettings.DefaultSbomMaxConcurrentCollections;

    /// <summary>
    /// Sentinel in the agent's completion error that marks an operator-initiated
    /// cancellation (the agent emits "Process error: SBOM collection cancelled by
    /// operator"). Used to converge late agent frames to 'Cancelled' instead of
    /// overwriting an operator cancel with 'Failed'.
    /// </summary>
    internal const string CancelErrorMarker = "cancelled by operator";

    private const int MaxErrorLength = 512;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IAgentCommandExecutor _commandExecutor;
    private readonly ILogger<SbomCollectionDispatcher> _logger;
    private readonly AgentConnectionManager? _connectionManager;

    private readonly ConcurrentDictionary<Guid, ActiveCollection> _inFlight = new();

    /// <summary>
    /// Bounds concurrent running collections to the CONFIGURED fleet concurrency
    /// (<see cref="SecurityAuditSettings.SbomMaxConcurrentCollections"/>, default
    /// <see cref="MaxConcurrentCollections"/>); excess dispatches wait here. The
    /// gate is resizable at runtime (SetLimit on every RunAsync start) so operator
    /// tweaks apply without an API restart. Queued waits are cancelable: canceling
    /// a queued host unblocks its gate wait immediately.
    /// </summary>
    private readonly DynamicConcurrencyGate _dispatchGate = new(MaxConcurrentCollections);

    public SbomCollectionDispatcher(
        IServiceScopeFactory scopeFactory,
        IAgentCommandExecutor commandExecutor,
        ILogger<SbomCollectionDispatcher> logger,
        AgentConnectionManager? connectionManager = null)
    {
        _scopeFactory = scopeFactory;
        _commandExecutor = commandExecutor;
        _logger = logger;
        _connectionManager = connectionManager;
    }

    /// <summary>
    /// One in-flight (running or queued) collection for a host, with its own
    /// cancellation source so <see cref="CancelAsync"/> can abort queued gate waits
    /// and running agent commands without touching other hosts.
    /// </summary>
    private sealed class ActiveCollection
    {
        public Guid JobId { get; } = Guid.NewGuid();
        public CancellationTokenSource Cts { get; } = new();

        private int _cancelRequested;

        public int CancelRequested => Volatile.Read(ref _cancelRequested);

        public void RequestCancel() => Interlocked.Exchange(ref _cancelRequested, 1);
    }

    /// <summary>
    /// True when an agent completion error carries the operator-cancel sentinel —
    /// the collection was canceled, not failed.
    /// </summary>
    internal static bool IsCancelError(string? error) =>
        error?.Contains(CancelErrorMarker, StringComparison.OrdinalIgnoreCase) == true;

    public bool TryDispatch(Guid hostId, string hostname, string trigger, SbomCollectOptions? options = null)
    {
        if (!_inFlight.TryAdd(hostId, new ActiveCollection()))
        {
            _logger.LogDebug("SBOM collection for {Hostname} ({Trigger}) already in flight; skipping duplicate dispatch.", hostname, trigger);
            return false;
        }

        _ = Task.Run(() => RunAsync(hostId, hostname, trigger, options));
        return true;
    }

    private async Task RunAsync(Guid hostId, string hostname, string trigger, SbomCollectOptions? options = null)
    {
        var entry = _inFlight.TryGetValue(hostId, out var existing) ? existing : new ActiveCollection();
        // Default budget until the configured timeout is loaded after gate
        // acquisition; only the timeout-catch path can observe this fallback
        // (the timeout CTS is created after the gate, so a cancel landing during
        // the gate wait always carries CancelRequested=1 and takes the other
        // branch). Nullable: null = no wall-clock deadline (unlimited timeout).
        TimeSpan? dispatcherTimeout = BuildCommandBudget(SecurityAuditSettings.DefaultSbomScanTimeoutMinutes).DispatcherTimeout;

        // Chunked-run id echoed to the agent (--run-id) and stamped on the host row
        // so per-chunk uploads from different runs never interleave.
        var runId = options?.RunId ?? Guid.NewGuid();

        // Liveness heartbeat: refresh LastSbomCollectAttemptAt while this entry is
        // in flight (queued at the gate OR running) so the age-based reaper never
        // mistakes an actively hosted collection for an orphan — including hosts
        // that queue behind stalled peers for longer than the reaper cutoff.
        using var heartbeatCts = new CancellationTokenSource();
        var heartbeatTask = HeartbeatLoopAsync(hostId, heartbeatCts.Token);
        try
        {
            // Record 'Collecting' BEFORE queueing on the dispatch gate so the UI
            // (and per-host deduplication) sees every dispatched host immediately,
            // even while it waits for a concurrency slot. The heartbeat keeps this
            // stamp fresh from here until the collection converges.
            await UpdateStatusAsync(hostId, SbomCollectStatuses.Collecting, error: null);
            await StampRunIdAsync(hostId, runId);

            // Resize the fleet gate from the CURRENT configured concurrency before
            // queueing, so operator tweaks (raise OR lower) apply without restart.
            // A transient DB hiccup must never block dispatch: keep the previous limit.
            try
            {
                using var limitScope = _scopeFactory.CreateScope();
                var limitDb = limitScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
                var limitSettings = await SecurityAuditService.LoadSettingsAsync(limitDb, CancellationToken.None);
                _dispatchGate.SetLimit(limitSettings.SbomMaxConcurrentCollections);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not load fleet SBOM concurrency for {Hostname}; keeping gate limit {Limit}.", hostname, _dispatchGate.Limit);
            }

            // Queued hosts unblock immediately when canceled (the gate wait is
            // bound to this collection's cancellation token).
            var gateSlot = await _dispatchGate.WaitAsync(entry.Cts.Token);
            try
            {
                // Refresh the liveness stamp the moment the gate is acquired: the
                // queued wait may have outlasted the initial stamp, and the reaper
                // must see this host as live for its entire RUNNING phase too.
                await TouchAttemptAtAsync(hostId);

                // Cross-replica queued-cancel guard: a peer replica may have
                // flipped this host to 'Cancelled' (or resolved it another way)
                // while it sat in the queue. Re-check the persisted status and
                // skip dispatching collect_sbom when it is no longer 'Collecting'.
                var current = await ReadStatusAsync(hostId);
                if (current != null && current != SbomCollectStatuses.Collecting)
                {
                    _logger.LogInformation(
                        "SBOM collection for {Hostname} ({Trigger}) skipped: status changed to {Status} while queued (cross-replica cancel?).",
                        hostname, trigger, current);
                    return;
                }

                // Same-replica cancel guard: CancelAsync sets this flag SYNCHRONOUSLY
                // (before its status persist commits), so a cancel that landed after
                // this host passed its gate wait is observed here even when the
                // persisted-status guard above raced the write. Converge without
                // dispatching a command the cancel will immediately kill anyway
                // (CancelAsync's own persist already records 'Cancelled').
                if (entry.CancelRequested == 1)
                {
                    _logger.LogInformation(
                        "SBOM collection for {Hostname} ({Trigger}) skipped: cancel requested while acquiring the dispatch gate.",
                        hostname, trigger);
                    return;
                }

                // Read the timeout + exclude + chunking settings AFTER acquiring the
                // gate so queued hosts pick up any tweak made while they were waiting.
                // A transient DB hiccup must never block dispatch: fall back to the
                // defaults (the agent keeps its compiled-in excludes).
                var collection = await ReadCollectionSettingsAsync(hostId);
                var (configuredMinutes, extraExcludes, chunkConcurrency, splitUserDirs) = collection;

                // Merge per-dispatch overrides with the persisted settings: an
                // explicit option wins; otherwise the GLOBAL setting applies. The
                // global SbomPerHostChunkConcurrency / SbomSplitUserDirs are
                // forwarded even when the dispatch carries no options (collect-all,
                // scheduled, and body-less single-host runs) — otherwise the global
                // settings would be silently ignored for every non-targeted run.
                // Older agents ignore unknown args (backward-compatible wire).
                var effectiveOptions = (options ?? new SbomCollectOptions()) with
                {
                    ChunkConcurrency = options?.ChunkConcurrency ?? Math.Max(1, chunkConcurrency),
                    SplitUserDirs = options?.SplitUserDirs ?? splitUserDirs,
                };
                var budget = BuildCommandBudget(configuredMinutes, extraExcludes, effectiveOptions, runId);
                dispatcherTimeout = DispatcherDeadlineOverride ?? budget.DispatcherTimeout;

                // No-deadline CTS when the effective budget is unlimited (timeout 0)
                // OR the run is chunked (DispatcherTimeout = null — the agent
                // enforces --timeout-seconds per chunk): the command is then
                // cancelled ONLY by the operator (entry.Cts), and dead pods are
                // reaped via the PR #36 heartbeat staleness window. Built from the
                // OVERRIDES-AWARE dispatcherTimeout so the test hook can exercise
                // the timeout-cancellation path with a short deadline.
                using var timeoutCts = dispatcherTimeout is { } deadline
                    ? new CancellationTokenSource(deadline)
                    : null;
                using var linkedCts = timeoutCts is null
                    ? CancellationTokenSource.CreateLinkedTokenSource(entry.Cts.Token)
                    : CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, entry.Cts.Token);
                var result = await _commandExecutor.ExecuteCommandAsync(
                    hostId, entry.JobId, "collect_sbom", budget.Args, linkedCts.Token);

                var error = result.Success ? null : result.ErrorMessage ?? $"exit code {result.ExitCode}";
                if (entry.CancelRequested == 1 || IsCancelError(error))
                {
                    // Operator cancel wins over the agent's late frame (which may
                    // report success after the cancel, or the cancel sentinel).
                    await UpdateStatusAsync(hostId, SbomCollectStatuses.Cancelled, error: null);
                    _logger.LogInformation("SBOM collection for {Hostname} ({Trigger}) canceled by operator.", hostname, trigger);
                }
                else if (result.Success)
                {
                    // The agent's gzipped upload may land just before or just after the
                    // completion frame; the upload endpoint also marks success, so this
                    // is idempotent convergence rather than a race.
                    //
                    // skipIfCancelled: a peer replica may have persisted 'Cancelled'
                    // (cross-replica cancel) while this replica was finishing the
                    // command — a late agent success frame must NEVER overwrite that
                    // terminal verdict (the same-replica case is already guarded by
                    // the CancelRequested check above).
                    //
                    // Checked BEFORE the deadline branch below: an agent that
                    // completed right as the wall-clock deadline fired still
                    // succeeded — a late CTS tick must not mask a real success.
                    await UpdateStatusAsync(hostId, SbomCollectStatuses.Succeeded, error: null, skipIfCancelled: true);
                    _logger.LogInformation("SBOM collection for {Hostname} ({Trigger}) completed.", hostname, trigger);
                }
                else if (timeoutCts?.IsCancellationRequested == true)
                {
                    // The dispatcher wall-clock deadline fired. The real
                    // AgentCommandExecutor swallows the OperationCanceledException
                    // and returns AgentCommandResult(false, -1, "Command execution
                    // was canceled or timed out."), so the exact timeout duration
                    // would otherwise be lost here — and the agent would keep
                    // scanning/uploading orphaned past the deadline. Route a
                    // best-effort CANCEL_COMMAND and persist the precise
                    // timeout diagnostic instead of the generic executor message.
                    await TrySendCancelCommandAsync(hostId, entry.JobId);
                    var message = dispatcherTimeout is { } timeoutBudget
                        ? $"SBOM collection timed out after {timeoutBudget.TotalMinutes:0} minutes."
                        : "SBOM collection timed out.";
                    _logger.LogWarning("SBOM collection for {Hostname} ({Trigger}) timed out after {Timeout} minutes.",
                        hostname, trigger, dispatcherTimeout?.TotalMinutes);
                    await UpdateStatusAsync(hostId, SbomCollectStatuses.Failed, message, skipIfCancelled: true);
                }
                else
                {
                    // Typical causes: syft not installed AND auto-install failed (no
                    // egress to the API), scan timeout, or upload rejected.
                    _logger.LogWarning("SBOM collection for {Hostname} ({Trigger}) did not complete: {Error}",
                        hostname, trigger, error);
                    await UpdateStatusAsync(hostId, SbomCollectStatuses.Failed, error, skipIfCancelled: true);
                }
            }
            finally
            {
                gateSlot.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            if (entry.CancelRequested == 1)
            {
                // CancelAsync aborted the gate wait or the running command; the
                // cancel endpoint (possibly another replica) already persisted
                // 'Cancelled' — converge idempotently and never write 'Failed'.
                _logger.LogInformation("SBOM collection for {Hostname} ({Trigger}) canceled by operator.", hostname, trigger);
                await UpdateStatusAsync(hostId, SbomCollectStatuses.Cancelled, error: null);
            }
            else
            {
                // Best-effort: stop the agent so it does not keep scanning/
                // uploading after the dispatcher gave up. Custom/test executors
                // may throw OperationCanceledException directly instead of
                // returning the real executor's swallowed-cancel result (which
                // is handled in the post-execute timeout branch above).
                await TrySendCancelCommandAsync(hostId, entry.JobId);
                _logger.LogWarning("SBOM collection for {Hostname} ({Trigger}) timed out after {Timeout}.",
                    hostname, trigger, dispatcherTimeout?.TotalMinutes);
                await UpdateStatusAsync(hostId, SbomCollectStatuses.Failed,
                    dispatcherTimeout is { } budget
                        ? $"SBOM collection timed out after {budget.TotalMinutes:0} minutes."
                        : "SBOM collection was cancelled without an operator cancel flag.", skipIfCancelled: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SBOM collection dispatch failed for {Hostname} ({Trigger}).", hostname, trigger);
            await UpdateStatusAsync(hostId, SbomCollectStatuses.Failed, ex.Message, skipIfCancelled: true);
        }
        finally
        {
            // Remove the entry FIRST (unchanged convergence window: a re-dispatch
            // must not wait on heartbeat teardown), then stop the heartbeat so the
            // stamp freezes once the collection converges and the reaper's age
            // check stays meaningful for genuine orphans. The heartbeat only
            // touches rows still 'Collecting', so any in-flight tick that races
            // the terminal write is a harmless no-op either way.
            _inFlight.TryRemove(hostId, out _);
            entry.Cts.Dispose();

            heartbeatCts.Cancel();
            try
            {
                await heartbeatTask;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "SBOM collection heartbeat task for {HostId} ended unexpectedly.", hostId);
            }
        }
    }

    /// <summary>
    /// Best-effort CANCEL_COMMAND for a TIMED-OUT collection: stops the agent's
    /// scan/upload instead of letting it run orphaned after the dispatcher gave
    /// up (observed live: chunk uploads continuing minutes past the deadline).
    /// Uses <see cref="CancellationToken.None"/> so the send is not immediately
    /// cancelled by the fired timeout source; failures are logged, never
    /// propagated (the persisted 'Failed' state already unblocks the UI).
    /// </summary>
    private async Task TrySendCancelCommandAsync(Guid hostId, Guid jobId)
    {
        if (_connectionManager is null)
        {
            return;
        }

        try
        {
            var sent = await _connectionManager.SendCommandAsync(hostId, new AgentCommandEnvelope
            {
                Type = "CANCEL_COMMAND",
                JobId = jobId,
                Command = "collect_sbom",
            }, CancellationToken.None);
            if (!sent)
            {
                _logger.LogWarning(
                    "CANCEL_COMMAND for timed-out SBOM collection of host {HostId} was not delivered (agent offline on all pods); status still converged to Failed.",
                    hostId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to route CANCEL_COMMAND for timed-out SBOM collection of host {HostId}; status still converged to Failed.", hostId);
        }
    }

    /// <summary>
    /// Liveness heartbeat loop: every <see cref="HeartbeatInterval"/>, refreshes
    /// <c>LastSbomCollectAttemptAt</c> (via <see cref="TouchAttemptAtAsync"/>) for
    /// as long as this collection is queued/running. Runs until the caller cancels
    /// <paramref name="ct"/> in the RunAsync finally block — so a pod crash ends
    /// the heartbeat with the pod, which is exactly what lets the age-based reaper
    /// converge orphaned 'Collecting' rows.
    /// </summary>
    private async Task HeartbeatLoopAsync(Guid hostId, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await Task.Delay(HeartbeatInterval, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await TouchAttemptAtAsync(hostId);
            }
            catch (Exception ex)
            {
                // Transient DB hiccup: keep the loop alive and retry next tick —
                // a single failed heartbeat must never kill the collection.
                _logger.LogDebug(ex, "SBOM collection heartbeat for {HostId} failed; retrying on the next tick.", hostId);
            }
        }
    }

    /// <summary>
    /// Refreshes <c>Host.Agent.LastSbomCollectAttemptAt</c> as a single atomic
    /// UPDATE (ExecuteUpdateAsync — portable across PostgreSQL and SQLite, and
    /// owned-reference friendly) and ONLY while the persisted status is still
    /// 'Collecting': terminal ('Succeeded'/'Failed'/'Cancelled') rows are never
    /// touched, so a late heartbeat can never resurrect or restamp a converged
    /// collection. Diagnostics-only path: failures are logged, never propagated.
    /// </summary>
    private async Task TouchAttemptAtAsync(Guid hostId)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            await db.Hosts
                .Where(h => h.Id == hostId && h.Agent.LastSbomCollectStatus == SbomCollectStatuses.Collecting)
                .ExecuteUpdateAsync(s => s.SetProperty(
                    h => h.Agent.LastSbomCollectAttemptAt,
                    DateTimeOffset.UtcNow));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not persist SBOM collection heartbeat for host {HostId}.", hostId);
        }
    }

    public async Task<bool> CancelAsync(Guid hostId, CancellationToken ct = default)
    {
        // 1) Abort the local task (if this instance hosts it): marks the cancel
        //    intent first (so the background task converges to 'Cancelled'), then
        //    cancels the gate wait / agent command.
        var jobId = Guid.Empty;
        var hadLocalEntry = false;
        if (_inFlight.TryGetValue(hostId, out var entry))
        {
            hadLocalEntry = true;
            jobId = entry.JobId;
            entry.RequestCancel();
            try
            {
                entry.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The background task finished and disposed the CTS between lookup
                // and cancel: nothing left to abort locally.
            }
        }

        // 2) Persist 'Cancelled' — but only when something was actually in progress
        //    or queued for this host (locally, or on any replica per the DB status).
        var status = await UpdateCancelledAsync(hostId, hadLocalEntry, ct);
        if (!status)
        {
            return false;
        }

        // 3) Best-effort agent-side cancellation: kills the running syft process
        //    and temp file on the host and aborts upload retries. Routed through
        //    AgentConnectionManager, which forwards to the pod holding the
        //    WebSocket via the agent message bus (multi-replica safe). A zero GUID
        //    jobId means "no local entry" — agents treat it as the collect_sbom
        //    wildcard. Send failures are logged but never fail the request: the
        //    persisted 'Cancelled' state already unblocks the UI.
        if (_connectionManager is not null)
        {
            try
            {
                var sent = await _connectionManager.SendCommandAsync(hostId, new AgentCommandEnvelope
                {
                    Type = "CANCEL_COMMAND",
                    JobId = jobId,
                    Command = "collect_sbom",
                }, ct);
                if (!sent)
                {
                    _logger.LogWarning(
                        "CANCEL_COMMAND for SBOM collection of host {HostId} was not delivered (agent offline on all pods); status still converged to Cancelled.",
                        hostId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to route CANCEL_COMMAND for host {HostId}; status still converged to Cancelled.", hostId);
            }
        }

        return true;
    }

    public async Task<int> CancelAllAsync(CancellationToken ct = default)
    {
        // Union of locally in-flight hosts (running or queued on THIS instance) and
        // every host whose persisted status is 'Collecting' (running/queued on any
        // replica, or a stale 'Collecting' from a crashed pod).
        var hostIds = new HashSet<Guid>(_inFlight.Keys);

        // Snapshot of hosts with a task on THIS instance: the pre-pass below
        // aborts them, and the count below treats them as canceled regardless of
        // whether their background task already converged (removed its entry and
        // persisted 'Cancelled') between this snapshot and the per-host persist.
        var localHostIds = new HashSet<Guid>(hostIds);

        // Pre-pass: synchronously abort every locally hosted collection BEFORE any
        // await. CancelAsync persists + routes per host (with awaits in between),
        // and a cancelled running host releases its gate slot — which can let a
        // queued host wake and dispatch a NEW agent command mid-cancel. Cancelling
        // all local CTSs up front guarantees the queued hosts' post-gate
        // CancelRequested guard observes the cancel before they can dispatch.
        foreach (var entry in _inFlight.Values)
        {
            entry.RequestCancel();
            try
            {
                entry.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The background task finished and disposed the CTS between the
                // snapshot and this cancel: nothing left to abort.
            }
        }

        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var collecting = await db.Hosts
                .AsNoTracking()
                .Where(h => h.Agent.LastSbomCollectStatus == SbomCollectStatuses.Collecting)
                .Select(h => h.Id)
                .ToListAsync(ct);

            foreach (var id in collecting)
            {
                hostIds.Add(id);
            }
        }

        var cancelled = 0;
        foreach (var hostId in hostIds)
        {
            // CancelAsync returns false when the host's entry vanished and the
            // persisted status is no longer 'Collecting' — which is exactly what
            // a pre-pass-cancelled host's own task looks like after it converges.
            // Hosts snapshotted as locally in flight WERE canceled by this call;
            // only DB-only ('Collecting' on another replica / stale) hosts rely
            // on the liveness-based return value.
            if (await CancelAsync(hostId, ct) || localHostIds.Contains(hostId))
            {
                cancelled++;
            }
        }

        return cancelled;
    }

    /// <summary>
    /// Persists a collection status transition in a fresh DI scope (safe to call
    /// from the background task long after the originating request scope ended).
    /// When <paramref name="skipIfCancelled"/> is set, the write is skipped if the
    /// persisted status is already 'Cancelled' — a late 'Failed'/'Succeeded' frame
    /// from one replica must never overwrite an operator cancel recorded by another.
    /// </summary>
    private async Task UpdateStatusAsync(Guid hostId, string status, string? error, bool skipIfCancelled = false)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

            var host = await db.Hosts.FirstOrDefaultAsync(h => h.Id == hostId);
            if (host is null) return;

            if (skipIfCancelled && host.Agent.LastSbomCollectStatus == SbomCollectStatuses.Cancelled)
            {
                return;
            }

            // Convergence guard (review fix): the chunked finalize endpoint
            // (ApplyFinalizeOutcome) persists the SERVER's run verdict —
            // 'Failed' plus a precise diagnostic — while the agent command is
            // still finishing. The dispatcher's terminal write must NEVER
            // downgrade that persisted 'Failed' to 'Succeeded' (which would
            // also clear the diagnostic), and a Failed-over-Failed write keeps
            // the more specific existing error instead of clobbering it with
            // the generic agent-exit message. A legitimate retry re-dispatches
            // through 'Collecting' first, so Failed -> Succeeded without an
            // intervening Collecting is ONLY the masking bug.
            var previousStatus = host.Agent.LastSbomCollectStatus;
            if (status == SbomCollectStatuses.Succeeded && previousStatus == SbomCollectStatuses.Failed)
            {
                _logger.LogInformation(
                    "Keeping persisted 'Failed' SBOM status for host {HostId}: a finalize/report path already converged the run with a diagnostic; the agent's late success frame must not mask it.",
                    hostId);
                return;
            }

            host.Agent.LastSbomCollectAttemptAt = DateTimeOffset.UtcNow;
            host.Agent.LastSbomCollectStatus = status;
            host.Agent.LastSbomCollectError = status == SbomCollectStatuses.Failed
                ? (previousStatus == SbomCollectStatuses.Failed && !string.IsNullOrEmpty(host.Agent.LastSbomCollectError)
                    ? host.Agent.LastSbomCollectError
                    : Truncate(error))
                : null;

            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            // Diagnostics-only path: never let a status-write failure mask the
            // underlying collection outcome.
            _logger.LogWarning(ex, "Could not persist SBOM collection status '{Status}' for host {HostId}.", status, hostId);
        }
    }

    /// <summary>
    /// Persists 'Cancelled' for one host. Returns false when the host does not
    /// exist or nothing is in progress (no local entry AND persisted status not
    /// 'Collecting'), so the endpoint can report "nothing to cancel" instead of
    /// fabricating a cancel.
    /// </summary>
    private async Task<bool> UpdateCancelledAsync(Guid hostId, bool hadLocalEntry, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

            var host = await db.Hosts.FirstOrDefaultAsync(h => h.Id == hostId, ct);
            if (host is null) return false;
            if (!hadLocalEntry && host.Agent.LastSbomCollectStatus != SbomCollectStatuses.Collecting)
            {
                return false;
            }

            host.Agent.LastSbomCollectAttemptAt = DateTimeOffset.UtcNow;
            host.Agent.LastSbomCollectStatus = SbomCollectStatuses.Cancelled;
            host.Agent.LastSbomCollectError = null;

            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not persist 'Cancelled' SBOM status for host {HostId}.", hostId);
            // Still report the cancel as attempted: the local entry (if any) was
            // already aborted, and the UI must not stay stuck on 'Collecting…'.
            return hadLocalEntry;
        }
    }

    /// <summary>
    /// Loads the configured SBOM scan timeout (minutes, UNCAPPED: 0 = unlimited),
    /// the fleet per-host chunk concurrency, the user-dir split toggle, AND the
    /// merged operator-configured excludes — global
    /// <see cref="SecurityAuditSettings.SbomExtraExcludes"/> followed by the
    /// target host's per-host patterns — in one fresh DI scope. Both lists are
    /// defensively re-validated (hand-edited DB rows must never produce a
    /// command syft rejects), deduplicated order-preservingly, and capped at
    /// <see cref="SbomExcludePatternValidator.MaxMergedPatterns"/>. Falls back
    /// to the default timeout/concurrency with NO excludes on any read error so
    /// a transient DB hiccup never blocks dispatch (the agent keeps its
    /// compiled-in static + /proc/mounts excludes).
    /// </summary>
    private async Task<(int ConfiguredMinutes, IReadOnlyList<string> ExtraExcludes, int ChunkConcurrency, bool SplitUserDirs)> ReadCollectionSettingsAsync(Guid hostId)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var settings = await SecurityAuditService.LoadSettingsAsync(db, CancellationToken.None);

            var hostPatternsJson = await db.Hosts
                .AsNoTracking()
                .Where(h => h.Id == hostId)
                .Select(h => h.Agent.SbomExcludePatternsJson)
                .FirstOrDefaultAsync();

            var (globalNormalized, _) = SbomExcludePatternValidator.Validate(settings.SbomExtraExcludes);
            var hostPatterns = SbomExcludePatternValidator.DeserializePatterns(hostPatternsJson);
            var (hostNormalized, _) = SbomExcludePatternValidator.Validate(hostPatterns);

            var merged = globalNormalized
                .Concat(hostNormalized)
                .Distinct(StringComparer.Ordinal)
                .Take(SbomExcludePatternValidator.MaxMergedPatterns)
                .ToList();

            return (
                settings.SbomScanTimeoutMinutes,
                merged,
                Math.Max(1, settings.SbomPerHostChunkConcurrency),
                settings.SbomSplitUserDirs);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Could not load SBOM timeout/exclude settings for host {HostId}; dispatching with defaults (agent compiled-in excludes only).",
                hostId);
            return (SecurityAuditSettings.DefaultSbomScanTimeoutMinutes, Array.Empty<string>(), 1, false);
        }
    }

    /// <summary>
    /// Stamps <c>Host.Agent.LastSbomRunId</c> for a dispatched chunked collection
    /// (single atomic UPDATE, portable across PostgreSQL and SQLite) so per-chunk
    /// uploads can be correlated with the run the dispatcher requested. Only
    /// touches rows still 'Collecting' — terminal rows are never restamped.
    /// Diagnostics-only: failures are logged, never propagated.
    /// </summary>
    private async Task StampRunIdAsync(Guid hostId, Guid runId)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            await db.Hosts
                .Where(h => h.Id == hostId && h.Agent.LastSbomCollectStatus == SbomCollectStatuses.Collecting)
                .ExecuteUpdateAsync(s => s.SetProperty(
                    h => h.Agent.LastSbomRunId,
                    runId));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not stamp SBOM run id {RunId} for host {HostId}.", runId, hostId);
        }
    }

    /// <summary>
    /// Reads the persisted collection status for one host (null when the host does
    /// not exist). Fresh DI scope; used by the queued-cancel cross-replica guard.
    /// </summary>
    private async Task<string?> ReadStatusAsync(Guid hostId)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            return await db.Hosts
                .AsNoTracking()
                .Where(h => h.Id == hostId)
                .Select(h => h.Agent.LastSbomCollectStatus)
                .FirstOrDefaultAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read SBOM collection status for host {HostId}.", hostId);
            return null;
        }
    }

    internal static string? Truncate(string? value) =>
        string.IsNullOrEmpty(value) ? null : value.Length <= MaxErrorLength ? value : value[..MaxErrorLength];
}