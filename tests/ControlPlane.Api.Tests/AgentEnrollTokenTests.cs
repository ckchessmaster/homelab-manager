using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Messaging;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Security;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Coverage for the ENROLL_TOKEN WebSocket delivery path (review #4 / #9):
///  - SendEnrollTokenAsync acquires the session SendLock (no concurrent
///    socket writes), never logs the raw token, and returns null on timeout.
///  - IsLocallyConnected distinguishes frames-pushable local sockets from
///    peer-relayed presence and simulated sessions.
///  - Cross-replica relay: the token travels between replicas ONLY as an
///    AES-256-GCM envelope (enc:v1:...), the holding replica decrypts in
///    memory, and plaintext/malformed relay payloads fail closed with a
///    relayed failed ACK (multi-replica 409 fix).
/// </summary>
public class AgentEnrollTokenSendTests
{
    /// <summary>Collects log messages so tests can assert the raw token never leaks.</summary>
    private sealed class CapturingLogger : ILogger<AgentConnectionManager>
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Enqueue(formatter(state, exception));

        public string All() => string.Join('\n', Messages);
    }

    /// <summary>
    /// Minimal duplex stream backing a fake in-memory WebSocket: everything the
    /// server-side socket WRITES lands in <see cref="Written"/> for assertions.
    /// </summary>
    private sealed class FakeDuplexStream : Stream
    {
        public MemoryStream Written { get; } = new();
        private readonly MemoryStream _readBuffer = new();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _readBuffer.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Written.Write(buffer, offset, count);
    }

    private static (AgentConnectionManager Manager, FakeDuplexStream Stream, AgentSession Session) CreateManagerWithOpenSocket(
        Guid hostId,
        IReadOnlyList<string>? capabilities = null,
        CapturingLogger? logger = null)
    {
        logger ??= new CapturingLogger();
        var manager = new AgentConnectionManager(logger);
        var stream = new FakeDuplexStream();
        var socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromMinutes(1));
        var session = manager.Register(hostId, "node-test", socket);
        session.Capabilities = capabilities;
        return (manager, stream, session);
    }

    private static AgentEnrollTokenEnvelope Envelope(string requestId, string token = "cpat_unitest_secret_0123456789") =>
        new() { RequestId = requestId, Token = token, HubUrl = "wss://hub.test/agent-hub", NodeId = "node-test" };

    [Fact]
    public async Task SendEnrollTokenAsync_NoSession_ReturnsNull()
    {
        var manager = new AgentConnectionManager(new CapturingLogger());
        var ack = await manager.SendEnrollTokenAsync(Guid.NewGuid(), Envelope("req-1"), TimeSpan.FromMilliseconds(200));
        Assert.Null(ack);
    }

    [Fact]
    public async Task SendEnrollTokenAsync_SimulatedSession_ReturnsNull_NoSocketToPush()
    {
        var manager = new AgentConnectionManager(new CapturingLogger());
        var hostId = Guid.NewGuid();
        manager.RegisterSimulated(hostId, "node-sim");

        Assert.True(manager.IsOnline(hostId));
        Assert.False(manager.IsLocallyConnected(hostId));

        var ack = await manager.SendEnrollTokenAsync(hostId, Envelope("req-sim"), TimeSpan.FromMilliseconds(200));
        Assert.Null(ack);
    }

    [Fact]
    public async Task SendEnrollTokenAsync_SimulatedSession_WithRelayBus_ReturnsNullImmediately_NoRelayPublished()
    {
        // Demo-mode simulated sessions have no real agent to stage a token:
        // even with a relay-capable bus + encryption service configured, the
        // send must fail fast (no relay published, no 15s hang).
        var bus = new RelayCapableFakeBus("origin-pod");
        var manager = new AgentConnectionManager(new CapturingLogger(), bus, CreateTestEncryption());
        var hostId = Guid.NewGuid();
        manager.RegisterSimulated(hostId, "node-sim");

        Assert.True(manager.IsOnline(hostId)); // simulated counts as online…
        Assert.False(manager.CanDeliverEnrollToken(hostId)); // …but NOT deliverable

        var ack = await manager.SendEnrollTokenAsync(hostId, Envelope("req-sim-relay"), TimeSpan.FromSeconds(5));
        Assert.Null(ack);
        Assert.Null(bus.TryTakeRelay()); // nothing was published on the bus
    }

    [Fact]
    public async Task SendEnrollTokenAsync_WritesEnvelopeFrame_And_NeverLogsRawToken()
    {
        var hostId = Guid.NewGuid();
        var logger = new CapturingLogger();
        var (manager, stream, _) = CreateManagerWithOpenSocket(hostId, new[] { "enroll_token" }, logger);

        const string secret = "cpat_unitest_secret_0123456789";
        // No agent ACK arrives on the fake socket => bounded timeout => null.
        var ack = await manager.SendEnrollTokenAsync(hostId, Envelope("req-frame", secret), TimeSpan.FromMilliseconds(300));
        Assert.Null(ack);

        var written = Encoding.ASCII.GetString(stream.Written.ToArray());
        Assert.Contains("ENROLL_TOKEN", written);
        Assert.Contains("req-frame", written);

        // The raw token travels ONLY in the wire frame — never in logs.
        Assert.DoesNotContain(secret, logger.All());
        Assert.DoesNotContain("--token", logger.All());
    }

    [Fact]
    public async Task SendEnrollTokenAsync_ConcurrentSends_SerializeUnderSendLock()
    {
        var hostId = Guid.NewGuid();
        var (manager, stream, _) = CreateManagerWithOpenSocket(hostId);

        // Two simultaneous sends on the SAME socket: without SendLock the second
        // SendAsync would throw InvalidOperationException (concurrent socket write).
        var taskA = manager.SendEnrollTokenAsync(hostId, Envelope("req-concurrent-A"), TimeSpan.FromMilliseconds(300));
        var taskB = manager.SendEnrollTokenAsync(hostId, Envelope("req-concurrent-B"), TimeSpan.FromMilliseconds(300));

        var results = await Task.WhenAll(taskA, taskB);
        Assert.All(results, r => Assert.Null(r)); // both time out waiting for ACK, neither crashes

        var written = Encoding.ASCII.GetString(stream.Written.ToArray());
        Assert.Contains("req-concurrent-A", written);
        Assert.Contains("req-concurrent-B", written);
    }

    [Fact]
    public async Task IsLocallyConnected_PeerRelayedPresence_IsOnlineButNotLocallyPushable()
    {
        var bus = new FakeAgentMessageBus();
        var manager = new AgentConnectionManager(new CapturingLogger(), bus);
        var hostId = Guid.NewGuid();

        // A peer replica relays presence with the enroll_token capability.
        await bus.RaisePresenceAsync(new AgentPresencePayload(
            HostId: hostId,
            State: "Heartbeat",
            PodId: "peer-pod",
            Timestamp: DateTimeOffset.UtcNow,
            Capabilities: new List<string> { "enroll_token" }));

        Assert.True(manager.IsOnline(hostId));                       // online fleet-wide…
        Assert.True(manager.HasCapability(hostId, "enroll_token"));  // …with the capability…
        Assert.False(manager.IsLocallyConnected(hostId));            // …but NOT pushable from this replica.
    }

    [Fact]
    public async Task IsLocallyConnected_OpenLocalSocket_IsTrue()
    {
        var hostId = Guid.NewGuid();
        var (manager, _, _) = CreateManagerWithOpenSocket(hostId, new[] { "enroll_token", "detached_commands" });

        Assert.True(manager.IsOnline(hostId));
        Assert.True(manager.IsLocallyConnected(hostId));
        Assert.True(manager.HasCapability(hostId, "enroll_token"));
    }

    // --- Cross-replica encrypted ENROLL_TOKEN relay (multi-replica 409 fix) ---

    private static ISecretEncryptionService CreateTestEncryption() =>
        new SecretEncryptionService(new TestRelayKeyProvider());

    private static (AgentConnectionManager Manager, FakeDuplexStream Stream) CreateHoldingReplica(
        IAgentMessageBus bus,
        CapturingLogger logger,
        Guid hostId)
    {
        var manager = new AgentConnectionManager(logger, bus, CreateTestEncryption());
        var stream = new FakeDuplexStream();
        var socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromMinutes(1));
        manager.Register(hostId, "node-test", socket);
        return (manager, stream);
    }

    [Fact]
    public async Task SendEnrollTokenAsync_PeerReplica_EncryptsTokenOnBus_AndResolvesAck()
    {
        var bus = new RelayCapableFakeBus("origin-pod");
        var logger = new CapturingLogger();
        var manager = new AgentConnectionManager(logger, bus, CreateTestEncryption());
        var hostId = Guid.NewGuid();

        // A peer replica holds the session: presence relayed with the capability.
        await bus.RaisePresenceAsync(new AgentPresencePayload(
            HostId: hostId,
            State: "Heartbeat",
            PodId: "peer-pod",
            Timestamp: DateTimeOffset.UtcNow,
            Capabilities: new List<string> { "enroll_token" }));

        const string secret = "cpat_unitest_secret_0123456789";
        var sendTask = manager.SendEnrollTokenAsync(
            hostId, Envelope("req-relay-1", secret), TimeSpan.FromSeconds(5));

        // Bounded poll for the relay publish (no fixed sleeps).
        AgentEnrollTokenRelayPayload? published = null;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && published is null)
        {
            published = bus.TryTakeRelay();
            if (published is null) await Task.Delay(25);
        }

        Assert.NotNull(published);
        Assert.Equal("req-relay-1", published!.RequestId);
        Assert.Equal(hostId, published.TargetHostId);
        // SECURITY: ONLY the AES-256-GCM envelope goes on the bus — never the
        // raw token, in any form.
        Assert.StartsWith("enc:v1:", published.EncryptedToken);
        Assert.DoesNotContain(secret, published.EncryptedToken);
        Assert.DoesNotContain("cpat_", published.EncryptedToken);
        Assert.Equal("wss://hub.test/agent-hub", published.HubUrl);
        Assert.Equal("node-test", published.NodeId);
        Assert.InRange(published.TimeoutMs, 1000, 15000);

        // The holding replica relays the agent's "staged" ACK back to us.
        await bus.RaiseEnrollTokenAckRelayAsync(new AgentEnrollTokenAckRelayPayload(
            "req-relay-1", hostId, "staged", null, "peer-pod"));

        var ack = await sendTask;
        Assert.NotNull(ack);
        Assert.Equal("staged", ack!.Status);

        // The raw token never leaks into any log line.
        Assert.DoesNotContain(secret, logger.All());
    }

    [Fact]
    public async Task HandleRemoteEnrollTokenRelayAsync_LocallyConnected_DecryptsAndSendsAndPublishesAck()
    {
        var bus = new RelayCapableFakeBus("holding-pod");
        var logger = new CapturingLogger();
        var hostId = Guid.NewGuid();
        var (manager, stream) = CreateHoldingReplica(bus, logger, hostId);

        const string secret = "cpat_unitest_secret_0123456789";
        var encrypted = CreateTestEncryption().Encrypt(secret);

        // The origin pod's relay arrives; the handler waits for the agent ACK,
        // so do NOT await it until after answering like a healthy agent.
        var relayTask = bus.RaiseEnrollTokenRelayAsync(new AgentEnrollTokenRelayPayload(
            "req-relay-2", hostId, encrypted, null, hostId.ToString(), 5000, "origin-pod"));

        // The DECRYPTED token is pushed over the local socket as a plaintext
        // WS frame (the only place the plaintext exists).
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var written = string.Empty;
        while (DateTime.UtcNow < deadline)
        {
            written = Encoding.UTF8.GetString(stream.Written.ToArray());
            if (written.Contains("ENROLL_TOKEN")) break;
            await Task.Delay(25);
        }

        Assert.Contains("ENROLL_TOKEN", written);
        Assert.Contains("req-relay-2", written);
        Assert.Contains(secret, written);
        Assert.DoesNotContain(secret, logger.All()); // never logged

        manager.CompleteEnrollTokenAck(new AgentEnrollTokenAckMessage
        {
            RequestId = "req-relay-2",
            Status = "staged",
        });

        await relayTask;

        // The holding replica relayed the ACK outcome back to the origin pod.
        var ackRelay = bus.TryTakeAckRelay();
        Assert.NotNull(ackRelay);
        Assert.Equal("req-relay-2", ackRelay!.RequestId);
        Assert.Equal(hostId, ackRelay.HostId);
        Assert.Equal("staged", ackRelay.Status);
    }

    [Fact]
    public async Task HandleRemoteEnrollTokenRelayAsync_PlaintextPayload_FailsClosedAndPublishesFailedAck()
    {
        var bus = new RelayCapableFakeBus("holding-pod");
        var hostId = Guid.NewGuid();
        var (manager, stream) = CreateHoldingReplica(bus, new CapturingLogger(), hostId);

        // A plaintext (unencrypted) relay payload must be REJECTED on the
        // holding replica — fail closed, never stage.
        await bus.RaiseEnrollTokenRelayAsync(new AgentEnrollTokenRelayPayload(
            "req-relay-3", hostId, "cpat_plaintext_must_never_stage", null, null, 5000, "origin-pod"));

        var ackRelay = bus.TryTakeAckRelay();
        Assert.NotNull(ackRelay);
        Assert.Equal("failed", ackRelay!.Status);
        Assert.Contains("Encrypted token payload required", ackRelay.Error);

        // No ENROLL_TOKEN frame was ever written to the socket.
        Assert.Empty(stream.Written.ToArray());
    }

    [Fact]
    public async Task HandleRemoteEnrollTokenRelayAsync_BadCiphertext_PublishesFailedAckWithoutThrowing()
    {
        var bus = new RelayCapableFakeBus("holding-pod");
        var hostId = Guid.NewGuid();
        var (manager, stream) = CreateHoldingReplica(bus, new CapturingLogger(), hostId);

        // Well-formed enc:v1: envelope with corrupt base64 (e.g. replicas
        // running with mismatched CONTROLPLANE_MASTER_KEY): the handler must
        // publish a failed ACK without throwing or writing any frame.
        await bus.RaiseEnrollTokenRelayAsync(new AgentEnrollTokenRelayPayload(
            "req-relay-4", hostId, "enc:v1:!!!invalid!!!:also-invalid:tag-invalid", null, null, 5000, "origin-pod"));

        var ackRelay = bus.TryTakeAckRelay();
        Assert.NotNull(ackRelay);
        Assert.Equal("failed", ackRelay!.Status);
        Assert.Contains("Could not decrypt", ackRelay.Error);
        Assert.Empty(stream.Written.ToArray());
    }

    [Fact]
    public async Task HandleRemoteEnrollTokenRelayAsync_NotLocallyConnected_IgnoresRelay()
    {
        var bus = new RelayCapableFakeBus("non-holding-pod");
        // No local session for the host: the relay must be ignored entirely
        // (no ACK published, no frame written) — another replica owns it.
        var manager = new AgentConnectionManager(new CapturingLogger(), bus, CreateTestEncryption());
        var hostId = Guid.NewGuid();

        await bus.RaiseEnrollTokenRelayAsync(new AgentEnrollTokenRelayPayload(
            "req-relay-5", hostId, "enc:v1:aGk:sGk:dGk=", null, null, 5000, "origin-pod"));

        Assert.Null(bus.TryTakeAckRelay());
        Assert.False(manager.IsLocallyConnected(hostId));
    }
}

/// <summary>
/// No-op SSH bootstrapper: satisfies DI for NodeAdoptionService endpoint
/// inference. Any actual call means the test accidentally reached the re-adopt
/// path, which is out of scope here.
/// </summary>
internal sealed class NoopSshBootstrapper : ControlPlane.Api.Features.Adoption.ISshBootstrapper
{
    private static NotSupportedException NotImplemented =>
        new("SSH bootstrapping is not available in this test fixture");

    public Task<string> ProbeArchitectureAsync(ControlPlane.Api.Features.Adoption.AdoptNodeRequest request, CancellationToken cancellationToken = default)
        => Task.FromCanceled<string>(cancellationToken);
    public Task UploadBinaryAsync(ControlPlane.Api.Features.Adoption.AdoptNodeRequest request, string localBinaryPath, string remotePath, CancellationToken cancellationToken = default)
        => Task.FromException(NotImplemented);
    public Task UploadTextAsync(ControlPlane.Api.Features.Adoption.AdoptNodeRequest request, string content, string remotePath, CancellationToken cancellationToken = default)
        => Task.FromException(NotImplemented);
    public Task<string> ExecuteRemoteCommandAsync(ControlPlane.Api.Features.Adoption.AdoptNodeRequest request, string command, CancellationToken cancellationToken = default)
        => Task.FromCanceled<string>(cancellationToken);
    public Task<string> ExecutePrivilegedCommandAsync(ControlPlane.Api.Features.Adoption.AdoptNodeRequest request, string command, CancellationToken cancellationToken = default)
        => Task.FromCanceled<string>(cancellationToken);
}

/// <summary>
/// Fake in-process message bus: lets tests raise presence events (simulating a
/// peer replica) without Postgres/Redis. All publish calls are no-ops.
/// </summary>
internal sealed class FakeAgentMessageBus : IAgentMessageBus
{
    public string PodId { get; } = "test-pod";

    public Task PublishPresenceAsync(Guid hostId, string state, CancellationToken ct = default) => Task.CompletedTask;
    public Task PublishCommandAsync(Guid targetHostId, AgentCommandEnvelope command, CancellationToken ct = default) => Task.CompletedTask;
    public Task PublishJobLogAsync(Guid jobId, long sequenceId, string streamType, string logLine, DateTimeOffset timestamp, CancellationToken ct = default) => Task.CompletedTask;
    public Task PublishJobStatusAsync(Guid jobId, string status, string? activeStep, CancellationToken ct = default) => Task.CompletedTask;

    public event Func<AgentPresencePayload, Task>? OnPresenceReceived;
    public event Func<AgentCommandPayload, Task>? OnCommandReceived;
    public event Func<JobLogPayload, Task>? OnJobLogReceived;
    public event Func<JobStatusPayload, Task>? OnJobStatusReceived;

    public Task RaisePresenceAsync(AgentPresencePayload payload) =>
        OnPresenceReceived?.Invoke(payload) ?? Task.CompletedTask;
}

/// <summary>
/// Thread-safe fake WebSocket stream: everything the server-side socket WRITES
/// lands in a lock-guarded buffer that tests can snapshot while the socket is
/// live (shared by the single-replica and cross-replica enroll fixtures).
/// </summary>
internal sealed class EnrollTestStream : Stream
{
    private readonly MemoryStream _written = new();
    private readonly MemoryStream _readBuffer = new();
    private readonly object _gate = new();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count)
    {
        lock (_gate) { return _readBuffer.Read(buffer, offset, count); }
    }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count)
    {
        // The server writes frames while the test polls SnapshotWritten —
        // guard the shared buffer (tests run against the live socket).
        lock (_gate) { _written.Write(buffer, offset, count); }
    }

    /// <summary>Thread-safe snapshot of everything the server wrote (WebSocket frames).</summary>
    public string SnapshotWritten()
    {
        lock (_gate) { return Encoding.UTF8.GetString(_written.ToArray()); }
    }
}

/// <summary>
/// Fixed 32-byte test master key for <see cref="SecretEncryptionService"/> —
/// identical across instances so "replicas" share the CONTROLPLANE_MASTER_KEY.
/// </summary>
internal sealed class TestRelayKeyProvider : ISecurityKeyProvider
{
    // 32 bytes (AES-256) — test-only material, not a secret.
    private readonly byte[] _key =
    [
        0x01, 0x23, 0x45, 0x67, 0x89, 0xAB, 0xCD, 0xEF,
        0xFE, 0xDC, 0xBA, 0x98, 0x76, 0x54, 0x32, 0x10,
        0x0F, 0x1E, 0x2D, 0x3C, 0x4B, 0x5A, 0x69, 0x78,
        0x87, 0x96, 0xA5, 0xB4, 0xC3, 0xD2, 0xE1, 0xF0
    ];

    public byte[] GetMasterKey() => (byte[])_key.Clone();
    public string KeySource => "Test";
    public string? KeyFilePath => null;
}

/// <summary>
/// Message bus fake WITH cross-replica ENROLL_TOKEN relay support: captures
/// published relays/ACKs for assertions and delivers them to registered peer
/// buses (simulating pg_notify fan-out to other replicas).
/// </summary>
internal sealed class RelayCapableFakeBus : IAgentMessageBus
{
    private readonly List<RelayCapableFakeBus> _peers = new();
    private readonly ConcurrentQueue<AgentEnrollTokenRelayPayload> _publishedRelays = new();
    private readonly ConcurrentQueue<AgentEnrollTokenAckRelayPayload> _publishedAckRelays = new();

    public string PodId { get; }

    public event Func<AgentPresencePayload, Task>? OnPresenceReceived;
    public event Func<AgentCommandPayload, Task>? OnCommandReceived;
    public event Func<JobLogPayload, Task>? OnJobLogReceived;
    public event Func<JobStatusPayload, Task>? OnJobStatusReceived;
    public event Func<AgentEnrollTokenRelayPayload, Task>? OnEnrollTokenRelayReceived;
    public event Func<AgentEnrollTokenAckRelayPayload, Task>? OnEnrollTokenAckRelayReceived;

    public RelayCapableFakeBus(string podId)
    {
        PodId = podId;
    }

    /// <summary>Registers another replica's bus; published relays are delivered to peers.</summary>
    public void RegisterPeer(RelayCapableFakeBus peer) => _peers.Add(peer);

    public AgentEnrollTokenRelayPayload? TryTakeRelay() =>
        _publishedRelays.TryDequeue(out var payload) ? payload : null;

    public AgentEnrollTokenAckRelayPayload? TryTakeAckRelay() =>
        _publishedAckRelays.TryDequeue(out var payload) ? payload : null;

    public Task RaisePresenceAsync(AgentPresencePayload payload) =>
        OnPresenceReceived?.Invoke(payload) ?? Task.CompletedTask;

    public Task RaiseEnrollTokenRelayAsync(AgentEnrollTokenRelayPayload payload) =>
        OnEnrollTokenRelayReceived?.Invoke(payload) ?? Task.CompletedTask;

    public Task RaiseEnrollTokenAckRelayAsync(AgentEnrollTokenAckRelayPayload payload) =>
        OnEnrollTokenAckRelayReceived?.Invoke(payload) ?? Task.CompletedTask;

    public Task PublishPresenceAsync(Guid hostId, string state, CancellationToken ct = default) => Task.CompletedTask;
    public Task PublishCommandAsync(Guid targetHostId, AgentCommandEnvelope command, CancellationToken ct = default) => Task.CompletedTask;
    public Task PublishJobLogAsync(Guid jobId, long sequenceId, string streamType, string logLine, DateTimeOffset timestamp, CancellationToken ct = default) => Task.CompletedTask;
    public Task PublishJobStatusAsync(Guid jobId, string status, string? activeStep, CancellationToken ct = default) => Task.CompletedTask;

    public Task PublishEnrollTokenRelayAsync(AgentEnrollTokenRelayPayload payload, CancellationToken ct = default)
    {
        _publishedRelays.Enqueue(payload);
        return DeliverToPeersAsync(_peers.Where(p => p.PodId != PodId),
            peer => peer.OnEnrollTokenRelayReceived?.Invoke(payload) ?? Task.CompletedTask);
    }

    public Task PublishEnrollTokenAckRelayAsync(AgentEnrollTokenAckRelayPayload payload, CancellationToken ct = default)
    {
        _publishedAckRelays.Enqueue(payload);
        return DeliverToPeersAsync(_peers.Where(p => p.PodId != PodId),
            peer => peer.OnEnrollTokenAckRelayReceived?.Invoke(payload) ?? Task.CompletedTask);
    }

    private static async Task DeliverToPeersAsync(
        IEnumerable<RelayCapableFakeBus> peers,
        Func<RelayCapableFakeBus, Task> deliver)
    {
        foreach (var peer in peers)
        {
            await deliver(peer);
        }
    }
}

/// <summary>
/// Endpoint-level coverage for POST /api/v1/hosts/{id}/auth-token/enroll-via-agent
/// (review #9 preconditions + #10): runs on the in-memory TestServer against
/// SQLite (dual-topology portable, no Docker required).
/// </summary>
public class AgentEnrollViaAgentEndpointTests : IAsyncLifetime
{
    /// <summary>Test-auth handler whose granted roles are configurable per test.</summary>
    private sealed class RoleAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public static string[] Roles { get; set; } = [AuthConstants.RoleAdmin];

        public RoleAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder) : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var claims = Roles.Select(r => new Claim(ClaimTypes.Role, r)).ToList();
            claims.Add(new Claim(ClaimTypes.Name, "tester"));
            var identity = new ClaimsIdentity(claims, "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private FakeAgentMessageBus _bus = null!;
    private AgentConnectionManager _connectionManager = null!;

    private Guid _offlineHostId;
    private Guid _peerHostId;
    private Guid _localHostId;

    public async Task InitializeAsync()
    {
        _bus = new FakeAgentMessageBus();
        _dbPath = Path.Combine(Path.GetTempPath(), $"cp-enroll-via-agent-{Guid.NewGuid():N}.db");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddLogging();
        builder.Services.AddOptions();
        builder.Services.AddDbContext<ControlPlaneDbContext>(opts => opts.UseSqlite($"Data Source={_dbPath}"));
        builder.Services.AddSingleton<IAgentMessageBus>(_bus);
        builder.Services.AddSingleton(sp =>
        {
            _connectionManager = new AgentConnectionManager(
                sp.GetRequiredService<ILogger<AgentConnectionManager>>(),
                sp.GetRequiredService<IAgentMessageBus>());
            return _connectionManager;
        });
        builder.Services.AddSingleton(sp => new AgentTokenService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILogger<AgentTokenService>>(),
            requireDeliverableRotation: true,
            sp.GetRequiredService<IOptionsMonitor<ApiKeyAuthenticationOptions>>()));
        // The re-adopt endpoint (mapped by the same route group) injects
        // NodeAdoptionService; a no-op SSH bootstrapper keeps endpoint
        // inference happy without ever performing remote operations here.
        builder.Services.AddSingleton<ControlPlane.Api.Features.Adoption.ISshBootstrapper>(new NoopSshBootstrapper());
        builder.Services.AddSingleton<ControlPlane.Api.Features.Adoption.NodeAdoptionService>();

        builder.Services.AddAuthentication("Test")
            .AddScheme<AuthenticationSchemeOptions, RoleAuthHandler>("Test", _ => { });
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthConstants.RequireAdmin, p => p.RequireRole(AuthConstants.RoleAdmin));
            options.AddPolicy(AuthConstants.RequireOperator, p => p.RequireRole(AuthConstants.RoleAdmin, AuthConstants.RoleOperator));
            options.AddPolicy(AuthConstants.RequireViewer, p => p.RequireRole(AuthConstants.RoleAdmin, AuthConstants.RoleOperator, AuthConstants.RoleViewer));
        });

        _app = builder.Build();

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Database.EnsureCreated();

            var offline = new HostEntity { Hostname = "enroll-offline", IpAddress = "10.7.0.1", OsFamily = "linux_ubuntu" };
            offline.Agent.Installed = true;
            var peer = new HostEntity { Hostname = "enroll-peer", IpAddress = "10.7.0.2", OsFamily = "windows_server" };
            peer.Agent.Installed = true;
            var local = new HostEntity { Hostname = "enroll-local", IpAddress = "10.7.0.3", OsFamily = "linux_debian" };
            local.Agent.Installed = true;
            db.Hosts.AddRange(offline, peer, local);
            db.SaveChanges();

            _offlineHostId = offline.Id;
            _peerHostId = peer.Id;
            _localHostId = local.Id;
        }

        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapAgentAuthEndpoints();
        await _app.StartAsync();
        _client = _app.GetTestClient();
        // Force singleton creation so RegisterLocalSocket can use it.
        _connectionManager = _app.Services.GetRequiredService<AgentConnectionManager>();
        RoleAuthHandler.Roles = [AuthConstants.RoleAdmin];
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        if (File.Exists(_dbPath))
        {
            try { File.Delete(_dbPath); } catch { }
        }
    }

    /// <summary>Registers a fake OPEN local WebSocket session for a host (pushable from this replica).</summary>
    private EnrollTestStream RegisterLocalSocket(Guid hostId, IReadOnlyList<string> capabilities)
    {
        var stream = new EnrollTestStream();
        var socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromMinutes(1));
        var session = _connectionManager.Register(hostId, "node-test", socket);
        session.Capabilities = capabilities;
        return stream;
    }

    private async Task<HttpResponseMessage> PostEnrollAsync(Guid hostId, object? body = null) =>
        await _client.PostAsync(
            $"/api/v1/hosts/{hostId}/auth-token/enroll-via-agent",
            new StringContent(body is null ? "{}" : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));

    private async Task<HostEntity?> GetHostAsync(Guid hostId)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        return await db.Hosts.AsNoTracking().FirstOrDefaultAsync(h => h.Id == hostId);
    }

    [Fact]
    public async Task EnrollViaAgent_UnknownHost_Returns404()
    {
        var response = await PostEnrollAsync(Guid.NewGuid());
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task EnrollViaAgent_ViewerRole_Returns403()
    {
        RoleAuthHandler.Roles = [AuthConstants.RoleViewer];
        try
        {
            var response = await PostEnrollAsync(_offlineHostId);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        finally
        {
            RoleAuthHandler.Roles = [AuthConstants.RoleAdmin];
        }
    }

    [Fact]
    public async Task EnrollViaAgent_OfflineAgent_Returns409()
    {
        var response = await PostEnrollAsync(_offlineHostId);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("not currently online", body);
    }

    [Fact]
    public async Task EnrollViaAgent_PeerReplicaSession_Returns409_AndMintsNoToken()
    {
        // UNRELAYABLE peer session: this fixture registers NO
        // ISecretEncryptionService, so CanDeliverEnrollToken is false even
        // though a peer replica relays presence WITH the enroll_token
        // capability (online+capability preconditions pass). The endpoint
        // must fail BEFORE minting any token — no encrypted inter-pod relay
        // means the frame could never be delivered. (The RELAYABLE peer
        // case is covered by AgentEnrollViaAgentCrossReplicaTests.)
        await _bus.RaisePresenceAsync(new AgentPresencePayload(
            HostId: _peerHostId,
            State: "Heartbeat",
            PodId: "peer-pod",
            Timestamp: DateTimeOffset.UtcNow,
            Capabilities: new List<string> { "enroll_token" }));

        var response = await PostEnrollAsync(_peerHostId, new { acknowledgeLegacyWsRisk = true });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("different API replica", body);

        // No credential was issued (rollback-free fast-fail, review #9).
        var host = await GetHostAsync(_peerHostId);
        Assert.Null(host!.Agent.AgentTokenHash);
        Assert.Null(host.Agent.AgentTokenPreviousHash);
    }

    [Fact]
    public async Task EnrollViaAgent_LegacyGuidHost_WithoutAcknowledgement_Returns400()
    {
        // Local open socket + capability => preconditions 1-3 pass; the host is
        // legacy GUID (no token hash, no recorded WS auth mode) so the explicit
        // trust acknowledgement is required BEFORE anything is minted or sent.
        RegisterLocalSocket(_localHostId, new[] { "enroll_token" });

        var response = await PostEnrollAsync(_localHostId, new { acknowledgeLegacyWsRisk = false });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("acknowledgeLegacyWsRisk", body);

        var host = await GetHostAsync(_localHostId);
        Assert.Null(host!.Agent.AgentTokenHash);
    }

    [Fact]
    public async Task EnrollViaAgent_AckTimeout_RestoresTokenState_AndReturns502()
    {
        // Local socket with capability + acknowledged legacy GUID risk: the token
        // is minted, but no ENROLL_TOKEN_ACK ever arrives on the fake socket, so
        // the endpoint must ROLL BACK the issued state (a revoked/undeliverable
        // host must never be left behind) and answer 502 with NO raw token.
        RegisterLocalSocket(_localHostId, new[] { "enroll_token" });

        var response = await PostEnrollAsync(_localHostId, new { acknowledgeLegacyWsRisk = true });
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("restored", body);
        // The raw token never appears in the HTTP response.
        Assert.DoesNotContain("cpat_", body);

        var host = await GetHostAsync(_localHostId);
        // Rollback restored the pre-rotation (tokenless) state.
        Assert.Null(host!.Agent.AgentTokenHash);
        Assert.Null(host.Agent.AgentTokenPreviousHash);
    }

    [Fact]
    public async Task EnrollViaAgent_ClientDisconnectDuringAckWait_RestoresTokenState()
    {
        // review #3: SendEnrollTokenAsync maps a cancelled wait to null, so
        // when the HTTP client disconnects while the endpoint waits for the
        // (never-arriving) ENROLL_TOKEN_ACK, the request CancellationToken is
        // already cancelled. The rollback MUST run on a token independent of
        // the request — otherwise it throws OperationCanceledException and the
        // freshly minted, undeliverable token stays persisted.
        RegisterLocalSocket(_localHostId, new[] { "enroll_token" });

        using var cts = new CancellationTokenSource();
        var postTask = _client.PostAsync(
            $"/api/v1/hosts/{_localHostId}/auth-token/enroll-via-agent",
            new StringContent(
                JsonSerializer.Serialize(new { acknowledgeLegacyWsRisk = true }),
                Encoding.UTF8,
                "application/json"),
            cts.Token);

        // Let the endpoint mint the token and enter the ACK-less send wait
        // (the fake socket never answers), then disconnect like an operator
        // who closed the browser tab.
        await Task.Delay(1500);
        cts.Cancel();

        try
        {
            await postTask;
        }
        catch (OperationCanceledException)
        {
            // Expected: the client went away mid-request.
        }

        // Bounded poll (no fixed sleeps): the rollback must converge to the
        // pre-enrollment state even though the request token is cancelled.
        var deadline = DateTime.UtcNow.AddSeconds(25);
        HostEntity? host = null;
        while (DateTime.UtcNow < deadline)
        {
            host = await GetHostAsync(_localHostId);
            if (host!.Agent.AgentTokenHash is null)
            {
                break;
            }
            await Task.Delay(100);
        }

        Assert.Null(host!.Agent.AgentTokenHash);
        Assert.Null(host.Agent.AgentTokenPreviousHash);
    }

    [Fact]
    public async Task EnrollViaAgent_AckStaged_Returns202_AndNeverLeaksRawToken()
    {
        // Happy path (review note): the fake agent answers ENROLL_TOKEN_ACK
        // with status "staged" — the endpoint must return 202 Accepted, the
        // raw token must travel ONLY inside the WebSocket frame (never in the
        // HTTP body), and the database must hold the hash + prefix hint.
        var stream = RegisterLocalSocket(_localHostId, new[] { "enroll_token" });

        var postTask = _client.PostAsync(
            $"/api/v1/hosts/{_localHostId}/auth-token/enroll-via-agent",
            new StringContent(
                JsonSerializer.Serialize(new { acknowledgeLegacyWsRisk = true }),
                Encoding.UTF8,
                "application/json"));

        // Bounded poll for the ENROLL_TOKEN frame on the fake socket, then
        // answer like a healthy agent that staged the token.
        string? requestId = null;
        string? rawToken = null;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && requestId is null)
        {
            var written = stream.SnapshotWritten();
            var idMatch = Regex.Match(written, "\"requestId\"\\s*:\\s*\"([^\"]+)\"");
            var tokenMatch = Regex.Match(written, "\"token\"\\s*:\\s*\"([^\"]+)\"");
            if (idMatch.Success && tokenMatch.Success)
            {
                requestId = idMatch.Groups[1].Value;
                rawToken = tokenMatch.Groups[1].Value;
            }
            else
            {
                await Task.Delay(50);
            }
        }

        Assert.NotNull(requestId);
        Assert.NotNull(rawToken);
        Assert.StartsWith("cpat_", rawToken!);

        _connectionManager.CompleteEnrollTokenAck(new AgentEnrollTokenAckMessage
        {
            RequestId = requestId!,
            Status = "staged",
        });

        var response = await postTask;
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        // The raw token is NEVER in the HTTP response; only the non-secret
        // prefix hint (first 11 chars) may appear.
        Assert.DoesNotContain(rawToken!, body);
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.True(doc.RootElement.GetProperty("enrolled").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("staged").GetBoolean());
            Assert.Equal(rawToken![..11], doc.RootElement.GetProperty("tokenPrefix").GetString());
        }

        var host = await GetHostAsync(_localHostId);
        Assert.NotNull(host!.Agent.AgentTokenHash);
        Assert.Equal(rawToken![..11], host.Agent.AgentTokenPrefix);
        // revokeExisting defaults to false in this flow: the previous state
        // (tokenless) is retained, so nothing was revoked.
        Assert.Null(host.Agent.AgentTokenRevokedAt);
    }

    [Fact]
    public async Task AuthHealth_PopulatesAgentConnectedAtAndSessionId()
    {
        // Live session identity (no DB migration): the auth-health endpoints
        // surface AgentConnectionManager.GetRebootSnapshot fields so the
        // frontend can verify reconnection for hosts ALREADY on HostToken.
        RegisterLocalSocket(_localHostId, new[] { "enroll_token" });
        var session = _connectionManager.GetSession(_localHostId);
        Assert.NotNull(session);
        session!.SessionId = "sess-live-1"; // as a heartbeat would report

        var response = await _client.GetAsync($"/api/v1/hosts/{_localHostId}/auth-health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal("sess-live-1", doc.RootElement.GetProperty("agentSessionId").GetString());
            var connectedAt = doc.RootElement.GetProperty("agentConnectedAt");
            Assert.Equal(JsonValueKind.String, connectedAt.ValueKind);
            Assert.True(DateTimeOffset.TryParse(connectedAt.GetString(), out var parsed));
            Assert.True(DateTimeOffset.UtcNow - parsed < TimeSpan.FromMinutes(5));
        }

        // The fleet-wide endpoint populates the same live fields.
        var fleetResponse = await _client.GetAsync("/api/v1/agents/auth-health");
        Assert.Equal(HttpStatusCode.OK, fleetResponse.StatusCode);
        var fleetBody = await fleetResponse.Content.ReadAsStringAsync();
        using var fleetDoc = JsonDocument.Parse(fleetBody);
        var entry = fleetDoc.RootElement.GetProperty("hosts")
            .EnumerateArray()
            .First(h => h.GetProperty("hostId").GetString() == _localHostId.ToString());
        Assert.Equal("sess-live-1", entry.GetProperty("agentSessionId").GetString());
        Assert.Equal(JsonValueKind.String, entry.GetProperty("agentConnectedAt").ValueKind);
    }
}
/// <summary>
/// Endpoint-level coverage for POST /api/v1/hosts/{id}/auth-token/enroll-via-agent
/// on MULTI-REPLICA deployments (the default Helm topology, replicaCount: 2):
/// the agent's WebSocket is held by a PEER replica's AgentConnectionManager
/// while the ORIGIN replica serves the HTTP request. The two replicas share a
/// brokered pair of <see cref="RelayCapableFakeBus"/> instances (standing in
/// for PostgresAgentMessageBus LISTEN/NOTIFY fan-out) plus the SAME
/// AES-256-GCM master key (shared CONTROLPLANE_MASTER_KEY across pods).
/// </summary>
public class AgentEnrollViaAgentCrossReplicaTests : IAsyncLifetime
{
    /// <summary>
    /// Test-auth handler that ALWAYS grants Admin — no shared static state, so
    /// this fixture can run in parallel with role-mutating tests elsewhere.
    /// </summary>
    private sealed class AdminAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public AdminAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder) : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.Role, AuthConstants.RoleAdmin),
                new(ClaimTypes.Name, "tester"),
            };
            var identity = new ClaimsIdentity(claims, "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private RelayCapableFakeBus _originBus = null!;
    private RelayCapableFakeBus _peerBus = null!;
    private AgentConnectionManager _peerManager = null!;
    private ISecretEncryptionService _encryption = null!;
    private EnrollTestStream _peerStream = null!;
    private Guid _peerHostId;

    public async Task InitializeAsync()
    {
        _encryption = new SecretEncryptionService(new TestRelayKeyProvider());
        _originBus = new RelayCapableFakeBus("origin-pod");
        _peerBus = new RelayCapableFakeBus("peer-pod");
        _originBus.RegisterPeer(_peerBus);
        _peerBus.RegisterPeer(_originBus);

        _dbPath = Path.Combine(Path.GetTempPath(), $"cp-enroll-xreplica-{Guid.NewGuid():N}.db");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddLogging();
        builder.Services.AddOptions();
        builder.Services.AddDbContext<ControlPlaneDbContext>(opts => opts.UseSqlite($"Data Source={_dbPath}"));
        builder.Services.AddSingleton<IAgentMessageBus>(_originBus);
        builder.Services.AddSingleton<ISecretEncryptionService>(_encryption);
        builder.Services.AddSingleton(sp =>
            // ORIGIN replica: serves the HTTP request; does NOT hold the
            // agent's socket (the peer replica does).
            new AgentConnectionManager(
                sp.GetRequiredService<ILogger<AgentConnectionManager>>(),
                _originBus,
                _encryption));
        builder.Services.AddSingleton(sp => new AgentTokenService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILogger<AgentTokenService>>(),
            requireDeliverableRotation: true,
            sp.GetRequiredService<IOptionsMonitor<ApiKeyAuthenticationOptions>>()));
        builder.Services.AddSingleton<ControlPlane.Api.Features.Adoption.ISshBootstrapper>(new NoopSshBootstrapper());
        builder.Services.AddSingleton<ControlPlane.Api.Features.Adoption.NodeAdoptionService>();

        builder.Services.AddAuthentication("Test")
            .AddScheme<AuthenticationSchemeOptions, AdminAuthHandler>("Test", _ => { });
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthConstants.RequireAdmin, p => p.RequireRole(AuthConstants.RoleAdmin));
            options.AddPolicy(AuthConstants.RequireOperator, p => p.RequireRole(AuthConstants.RoleAdmin, AuthConstants.RoleOperator));
            options.AddPolicy(AuthConstants.RequireViewer, p => p.RequireRole(AuthConstants.RoleAdmin, AuthConstants.RoleOperator, AuthConstants.RoleViewer));
        });

        _app = builder.Build();

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Database.EnsureCreated();

            var peer = new HostEntity { Hostname = "enroll-xreplica-peer", IpAddress = "10.7.0.9", OsFamily = "windows_server" };
            peer.Agent.Installed = true;
            db.Hosts.Add(peer);
            db.SaveChanges();
            _peerHostId = peer.Id;
        }

        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapAgentAuthEndpoints();
        await _app.StartAsync();
        _client = _app.GetTestClient();

        // Force the ORIGIN manager's singleton creation NOW so its bus event
        // subscriptions are live before the peer presence below is simulated
        // (a lazily-created manager would miss the presence event and report
        // the agent offline).
        _ = _app.Services.GetRequiredService<AgentConnectionManager>();

        // PEER replica holds the agent's WebSocket (pushable only from there).
        _peerManager = new AgentConnectionManager(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentConnectionManager>.Instance,
            _peerBus,
            _encryption);
        _peerStream = new EnrollTestStream();
        var socket = WebSocket.CreateFromStream(_peerStream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromMinutes(1));
        var session = _peerManager.Register(_peerHostId, "node-test", socket);
        session.Capabilities = new List<string> { "enroll_token" };

        // The origin replica learns about the peer-held session via the bus
        // (a peer heartbeat reaching the origin over the wire).
        await _originBus.RaisePresenceAsync(new AgentPresencePayload(
            HostId: _peerHostId,
            State: "Heartbeat",
            PodId: "peer-pod",
            Timestamp: DateTimeOffset.UtcNow,
            Capabilities: new List<string> { "enroll_token" }));
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        if (File.Exists(_dbPath))
        {
            try { File.Delete(_dbPath); } catch { }
        }
    }

    private Task<HttpResponseMessage> PostEnrollAsync() =>
        _client.PostAsync(
            $"/api/v1/hosts/{_peerHostId}/auth-token/enroll-via-agent",
            new StringContent(
                JsonSerializer.Serialize(new { acknowledgeLegacyWsRisk = true }),
                Encoding.UTF8,
                "application/json"));

    private async Task<HostEntity?> GetHostAsync()
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        return await db.Hosts.AsNoTracking().FirstOrDefaultAsync(h => h.Id == _peerHostId);
    }

    /// <summary>Bounded poll for the ENROLL_TOKEN frame on the PEER's socket (no fixed sleeps).</summary>
    private async Task<(string RequestId, string RawToken)?> AwaitEnrollFrameAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var written = _peerStream.SnapshotWritten();
            var idMatch = Regex.Match(written, "\"requestId\"\\s*:\\s*\"([^\"]+)\"");
            var tokenMatch = Regex.Match(written, "\"token\"\\s*:\\s*\"([^\"]+)\"");
            if (idMatch.Success && tokenMatch.Success)
            {
                return (idMatch.Groups[1].Value, tokenMatch.Groups[1].Value);
            }
            await Task.Delay(50);
        }
        return null;
    }

    [Fact]
    public async Task EnrollViaAgent_PeerReplicaWithRelay_Returns202_SendsNullHubUrl_AndNeverLeaksRawToken()
    {
        // The cross-replica 409 fix: the request lands on the replica WITHOUT
        // the agent's socket, relays the ENCRYPTED token to the holding peer,
        // and still succeeds end-to-end.
        var postTask = PostEnrollAsync();

        var frame = await AwaitEnrollFrameAsync();
        Assert.NotNull(frame);
        var (requestId, rawToken) = frame!.Value;
        Assert.StartsWith("cpat_", rawToken);

        // HubUrl=null on the relayed envelope: the frame must NOT carry the
        // admin browser's request-derived hub URL (no ws:// or wss:// at all),
        // so the agent preserves its existing working --hub-url.
        var writtenFrame = _peerStream.SnapshotWritten();
        Assert.DoesNotContain("ws://", writtenFrame);
        Assert.DoesNotContain("wss://", writtenFrame);

        // The relay published by the ORIGIN replica carried ONLY the
        // AES-256-GCM envelope — never the raw token.
        var relay = _originBus.TryTakeRelay();
        Assert.NotNull(relay);
        Assert.Equal(requestId, relay!.RequestId);
        Assert.Equal(_peerHostId, relay.TargetHostId);
        Assert.StartsWith("enc:v1:", relay.EncryptedToken);
        Assert.DoesNotContain(rawToken, relay.EncryptedToken);
        Assert.Null(relay.HubUrl);

        // The holding replica answers like a healthy agent that staged the
        // token; the ACK is relayed back to the origin replica.
        _peerManager.CompleteEnrollTokenAck(new AgentEnrollTokenAckMessage
        {
            RequestId = requestId,
            Status = "staged",
        });

        var response = await postTask;
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        // The raw token is NEVER in the HTTP response; only the non-secret
        // prefix hint (first 11 chars) may appear.
        Assert.DoesNotContain(rawToken, body);
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.True(doc.RootElement.GetProperty("enrolled").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("staged").GetBoolean());
            Assert.Equal(rawToken[..11], doc.RootElement.GetProperty("tokenPrefix").GetString());
        }

        var host = await GetHostAsync();
        Assert.NotNull(host!.Agent.AgentTokenHash);
        Assert.Equal(rawToken[..11], host.Agent.AgentTokenPrefix);
    }

    [Fact]
    public async Task EnrollViaAgent_PeerReplicaRelayFailedAck_RestoresTokenState_AndReturns502()
    {
        // The relay works, but the agent's staging FAILS on the holding
        // replica: the failed ACK is relayed back, the origin rolls back the
        // minted token state, and answers 502 with no raw token.
        var postTask = PostEnrollAsync();

        var frame = await AwaitEnrollFrameAsync();
        Assert.NotNull(frame);
        var (requestId, _) = frame!.Value;

        _peerManager.CompleteEnrollTokenAck(new AgentEnrollTokenAckMessage
        {
            RequestId = requestId,
            Status = "failed",
            Error = "simulated staging failure",
        });

        var response = await postTask;
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("restored", body);
        Assert.DoesNotContain("cpat_", body);

        var host = await GetHostAsync();
        // Rollback restored the pre-enrollment (tokenless) state.
        Assert.Null(host!.Agent.AgentTokenHash);
        Assert.Null(host.Agent.AgentTokenPreviousHash);
    }
}
