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

    /// <summary>
    /// Optional shell override: "auto" | "powershell" | "cmd" | "sh" | "bash" | "direct".
    /// When omitted or empty, preserves existing "direct" execution behavior.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Shell { get; set; }
}

public class AgentDetachedCommandResponse
{
    public string Type { get; set; } = "DETACHED_COMMAND_RESPONSE";
    public string NodeId { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty;
    public Guid JobId { get; set; }
    public bool Accepted { get; set; }
    public bool AlreadyStarted { get; set; }
    public string State { get; set; } = string.Empty; // "running" | "completed" | "failed" | "not_found"
    public int? ExitCode { get; set; }
    public long NextLogOffset { get; set; }
    public List<string>? Lines { get; set; }
    public string? Error { get; set; }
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
