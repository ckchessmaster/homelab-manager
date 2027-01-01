using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ControlPlane.Api.Features.Agents.Messaging;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Security;

namespace ControlPlane.Api.Features.Agents;

public class AgentSession
{
    public Guid HostId { get; init; }
    public string NodeId { get; init; } = string.Empty;
    public WebSocket? Socket { get; init; }
    public bool IsSimulated { get; init; }
    public DateTimeOffset ConnectedAt { get; init; } = DateTimeOffset.UtcNow;
    public SemaphoreSlim SendLock { get; } = new(1, 1);
    public AgentMetrics? LatestMetrics { get; set; }
    public AgentHardwareSummary? LatestHardware { get; set; }
    public DateTimeOffset? LastHeartbeatAt { get; set; }
    public string? KernelVersion { get; set; }
    public string? BootId { get; set; }
    public string? SessionId { get; set; }
    public IReadOnlyList<string>? Capabilities { get; set; }
    public string? InboundHost { get; init; }
    public string? InboundScheme { get; init; }
}

public record AgentRebootSnapshot(
    bool IsOnline,
    string? BootId,
    string? SessionId,
    string? KernelVersion,
    DateTimeOffset? ConnectedAt,
    DateTimeOffset? LastDisconnectedAt,
    IReadOnlyList<string> Capabilities);

public class AgentConnectionManager
{
    private readonly ConcurrentDictionary<Guid, AgentSession> _sessions = new();
    private readonly ConcurrentDictionary<Guid, RemoteAgentSession> _remoteSessions = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _lastDisconnectedAt = new();
    private readonly ConcurrentDictionary<Guid, string> _lastKnownBootId = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<AgentSession>> _reconnectWaiters = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<TaskCompletionSource<bool>, byte>> _presenceSignals = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<bool>> _rebootCommencingWaiters = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<AgentEnrollTokenAckMessage>> _enrollTokenAckWaiters = new();
    private readonly IAgentMessageBus? _messageBus;
    private readonly ISecretEncryptionService? _secretEncryption;
    private readonly ILogger<AgentConnectionManager> _logger;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public event Action<Guid, string?>? OnRebootCommencing;

    public AgentConnectionManager(
        ILogger<AgentConnectionManager> logger,
        IAgentMessageBus? messageBus = null,
        ISecretEncryptionService? secretEncryption = null)
    {
        _logger = logger;
        _messageBus = messageBus;
        _secretEncryption = secretEncryption;

        if (_messageBus != null)
        {
            _messageBus.OnPresenceReceived += HandleRemotePresenceAsync;
            _messageBus.OnCommandReceived += HandleRemoteCommandAsync;
            _messageBus.OnEnrollTokenRelayReceived += HandleRemoteEnrollTokenRelayAsync;
            _messageBus.OnEnrollTokenAckRelayReceived += HandleRemoteEnrollTokenAckRelayAsync;
        }
    }

    public AgentSession? GetSession(Guid hostId)
    {
        _sessions.TryGetValue(hostId, out var session);
        return session;
    }

    public AgentSession Register(Guid hostId, string nodeId, WebSocket socket, string? inboundHost = null, string? inboundScheme = null)
    {
        var session = new AgentSession
        {
            HostId = hostId,
            NodeId = nodeId,
            Socket = socket,
            ConnectedAt = DateTimeOffset.UtcNow,
            InboundHost = inboundHost,
            InboundScheme = inboundScheme
        };

        _sessions.AddOrUpdate(hostId, session, (key, oldSession) =>
        {
            try
            {
                if (oldSession.Socket?.State == WebSocketState.Open)
                {
                    _ = oldSession.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Replaced by new connection", CancellationToken.None);
                }
            }
            catch
            {
                // ignore
            }
            return session;
        });

        _remoteSessions.TryRemove(hostId, out _);

        _logger.LogInformation("Registered agent session for host {HostId} (Node: {NodeId})", hostId, nodeId);

        // Notify other pods of local registration
        if (_messageBus != null)
        {
            _ = _messageBus.PublishPresenceAsync(hostId, "Connected", session.BootId, session.SessionId, session.Capabilities);
        }

        // Resolve any waiters awaiting reconnection for this host
        if (_reconnectWaiters.TryRemove(hostId, out var waiter))
        {
            waiter.TrySetResult(session);
        }

        SignalPresenceChange(hostId);

        return session;
    }

    public AgentSession RegisterSimulated(Guid hostId, string nodeId)
    {
        var session = new AgentSession
        {
            HostId = hostId,
            NodeId = nodeId,
            IsSimulated = true,
            ConnectedAt = DateTimeOffset.UtcNow
        };

        _sessions[hostId] = session;
        _remoteSessions.TryRemove(hostId, out _);
        _logger.LogInformation("Registered simulated agent session for host {HostId} (Node: {NodeId})", hostId, nodeId);

        if (_messageBus != null)
        {
            _ = _messageBus.PublishPresenceAsync(hostId, "Connected", session.BootId, session.SessionId, session.Capabilities);
        }

        if (_reconnectWaiters.TryRemove(hostId, out var waiter))
        {
            waiter.TrySetResult(session);
        }

        SignalPresenceChange(hostId);

        return session;
    }

    public bool Unregister(Guid hostId, WebSocket? socket = null)
    {
        if (_sessions.TryGetValue(hostId, out var currentSession))
        {
            if (socket != null && !ReferenceEquals(currentSession.Socket, socket))
            {
                _logger.LogDebug("Ignoring unregister for host {HostId} because active session belongs to a different socket", hostId);
                return false;
            }

            if (((ICollection<KeyValuePair<Guid, AgentSession>>)_sessions).Remove(new KeyValuePair<Guid, AgentSession>(hostId, currentSession)))
            {
                _lastDisconnectedAt[hostId] = DateTimeOffset.UtcNow;
                _logger.LogInformation("Unregistered agent session for host {HostId}", hostId);

                if (_messageBus != null)
                {
                    _ = _messageBus.PublishPresenceAsync(hostId, "Disconnected");
                }

                SignalPresenceChange(hostId);

                return true;
            }
        }
        return false;
    }

    public bool IsOnline(Guid hostId)
    {
        if (_sessions.TryGetValue(hostId, out var session))
        {
            if (session.IsSimulated) return true;
            return session.Socket != null && session.Socket.State == WebSocketState.Open;
        }

        if (_remoteSessions.TryGetValue(hostId, out var remote))
        {
            return DateTimeOffset.UtcNow - remote.LastSeenAt < TimeSpan.FromSeconds(45);
        }

        return false;
    }

    /// <summary>
    /// True when the host's WebSocket session is held by THIS replica with an
    /// open socket — i.e. frames can actually be pushed to it locally.
    /// <see cref="IsOnline"/> also counts presence relayed from peer replicas
    /// via the message bus, which cannot receive direct sends (review #9):
    /// endpoints that must PUSH a frame (e.g. ENROLL_TOKEN) must gate on this
    /// method so they fail fast with an actionable message instead of issuing
    /// state (tokens) that cannot be delivered.
    /// </summary>
    public bool IsLocallyConnected(Guid hostId)
    {
        if (_sessions.TryGetValue(hostId, out var session))
        {
            // Simulated sessions have no socket to push frames through.
            if (session.IsSimulated) return false;
            return session.Socket != null && session.Socket.State == WebSocketState.Open;
        }

        return false;
    }

    /// <summary>
    /// True when an ENROLL_TOKEN frame for this host can actually be DELIVERED
    /// from this replica — either over the local socket, or via the encrypted
    /// inter-pod relay to the replica holding the session. Endpoints gate the
    /// "Migrate via Agent" action on this BEFORE minting a token: a false here
    /// means neither delivery path exists (single-instance InMemory bus with a
    /// peer-held session, or no AES-256-GCM encryption service configured), so
    /// the request must fail fast instead of issuing an undeliverable credential.
    /// The relay path additionally requires a non-InMemory message bus: only
    /// PostgresAgentMessageBus (LISTEN/NOTIFY) spans replicas.
    /// </summary>
    public bool CanDeliverEnrollToken(Guid hostId)
    {
        if (IsLocallyConnected(hostId))
        {
            return true;
        }

        // Simulated (demo-mode) sessions have no real agent anywhere to stage
        // a token: never advertise relay delivery for them (IsOnline counts
        // simulated sessions as online, which would otherwise hang the relay
        // until its deadline instead of failing fast).
        if (_sessions.TryGetValue(hostId, out var local) && local.IsSimulated)
        {
            return false;
        }

        return IsOnline(hostId)
            && _messageBus is not null
            && _messageBus is not InMemoryAgentMessageBus
            && _secretEncryption is not null;
    }

    public IReadOnlyCollection<Guid> GetOnlineHostIds()
    {
        var localOnline = _sessions
            .Where(s => s.Value.IsSimulated || (s.Value.Socket != null && s.Value.Socket.State == WebSocketState.Open))
            .Select(s => s.Key);

        var remoteOnline = _remoteSessions
            .Where(r => DateTimeOffset.UtcNow - r.Value.LastSeenAt < TimeSpan.FromSeconds(45))
            .Select(r => r.Key);

        return localOnline.Union(remoteOnline).ToList();
    }

    public void UpdateMetrics(Guid hostId, AgentMetrics? metrics)
    {
        if (_sessions.TryGetValue(hostId, out var session))
        {
            session.LatestMetrics = metrics;
            session.LastHeartbeatAt = DateTimeOffset.UtcNow;
        }
    }

    public void UpdateHeartbeat(Guid hostId, AgentHeartbeatMessage heartbeat)
    {
        if (_sessions.TryGetValue(hostId, out var session))
        {
            var previousBootId = session.BootId
                ?? (_lastKnownBootId.TryGetValue(hostId, out var knownBoot) ? knownBoot : null);

            session.LatestMetrics = heartbeat.Metrics;
            session.LastHeartbeatAt = DateTimeOffset.UtcNow;
            if (heartbeat.Hardware != null)
            {
                session.LatestHardware = heartbeat.Hardware;
            }
            if (!string.IsNullOrWhiteSpace(heartbeat.KernelVersion))
            {
                session.KernelVersion = heartbeat.KernelVersion;
            }
            if (!string.IsNullOrWhiteSpace(heartbeat.BootId))
            {
                session.BootId = heartbeat.BootId;
                _lastKnownBootId[hostId] = heartbeat.BootId;
            }
            if (!string.IsNullOrWhiteSpace(heartbeat.SessionId))
            {
                session.SessionId = heartbeat.SessionId;
            }
            if (heartbeat.Capabilities != null)
            {
                session.Capabilities = heartbeat.Capabilities.ToList();
            }

            if (_messageBus != null)
            {
                _ = _messageBus.PublishPresenceAsync(hostId, "Heartbeat", session.BootId, session.SessionId, session.Capabilities, session.LatestMetrics);
            }

            var bootIdChanged = !string.IsNullOrWhiteSpace(previousBootId)
                && !string.IsNullOrWhiteSpace(heartbeat.BootId)
                && !string.Equals(previousBootId, heartbeat.BootId, StringComparison.Ordinal);

            if (bootIdChanged && _reconnectWaiters.TryRemove(hostId, out var waiter))
            {
                waiter.TrySetResult(session);
            }

            SignalPresenceChange(hostId);
        }
    }

    public void SyncRemotePresence(IEnumerable<(Guid HostId, DateTimeOffset LastSeenAt)> activeHosts)
    {
        foreach (var (hostId, lastSeenAt) in activeHosts)
        {
            if (!_sessions.ContainsKey(hostId))
            {
                _remoteSessions.AddOrUpdate(
                    hostId,
                    _ => new RemoteAgentSession(hostId, "remote", lastSeenAt),
                    (_, existing) => lastSeenAt > existing.LastSeenAt
                        ? existing with { LastSeenAt = lastSeenAt }
                        : existing
                );
            }
        }
    }

    public AgentRebootSnapshot GetRebootSnapshot(Guid hostId)
    {
        DateTimeOffset? lastDisconnectedAt = _lastDisconnectedAt.TryGetValue(hostId, out var disc) ? disc : null;

        if (_sessions.TryGetValue(hostId, out var local))
        {
            var online = local.IsSimulated || (local.Socket != null && local.Socket.State == WebSocketState.Open);
            return new AgentRebootSnapshot(
                online,
                local.BootId,
                local.SessionId,
                local.KernelVersion,
                local.ConnectedAt,
                lastDisconnectedAt,
                local.Capabilities ?? Array.Empty<string>());
        }

        if (_remoteSessions.TryGetValue(hostId, out var remote))
        {
            var online = DateTimeOffset.UtcNow - remote.LastSeenAt < TimeSpan.FromSeconds(45);
            return new AgentRebootSnapshot(
                online,
                remote.BootId,
                remote.SessionId,
                null,
                remote.ConnectedAt,
                lastDisconnectedAt,
                (IReadOnlyList<string>?)remote.Capabilities ?? Array.Empty<string>());
        }

        return new AgentRebootSnapshot(
            false,
            null,
            null,
            null,
            null,
            lastDisconnectedAt,
            Array.Empty<string>());
    }

    public bool HasCapability(Guid hostId, string capability)
    {
        if (string.IsNullOrWhiteSpace(capability))
        {
            return false;
        }

        IReadOnlyList<string>? caps = null;
        if (_sessions.TryGetValue(hostId, out var local))
        {
            caps = local.Capabilities;
        }
        else if (_remoteSessions.TryGetValue(hostId, out var remote))
        {
            caps = remote.Capabilities;
        }

        return caps != null && caps.Any(c => string.Equals(c, capability, StringComparison.OrdinalIgnoreCase));
    }

    public string? GetBootId(Guid hostId)
    {
        if (_sessions.TryGetValue(hostId, out var local))
        {
            return local.BootId;
        }
        if (_remoteSessions.TryGetValue(hostId, out var remote))
        {
            return remote.BootId;
        }
        return null;
    }

    public string? GetSessionId(Guid hostId)
    {
        if (_sessions.TryGetValue(hostId, out var local))
        {
            return local.SessionId;
        }
        if (_remoteSessions.TryGetValue(hostId, out var remote))
        {
            return remote.SessionId;
        }
        return null;
    }

    public bool IsReconnectedSince(
        Guid hostId,
        string? preRebootBootId,
        string? preRebootSessionId,
        DateTimeOffset? rebootDispatchedAt)
    {
        var snapshot = GetRebootSnapshot(hostId);
        if (!snapshot.IsOnline)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(preRebootBootId))
        {
            // When pre-reboot BootId is known, require a confirmed differing BootId to prove OS restart
            return !string.IsNullOrWhiteSpace(snapshot.BootId)
                && !string.Equals(preRebootBootId, snapshot.BootId, StringComparison.Ordinal);
        }

        if (!string.IsNullOrWhiteSpace(preRebootSessionId)
            && !string.IsNullOrWhiteSpace(snapshot.SessionId)
            && !string.Equals(preRebootSessionId, snapshot.SessionId, StringComparison.Ordinal))
        {
            if (!rebootDispatchedAt.HasValue || !snapshot.ConnectedAt.HasValue || snapshot.ConnectedAt.Value > rebootDispatchedAt.Value)
            {
                return true;
            }
        }

        if (rebootDispatchedAt.HasValue)
        {
            if (snapshot.ConnectedAt.HasValue && snapshot.ConnectedAt.Value > rebootDispatchedAt.Value)
            {
                if (!snapshot.LastDisconnectedAt.HasValue || snapshot.ConnectedAt.Value >= snapshot.LastDisconnectedAt.Value)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public string? GetKernelVersion(Guid hostId)
    {
        if (_sessions.TryGetValue(hostId, out var session))
        {
            return session.KernelVersion;
        }
        return null;
    }

    public AgentMetrics? GetLatestMetrics(Guid hostId)
    {
        if (_sessions.TryGetValue(hostId, out var session))
        {
            return session.LatestMetrics;
        }
        if (_remoteSessions.TryGetValue(hostId, out var remote) &&
            DateTimeOffset.UtcNow - remote.LastSeenAt < TimeSpan.FromSeconds(45))
        {
            return remote.LatestMetrics;
        }
        return null;
    }

    public AgentHardwareSummary? GetLatestHardware(Guid hostId)
    {
        if (_sessions.TryGetValue(hostId, out var session))
        {
            return session.LatestHardware;
        }
        return null;
    }

    public async Task<bool> SendCommandAsync(Guid hostId, AgentCommandEnvelope command, CancellationToken ct = default)
    {
        if (_sessions.TryGetValue(hostId, out var session))
        {
            return await SendLocalCommandAsync(session, hostId, command, ct);
        }

        // Host is not connected to this pod locally. Forward via message bus if available and host is online
        if (_messageBus != null && IsOnline(hostId))
        {
            _logger.LogInformation("Broadcasting command {CommandType} for host {HostId} across pods via message bus", command.Type, hostId);
            await _messageBus.PublishCommandAsync(hostId, command, ct);
            return true;
        }

        _logger.LogWarning("Cannot send command to host {HostId}: agent is not connected on any pod", hostId);
        return false;
    }

    private async Task<bool> SendLocalCommandAsync(AgentSession session, Guid hostId, AgentCommandEnvelope command, CancellationToken ct)
    {
        if (session.IsSimulated)
        {
            _logger.LogInformation("Dispatched simulated command {CommandType} to host {HostId}", command.Type, hostId);
            return true;
        }

        if (session.Socket == null || session.Socket.State != WebSocketState.Open)
        {
            _logger.LogWarning("Cannot send command to host {HostId}: agent socket is not open", hostId);
            return false;
        }

        var json = JsonSerializer.Serialize(command, JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);

        await session.SendLock.WaitAsync(ct);
        try
        {
            if (session.Socket.State != WebSocketState.Open)
            {
                return false;
            }

            await session.Socket.SendAsync(
                new ArraySegment<byte>(bytes),
                WebSocketMessageType.Text,
                true,
                ct
            );
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send command to host {HostId}", hostId);
            return false;
        }
        finally
        {
            session.SendLock.Release();
        }
    }

    private Task HandleRemotePresenceAsync(AgentPresencePayload payload)
    {
        if (payload.State is "Connected" or "Heartbeat")
        {
            _remoteSessions.TryGetValue(payload.HostId, out var existingRemote);
            var previousBootId = existingRemote?.BootId
                ?? (_lastKnownBootId.TryGetValue(payload.HostId, out var knownBoot) ? knownBoot : null);

            var bootIdChanged = !string.IsNullOrWhiteSpace(previousBootId)
                && !string.IsNullOrWhiteSpace(payload.BootId)
                && !string.Equals(previousBootId, payload.BootId, StringComparison.Ordinal);

            if (!string.IsNullOrWhiteSpace(payload.BootId))
            {
                _lastKnownBootId[payload.HostId] = payload.BootId;
            }

            RemoteAgentSession? updatedRemote = existingRemote;
            if (!_sessions.ContainsKey(payload.HostId))
            {
                var isConnectedEvent = string.Equals(payload.State, "Connected", StringComparison.Ordinal);
                var connectedAt = isConnectedEvent
                    ? payload.Timestamp
                    : existingRemote?.ConnectedAt;
                var bootId = !string.IsNullOrWhiteSpace(payload.BootId)
                    ? payload.BootId
                    : (isConnectedEvent ? null : existingRemote?.BootId);
                var sessionId = !string.IsNullOrWhiteSpace(payload.SessionId)
                    ? payload.SessionId
                    : (isConnectedEvent ? null : existingRemote?.SessionId);
                var capabilities = payload.Capabilities != null
                    ? new List<string>(payload.Capabilities)
                    : (isConnectedEvent ? null : existingRemote?.Capabilities);
                var metrics = payload.Metrics ?? (isConnectedEvent ? null : existingRemote?.LatestMetrics);

                updatedRemote = new RemoteAgentSession(
                    payload.HostId,
                    payload.PodId,
                    payload.Timestamp,
                    connectedAt,
                    bootId,
                    sessionId,
                    capabilities,
                    metrics);
                _remoteSessions[payload.HostId] = updatedRemote;
            }

            // Never resolve reconnect waiters on routine Heartbeat unless a confirmed BootId change occurred
            if ((string.Equals(payload.State, "Connected", StringComparison.Ordinal) || bootIdChanged)
                && _reconnectWaiters.TryRemove(payload.HostId, out var waiter))
            {
                waiter.TrySetResult(new AgentSession
                {
                    HostId = payload.HostId,
                    NodeId = payload.PodId,
                    IsSimulated = false,
                    ConnectedAt = updatedRemote?.ConnectedAt ?? payload.Timestamp,
                    BootId = updatedRemote?.BootId ?? payload.BootId,
                    SessionId = updatedRemote?.SessionId ?? payload.SessionId,
                    Capabilities = updatedRemote?.Capabilities ?? payload.Capabilities
                });
            }

            SignalPresenceChange(payload.HostId);
        }
        else if (payload.State == "Disconnected")
        {
            _remoteSessions.TryRemove(payload.HostId, out _);
            _lastDisconnectedAt[payload.HostId] = payload.Timestamp;
            SignalPresenceChange(payload.HostId);
        }
        else if (payload.State.StartsWith("RebootCommencing", StringComparison.OrdinalIgnoreCase))
        {
            var parts = payload.State.Split(':', 2);
            var jobId = parts.Length > 1 ? parts[1] : null;
            NotifyRebootCommencing(payload.HostId, jobId, broadcast: false);
        }

        return Task.CompletedTask;
    }

    private async Task HandleRemoteCommandAsync(AgentCommandPayload payload)
    {
        if (_sessions.TryGetValue(payload.TargetHostId, out var session))
        {
            _logger.LogInformation("Executing inter-pod forwarded command {CommandType} for host {HostId}", payload.Command.Type, payload.TargetHostId);
            await SendLocalCommandAsync(session, payload.TargetHostId, payload.Command, CancellationToken.None);
        }
    }

    public async Task<AgentSession> WaitForReconnectAsync(Guid hostId, TimeSpan timeout, CancellationToken ct = default)
    {
        if (_sessions.TryGetValue(hostId, out var existingSession) && existingSession.IsSimulated)
        {
            return existingSession;
        }

        var tcs = _reconnectWaiters.GetOrAdd(hostId, _ => new TaskCompletionSource<AgentSession>(TaskCreationOptions.RunContinuationsAsynchronously));

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(timeout);

        using var registration = linkedCts.Token.Register(() =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
            }
            else
            {
                tcs.TrySetException(new TimeoutException($"Agent for host {hostId} did not reconnect within {timeout.TotalSeconds} seconds."));
            }
            _reconnectWaiters.TryRemove(new KeyValuePair<Guid, TaskCompletionSource<AgentSession>>(hostId, tcs));
        });

        try
        {
            return await tcs.Task;
        }
        finally
        {
            _reconnectWaiters.TryRemove(new KeyValuePair<Guid, TaskCompletionSource<AgentSession>>(hostId, tcs));
        }
    }

    public async Task<AgentSession> WaitForReconnectAsync(
        Guid hostId,
        TimeSpan timeout,
        string? preRebootBootId,
        string? preRebootSessionId,
        DateTimeOffset? rebootDispatchedAt,
        CancellationToken ct = default)
    {
        if (_sessions.TryGetValue(hostId, out var existingSession) && existingSession.IsSimulated)
        {
            return existingSession;
        }

        if (string.IsNullOrWhiteSpace(preRebootBootId)
            && string.IsNullOrWhiteSpace(preRebootSessionId)
            && !rebootDispatchedAt.HasValue)
        {
            return await WaitForReconnectAsync(hostId, timeout, ct);
        }

        var deadline = DateTimeOffset.UtcNow + timeout;

        while (true)
        {
            if (IsReconnectedSince(hostId, preRebootBootId, preRebootSessionId, rebootDispatchedAt))
            {
                return BuildSessionSnapshot(hostId);
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException($"Agent for host {hostId} did not reconnect within {timeout.TotalSeconds} seconds.");
            }

            var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var waiters = _presenceSignals.GetOrAdd(hostId, _ => new ConcurrentDictionary<TaskCompletionSource<bool>, byte>());
            waiters[signal] = 0;

            try
            {
                if (IsReconnectedSince(hostId, preRebootBootId, preRebootSessionId, rebootDispatchedAt))
                {
                    return BuildSessionSnapshot(hostId);
                }

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linkedCts.CancelAfter(remaining);

                using var registration = linkedCts.Token.Register(() =>
                {
                    if (ct.IsCancellationRequested)
                    {
                        signal.TrySetCanceled(ct);
                    }
                    else
                    {
                        signal.TrySetResult(false);
                    }
                });

                await signal.Task;
            }
            finally
            {
                waiters.TryRemove(signal, out _);
            }
        }
    }

    private AgentSession BuildSessionSnapshot(Guid hostId)
    {
        if (_sessions.TryGetValue(hostId, out var local))
        {
            return local;
        }

        if (_remoteSessions.TryGetValue(hostId, out var remote))
        {
            return new AgentSession
            {
                HostId = hostId,
                NodeId = remote.PodId,
                IsSimulated = false,
                ConnectedAt = remote.ConnectedAt ?? remote.LastSeenAt,
                BootId = remote.BootId,
                SessionId = remote.SessionId,
                Capabilities = remote.Capabilities
            };
        }

        return new AgentSession
        {
            HostId = hostId,
            IsSimulated = false
        };
    }

    private void SignalPresenceChange(Guid hostId)
    {
        if (_presenceSignals.TryGetValue(hostId, out var waiters))
        {
            foreach (var signal in waiters.Keys)
            {
                signal.TrySetResult(true);
            }
        }
    }

    public void NotifyRebootCommencing(Guid hostId, string? jobId, bool broadcast = true)
    {
        _logger.LogInformation("Agent acknowledged reboot commencing for host {HostId} (Job: {JobId})", hostId, jobId);
        if (_rebootCommencingWaiters.TryRemove(hostId, out var waiter))
        {
            waiter.TrySetResult(true);
        }
        OnRebootCommencing?.Invoke(hostId, jobId);

        if (broadcast && _messageBus != null)
        {
            _ = _messageBus.PublishPresenceAsync(hostId, $"RebootCommencing:{jobId}");
        }
    }

    public async Task<bool> WaitForRebootCommencingAsync(Guid hostId, TimeSpan timeout, CancellationToken ct = default)
    {
        var tcs = _rebootCommencingWaiters.GetOrAdd(hostId, _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(timeout);

        using var registration = linkedCts.Token.Register(() =>
        {
            tcs.TrySetResult(false);
            _rebootCommencingWaiters.TryRemove(new KeyValuePair<Guid, TaskCompletionSource<bool>>(hostId, tcs));
        });

        try
        {
            return await tcs.Task;
        }
        finally
        {
            _rebootCommencingWaiters.TryRemove(new KeyValuePair<Guid, TaskCompletionSource<bool>>(hostId, tcs));
        }
    }

    /// <summary>
    /// Sends an ENROLL_TOKEN envelope to the agent and waits for the ACK.
    /// The raw token is NEVER logged.
    ///
    /// Delivery paths (multi-replica safe):
    ///  1. LOCAL — this replica holds the agent's open WebSocket: the frame is
    ///     pushed directly under the session SendLock.
    ///  2. RELAY — a peer replica holds the session: the token is encrypted
    ///     (AES-256-GCM, shared CONTROLPLANE_MASTER_KEY) and published on the
    ///     inter-pod bus; the holding replica decrypts it in memory and pushes
    ///     the frame locally, then relays the ACK outcome back. Plaintext
    ///     tokens NEVER travel on the bus — if encryption is unavailable the
    ///     relay FAILS CLOSED (returns null) before anything is published.
    /// </summary>
    public async Task<AgentEnrollTokenAckMessage?> SendEnrollTokenAsync(
        Guid hostId,
        AgentEnrollTokenEnvelope envelope,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        // Local path: this replica owns a pushable socket for the host.
        if (_sessions.TryGetValue(hostId, out var localSession) &&
            !localSession.IsSimulated &&
            localSession.Socket != null &&
            localSession.Socket.State == WebSocketState.Open)
        {
            return await SendEnrollTokenLocallyAsync(hostId, envelope, timeout, ct);
        }

        // Cross-replica relay path: the session lives on a peer replica and an
        // encrypted bus + encryption service are available (CanDeliverEnrollToken
        // also covers the IsOnline check).
        if (CanDeliverEnrollToken(hostId))
        {
            return await RelayEnrollTokenAcrossPodsAsync(hostId, envelope, timeout, ct);
        }

        _logger.LogWarning("Cannot send ENROLL_TOKEN: no deliverable session for host {HostId}", hostId);
        return null;
    }

    /// <summary>
    /// Pushes the ENROLL_TOKEN frame over THIS replica's local socket and waits
    /// for the agent's ACK under a single bounded deadline.
    /// </summary>
    private async Task<AgentEnrollTokenAckMessage?> SendEnrollTokenLocallyAsync(
        Guid hostId,
        AgentEnrollTokenEnvelope envelope,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (!_sessions.TryGetValue(hostId, out var session) ||
            session.IsSimulated ||
            session.Socket == null ||
            session.Socket.State != WebSocketState.Open)
        {
            _logger.LogWarning("Cannot send ENROLL_TOKEN locally: no open socket for host {HostId}", hostId);
            return null;
        }

        // Register ACK waiter
        var tcs = new TaskCompletionSource<AgentEnrollTokenAckMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _enrollTokenAckWaiters[envelope.RequestId] = tcs;

        try
        {
            // ONE bounded deadline covers the whole exchange (send + ACK wait):
            // two sequential timeouts could block the caller for up to 2x the
            // configured timeout (review note).
            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadlineCts.CancelAfter(timeout);

            // Send the envelope (never log the payload or token!) under the
            // session's SendLock: WebSocket sockets do not support concurrent
            // SendAsync calls (review #4) and other dispatch paths (commands,
            // reboots, PoE) may be writing to the same socket concurrently.
            var json = JsonSerializer.Serialize(envelope, JsonOptions);
            var bytes = Encoding.UTF8.GetBytes(json);

            await session.SendLock.WaitAsync(deadlineCts.Token);
            try
            {
                if (session.Socket.State != WebSocketState.Open)
                {
                    _logger.LogWarning("Socket closed while acquiring SendLock for host {HostId}", hostId);
                    return null;
                }

                await session.Socket.SendAsync(
                    new ArraySegment<byte>(bytes),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    deadlineCts.Token);
            }
            finally
            {
                session.SendLock.Release();
            }

            _logger.LogInformation("Sent ENROLL_TOKEN to host {HostId} (requestId={RequestId})", hostId, envelope.RequestId);

            // Wait for ACK within the same deadline
            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(Timeout.Infinite, deadlineCts.Token));

            if (completedTask == tcs.Task)
            {
                var ack = await tcs.Task;
                _logger.LogInformation("Received ENROLL_TOKEN_ACK for host {HostId} (requestId={RequestId}, status={Status})",
                    hostId, envelope.RequestId, ack.Status);
                return ack;
            }

            // Timeout
            _logger.LogWarning("ENROLL_TOKEN_ACK timeout for host {HostId} (requestId={RequestId})", hostId, envelope.RequestId);
            return null;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("ENROLL_TOKEN send or wait canceled for host {HostId} (requestId={RequestId})", hostId, envelope.RequestId);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending ENROLL_TOKEN to host {HostId} (requestId={RequestId})", hostId, envelope.RequestId);
            return null;
        }
        finally
        {
            _enrollTokenAckWaiters.TryRemove(envelope.RequestId, out _);
        }
    }

    /// <summary>
    /// Cross-replica ENROLL_TOKEN delivery: encrypts the token with the shared
    /// AES-256-GCM master key, publishes the ciphertext on the inter-pod bus
    /// for the replica holding the agent's WebSocket, and waits for the ACK to
    /// be relayed back. FAILS CLOSED — no plaintext token is ever published,
    /// and a missing/failed encryption step aborts before any bus write.
    /// The raw token and the encrypted envelope are NEVER logged.
    /// </summary>
    private async Task<AgentEnrollTokenAckMessage?> RelayEnrollTokenAcrossPodsAsync(
        Guid hostId,
        AgentEnrollTokenEnvelope envelope,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (_messageBus is null || _secretEncryption is null)
        {
            // CanDeliverEnrollToken already gates on both; defensive only.
            _logger.LogWarning("Cannot relay ENROLL_TOKEN for host {HostId}: inter-pod bus or encryption service unavailable", hostId);
            return null;
        }

        // Encrypt BEFORE anything is published. Verify the output really is in
        // the encrypted envelope format — a misconfigured key provider that
        // silently returns plaintext must never leak a token onto pg_notify.
        string encryptedToken;
        try
        {
            encryptedToken = _secretEncryption.Encrypt(envelope.Token);
        }
        catch (Exception ex)
        {
            // Log the failure WITHOUT the token or payload.
            _logger.LogError(ex, "Failed to encrypt ENROLL_TOKEN for cross-pod relay to host {HostId} (requestId={RequestId})", hostId, envelope.RequestId);
            return null;
        }

        if (!_secretEncryption.IsEncrypted(encryptedToken))
        {
            _logger.LogError(
                "ENROLL_TOKEN relay aborted for host {HostId} (requestId={RequestId}): encryption service produced non-encrypted output",
                hostId, envelope.RequestId);
            return null;
        }

        // Register the ACK waiter BEFORE publishing so a fast peer ACK cannot
        // be missed between publish and registration.
        var tcs = new TaskCompletionSource<AgentEnrollTokenAckMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _enrollTokenAckWaiters[envelope.RequestId] = tcs;

        try
        {
            // ONE bounded deadline covers publish + relayed-ACK wait (same
            // rationale as the local path).
            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadlineCts.CancelAfter(timeout);

            var payload = new AgentEnrollTokenRelayPayload(
                RequestId: envelope.RequestId,
                TargetHostId: hostId,
                EncryptedToken: encryptedToken,
                HubUrl: envelope.HubUrl,
                NodeId: envelope.NodeId,
                TimeoutMs: (int)Math.Clamp(timeout.TotalMilliseconds, 1000, 15000),
                OriginPodId: _messageBus.PodId);

            await _messageBus.PublishEnrollTokenRelayAsync(payload, deadlineCts.Token);

            _logger.LogInformation(
                "Published encrypted ENROLL_TOKEN relay for host {HostId} (requestId={RequestId}) to the holding replica",
                hostId, envelope.RequestId);

            // Wait for the relayed ACK within the same deadline
            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(Timeout.Infinite, deadlineCts.Token));

            if (completedTask == tcs.Task)
            {
                var ack = await tcs.Task;
                _logger.LogInformation(
                    "Received ENROLL_TOKEN_ACK via relay for host {HostId} (requestId={RequestId}, status={Status})",
                    hostId, envelope.RequestId, ack.Status);
                return ack;
            }

            _logger.LogWarning("ENROLL_TOKEN_ACK relay timeout for host {HostId} (requestId={RequestId})", hostId, envelope.RequestId);
            return null;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("ENROLL_TOKEN relay send or wait canceled for host {HostId} (requestId={RequestId})", hostId, envelope.RequestId);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error relaying ENROLL_TOKEN for host {HostId} (requestId={RequestId})", hostId, envelope.RequestId);
            return null;
        }
        finally
        {
            _enrollTokenAckWaiters.TryRemove(envelope.RequestId, out _);
        }
    }

    /// <summary>
    /// HOLDING-replica side of the relay: decrypts the token in memory, pushes
    /// ENROLL_TOKEN over the locally held socket, and relays the agent's ACK
    /// outcome (status + secret-free error only) back to the origin pod.
    /// </summary>
    private async Task HandleRemoteEnrollTokenRelayAsync(AgentEnrollTokenRelayPayload payload)
    {
        // Another replica owns the session (or it moved while in flight): only
        // the replica holding the open socket may push the frame.
        if (!IsLocallyConnected(payload.TargetHostId))
        {
            return;
        }

        if (_messageBus is null)
        {
            return;
        }

        // FAIL CLOSED on the receiving side as well: a plaintext (or missing)
        // token payload must never be staged — e.g. replicas running with
        // mismatched encryption configuration reject rather than half-enroll.
        if (_secretEncryption is null || !_secretEncryption.IsEncrypted(payload.EncryptedToken))
        {
            _logger.LogWarning(
                "Ignoring ENROLL_TOKEN relay for host {HostId} (requestId={RequestId}): encrypted token payload required on holding replica",
                payload.TargetHostId, payload.RequestId);
            await PublishEnrollTokenAckRelayAsync(payload.RequestId, payload.TargetHostId, "failed", "Encrypted token payload required on holding replica.");
            return;
        }

        string token;
        try
        {
            token = _secretEncryption.Decrypt(payload.EncryptedToken);
        }
        catch (Exception ex)
        {
            // Typically a CONTROLPLANE_MASTER_KEY mismatch across replicas.
            // Log the exception only — NEVER the ciphertext or plaintext.
            _logger.LogError(ex, "Could not decrypt relayed ENROLL_TOKEN for host {HostId} (requestId={RequestId})", payload.TargetHostId, payload.RequestId);
            await PublishEnrollTokenAckRelayAsync(payload.RequestId, payload.TargetHostId, "failed", "Could not decrypt relayed token on holding replica.");
            return;
        }

        var timeout = TimeSpan.FromMilliseconds(Math.Clamp(payload.TimeoutMs, 1000, 15000));
        var localEnvelope = new AgentEnrollTokenEnvelope
        {
            RequestId = payload.RequestId,
            Token = token,
            HubUrl = payload.HubUrl,
            NodeId = payload.NodeId
        };

        AgentEnrollTokenAckMessage? ack = null;
        try
        {
            ack = await SendEnrollTokenLocallyAsync(payload.TargetHostId, localEnvelope, timeout, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Local ENROLL_TOKEN send failed on holding replica for host {HostId} (requestId={RequestId})", payload.TargetHostId, payload.RequestId);
        }

        if (ack is null)
        {
            // Send failure/timeout on the holding replica: relay a failed ACK
            // so the origin pod fails fast and rolls back immediately instead
            // of waiting out its own deadline.
            await PublishEnrollTokenAckRelayAsync(
                payload.RequestId, payload.TargetHostId, "failed",
                "Agent staging send failed or timed out on holding replica.");
            return;
        }

        await PublishEnrollTokenAckRelayAsync(payload.RequestId, payload.TargetHostId, ack.Status, ack.Error);
    }

    /// <summary>
    /// ORIGIN-replica side of the relay: completes the pending ENROLL_TOKEN_ACK
    /// waiter with the outcome relayed back by the holding replica.
    /// </summary>
    private Task HandleRemoteEnrollTokenAckRelayAsync(AgentEnrollTokenAckRelayPayload payload)
    {
        CompleteEnrollTokenAck(new AgentEnrollTokenAckMessage
        {
            RequestId = payload.RequestId,
            Status = payload.Status,
            Error = payload.Error
        });
        return Task.CompletedTask;
    }

    /// <summary>
    /// Publishes an ENROLL_TOKEN_ACK relay (status + secret-free error only).
    /// Publish failures are logged secret-free and swallowed: the origin pod's
    /// bounded deadline remains the ultimate backstop.
    /// </summary>
    private async Task PublishEnrollTokenAckRelayAsync(string requestId, Guid hostId, string status, string? error)
    {
        if (_messageBus is null)
        {
            return;
        }

        try
        {
            await _messageBus.PublishEnrollTokenAckRelayAsync(
                new AgentEnrollTokenAckRelayPayload(requestId, hostId, status, error, _messageBus.PodId));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to publish ENROLL_TOKEN_ACK relay for host {HostId} (requestId={RequestId})", hostId, requestId);
        }
    }

    /// <summary>
    /// Completes a pending ENROLL_TOKEN_ACK waiter when the agent sends the ACK message.
    /// </summary>
    public void CompleteEnrollTokenAck(AgentEnrollTokenAckMessage ack)
    {
        if (_enrollTokenAckWaiters.TryRemove(ack.RequestId, out var tcs))
        {
            tcs.TrySetResult(ack);
        }
    }
}
