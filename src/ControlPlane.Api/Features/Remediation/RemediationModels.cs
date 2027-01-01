namespace ControlPlane.Api.Features.Remediation;

// ---------------------------------------------------------------------------
// Requests
// ---------------------------------------------------------------------------

/// <summary>
/// Stage a new immutable PendingApproval remediation script run. Targets are
/// resolved from the union of HostIds, FindingIds, CveIds and (when no explicit
/// selector is given) every host whose OsFamily matches OsType. Mixed-OS target
/// sets are rejected.
/// </summary>
public record StageScriptRunRequest
{
    public string Title { get; init; } = string.Empty;
    public string? Description { get; init; }

    /// <summary>'windows' | 'linux' (required).</summary>
    public string OsType { get; init; } = string.Empty;

    /// <summary>'powershell' | 'pwsh' (windows) or 'bash' | 'sh' (linux) — validated against OsType.</summary>
    public string Shell { get; init; } = string.Empty;

    /// <summary>Script body (max 256 KiB); line endings normalized before hashing.</summary>
    public string ScriptBody { get; init; } = string.Empty;

    public IReadOnlyList<Guid>? HostIds { get; init; }
    public IReadOnlyList<Guid>? FindingIds { get; init; }
    public IReadOnlyList<string>? CveIds { get; init; }

    /// <summary>Audit/risk flag: true requires Admin approval (v1 executes under the agent service account regardless).</summary>
    public bool RunElevated { get; init; }

    /// <summary>Per-host execution budget (seconds); 10..3600, default 300.</summary>
    public int TimeoutSeconds { get; init; } = 300;

    /// <summary>Parallel hosts per rollout wave; 1..10, default 1.</summary>
    public int MaxConcurrency { get; init; } = 1;

    /// <summary>Dispatch the canary first and require exit 0 before the remaining hosts.</summary>
    public bool CanaryFirst { get; init; } = true;

    /// <summary>Explicit canary target (must be inside the resolved set); null picks deterministically.</summary>
    public Guid? CanaryHostId { get; init; }

    /// <summary>Stop scheduling further hosts once this many hosts failed/timed out/offline/auth-failed (min 1).</summary>
    public int StopOnFailureThreshold { get; init; } = 1;

    /// <summary>Trigger a targeted post-run SBOM re-scan on hosts exiting 0.</summary>
    public bool TriggerPostScan { get; init; }
}

/// <summary>Approval must present the staged SHA-256 digest (fail-closed on mismatch).</summary>
public record ApproveScriptRunRequest(string ExpectedSha256);

public record CancelScriptRunRequest(string? Reason);

public record RetryScriptRunRequest(string? Title);

// ---------------------------------------------------------------------------
// Responses
// ---------------------------------------------------------------------------

public record ScriptRunSummaryDto(
    Guid Id,
    string Title,
    string? Description,
    string OsType,
    string Shell,
    string ScriptSha256,
    bool RunElevated,
    string Status,
    int TotalHosts,
    int SucceededHosts,
    int FailedHosts,
    int PendingHosts,
    int RunningHosts,
    int OfflineHosts,
    int AuthFailedHosts,
    int TimedOutHosts,
    int CancelledHosts,
    int TimeoutSeconds,
    int MaxConcurrency,
    bool CanaryFirst,
    Guid? CanaryHostId,
    int StopOnFailureThreshold,
    bool TriggerPostScan,
    Guid? ParentRunId,
    string CreatedBy,
    string? ApprovedBy,
    DateTimeOffset? ApprovedAt,
    string? CancelledBy,
    DateTimeOffset? CancelledAt,
    string? CancelReason,
    IReadOnlyList<Guid> LinkedFindingIds,
    IReadOnlyList<string> LinkedCveIds,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt);

public record ScriptRunHostDto(
    Guid Id,
    Guid HostId,
    string HostnameSnapshot,
    string OsTypeSnapshot,
    bool IsCanary,
    int ExecutionOrder,
    string Status,
    int? ExitCode,
    long? DurationMs,
    Guid AgentJobId,
    string? Stdout,
    string? Stderr,
    bool StdoutTruncated,
    bool StderrTruncated,
    long StdoutTotalBytes,
    long StderrTotalBytes,
    string LogArchiveStatus,
    string? LogArchiveProvider,
    string? StdoutArchiveKey,
    string? StderrArchiveKey,
    string? StdoutArchiveSha256,
    string? StderrArchiveSha256,
    long StdoutArchiveBytes,
    long StderrArchiveBytes,
    string? LogArchiveError,
    bool PostScanTriggered,
    Guid? PostScanRunId,
    string? ErrorMessage,
    DateTimeOffset? LastHeartbeatAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt);

/// <summary>Full run detail: metadata + the immutable script body + per-host rows.</summary>
public record ScriptRunDetailDto(
    ScriptRunSummaryDto Run,
    string ScriptBody,
    IReadOnlyList<ScriptRunHostDto> Hosts);

public record PagedScriptRunsDto(
    IReadOnlyList<ScriptRunSummaryDto> Items,
    int TotalCount,
    int Page,
    int PageSize,
    int PendingApprovalCount);

/// <summary>Staging result: the pending run, non-blocking secret-pattern warnings, and the approval contract.</summary>
public record StageScriptRunResponse(
    ScriptRunDetailDto Run,
    IReadOnlyList<string> SecretWarnings,
    string ApprovalNotice,
    string ServiceIdentityNotice);