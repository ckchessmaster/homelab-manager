namespace ControlPlane.Api.Storage.Entities;

/// <summary>
/// Lifecycle states of a multi-host remediation script run.
/// </summary>
public static class ScriptRunStatuses
{
    /// <summary>Staged and immutable; awaits explicit human approval. Nothing executes in this state.</summary>
    public const string PendingApproval = "PendingApproval";

    /// <summary>Human-approved (SHA-256 verified); queued for dispatch.</summary>
    public const string Approved = "Approved";

    /// <summary>At least one host is executing the script.</summary>
    public const string Running = "Running";

    /// <summary>Every targeted host exited 0.</summary>
    public const string Completed = "Completed";

    /// <summary>Mixed outcomes: some hosts succeeded, others failed/timed out/offline/auth-failed.</summary>
    public const string CompletedWithErrors = "CompletedWithErrors";

    /// <summary>The canary failed, or no host succeeded.</summary>
    public const string Failed = "Failed";

    /// <summary>Operator-cancelled before or during execution.</summary>
    public const string Cancelled = "Cancelled";
}

/// <summary>
/// Per-host execution states within a <see cref="ScriptRun"/>.
/// </summary>
public static class ScriptRunHostStatuses
{
    public const string Pending = "Pending";
    public const string Skipped = "Skipped";
    public const string Offline = "Offline";
    public const string AuthFailed = "AuthFailed";
    public const string Running = "Running";
    public const string Succeeded = "Succeeded";
    public const string Failed = "Failed";
    public const string TimedOut = "TimedOut";
    public const string Cancelled = "Cancelled";
}

/// <summary>
/// Shells accepted per OS for remediation script runs (validated fail-closed
/// against Host.OsFamily AND the agent's runtime.GOOS — no silent cross-shell fallback).
/// </summary>
public static class ScriptRunShells
{
    public const string PowerShell = "powershell";
    public const string Pwsh = "pwsh";
    public const string Bash = "bash";
    public const string Sh = "sh";

    public static readonly IReadOnlyDictionary<string, string[]> ShellsByOsType = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["windows"] = [PowerShell, Pwsh],
        ["linux"] = [Bash, Sh],
    };

    public static bool IsValid(string osType, string shell) =>
        ShellsByOsType.TryGetValue(osType ?? string.Empty, out var shells) &&
        shells.Contains(shell ?? string.Empty, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Archive state of a host's full stdout/stderr log artifacts (SeaweedFS S3
/// gateway or local disk PVC fallback). The bounded 64 KiB head/tail preview
/// lives in PostgreSQL for fast UI/MCP reads regardless of this state.
/// </summary>
public static class ScriptLogArchiveStatuses
{
    /// <summary>Full logs not yet archived (execution still running or upload pending).</summary>
    public const string Pending = "Pending";

    /// <summary>Gzipped full logs uploaded to the configured S3-compatible archive.</summary>
    public const string Uploaded = "Uploaded";

    /// <summary>Gzipped full logs persisted to the local disk archive (PVC fallback).</summary>
    public const string LocalOnly = "LocalOnly";

    /// <summary>The script produced no output on this stream.</summary>
    public const string Empty = "Empty";

    /// <summary>Archiving failed (see LogArchiveError for the non-secret diagnostic).</summary>
    public const string Failed = "Failed";
}

/// <summary>
/// An immutable, human-approved remediation script run: the exact script body,
/// its SHA-256 digest, target OS/shell, resolved host snapshot, and rollout
/// policy. Script runs NEVER execute without an explicit approval transition
/// (PendingApproval -> Approved) that verifies the expected SHA-256 digest.
/// </summary>
public class ScriptRun
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Parent run when this run was staged by 'retry failed hosts' (targets only
    /// the failed/timed-out/offline/auth-failed hosts of the parent). Null for
    /// top-level runs.
    /// </summary>
    public Guid? ParentRunId { get; set; }

    public string Title { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>'windows' | 'linux' — validated against Host.OsFamily at stage time and re-verified at dispatch.</summary>
    public string OsType { get; set; } = string.Empty;

    /// <summary>'powershell' | 'pwsh' (windows) or 'bash' | 'sh' (linux).</summary>
    public string Shell { get; set; } = string.Empty;

    /// <summary>Immutable once staged. Line endings normalized (CRLF windows / LF linux) before hashing.</summary>
    public string ScriptBody { get; set; } = string.Empty;

    /// <summary>Lowercase hex SHA-256 of the NORMALIZED script bytes; approval must present this digest.</summary>
    public string ScriptSha256 { get; set; } = string.Empty;

    /// <summary>
    /// Audit flag only in v1: the agent service account (LocalSystem / root)
    /// executes every run; runElevated=true requires Admin approval and is
    /// surfaced as an elevated-risk warning in the UI/MCP. OS privilege-drop
    /// sandboxing for runElevated=false is deferred to v2.
    /// </summary>
    public bool RunElevated { get; set; }

    /// <summary>Per-host execution budget (seconds); range 10..3600, default 300.</summary>
    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>Parallel hosts per rollout wave; range 1..10, default 1.</summary>
    public int MaxConcurrency { get; set; } = 1;

    /// <summary>Dispatch the canary host first and require exit 0 before the remaining hosts.</summary>
    public bool CanaryFirst { get; set; } = true;

    /// <summary>Explicit canary target (must be inside the resolved host set); null picks deterministically.</summary>
    public Guid? CanaryHostId { get; set; }

    /// <summary>Stop scheduling further hosts once this many hosts failed/timed out/offline/auth-failed.</summary>
    public int StopOnFailureThreshold { get; set; } = 1;

    /// <summary>Trigger a targeted post-run SBOM re-scan (ISbomCollectionDispatcher) on hosts exiting 0.</summary>
    public bool TriggerPostScan { get; set; }

    public string Status { get; set; } = ScriptRunStatuses.PendingApproval;

    /// <summary>Actor who staged the run ('AI Agent via MCP' for MCP-staged runs).</summary>
    public string CreatedBy { get; set; } = string.Empty;

    public string? ApprovedBy { get; set; }

    public DateTimeOffset? ApprovedAt { get; set; }

    public string? CancelledBy { get; set; }

    public DateTimeOffset? CancelledAt { get; set; }

    public string? CancelReason { get; set; }

    /// <summary>
    /// JSON array of linked security finding ids (stored as a JSON string
    /// column — NOT a provider-specific jsonb type — so Cluster (PostgreSQL)
    /// and Standby (SQLite) modes share the schema).
    /// </summary>
    public string? LinkedFindingIdsJson { get; set; }

    /// <summary>JSON array of linked CVE ids (JSON string column; see LinkedFindingIdsJson).</summary>
    public string? LinkedCveIdsJson { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    // Navigations
    public ICollection<ScriptRunHost> Hosts { get; set; } = new List<ScriptRunHost>();
}

/// <summary>
/// One host's execution slot inside a <see cref="ScriptRun"/>: immutable
/// hostname/OS snapshot, rollout position, bounded UTF-8 stdout/stderr preview
/// (16 KiB head + 48 KiB tail with truncation flags and exact total byte
/// counts), and full-log archive metadata.
/// </summary>
public class ScriptRunHost
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ScriptRunId { get; set; }

    public ScriptRun? ScriptRun { get; set; }

    public Guid HostId { get; set; }

    /// <summary>Hostname captured at stage time (the run targets an immutable snapshot).</summary>
    public string HostnameSnapshot { get; set; } = string.Empty;

    /// <summary>OS family captured at stage time ('linux_debian', 'windows', ...).</summary>
    public string OsTypeSnapshot { get; set; } = string.Empty;

    /// <summary>True for the canary host dispatched first (CanaryFirst rollouts).</summary>
    public bool IsCanary { get; set; }

    /// <summary>Deterministic dispatch order (0 = first).</summary>
    public int ExecutionOrder { get; set; }

    public string Status { get; set; } = ScriptRunHostStatuses.Pending;

    public int? ExitCode { get; set; }

    public long? DurationMs { get; set; }

    /// <summary>
    /// Per-host agent job id (fresh GUID per execution) used for
    /// START/POLL_DETACHED_COMMAND routing and CANCEL_COMMAND targeting.
    /// </summary>
    public Guid AgentJobId { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Bounded UTF-8 safe preview (16 KiB head + 48 KiB tail, <= 64 KiB total)
    /// of stdout; null until output is captured.
    /// </summary>
    public string? Stdout { get; set; }

    /// <summary>Bounded UTF-8 safe preview of stderr (see Stdout).</summary>
    public string? Stderr { get; set; }

    public bool StdoutTruncated { get; set; }

    public bool StderrTruncated { get; set; }

    /// <summary>Exact total uncompressed bytes of each stream (0 when empty/unknown).</summary>
    public long StdoutTotalBytes { get; set; }

    public long StderrTotalBytes { get; set; }

    public string LogArchiveStatus { get; set; } = ScriptLogArchiveStatuses.Pending;

    /// <summary>'S3' | 'Local' — which archive backend stored the full logs.</summary>
    public string? LogArchiveProvider { get; set; }

    public string? StdoutArchiveKey { get; set; }

    public string? StderrArchiveKey { get; set; }

    /// <summary>SHA-256 (lowercase hex) of the gzipped archive artifacts.</summary>
    public string? StdoutArchiveSha256 { get; set; }

    public string? StderrArchiveSha256 { get; set; }

    public long StdoutArchiveBytes { get; set; }

    public long StderrArchiveBytes { get; set; }

    /// <summary>Non-secret diagnostic for LogArchiveStatus=Failed.</summary>
    public string? LogArchiveError { get; set; }

    public bool PostScanTriggered { get; set; }

    /// <summary>SBOM collection run id dispatched for post-run verification (TriggerPostScan).</summary>
    public Guid? PostScanRunId { get; set; }

    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Liveness heartbeat refreshed while this host is executing, so the
    /// startup orphan reaper measures time since the LAST LIVENESS SIGNAL,
    /// not time since dispatch.
    /// </summary>
    public DateTimeOffset? LastHeartbeatAt { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }
}