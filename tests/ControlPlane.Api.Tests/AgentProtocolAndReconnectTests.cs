using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Messaging;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Orchestration.Temporal;
using ControlPlane.Api.Hubs;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using EFCore.NamingConventions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

public class AgentProtocolAndReconnectTests
{
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    private sealed class FakeAgentWebSocket : WebSocket
    {
        private readonly Action<AgentCommandEnvelope>? _onCommandSent;
        private WebSocketState _state = WebSocketState.Open;

        public List<AgentCommandEnvelope> SentEnvelopes { get; } = new();

        public FakeAgentWebSocket(Action<AgentCommandEnvelope>? onCommandSent = null)
        {
            _onCommandSent = onCommandSent;
        }

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort() => _state = WebSocketState.Aborted;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override void Dispose() => _state = WebSocketState.Closed;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => Task.FromCanceled<WebSocketReceiveResult>(cancellationToken);

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            var json = Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count);
            var envelope = JsonSerializer.Deserialize<AgentCommandEnvelope>(json, WebJsonOptions);
            if (envelope != null)
            {
                SentEnvelopes.Add(envelope);
                _onCommandSent?.Invoke(envelope);
            }
            return Task.CompletedTask;
        }
    }

    private sealed class TestBrokerBus : IAgentMessageBus
    {
        private readonly List<TestBrokerBus> _peers;

        public string PodId { get; }

        public event Func<AgentPresencePayload, Task>? OnPresenceReceived;
        public event Func<AgentCommandPayload, Task>? OnCommandReceived;
        public event Func<AgentRpcResponsePayload, Task>? OnRpcResponseReceived;
        public event Func<JobLogPayload, Task>? OnJobLogReceived;
        public event Func<JobStatusPayload, Task>? OnJobStatusReceived;

        public TestBrokerBus(string podId, List<TestBrokerBus> peers)
        {
            PodId = podId;
            _peers = peers;
            _peers.Add(this);
        }

        public Task PublishPresenceAsync(Guid hostId, string state, CancellationToken ct = default)
            => PublishPresenceAsync(hostId, state, null, null, null, ct);

        public async Task PublishPresenceAsync(
            Guid hostId,
            string state,
            string? bootId,
            string? sessionId,
            IReadOnlyList<string>? capabilities,
            CancellationToken ct = default)
        {
            var payload = new AgentPresencePayload(
                hostId,
                state,
                PodId,
                DateTimeOffset.UtcNow,
                bootId,
                sessionId,
                capabilities != null ? new List<string>(capabilities) : null);

            foreach (var peer in _peers.Where(p => p.PodId != PodId))
            {
                await peer.DeliverPresenceAsync(payload);
            }
        }

        public async Task PublishCommandAsync(Guid targetHostId, AgentCommandEnvelope command, CancellationToken ct = default)
        {
            var payload = new AgentCommandPayload(targetHostId, command, PodId);
            foreach (var peer in _peers.Where(p => p.PodId != PodId))
            {
                if (peer.OnCommandReceived != null)
                {
                    await peer.OnCommandReceived.Invoke(payload);
                }
            }
        }

        public async Task PublishRpcResponseAsync(Guid hostId, AgentDetachedCommandResponse response, CancellationToken ct = default)
        {
            var payload = new AgentRpcResponsePayload(response.RequestId, hostId, response, PodId);
            foreach (var peer in _peers.Where(p => p.PodId != PodId))
            {
                if (peer.OnRpcResponseReceived != null)
                {
                    await peer.OnRpcResponseReceived.Invoke(payload);
                }
            }
        }

        public async Task PublishJobLogAsync(Guid jobId, long sequenceId, string streamType, string logLine, DateTimeOffset timestamp, CancellationToken ct = default)
        {
            var payload = new JobLogPayload(jobId, sequenceId, streamType, logLine, timestamp);
            foreach (var peer in _peers.Where(p => p.PodId != PodId))
            {
                if (peer.OnJobLogReceived != null)
                {
                    await peer.OnJobLogReceived.Invoke(payload);
                }
            }
        }

        public async Task PublishJobStatusAsync(Guid jobId, string status, string? activeStep, CancellationToken ct = default)
        {
            var payload = new JobStatusPayload(jobId, status, activeStep);
            foreach (var peer in _peers.Where(p => p.PodId != PodId))
            {
                if (peer.OnJobStatusReceived != null)
                {
                    await peer.OnJobStatusReceived.Invoke(payload);
                }
            }
        }

        public async Task DeliverPresenceAsync(AgentPresencePayload payload)
        {
            if (OnPresenceReceived != null)
            {
                await OnPresenceReceived.Invoke(payload);
            }
        }
    }

    private sealed class RecordingJobClient : IJobClient
    {
        public List<(Guid JobId, long Seq, string Stream, string Line)> Logs { get; } = new();

        public Task ReceiveLogLine(Guid jobId, long sequenceId, string streamType, string logLine, DateTimeOffset timestamp)
        {
            Logs.Add((jobId, sequenceId, streamType, logLine));
            return Task.CompletedTask;
        }

        public Task JobStatusChanged(Guid jobId, string status, string? activeStep) => Task.CompletedTask;
    }

    private sealed class RecordingHubClients : IHubClients<IJobClient>
    {
        private readonly RecordingJobClient _client;
        public RecordingHubClients(RecordingJobClient client) => _client = client;
        public IJobClient All => _client;
        public IJobClient AllExcept(IReadOnlyList<string> excludedConnectionIds) => _client;
        public IJobClient Client(string connectionId) => _client;
        public IJobClient Clients(IReadOnlyList<string> connectionIds) => _client;
        public IJobClient Group(string groupName) => _client;
        public IJobClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => _client;
        public IJobClient Groups(IReadOnlyList<string> groupNames) => _client;
        public IJobClient User(string userId) => _client;
        public IJobClient Users(IReadOnlyList<string> userIds) => _client;
    }

    private sealed class RecordingHubContext : IHubContext<JobLogHub, IJobClient>
    {
        public RecordingJobClient Client { get; } = new();
        public IHubClients<IJobClient> Clients { get; }
        public IGroupManager Groups { get; } = null!;
        public RecordingHubContext() => Clients = new RecordingHubClients(Client);
    }

    [Fact]
    public async Task RemoteHeartbeat_WithSameOrEmptyBootId_DoesNotResolveWaitForReconnect_AndConnectedResolvesNonSimulated()
    {
        var peers = new List<TestBrokerBus>();
        var busA = new TestBrokerBus("pod-a", peers);
        var busB = new TestBrokerBus("pod-b", peers);

        var managerB = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance, busB);
        var hostId = Guid.NewGuid();

        // Seed remote presence with an initial Connected + Heartbeat carrying boot-1
        await busA.PublishPresenceAsync(hostId, "Connected", bootId: null, sessionId: null, capabilities: null);
        await busA.PublishPresenceAsync(hostId, "Heartbeat", bootId: "boot-1", sessionId: "sess-1", capabilities: new[] { "detached_commands" });

        // Routine heartbeats (same BootId and empty BootId) must NOT resolve WaitForReconnectAsync
        var waitTask = managerB.WaitForReconnectAsync(hostId, TimeSpan.FromMilliseconds(250));

        await busA.PublishPresenceAsync(hostId, "Heartbeat", bootId: "boot-1", sessionId: "sess-1", capabilities: new[] { "detached_commands" });
        await busA.PublishPresenceAsync(hostId, "Heartbeat", bootId: null, sessionId: "sess-1", capabilities: null);

        await Assert.ThrowsAsync<TimeoutException>(() => waitTask);

        // Now start a new reconnect wait and simulate an actual reconnect via remote "Connected"
        var connectedWait = managerB.WaitForReconnectAsync(hostId, TimeSpan.FromSeconds(5));
        await busA.PublishPresenceAsync(hostId, "Disconnected");
        await busA.PublishPresenceAsync(hostId, "Connected", bootId: "boot-2", sessionId: "sess-2", capabilities: new[] { "detached_commands" });

        var reconnectedSession = await connectedWait;
        Assert.Equal(hostId, reconnectedSession.HostId);
        Assert.False(reconnectedSession.IsSimulated);
        Assert.Equal("boot-2", reconnectedSession.BootId);
        Assert.Equal("sess-2", reconnectedSession.SessionId);
    }

    [Fact]
    public async Task RemoteHeartbeat_WithChangedBootId_ResolvesWaitForReconnect_AsNonSimulated()
    {
        var peers = new List<TestBrokerBus>();
        var busA = new TestBrokerBus("pod-a", peers);
        var busB = new TestBrokerBus("pod-b", peers);

        var managerB = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance, busB);
        var hostId = Guid.NewGuid();

        await busA.PublishPresenceAsync(hostId, "Connected", bootId: "boot-old", sessionId: "sess-1", capabilities: null);

        var waitTask = managerB.WaitForReconnectAsync(hostId, TimeSpan.FromSeconds(5));

        // Even if the "Connected" notification was missed, a Heartbeat with a new BootId proves reboot
        await busA.PublishPresenceAsync(hostId, "Heartbeat", bootId: "boot-new", sessionId: "sess-2", capabilities: new[] { "detached_commands" });

        var session = await waitTask;
        Assert.False(session.IsSimulated);
        Assert.Equal("boot-new", session.BootId);
        Assert.Equal("sess-2", session.SessionId);
    }

    [Fact]
    public async Task WaitForReconnectAsync_WithPreRebootMetadata_RequiresBootIdChangeWhenKnown()
    {
        var peers = new List<TestBrokerBus>();
        var busA = new TestBrokerBus("pod-a", peers);
        var busB = new TestBrokerBus("pod-b", peers);

        var managerB = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance, busB);
        var hostId = Guid.NewGuid();
        var dispatchedAt = DateTimeOffset.UtcNow;

        await busA.PublishPresenceAsync(hostId, "Connected", bootId: "boot-1", sessionId: "sess-1", capabilities: null);

        var waitTask = managerB.WaitForReconnectAsync(
            hostId,
            TimeSpan.FromSeconds(5),
            preRebootBootId: "boot-1",
            preRebootSessionId: "sess-1",
            rebootDispatchedAt: dispatchedAt);

        // Network blip reconnect without OS reboot keeps the same BootId -> must NOT resolve yet
        await busA.PublishPresenceAsync(hostId, "Disconnected");
        await busA.PublishPresenceAsync(hostId, "Connected", bootId: null, sessionId: null, capabilities: null);
        await busA.PublishPresenceAsync(hostId, "Heartbeat", bootId: "boot-1", sessionId: "sess-2", capabilities: null);

        await Task.Delay(100);
        Assert.False(waitTask.IsCompleted);

        // Actual reboot reports new BootId -> resolves immediately
        await busA.PublishPresenceAsync(hostId, "Heartbeat", bootId: "boot-2", sessionId: "sess-3", capabilities: null);

        var session = await waitTask;
        Assert.False(session.IsSimulated);
        Assert.Equal("boot-2", session.BootId);
    }

    [Fact]
    public async Task WaitForRebootCommencingAsync_ReturnsFalseOnTimeout_AndTrueWhenNotified()
    {
        var manager = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);
        var hostId = Guid.NewGuid();

        // Must return false when timeout elapses without NotifyRebootCommencing
        var timedOutResult = await manager.WaitForRebootCommencingAsync(hostId, TimeSpan.FromMilliseconds(120));
        Assert.False(timedOutResult);

        // Must return true when NotifyRebootCommencing is called (even with null/empty jobId)
        var waitTask = manager.WaitForRebootCommencingAsync(hostId, TimeSpan.FromSeconds(5));
        manager.NotifyRebootCommencing(hostId, jobId: null);
        var notifiedResult = await waitTask;
        Assert.True(notifiedResult);
    }

    [Fact]
    public async Task GetRebootSnapshot_TracksLocalAndRemoteMetadata_ConnectedAt_AndLastDisconnectedAt()
    {
        var peers = new List<TestBrokerBus>();
        var busA = new TestBrokerBus("pod-a", peers);
        var busB = new TestBrokerBus("pod-b", peers);

        var managerA = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance, busA);
        var managerB = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance, busB);

        var hostId = Guid.NewGuid();
        using var socket = new FakeAgentWebSocket();

        managerA.Register(hostId, "node-alpha", socket);
        for (var i = 0; i < 80 && !managerB.GetRebootSnapshot(hostId).IsOnline; i++)
        {
            await Task.Delay(25);
        }
        var connectedSnapshotB = managerB.GetRebootSnapshot(hostId);
        Assert.True(connectedSnapshotB.IsOnline);
        Assert.NotNull(connectedSnapshotB.ConnectedAt);
        var originalRemoteConnectedAt = connectedSnapshotB.ConnectedAt;

        await Task.Delay(25);

        managerA.UpdateHeartbeat(hostId, new AgentHeartbeatMessage
        {
            NodeId = "node-alpha",
            KernelVersion = "6.8.0-45-generic",
            BootId = "boot-aaa",
            SessionId = "sess-aaa",
            Capabilities = new List<string> { "detached_commands", "boot_id" }
        });

        // Allow fire-and-forget presence broadcast on in-process test bus to settle
        for (var i = 0; i < 80 && managerB.GetRebootSnapshot(hostId).BootId != "boot-aaa"; i++)
        {
            await Task.Delay(25);
        }

        var localSnap = managerA.GetRebootSnapshot(hostId);
        Assert.True(localSnap.IsOnline);
        Assert.Equal("boot-aaa", localSnap.BootId);
        Assert.Equal("sess-aaa", localSnap.SessionId);
        Assert.Equal("6.8.0-45-generic", localSnap.KernelVersion);
        Assert.NotNull(localSnap.ConnectedAt);
        Assert.Null(localSnap.LastDisconnectedAt);
        Assert.True(managerA.HasCapability(hostId, "detached_commands"));
        Assert.Equal("boot-aaa", managerA.GetBootId(hostId));
        Assert.Equal("sess-aaa", managerA.GetSessionId(hostId));

        var remoteSnap = managerB.GetRebootSnapshot(hostId);
        Assert.True(remoteSnap.IsOnline);
        Assert.Equal("boot-aaa", remoteSnap.BootId);
        Assert.Equal("sess-aaa", remoteSnap.SessionId);
        Assert.Equal(originalRemoteConnectedAt, remoteSnap.ConnectedAt); // Preserved on Heartbeat!
        Assert.True(managerB.HasCapability(hostId, "DETACHED_COMMANDS"));
        Assert.Equal("boot-aaa", managerB.GetBootId(hostId));
        Assert.Equal("sess-aaa", managerB.GetSessionId(hostId));

        // Unregister updates LastDisconnectedAt on both local and remote pods
        managerA.Unregister(hostId, socket);
        for (var i = 0; i < 80 && managerB.GetRebootSnapshot(hostId).IsOnline; i++)
        {
            await Task.Delay(25);
        }

        var disconnectedLocal = managerA.GetRebootSnapshot(hostId);
        Assert.False(disconnectedLocal.IsOnline);
        Assert.NotNull(disconnectedLocal.LastDisconnectedAt);

        var disconnectedRemote = managerB.GetRebootSnapshot(hostId);
        Assert.False(disconnectedRemote.IsOnline);
        Assert.NotNull(disconnectedRemote.LastDisconnectedAt);
    }

    [Fact]
    public async Task AgentCommandExecutor_DetachedStartAndPoll_CorrelateLocallyViaRequestId()
    {
        var manager = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);
        using var executor = new AgentCommandExecutor(manager, NullLogger<AgentCommandExecutor>.Instance);

        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using var socket = new FakeAgentWebSocket(envelope =>
        {
            if (envelope.Type == "START_DETACHED_COMMAND")
            {
                executor.NotifyDetachedResponse(hostId, new AgentDetachedCommandResponse
                {
                    NodeId = "node-local",
                    RequestId = envelope.RequestId!,
                    JobId = envelope.JobId,
                    Accepted = true,
                    AlreadyStarted = false,
                    State = "running",
                    NextLogOffset = 0
                });
            }
            else if (envelope.Type == "POLL_DETACHED_COMMAND")
            {
                executor.NotifyDetachedResponse(hostId, new AgentDetachedCommandResponse
                {
                    NodeId = "node-local",
                    RequestId = envelope.RequestId!,
                    JobId = envelope.JobId,
                    Accepted = true,
                    State = "completed",
                    ExitCode = 0,
                    NextLogOffset = 42,
                    Lines = new List<string> { "line 1", "line 2" }
                });
            }
        });

        manager.Register(hostId, "node-local", socket);

        var startResp = await executor.StartDetachedCommandAsync(hostId, jobId, "sh", new[] { "-c", "echo hi" }, TimeSpan.FromSeconds(5));
        Assert.True(startResp.Accepted);
        Assert.Equal("running", startResp.State);
        Assert.Equal(jobId, startResp.JobId);

        var pollResp = await executor.PollDetachedCommandAsync(hostId, jobId, logOffset: 0, maxBytes: 4096, timeout: TimeSpan.FromSeconds(5));
        Assert.True(pollResp.Accepted);
        Assert.Equal("completed", pollResp.State);
        Assert.Equal(0, pollResp.ExitCode);
        Assert.Equal(42, pollResp.NextLogOffset);
        Assert.Equal(new[] { "line 1", "line 2" }, pollResp.Lines);

        Assert.Equal(2, socket.SentEnvelopes.Count);
        Assert.Equal("START_DETACHED_COMMAND", socket.SentEnvelopes[0].Type);
        Assert.Equal("POLL_DETACHED_COMMAND", socket.SentEnvelopes[1].Type);
        Assert.Equal(0, socket.SentEnvelopes[1].LogOffset);
        Assert.Equal(4096, socket.SentEnvelopes[1].MaxBytes);
    }

    [Fact]
    public async Task AgentCommandExecutor_DetachedStartAndPoll_CorrelateAcrossTwoPodsViaInMemoryAgentMessageBus()
    {
        var sharedBus = new InMemoryAgentMessageBus(NullLogger<InMemoryAgentMessageBus>.Instance);

        // Pod A handles the Temporal activity (no local socket for host)
        var managerA = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance, sharedBus);
        using var executorA = new AgentCommandExecutor(managerA, NullLogger<AgentCommandExecutor>.Instance, null, sharedBus);

        // Pod B owns the WebSocket connection to the agent
        var managerB = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance, sharedBus);
        using var executorB = new AgentCommandExecutor(managerB, NullLogger<AgentCommandExecutor>.Instance, null, sharedBus);

        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using var socketOnPodB = new FakeAgentWebSocket(envelope =>
        {
            if (envelope.Type == "START_DETACHED_COMMAND")
            {
                // Agent responds to Pod B -> Pod B does not own the pending RPC so it publishes over sharedBus to Pod A
                executorB.NotifyDetachedResponse(hostId, new AgentDetachedCommandResponse
                {
                    NodeId = "node-on-pod-b",
                    RequestId = envelope.RequestId!,
                    JobId = envelope.JobId,
                    Accepted = true,
                    AlreadyStarted = true,
                    State = "running",
                    NextLogOffset = 0
                });
            }
            else if (envelope.Type == "POLL_DETACHED_COMMAND")
            {
                executorB.NotifyDetachedResponse(hostId, new AgentDetachedCommandResponse
                {
                    NodeId = "node-on-pod-b",
                    RequestId = envelope.RequestId!,
                    JobId = envelope.JobId,
                    Accepted = true,
                    State = "completed",
                    ExitCode = 0,
                    NextLogOffset = 128,
                    Lines = new List<string> { "cross-pod stdout" }
                });
            }
        });

        managerB.Register(hostId, "node-on-pod-b", socketOnPodB);
        managerA.SyncRemotePresence(new[] { (hostId, DateTimeOffset.UtcNow) });

        var startResp = await executorA.StartDetachedCommandAsync(hostId, jobId, "apt-get", new[] { "dist-upgrade", "-y" }, TimeSpan.FromSeconds(5));
        Assert.True(startResp.Accepted);
        Assert.True(startResp.AlreadyStarted);
        Assert.Equal("running", startResp.State);

        var pollResp = await executorA.PollDetachedCommandAsync(hostId, jobId, logOffset: 0, maxBytes: 4096, timeout: TimeSpan.FromSeconds(5));
        Assert.True(pollResp.Accepted);
        Assert.Equal("completed", pollResp.State);
        Assert.Equal(0, pollResp.ExitCode);
        Assert.Equal(128, pollResp.NextLogOffset);
        Assert.Equal(new[] { "cross-pod stdout" }, pollResp.Lines);
    }

    [Fact]
    public void PostgresAgentMessageBus_BuildBoundedRpcResponseEnvelope_RespectsPgNotify8000ByteLimit()
    {
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var hugeLines = Enumerable.Range(0, 40)
            .Select(i => $"line-{i}: " + new string('X', 400))
            .ToList();

        var response = new AgentDetachedCommandResponse
        {
            NodeId = "node-big",
            RequestId = Guid.NewGuid().ToString("N"),
            JobId = jobId,
            Accepted = true,
            State = "running",
            NextLogOffset = 18000,
            Lines = hugeLines
        };

        var envelope = PostgresAgentMessageBus.BuildBoundedRpcResponseEnvelope(hostId, response, "pod-b", WebJsonOptions);
        var serializedBytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(envelope, WebJsonOptions));

        Assert.True(serializedBytes <= PostgresAgentMessageBus.MaxPgNotifyEnvelopeBytes,
            $"Expected envelope size <= {PostgresAgentMessageBus.MaxPgNotifyEnvelopeBytes} bytes, got {serializedBytes}");
        Assert.Equal("RpcResponse", envelope.Type);

        var payload = JsonSerializer.Deserialize<AgentRpcResponsePayload>(envelope.PayloadJson, WebJsonOptions);
        Assert.NotNull(payload);
        Assert.Equal(response.RequestId, payload!.RequestId);
        Assert.Equal(18000, payload.Response.NextLogOffset);
    }

    [Fact]
    public async Task WorkflowLogEmitter_SeedsSequenceCounterFromDatabase_OnPodFailover()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddDbContext<ControlPlaneDbContext>(options =>
            options.UseSqlite(connection).UseSnakeCaseNamingConvention());
        using var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using (var initScope = scopeFactory.CreateScope())
        {
            var db = initScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            await db.Database.EnsureCreatedAsync();

            db.Hosts.Add(new HostEntity
            {
                Id = hostId,
                Hostname = "failover-host",
                IpAddress = "10.0.0.42",
                OsFamily = "linux_ubuntu",
                TargetType = "baremetal"
            });
            db.UpdateJobs.Add(new UpdateJob
            {
                Id = jobId,
                TargetHostId = hostId,
                PipelineId = "temporal-host-upgrade",
                Status = "Running",
                StartedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var hubContext = new RecordingHubContext();

        // First pod emits 3 log lines -> sequences 1, 2, 3
        var emitterPod1 = new WorkflowLogEmitter(scopeFactory, hubContext, NullLogger<WorkflowLogEmitter>.Instance);
        await emitterPod1.EmitLogAsync(jobId, "system", "Pod 1 line 1");
        await emitterPod1.EmitLogAsync(jobId, "system", "Pod 1 line 2");
        await emitterPod1.EmitLogAsync(jobId, "system", "Pod 1 line 3");

        // Second pod starts cold (empty in-memory _sequenceCounters) -> must continue at 4, 5
        var emitterPod2 = new WorkflowLogEmitter(scopeFactory, hubContext, NullLogger<WorkflowLogEmitter>.Instance);
        await emitterPod2.EmitLogAsync(jobId, "system", "Pod 2 line 4");
        await emitterPod2.EmitLogAsync(jobId, "system", "Pod 2 line 5");

        using var verifyScope = scopeFactory.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var persistedSequences = await verifyDb.StepLogs
            .Where(l => l.JobId == jobId)
            .OrderBy(l => l.SequenceId)
            .Select(l => l.SequenceId)
            .ToListAsync();

        Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, persistedSequences);
        Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, hubContext.Client.Logs.Select(l => l.Seq).ToArray());
    }
}
