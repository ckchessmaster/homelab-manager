using ControlPlane.Api.Features.Agents.Models;
using Microsoft.Extensions.Logging;

namespace ControlPlane.Api.Features.Agents.Messaging;

public class InMemoryAgentMessageBus : IAgentMessageBus
{
    private readonly ILogger<InMemoryAgentMessageBus> _logger;

    public string PodId { get; } = "local-single-instance";

#pragma warning disable CS0067
    public event Func<AgentPresencePayload, Task>? OnPresenceReceived;
    public event Func<AgentCommandPayload, Task>? OnCommandReceived;
    public event Func<AgentRpcResponsePayload, Task>? OnRpcResponseReceived;
    public event Func<JobLogPayload, Task>? OnJobLogReceived;
    public event Func<JobStatusPayload, Task>? OnJobStatusReceived;
    public event Func<AgentEnrollTokenRelayPayload, Task>? OnEnrollTokenRelayReceived;
    public event Func<AgentEnrollTokenAckRelayPayload, Task>? OnEnrollTokenAckRelayReceived;
#pragma warning restore CS0067

    public InMemoryAgentMessageBus(ILogger<InMemoryAgentMessageBus> logger)
    {
        _logger = logger;
    }

    public Task PublishPresenceAsync(Guid hostId, string state, CancellationToken ct = default)
        => PublishPresenceAsync(hostId, state, null, null, null, ct);

    public Task PublishPresenceAsync(
        Guid hostId,
        string state,
        string? bootId,
        string? sessionId,
        IReadOnlyList<string>? capabilities,
        CancellationToken ct = default)
        => PublishPresenceAsync(hostId, state, bootId, sessionId, capabilities, null, ct);

    public Task PublishPresenceAsync(
        Guid hostId,
        string state,
        string? bootId,
        string? sessionId,
        IReadOnlyList<string>? capabilities,
        AgentMetrics? metrics,
        CancellationToken ct = default)
    {
        _logger.LogDebug("Local presence event for host {HostId}: {State}", hostId, state);
        return Task.CompletedTask;
    }

    public async Task PublishCommandAsync(Guid targetHostId, AgentCommandEnvelope command, CancellationToken ct = default)
    {
        _logger.LogDebug("Local command event for host {HostId}: {Type}", targetHostId, command.Type);
        await InvokeAllAsync(OnCommandReceived, new AgentCommandPayload(targetHostId, command, PodId));
    }

    public async Task PublishRpcResponseAsync(Guid hostId, AgentDetachedCommandResponse response, CancellationToken ct = default)
    {
        _logger.LogDebug("Local RPC response event for host {HostId}: {RequestId}", hostId, response.RequestId);
        await InvokeAllAsync(OnRpcResponseReceived, new AgentRpcResponsePayload(response.RequestId, hostId, response, PodId));
    }

    public Task PublishJobLogAsync(Guid jobId, long sequenceId, string streamType, string logLine, DateTimeOffset timestamp, CancellationToken ct = default)
    {
        return Task.CompletedTask;
    }

    public Task PublishJobStatusAsync(Guid jobId, string status, string? activeStep, CancellationToken ct = default)
    {
        return Task.CompletedTask;
    }

    // Single-instance mode: AgentConnectionManager.CanDeliverEnrollToken
    // rejects this bus for peer-relayed sessions, so the encrypted relay path
    // is never exercised in production here. The local dispatch below exists
    // only for symmetry with PublishCommandAsync and test harnesses; the
    // receiving handler still gates on IsLocallyConnected, so a dispatched
    // relay can never double-send to a host this instance already owns.
    public async Task PublishEnrollTokenRelayAsync(AgentEnrollTokenRelayPayload payload, CancellationToken ct = default)
    {
        _logger.LogDebug("Local ENROLL_TOKEN relay event for host {HostId}", payload.TargetHostId);
        await InvokeAllAsync(OnEnrollTokenRelayReceived, payload);
    }

    public async Task PublishEnrollTokenAckRelayAsync(AgentEnrollTokenAckRelayPayload payload, CancellationToken ct = default)
    {
        _logger.LogDebug("Local ENROLL_TOKEN_ACK relay event for host {HostId}", payload.HostId);
        await InvokeAllAsync(OnEnrollTokenAckRelayReceived, payload);
    }

    private static async Task InvokeAllAsync<T>(Func<T, Task>? handler, T payload)
    {
        if (handler == null) return;
        foreach (var d in handler.GetInvocationList().Cast<Func<T, Task>>())
        {
            await d(payload);
        }
    }
}
