using System.Text.Json.Serialization;

namespace ControlPlane.Api.Features.Agents.Models;

public class AgentCommandEnvelope
{
    public string Type { get; set; } = "EXECUTE_COMMAND";
    public Guid JobId { get; set; }
    public string Command { get; set; } = string.Empty;
    public string[] Args { get; set; } = Array.Empty<string>();
    public string? DownloadUrl { get; set; }
    public string? TargetVersion { get; set; }
    public string? RequestId { get; set; }
    public long? LogOffset { get; set; }
    public int? MaxBytes { get; set; }

    // ------------------------------------------------------------------
    // Remediation script execution (START_DETACHED_COMMAND with script)
    // ------------------------------------------------------------------

    /// <summary>
    /// Normalized script body (CRLF for windows / LF for linux). The agent
    /// re-verifies <see cref="ScriptSha256"/> against the normalized bytes and
    /// fails closed on any mismatch; empty for legacy command envelopes.
    /// </summary>
    public string? ScriptContent { get; set; }

    /// <summary>Lowercase hex SHA-256 of the normalized script (approval digest).</summary>
    public string? ScriptSha256 { get; set; }

    /// <summary>'windows' | 'linux' — validated by the agent against runtime.GOOS.</summary>
    public string? OsType { get; set; }

    /// <summary>
    /// Optional shell selection. Remediation script runs use 'powershell' | 'pwsh'
    /// (windows) or 'bash' | 'sh' (linux) — the detached runner validates them
    /// against runtime.GOOS and fails closed on mismatch. The EXECUTE_COMMAND
    /// enrollment flow additionally accepts "auto" | "cmd" | "direct"; when
    /// omitted or empty, existing direct-execution behavior is preserved.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Shell { get; set; }

    /// <summary>Agent-side watchdog budget in seconds (0 = none; the dispatcher enforces its own deadline).</summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>Overrides the derived log archive endpoint when set (absolute URL).</summary>
    public string? LogUploadUrl { get; set; }

    /// <summary>Write stdout.log and stderr.log independently (remediation scripts).</summary>
    public bool SeparateStreams { get; set; }

    /// <summary>Delete the script file immediately after exit.</summary>
    public bool CleanupScriptOnExit { get; set; }

    /// <summary>Per-stream poll cursors for POLL_DETACHED_COMMAND on separate-stream jobs.</summary>
    public long? StdoutOffset { get; set; }
    public long? StderrOffset { get; set; }

    /// <summary>Backend script_run_hosts row id (log upload correlation).</summary>
    public string? RunHostId { get; set; }

    /// <summary>Target host id (log upload correlation).</summary>
    public string? HostId { get; set; }
}

public class AgentDetachedCommandResponse
{
    public string Type { get; set; } = "DETACHED_COMMAND_RESPONSE";
    public string NodeId { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty;
    public Guid JobId { get; set; }
    public bool Accepted { get; set; }
    public bool AlreadyStarted { get; set; }
    public string State { get; set; } = string.Empty; // "running" | "completed" | "failed" | "cancelled" | "not_found"
    public int? ExitCode { get; set; }
    public long NextLogOffset { get; set; }
    public List<string>? Lines { get; set; }
    public string? Error { get; set; }

    // ------------------------------------------------------------------
    // Separate stdout/stderr streams (remediation script jobs)
    // ------------------------------------------------------------------

    public List<string>? StdoutLines { get; set; }
    public List<string>? StderrLines { get; set; }
    public long NextStdoutOffset { get; set; }
    public long NextStderrOffset { get; set; }

    /// <summary>Exact current size (bytes) of each stream's log file on the agent.</summary>
    public long StdoutBytes { get; set; }
    public long StderrBytes { get; set; }

    /// <summary>True once the agent recorded the operator CANCEL_COMMAND for this job.</summary>
    public bool Canceled { get; set; }

    /// <summary>True when the agent-side timeout watchdog fired (exit code 124).</summary>
    public bool TimedOut { get; set; }
}

public class AgentFrameMessage
{
    public string Type { get; set; } = "FRAME";
    public string NodeId { get; set; } = string.Empty;
    public AgentFrameData Frame { get; set; } = new();
}

public class AgentFrameData
{
    public Guid JobId { get; set; }
    public long SequenceId { get; set; }
    public string StreamType { get; set; } = "stdout";
    public string LogLine { get; set; } = string.Empty;
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
}
