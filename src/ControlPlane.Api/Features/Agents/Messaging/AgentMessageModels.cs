using ControlPlane.Api.Features.Agents.Models;

namespace ControlPlane.Api.Features.Agents.Messaging;

public static class AgentBusChannels
{
    public const string ControlPlaneBus = "controlplane_bus";
}

public record InterPodEnvelope(
    string Type,
    string OriginPodId,
    string PayloadJson,
    DateTimeOffset Timestamp
);

public record AgentPresencePayload(
    Guid HostId,
    string State, // "Connected" | "Disconnected" | "Heartbeat"
    string PodId,
    DateTimeOffset Timestamp,
    string? BootId = null,
    string? SessionId = null,
    List<string>? Capabilities = null,
    AgentMetrics? Metrics = null
);

public record AgentCommandPayload(
    Guid TargetHostId,
    AgentCommandEnvelope Command,
    string OriginPodId
);

public record AgentRpcResponsePayload(
    string RequestId,
    Guid HostId,
    AgentDetachedCommandResponse Response,
    string OriginPodId
);

/// <summary>
/// Cross-replica ENROLL_TOKEN relay request: the ORIGIN pod (holding the HTTP
/// request) publishes an AES-256-GCM encrypted token envelope so the peer pod
/// that owns the agent's WebSocket can stage it locally. SECURITY: the raw
/// token NEVER travels on the bus — only <see cref="EncryptedToken"/>
/// (enc:v1:...); the holding replica decrypts it in memory and pushes the
/// ENROLL_TOKEN frame over its local socket.
/// </summary>
public record AgentEnrollTokenRelayPayload(
    string RequestId,
    Guid TargetHostId,
    string EncryptedToken,
    string? HubUrl,
    string? NodeId,
    int TimeoutMs,
    string OriginPodId
);

/// <summary>
/// Cross-replica ENROLL_TOKEN_ACK relay: the HOLDING replica publishes the
/// agent's staging outcome back to the origin pod. Carries only the status
/// (and a secret-free error string) — never the token.
/// </summary>
public record AgentEnrollTokenAckRelayPayload(
    string RequestId,
    Guid HostId,
    string Status,
    string? Error,
    string OriginPodId
);

public record JobLogPayload(
    Guid JobId,
    long SequenceId,
    string StreamType,
    string LogLine,
    DateTimeOffset Timestamp
);

public record JobStatusPayload(
    Guid JobId,
    string Status,
    string? ActiveStep
);

public record RemoteAgentSession(
    Guid HostId,
    string PodId,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? ConnectedAt = null,
    string? BootId = null,
    string? SessionId = null,
    List<string>? Capabilities = null,
    AgentMetrics? LatestMetrics = null
);
