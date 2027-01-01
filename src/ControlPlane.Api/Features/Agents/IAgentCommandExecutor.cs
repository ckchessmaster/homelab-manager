using ControlPlane.Api.Features.Agents.Models;

namespace ControlPlane.Api.Features.Agents;

public record AgentCommandResult(
    bool Success,
    int ExitCode,
    string? ErrorMessage,
    string? StandardOutput = null,
    string? StandardError = null);

public interface IAgentCommandExecutor
{
    Task<AgentCommandResult> ExecuteCommandAsync(
        Guid hostId,
        Guid jobId,
        string command,
        string[] args,
        CancellationToken cancellationToken = default);

    Task<AgentCommandResult> ExecuteCommandAsync(
        Guid hostId,
        string command,
        string[] args,
        CancellationToken cancellationToken = default) =>
        ExecuteCommandAsync(hostId, Guid.NewGuid(), command, args, cancellationToken);

    void NotifyFrame(Guid hostId, AgentFrameData frame);

    Task<AgentDetachedCommandResponse> StartDetachedCommandAsync(
        Guid hostId,
        Guid jobId,
        string command,
        string[] args,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Detached command execution is not supported by this command executor.");

    Task<AgentDetachedCommandResponse> PollDetachedCommandAsync(
        Guid hostId,
        Guid jobId,
        long logOffset,
        int maxBytes = 4096,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Detached command polling is not supported by this command executor.");

    /// <summary>
    /// Dispatches a remediation SCRIPT for detached execution: the agent writes
    /// jobDir/script.{ps1|sh}, re-verifies the SHA-256 digest of the normalized
    /// body (fail-closed), and streams separate stdout.log/stderr.log.
    /// </summary>
    Task<AgentDetachedCommandResponse> StartDetachedScriptAsync(
        Guid hostId,
        Guid jobId,
        Guid runHostId,
        string scriptContent,
        string scriptSha256,
        string osType,
        string shell,
        int timeoutSeconds,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Detached script execution is not supported by this command executor.");

    /// <summary>
    /// Polls a separate-stream (remediation script) detached job, reading new
    /// lines from BOTH stdout.log and stderr.log using the per-stream cursors.
    /// </summary>
    Task<AgentDetachedCommandResponse> PollDetachedScriptAsync(
        Guid hostId,
        Guid jobId,
        long stdoutOffset,
        long stderrOffset,
        int maxBytes = 4096,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Detached script polling is not supported by this command executor.");

    /// <summary>
    /// Routes a CANCEL_COMMAND envelope to the agent hosting <paramref name="hostId"/>
    /// (cross-replica safe via the agent message bus). The agent kills the job's
    /// FULL process tree (systemctl stop / negative PGID on Unix, taskkill /T /F
    /// on Windows) and marks the job 'cancelled'. Returns false when delivery failed.
    /// </summary>
    Task<bool> CancelCommandAsync(
        Guid hostId,
        Guid jobId,
        string command,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    void NotifyDetachedResponse(Guid hostId, AgentDetachedCommandResponse response) { }
}
