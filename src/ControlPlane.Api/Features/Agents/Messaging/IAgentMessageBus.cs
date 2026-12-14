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

    event Func<AgentPresencePayload, Task>? OnPresenceReceived;
    event Func<AgentCommandPayload, Task>? OnCommandReceived;
    event Func<AgentRpcResponsePayload, Task>? OnRpcResponseReceived
    {
        add { }
        remove { }
    }
    event Func<JobLogPayload, Task>? OnJobLogReceived;
    event Func<JobStatusPayload, Task>? OnJobStatusReceived;
}
