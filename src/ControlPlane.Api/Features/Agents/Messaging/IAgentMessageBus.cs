using ControlPlane.Api.Features.Agents.Models;

namespace ControlPlane.Api.Features.Agents.Messaging;

public interface IAgentMessageBus
{
    string PodId { get; }

    Task PublishPresenceAsync(Guid hostId, string state, CancellationToken ct = default);
    Task PublishPresenceAsync(
        Guid hostId,
        string state,
        string? bootId,
        string? sessionId,
        IReadOnlyList<string>? capabilities,
        CancellationToken ct = default) => PublishPresenceAsync(hostId, state, ct);

    Task PublishPresenceAsync(
        Guid hostId,
        string state,
        string? bootId,
        string? sessionId,
        IReadOnlyList<string>? capabilities,
        AgentMetrics? metrics,
        CancellationToken ct = default) => PublishPresenceAsync(hostId, state, bootId, sessionId, capabilities, ct);

    Task PublishCommandAsync(Guid targetHostId, AgentCommandEnvelope command, CancellationToken ct = default);
    Task PublishRpcResponseAsync(Guid hostId, AgentDetachedCommandResponse response, CancellationToken ct = default) => Task.CompletedTask;
    Task PublishJobLogAsync(Guid jobId, long sequenceId, string streamType, string logLine, DateTimeOffset timestamp, CancellationToken ct = default);
    Task PublishJobStatusAsync(Guid jobId, string status, string? activeStep, CancellationToken ct = default);

    /// <summary>
    /// Publishes an ENCRYPTED cross-replica ENROLL_TOKEN relay so the peer pod
    /// holding the agent's WebSocket can stage the token locally. Default
    /// no-op: buses without inter-pod relay support (single-instance mode)
    /// simply never deliver — callers gate on AgentConnectionManager
    /// .CanDeliverEnrollToken before minting anything.
    /// </summary>
    Task PublishEnrollTokenRelayAsync(AgentEnrollTokenRelayPayload payload, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Publishes the agent's ENROLL_TOKEN_ACK staging outcome back to the
    /// origin pod (status + secret-free error only — never the token).
    /// </summary>
    Task PublishEnrollTokenAckRelayAsync(AgentEnrollTokenAckRelayPayload payload, CancellationToken ct = default) => Task.CompletedTask;

    event Func<AgentPresencePayload, Task>? OnPresenceReceived;
    event Func<AgentCommandPayload, Task>? OnCommandReceived;
    event Func<AgentRpcResponsePayload, Task>? OnRpcResponseReceived
    {
        add { }
        remove { }
    }
    event Func<JobLogPayload, Task>? OnJobLogReceived;
    event Func<JobStatusPayload, Task>? OnJobStatusReceived;

    /// <summary>
    /// Raised when a peer pod publishes an encrypted ENROLL_TOKEN relay
    /// (default no-op keeps test/bus fakes source-compatible).
    /// </summary>
    event Func<AgentEnrollTokenRelayPayload, Task>? OnEnrollTokenRelayReceived
    {
        add { }
        remove { }
    }

    /// <summary>
    /// Raised when a peer pod relays the agent's ENROLL_TOKEN_ACK outcome
    /// back to the requesting (origin) pod.
    /// </summary>
    event Func<AgentEnrollTokenAckRelayPayload, Task>? OnEnrollTokenAckRelayReceived
    {
        add { }
        remove { }
    }
}
