namespace ControlPlane.Api.Features.Orchestration.Temporal.Scheduling;

/// <summary>
/// Manages idempotent Temporal Schedules for ControlPlane's recurring background jobs
/// (Cloudflare sync, security audit scans, snapshot retention, agent binary sync,
/// Authentik sync). All schedules use <c>ScheduleOverlapPolicy.Skip</c> so a slow run
/// never stacks on top of itself.
/// </summary>
public interface ITemporalScheduleService
{
    /// <summary>
    /// Ensures a Temporal Schedule with a deterministic id exists and matches the desired
    /// interval + paused state. Creates the schedule when missing, updates the interval or
    /// pause state when they drift, and is a safe no-op (structured debug log) when
    /// <see cref="Temporalio.Client.ITemporalClient"/> is unavailable (Temporal:Enabled=false,
    /// unit tests, local dev).
    /// </summary>
    /// <param name="scheduleId">Deterministic schedule id, e.g. 'cloudflare-sync-schedule'.</param>
    /// <param name="workflowType">Registered Temporal workflow type name, e.g. 'CloudflareSyncWorkflow'.</param>
    /// <param name="args">Workflow input arguments (must not contain secrets — never place tokens in schedule payloads).</param>
    /// <param name="interval">Desired action interval.</param>
    /// <param name="paused">Whether the schedule should be paused.</param>
    Task EnsureIntervalScheduleAsync(
        string scheduleId,
        string workflowType,
        object[] args,
        TimeSpan interval,
        bool paused,
        CancellationToken ct = default);

    /// <summary>
    /// Pauses an existing schedule (no-op when Temporal is disabled or the schedule does not exist).
    /// </summary>
    Task PauseScheduleAsync(string scheduleId, string? note = null, CancellationToken ct = default);

    /// <summary>
    /// Deletes an existing schedule (no-op when Temporal is disabled or the schedule does not exist).
    /// </summary>
    Task DeleteScheduleAsync(string scheduleId, CancellationToken ct = default);
}