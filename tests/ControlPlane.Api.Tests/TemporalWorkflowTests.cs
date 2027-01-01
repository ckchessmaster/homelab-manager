using ControlPlane.Api.Tests.Infrastructure;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using ControlPlane.Api.Features.Adapters.Kubernetes;
using ControlPlane.Api.Features.Adapters.Proxmox;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Orchestration.Temporal;
using ControlPlane.Api.Features.Orchestration.Temporal.Activities;
using ControlPlane.Api.Features.Orchestration.Temporal.Activities.Models;
using ControlPlane.Api.Features.Orchestration.Temporal.Workflows;
using ControlPlane.Api.Features.Orchestration.Temporal.Workflows.Models;
using ControlPlane.Api.Hubs;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using EFCore.NamingConventions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

public class TemporalWorkflowTests : IDisposable
{
    private readonly string _tempDbFile;
    private readonly DbContextOptions<ControlPlaneDbContext> _dbOptions;

    private readonly SharedTestPostgres.TestPostgresDatabase _pgDb;

    public TemporalWorkflowTests()
    {
        _tempDbFile = Path.Combine(Path.GetTempPath(), $"cp-temporal-test-{Guid.NewGuid():N}.db");
        _pgDb = SharedTestPostgres.CreateDatabase();
        _dbOptions = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseNpgsql(_pgDb.ConnectionString)
            .UseSnakeCaseNamingConvention()
            .Options;

        using var db = new ControlPlaneDbContext(_dbOptions);
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _pgDb.Dispose();
        if (File.Exists(_tempDbFile))
        {
            try { File.Delete(_tempDbFile); } catch { }
        }
    }

    private ControlPlaneDbContext CreateDbContext() => new(_dbOptions);

    private class TestWorkflowLogEmitter : IWorkflowLogEmitter
    {
        public List<(Guid JobId, string Stream, string Line)> Logs { get; } = new();
        public List<(Guid JobId, string Status, string? ActiveStep)> StatusChanges { get; } = new();
        public string? LastSnapshotIdentifier { get; private set; }

        public Task EmitLogAsync(Guid jobId, string streamType, string logLine, CancellationToken ct = default)
        {
            Logs.Add((jobId, streamType, logLine));
            return Task.CompletedTask;
        }

        public Task UpdateJobStatusAsync(Guid jobId, string status, string? activeStep, string? failureReason = null, CancellationToken ct = default)
        {
            StatusChanges.Add((jobId, status, activeStep));
            return Task.CompletedTask;
        }

        public Task SetSnapshotIdentifierAsync(Guid jobId, string? snapshotIdentifier, CancellationToken ct = default)
        {
            LastSnapshotIdentifier = snapshotIdentifier;
            return Task.CompletedTask;
        }
    }

    private class TestCommandExecutor : IAgentCommandExecutor
    {
        public Func<string, string[], AgentCommandResult>? Handler { get; set; }
        public Func<Guid, Guid, string, string[], AgentDetachedCommandResponse>? DetachedStartHandler { get; set; }
        public Func<Guid, Guid, long, int, AgentDetachedCommandResponse>? DetachedPollHandler { get; set; }

        public Task<AgentCommandResult> ExecuteCommandAsync(
            Guid hostId,
            Guid jobId,
            string command,
            string[] args,
            CancellationToken cancellationToken = default)
        {
            if (Handler != null)
            {
                return Task.FromResult(Handler(command, args));
            }
            return Task.FromResult(new AgentCommandResult(true, 0, null));
        }

        public void NotifyFrame(Guid hostId, AgentFrameData frame) { }

        public Task<AgentDetachedCommandResponse> StartDetachedCommandAsync(
            Guid hostId,
            Guid jobId,
            string command,
            string[] args,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            if (DetachedStartHandler != null)
            {
                return Task.FromResult(DetachedStartHandler(hostId, jobId, command, args));
            }

            return Task.FromResult(new AgentDetachedCommandResponse
            {
                JobId = jobId,
                Accepted = true,
                State = "running"
            });
        }

        public Task<AgentDetachedCommandResponse> PollDetachedCommandAsync(
            Guid hostId,
            Guid jobId,
            long logOffset,
            int maxBytes = 4096,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            if (DetachedPollHandler != null)
            {
                return Task.FromResult(DetachedPollHandler(hostId, jobId, logOffset, maxBytes));
            }

            return Task.FromResult(new AgentDetachedCommandResponse
            {
                JobId = jobId,
                Accepted = true,
                State = "completed",
                ExitCode = 0,
                NextLogOffset = logOffset
            });
        }
    }

    private class TestProxmoxClient : IProxmoxClient
    {
        public bool HasSnapshotSupport { get; set; } = true;
        public string CreatedSnapshotName { get; set; } = string.Empty;
        public bool RollbackInvoked { get; set; }
        public Func<string, int, bool, bool>? OnHasSnapshotFeature { get; set; }
        public Func<string, int, string, string?, bool, string>? OnCreateSnapshot { get; set; }

        public Task<bool> HasSnapshotFeatureAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) =>
            Task.FromResult(OnHasSnapshotFeature?.Invoke(node, vmid, isLxc) ?? HasSnapshotSupport);

        public Task<string> CreateVmSnapshotAsync(string node, int vmid, string snapname, string? description = null, bool isLxc = false, CancellationToken ct = default)
        {
            CreatedSnapshotName = snapname;
            if (OnCreateSnapshot != null)
            {
                return Task.FromResult(OnCreateSnapshot(node, vmid, snapname, description, isLxc));
            }
            return Task.FromResult("UPID:node:1234");
        }

        public Task<ProxmoxTaskStatus> PollTaskCompletionAsync(string node, string upid, TimeSpan? timeout = null, CancellationToken ct = default) =>
            Task.FromResult(new ProxmoxTaskStatus("stopped", "OK", "100", node, "qmsnapshot"));

        public Task<string> RollbackVmSnapshotAsync(string node, int vmid, string snapname, bool isLxc = false, CancellationToken ct = default)
        {
            RollbackInvoked = true;
            return Task.FromResult("UPID:node:5678");
        }

        public bool StartVmInvoked { get; set; }
        public bool DeleteSnapshotInvoked { get; set; }
        public List<ProxmoxSnapshotItem> Snapshots { get; set; } = new();

        public Task<string> StartVmAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default)
        {
            StartVmInvoked = true;
            return Task.FromResult($"UPID:{node}:start123");
        }

        public Task<string> DeleteVmSnapshotAsync(string node, int vmid, string snapname, bool isLxc = false, CancellationToken ct = default)
        {
            DeleteSnapshotInvoked = true;
            return Task.FromResult("UPID:node:9999");
        }

        public Task<string> ShutdownVmAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) =>
            Task.FromResult($"UPID:{node}:00000000:00000000:00000000:qmshutdown:{vmid}:root@pam:");
        
        public Task<string> StopVmAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) =>
            Task.FromResult($"UPID:{node}:00000000:00000000:00000000:qmstop:{vmid}:root@pam:");
        
        public Task<string> RebootVmAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) =>
            Task.FromResult($"UPID:{node}:00000000:00000000:00000000:qmreboot:{vmid}:root@pam:");
        
        public Task<string> ResetVmAsync(string node, int vmid, CancellationToken ct = default) =>
            Task.FromResult($"UPID:{node}:00000000:00000000:00000000:qmreset:{vmid}:root@pam:");
        
        public Task<ProxmoxTaskStatus> GetTaskStatusAsync(string node, string upid, CancellationToken ct = default) =>
            Task.FromResult(new ProxmoxTaskStatus("stopped", "OK", "100", node, "qmsnapshot"));

        public Task<List<ProxmoxClusterResourceDto>> DiscoverClusterResourcesAsync(CancellationToken ct = default) =>
            Task.FromResult(new List<ProxmoxClusterResourceDto>());

        public Task<List<ProxmoxNodeDto>> ListNodesAsync(CancellationToken ct = default) =>
            Task.FromResult(new List<ProxmoxNodeDto>());

        public Task<string?> TryGetGuestIpAddressAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public Task<List<ProxmoxSnapshotItem>> ListVmSnapshotsAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) =>
            Task.FromResult(Snapshots);

        public Task<bool> HasVmAuditPermissionAsync(CancellationToken ct = default) =>
            Task.FromResult(true);
    }

    private class TestKubernetesAdapter : IKubernetesAdapter
    {
        public bool IsRegistered { get; set; } = true;
        public bool Cordoned { get; set; }
        public bool Drained { get; set; }
        public bool Uncordoned { get; set; }

        public Task<K8sNodeStatus?> GetNodeStatusAsync(string nodeName, CancellationToken ct = default)
        {
            if (!IsRegistered) return Task.FromResult<K8sNodeStatus?>(null);
            return Task.FromResult<K8sNodeStatus?>(new K8sNodeStatus(nodeName, true, false, "192.168.1.10", 5));
        }

        public Task<bool> CordonNodeAsync(string nodeName, CancellationToken ct = default)
        {
            Cordoned = true;
            return Task.FromResult(true);
        }

        public Task<bool> UncordonNodeAsync(string nodeName, CancellationToken ct = default)
        {
            Uncordoned = true;
            return Task.FromResult(true);
        }

        public Task<K8sDrainResult> DrainNodeAsync(string nodeName, TimeSpan timeout, bool ignoreDaemonSets = true, bool deleteEmptyDirData = true, CancellationToken ct = default, Func<string, Task>? onProgress = null)
        {
            Drained = true;
            return Task.FromResult(new K8sDrainResult(nodeName, true, 3, 0, null));
        }

        public Task<List<K8sDiscoveredNodeDto>> ListNodesAsync(CancellationToken ct = default) =>
            Task.FromResult(new List<K8sDiscoveredNodeDto>());
    }

    private class TestWebSocket : System.Net.WebSockets.WebSocket
    {
        public override System.Net.WebSockets.WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override System.Net.WebSockets.WebSocketState State => System.Net.WebSockets.WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(System.Net.WebSockets.WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<System.Net.WebSockets.WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            Task.FromResult(new System.Net.WebSockets.WebSocketReceiveResult(0, System.Net.WebSockets.WebSocketMessageType.Text, true));
        public override Task SendAsync(ArraySegment<byte> buffer, System.Net.WebSockets.WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    /// <summary>
    /// Minimal loopback TCP server that accepts connections and replies with a fixed raw HTTP response.
    /// Used to exercise synthetic HTTP health probes deterministically (200/404/503) without real endpoints.
    /// </summary>
    private sealed class StatusStubServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public int Port { get; }

        public StatusStubServer(string rawHttpResponse)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(() => AcceptAndServeAsync(rawHttpResponse));
        }

        private async Task AcceptAndServeAsync(string rawHttpResponse)
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync();
                }
                catch
                {
                    break; // Listener stopped/disposed
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(rawHttpResponse), CancellationToken.None);
                    }
                    catch
                    {
                        // Client disconnected before the response was fully written
                    }
                    finally
                    {
                        try { client.Dispose(); } catch { }
                    }
                });
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }

    /// <summary>
    /// Saturates the accept queue of a minimal-backlog listening socket so subsequent TCP connects
    /// hang (SYNs silently dropped) instead of being refused — simulating a host whose network stack
    /// is not yet accepting connections shortly after a reboot.
    /// </summary>
    private sealed class SaturatedBacklogListener : IDisposable
    {
        private readonly Socket _listenSocket;
        private readonly List<TcpClient> _fillers = new();

        public int Port { get; }

        public SaturatedBacklogListener(int fillerAttempts = 8, int fillerTimeoutMs = 400)
        {
            _listenSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            _listenSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _listenSocket.Listen(1);
            Port = ((IPEndPoint)_listenSocket.LocalEndPoint).Port;

            // Fill the accept queue until a connect attempt hangs (queue saturated).
            for (var i = 0; i < fillerAttempts; i++)
            {
                var filler = new TcpClient();
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(fillerTimeoutMs));
                try
                {
                    filler.ConnectAsync(IPAddress.Loopback, Port, cts.Token).GetAwaiter().GetResult();
                    _fillers.Add(filler);
                }
                catch
                {
                    try { filler.Dispose(); } catch { }
                    break;
                }
            }
        }

        public void Dispose()
        {
            foreach (var filler in _fillers)
            {
                try { filler.Dispose(); } catch { }
            }
            try { _listenSocket.Close(); } catch { }
        }
    }

    [Fact]
    public async Task PreflightActivities_CheckHeartbeat_WhenOnline_Succeeds()
    {
        var services = new ServiceCollection();
        services.AddSingleton(CreateDbContext());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var connectionManager = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        // Seed host
        using (var db = CreateDbContext())
        {
            var host = new HostEntity
            {
                Id = hostId,
                Hostname = "node-01",
                TargetType = "bare_metal",
                IpAddress = "192.168.1.50",
                Agent = new AgentState
                {
                    Installed = true,
                    LastSeenAt = DateTimeOffset.UtcNow.AddSeconds(-2)
                }
            };
            db.Hosts.Add(host);
            await db.SaveChangesAsync();
        }

        var logEmitter = new TestWorkflowLogEmitter();
        var cmdExec = new TestCommandExecutor();

        var activities = new PreflightActivities(
            connectionManager,
            cmdExec,
            scopeFactory,
            logEmitter,
            NullLogger<PreflightActivities>.Instance
        );

        // Offline initially
        var offlineResult = await activities.CheckHeartbeatAsync(new PreflightHeartbeatInput(jobId, hostId, "node-01"));
        Assert.False(offlineResult.Success);
        Assert.Contains("offline", offlineResult.Message, StringComparison.OrdinalIgnoreCase);

        // Simulate agent online session
        connectionManager.Register(hostId, "node-01", new TestWebSocket());

        var onlineResult = await activities.CheckHeartbeatAsync(new PreflightHeartbeatInput(jobId, hostId, "node-01"));
        Assert.True(onlineResult.Success);
        Assert.Contains("verified", onlineResult.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PreflightActivities_CheckDiskHeadroom_ReturnsHeadroomStatus()
    {
        var services = new ServiceCollection();
        services.AddSingleton(CreateDbContext());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var connectionManager = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        var logEmitter = new TestWorkflowLogEmitter();
        var cmdExec = new TestCommandExecutor();

        var activities = new PreflightActivities(
            connectionManager,
            cmdExec,
            scopeFactory,
            logEmitter,
            NullLogger<PreflightActivities>.Instance
        );

        // Register session
        connectionManager.Register(hostId, "node-01", new TestWebSocket());

        // Update metrics with 25% free (above 20% limit)
        connectionManager.UpdateMetrics(hostId, new AgentMetrics { DiskFreePct = 25.0 });

        var successResult = await activities.CheckDiskHeadroomAsync(new PreflightDiskHeadroomInput(jobId, hostId, "node-01", MinFreePct: 20.0));
        Assert.True(successResult.Success);
        Assert.Contains("25.0% available", successResult.Message);

        // Update metrics with 10% free (below 20% limit)
        connectionManager.UpdateMetrics(hostId, new AgentMetrics { DiskFreePct = 10.0 });
        var failResult = await activities.CheckDiskHeadroomAsync(new PreflightDiskHeadroomInput(jobId, hostId, "node-01", MinFreePct: 20.0));
        Assert.False(failResult.Success);
        Assert.Contains("Insufficient root filesystem headroom", failResult.Message);
    }

    [Fact]
    public async Task PreflightActivities_CheckPackageLock_DetectsLockStatus()
    {
        var services = new ServiceCollection();
        services.AddSingleton(CreateDbContext());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var connectionManager = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        var logEmitter = new TestWorkflowLogEmitter();
        var cmdExec = new TestCommandExecutor
        {
            Handler = (cmd, args) => new AgentCommandResult(true, 0, null)
        };

        var activities = new PreflightActivities(
            connectionManager,
            cmdExec,
            scopeFactory,
            logEmitter,
            NullLogger<PreflightActivities>.Instance
        );

        var result = await activities.CheckPackageLockAsync(new PreflightPackageLockInput(jobId, hostId, "node-01", "debian"));
        Assert.True(result.Success);
        Assert.Contains("No active package manager locks", result.Message);

        // Simulate lock failure
        cmdExec.Handler = (cmd, args) => new AgentCommandResult(false, 1, "Lock file /var/lib/dpkg/lock held");
        var lockFailResult = await activities.CheckPackageLockAsync(new PreflightPackageLockInput(jobId, hostId, "node-01", "debian"));
        Assert.False(lockFailResult.Success);
        Assert.Contains("Package manager lock detected", lockFailResult.Message);

        // Windows: success
        cmdExec.Handler = (cmd, args) => new AgentCommandResult(true, 0, "No locks");
        var winResult = await activities.CheckPackageLockAsync(new PreflightPackageLockInput(jobId, hostId, "win-01", "windows"));
        Assert.True(winResult.Success);
        Assert.Contains("No active Windows installer locks detected", winResult.Message);

        // Windows: failure
        cmdExec.Handler = (cmd, args) => new AgentCommandResult(false, 1, "Locked: TiWorker active");
        var winLockResult = await activities.CheckPackageLockAsync(new PreflightPackageLockInput(jobId, hostId, "win-01", "windows"));
        Assert.False(winLockResult.Success);
        Assert.Contains("Windows installer lock detected", winLockResult.Message);
    }

    [Fact]
    public async Task ProxmoxActivities_SnapshotAndRollback_OperateCorrectly()
    {
        var services = new ServiceCollection();
        services.AddSingleton(CreateDbContext());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using (var db = CreateDbContext())
        {
            var host = new HostEntity
            {
                Id = hostId,
                Hostname = "pve-vm-01",
                TargetType = "proxmox_vm",
                IpAddress = "192.168.1.100",
                Proxmox = new ProxmoxTarget
                {
                    Node = "pve1",
                    Vmid = 101
                }
            };
            db.Hosts.Add(host);
            await db.SaveChangesAsync();
        }

        var proxmoxClient = new TestProxmoxClient();
        var logEmitter = new TestWorkflowLogEmitter();

        var activities = new ProxmoxActivities(
            scopeFactory,
            logEmitter,
            NullLogger<ProxmoxActivities>.Instance,
            proxmoxClient
        );

        // 1. Create snapshot
        var snapResult = await activities.CreateSnapshotAsync(
            new ProxmoxSnapshotInput(jobId, hostId, "pve-vm-01", "proxmox_vm", "test-snap-01")
        );

        Assert.True(snapResult.Success);
        Assert.True(snapResult.Created);
        Assert.Equal("test-snap-01", snapResult.SnapshotName);
        Assert.Equal("test-snap-01", proxmoxClient.CreatedSnapshotName);

        // 2. Rollback snapshot
        var rollbackResult = await activities.RollbackSnapshotAsync(
            new ProxmoxRollbackInput(jobId, hostId, "test-snap-01", "proxmox_vm")
        );

        Assert.True(rollbackResult.Success);
        Assert.True(proxmoxClient.RollbackInvoked);
    }

    [Fact]
    public async Task ProxmoxActivities_CreateSnapshotAsync_SkipsGracefully_WhenFeatureCheckReturnsFalse()
    {
        var services = new ServiceCollection();
        var db = CreateDbContext();
        services.AddSingleton(db);
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        var host = new HostEntity
        {
            Id = hostId,
            Hostname = "pve-vm-nosnap",
            TargetType = "proxmox_vm",
            Proxmox = new ProxmoxTarget { Node = "node-1", Vmid = 101 }
        };
        db.Hosts.Add(host);
        await db.SaveChangesAsync();

        var proxmoxClient = new TestProxmoxClient { HasSnapshotSupport = false };
        var logEmitter = new TestWorkflowLogEmitter();

        var activities = new ProxmoxActivities(
            scopeFactory,
            logEmitter,
            NullLogger<ProxmoxActivities>.Instance,
            proxmoxClient
        );

        var result = await activities.CreateSnapshotAsync(
            new ProxmoxSnapshotInput(jobId, hostId, "pve-vm-nosnap", "proxmox_vm")
        );

        Assert.True(result.Success);
        Assert.False(result.Created);
        Assert.Contains("Skipped", result.Message);
        Assert.Contains(logEmitter.Logs, l => l.Line.Contains("does not support snapshots"));
    }

    [Fact]
    public async Task ProxmoxActivities_CreateSnapshotAsync_SkipsGracefully_WhenCreateThrowsFeatureNotAvailable()
    {
        var services = new ServiceCollection();
        var db = CreateDbContext();
        services.AddSingleton(db);
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        var host = new HostEntity
        {
            Id = hostId,
            Hostname = "pve-vm-nosnap-create",
            TargetType = "proxmox_vm",
            Proxmox = new ProxmoxTarget { Node = "node-1", Vmid = 102 }
        };
        db.Hosts.Add(host);
        await db.SaveChangesAsync();

        var proxmoxClient = new TestProxmoxClient
        {
            HasSnapshotSupport = true,
            OnCreateSnapshot = (_, _, _, _, _) => throw new HttpRequestException("Proxmox API request failed with status 400: snapshot feature is not available")
        };
        var logEmitter = new TestWorkflowLogEmitter();

        var activities = new ProxmoxActivities(
            scopeFactory,
            logEmitter,
            NullLogger<ProxmoxActivities>.Instance,
            proxmoxClient
        );

        var result = await activities.CreateSnapshotAsync(
            new ProxmoxSnapshotInput(jobId, hostId, "pve-vm-nosnap-create", "proxmox_vm")
        );

        Assert.True(result.Success);
        Assert.False(result.Created);
        Assert.Contains("Skipped", result.Message);
        Assert.Contains(logEmitter.Logs, l => l.Line.Contains("snapshots not supported"));
    }

    [Fact]
    public async Task ProxmoxActivities_CreateSnapshotAsync_FailsCleanly_WhenApiThrowsAuthError()
    {
        var services = new ServiceCollection();
        var db = CreateDbContext();
        services.AddSingleton(db);
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        var host = new HostEntity
        {
            Id = hostId,
            Hostname = "pve-vm-auth-err",
            TargetType = "proxmox_vm",
            Proxmox = new ProxmoxTarget { Node = "node-1", Vmid = 103 }
        };
        db.Hosts.Add(host);
        await db.SaveChangesAsync();

        var proxmoxClient = new TestProxmoxClient
        {
            OnHasSnapshotFeature = (_, _, _) => throw new HttpRequestException("Proxmox API request failed with status 401 (Authentication failed!): ")
        };
        var logEmitter = new TestWorkflowLogEmitter();

        var activities = new ProxmoxActivities(
            scopeFactory,
            logEmitter,
            NullLogger<ProxmoxActivities>.Instance,
            proxmoxClient
        );

        // Must not throw an unhandled exception to Temporal!
        var result = await activities.CreateSnapshotAsync(
            new ProxmoxSnapshotInput(jobId, hostId, "pve-vm-auth-err", "proxmox_vm")
        );

        Assert.False(result.Success);
        Assert.False(result.Created);
        Assert.Contains("401", result.Message);
        Assert.Contains(logEmitter.Logs, l => l.Line.Contains("Exception creating snapshot"));
    }

    [Fact]
    public async Task KubernetesActivities_CordonDrainUncordon_OperateCorrectly()
    {
        var services = new ServiceCollection();
        services.AddSingleton(CreateDbContext());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        var k8sAdapter = new TestKubernetesAdapter();
        var logEmitter = new TestWorkflowLogEmitter();

        var activities = new KubernetesActivities(
            scopeFactory,
            logEmitter,
            NullLogger<KubernetesActivities>.Instance,
            k8sAdapter
        );

        // Cordon
        var cordonResult = await activities.CordonNodeAsync(new KubernetesNodeInput(jobId, hostId, "k8s-node-01"));
        Assert.True(cordonResult.Success);
        Assert.True(cordonResult.Cordoned);
        Assert.True(k8sAdapter.Cordoned);

        // Drain
        var drainResult = await activities.DrainNodeAsync(new KubernetesDrainInput(jobId, hostId, "k8s-node-01"));
        Assert.True(drainResult.Success);
        Assert.True(drainResult.Drained);
        Assert.Equal(3, drainResult.EvictedPodCount);

        // Uncordon
        var uncordonResult = await activities.UncordonNodeAsync(new KubernetesNodeInput(jobId, hostId, "k8s-node-01"));
        Assert.True(uncordonResult.Success);
        Assert.True(k8sAdapter.Uncordoned);
    }

    [Fact]
    public async Task AgentActivities_UpgradeAndRebootHandshake_OperateCorrectly()
    {
        var services = new ServiceCollection();
        services.AddSingleton(CreateDbContext());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var connectionManager = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using (var db = CreateDbContext())
        {
            var host = new HostEntity
            {
                Id = hostId,
                Hostname = "worker-01",
                TargetType = "bare_metal",
                IpAddress = "192.168.1.10",
                Agent = new AgentState
                {
                    Installed = true,
                    PendingReboot = false
                }
            };
            db.Hosts.Add(host);
            await db.SaveChangesAsync();
        }

        var cmdExec = new TestCommandExecutor
        {
            Handler = (cmd, args) => new AgentCommandResult(true, 0, null)
        };
        var logEmitter = new TestWorkflowLogEmitter();

        var activities = new AgentActivities(
            connectionManager,
            cmdExec,
            scopeFactory,
            logEmitter,
            NullLogger<AgentActivities>.Instance
        );

        // Upgrade packages
        var upgradeResult = await activities.UpgradePackagesAsync(new AgentUpgradeInput(jobId, hostId, "worker-01", "ubuntu"));
        Assert.True(upgradeResult.Success);
        Assert.Equal(0, upgradeResult.ExitCode);

        // Reboot skipped if not required
        var rebootResult = await activities.InitiateRebootAsync(new AgentRebootInput(jobId, hostId, "worker-01", AlwaysReboot: false));
        Assert.True(rebootResult.Success);
        Assert.True(rebootResult.Skipped);

        // Await reconnect skipped if reboot was skipped
        var reconnectResult = await activities.AwaitReconnectionAsync(new AgentReconnectInput(jobId, hostId, "worker-01", RebootSkipped: true));
        Assert.True(reconnectResult.Success);
    }

    [Fact]
    public async Task UpdateJobActivities_UpdatesJobStatus_AndRecordsCompletion()
    {
        var logEmitter = new TestWorkflowLogEmitter();
        var activities = new UpdateJobActivities(logEmitter, NullLogger<UpdateJobActivities>.Instance);
        var jobId = Guid.NewGuid();

        await activities.UpdateJobStatusAsync(new UpdateJobStatusInput(jobId, "Running", "Step 1"));
        Assert.Contains(logEmitter.StatusChanges, s => s.JobId == jobId && s.Status == "Running" && s.ActiveStep == "Step 1");

        await activities.RecordJobCompletionAsync(new RecordJobCompletionInput(jobId, "Completed", null));
        Assert.Contains(logEmitter.StatusChanges, s => s.JobId == jobId && s.Status == "Completed" && s.ActiveStep == null);
    }

    [Fact]
    public async Task HostUpgradeWorkflow_SignalsAndQuery_TrackStateCorrectly()
    {
        var workflow = new HostUpgradeWorkflow();

        // Initial state query
        var state = workflow.GetWorkflowState();
        Assert.Equal("Pending", state.Status);
        Assert.False(state.RebootApproved);
        Assert.False(state.Cancelled);

        // Approve reboot signal
        await workflow.ApproveRebootAsync();
        state = workflow.GetWorkflowState();
        Assert.True(state.RebootApproved);

        // Cancel signal
        await workflow.CancelAsync("Operator requested cancellation");
        state = workflow.GetWorkflowState();
        Assert.True(state.Cancelled);
        Assert.Equal("Operator requested cancellation", state.CancelReason);
    }

    [Fact]
    public async Task WorkflowEndpoints_WhenTemporalUnavailable_ReturnsServiceUnavailable()
    {
        // Custom factory with Temporal:Enabled=false so Temporal is disabled
        using var wfPgDb = SharedTestPostgres.CreateDatabase();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Temporal:Enabled", "false");
            builder.UseSetting("ConnectionStrings:ControlPlaneDatabase", wfPgDb.ConnectionString);
            builder.UseSetting("ControlPlane:ApiKey", "test-key");
            builder.UseSetting("ConnectionStrings:PostgresDatabase", "");
            builder.UseEnvironment("Development");
        });

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-ControlPlane-Key", "test-key");

        var response = await client.PostAsJsonAsync("/api/v1/orchestration/temporal/workflows/start", new
        {
            HostId = Guid.NewGuid(),
            RequireApprovalBeforeReboot = false
        });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task ProxmoxActivities_CreateSnapshot_PrunesStaleSnapshot_WhenAlreadyExists()
    {
        var db = CreateDbContext();
        var services = new ServiceCollection();
        services.AddSingleton(db);
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var host = new HostEntity
        {
            Id = hostId,
            Hostname = "pve-vm-stale-test",
            TargetType = "proxmox_vm",
            Proxmox = new ProxmoxTarget { Node = "node-1", Vmid = 105 }
        };
        db.Hosts.Add(host);
        await db.SaveChangesAsync();

        var proxmoxClient = new TestProxmoxClient();
        proxmoxClient.Snapshots.Add(new ProxmoxSnapshotItem("pre-rolling-pve-vm-stale-test", null, "old snap"));

        var logEmitter = new TestWorkflowLogEmitter();
        var activities = new ProxmoxActivities(
            scopeFactory,
            logEmitter,
            NullLogger<ProxmoxActivities>.Instance,
            proxmoxClient
        );

        var result = await activities.CreateSnapshotAsync(
            new ProxmoxSnapshotInput(jobId, hostId, "pve-vm-stale-test", "proxmox_vm", "pre-rolling-pve-vm-stale-test")
        );

        Assert.True(result.Success);
        Assert.True(result.Created);
        Assert.True(proxmoxClient.DeleteSnapshotInvoked);
        Assert.Contains(logEmitter.Logs, l => l.Line.Contains("Deleting stale snapshot"));
    }

    [Fact]
    public async Task ProxmoxActivities_RollbackSnapshot_PowersOnVm_FollowingRollback()
    {
        var db = CreateDbContext();
        var services = new ServiceCollection();
        services.AddSingleton(db);
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var host = new HostEntity
        {
            Id = hostId,
            Hostname = "pve-vm-rollback-test",
            TargetType = "proxmox_vm",
            Proxmox = new ProxmoxTarget { Node = "node-1", Vmid = 106 }
        };
        db.Hosts.Add(host);
        await db.SaveChangesAsync();

        var proxmoxClient = new TestProxmoxClient();
        var logEmitter = new TestWorkflowLogEmitter();
        var activities = new ProxmoxActivities(
            scopeFactory,
            logEmitter,
            NullLogger<ProxmoxActivities>.Instance,
            proxmoxClient
        );

        var result = await activities.RollbackSnapshotAsync(
            new ProxmoxRollbackInput(jobId, hostId, "pre-rolling-pve-vm-rollback-test", "proxmox_vm")
        );

        Assert.True(result.Success);
        Assert.True(proxmoxClient.RollbackInvoked);
        Assert.True(proxmoxClient.StartVmInvoked);
        Assert.Contains(logEmitter.Logs, l => l.Line.Contains("Powered on VM 106 following rollback"));
    }

    [Fact]
    public async Task WorkflowLogEmitter_UpdateJobStatusAsync_CreatesJobIfNotFound_WhenHostIdProvided()
    {
        var db = CreateDbContext();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(db);
        services.AddSignalR();
        var sp = services.BuildServiceProvider();
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
        var hubContext = sp.GetRequiredService<IHubContext<JobLogHub, IJobClient>>();

        var hostId = Guid.NewGuid();
        var host = new HostEntity
        {
            Id = hostId,
            Hostname = "host-child-test",
            IpAddress = "10.0.0.50"
        };
        db.Hosts.Add(host);
        await db.SaveChangesAsync();

        var logEmitter = new WorkflowLogEmitter(
            scopeFactory,
            hubContext,
            NullLogger<WorkflowLogEmitter>.Instance
        );

        var childJobId = Guid.NewGuid();
        await logEmitter.UpdateJobStatusAsync(childJobId, "Running", "Preflight Checks", null, hostId);

        var job = await db.UpdateJobs.FirstOrDefaultAsync(j => j.Id == childJobId);
        Assert.NotNull(job);
        Assert.Equal("Running", job.Status);
        Assert.Equal("Preflight Checks", job.ActiveStep);
        Assert.Equal(hostId, job.TargetHostId);
    }

    [Fact]
    public async Task WorkflowLogEmitter_EmitLogAsync_WhenJobDoesNotExist_DoesNotThrow()
    {
        var db = CreateDbContext();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(db);
        services.AddSignalR();
        var sp = services.BuildServiceProvider();
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
        var hubContext = sp.GetRequiredService<IHubContext<JobLogHub, IJobClient>>();

        var logEmitter = new WorkflowLogEmitter(
            scopeFactory,
            hubContext,
            NullLogger<WorkflowLogEmitter>.Instance
        );

        var nonexistentJobId = Guid.NewGuid();
        // Emitting a log line for an uncreated job must safely bypass DB insert and not throw FK constraint exception
        await logEmitter.EmitLogAsync(nonexistentJobId, "system", "Entering pipeline step");

        var logCount = await db.StepLogs.CountAsync(l => l.JobId == nonexistentJobId);
        Assert.Equal(0, logCount);
    }

    [Fact]
    public async Task AgentActivities_StartPackageUpgradeAsync_UsesDetached_FallsBackToLegacy_AndThrowsWhenOffline()
    {
        var services = new ServiceCollection();
        services.AddSingleton(CreateDbContext());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var connectionManager = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var detachedInvoked = false;

        var cmdExec = new TestCommandExecutor
        {
            DetachedStartHandler = (hId, jId, cmd, args) =>
            {
                detachedInvoked = true;
                return new AgentDetachedCommandResponse
                {
                    JobId = jId,
                    Accepted = true,
                    AlreadyStarted = false,
                    State = "running"
                };
            }
        };
        var logEmitter = new TestWorkflowLogEmitter();
        var activities = new AgentActivities(
            connectionManager,
            cmdExec,
            scopeFactory,
            logEmitter,
            NullLogger<AgentActivities>.Instance);

        // 1. Offline -> throws retryable InvalidOperationException
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            activities.StartPackageUpgradeAsync(new AgentUpgradeInput(jobId, hostId, "node-01", "ubuntu")));

        // 2. Online without detached_commands capability -> legacy fallback
        connectionManager.Register(hostId, "node-01", new TestWebSocket());
        var legacyResult = await activities.StartPackageUpgradeAsync(new AgentUpgradeInput(jobId, hostId, "node-01", "ubuntu"));
        Assert.True(legacyResult.Success);
        Assert.False(legacyResult.DetachedSupported);
        Assert.Equal("legacy", legacyResult.State);
        Assert.False(detachedInvoked);

        // 3. Online WITH detached_commands capability -> uses detached runner
        connectionManager.UpdateHeartbeat(hostId, new AgentHeartbeatMessage
        {
            Hostname = "node-01",
            Capabilities = new List<string> { "detached_commands" }
        });

        var detachedResult = await activities.StartPackageUpgradeAsync(new AgentUpgradeInput(jobId, hostId, "node-01", "ubuntu"));
        Assert.True(detachedResult.Success);
        Assert.True(detachedResult.DetachedSupported);
        Assert.Equal("running", detachedResult.State);
        Assert.True(detachedInvoked);
    }

    [Fact]
    public async Task AgentActivities_PollPackageUpgradeStatusAsync_StreamsLogs_HandlesOffline_AndCompletesOrFails()
    {
        var services = new ServiceCollection();
        services.AddSingleton(CreateDbContext());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var connectionManager = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var logEmitter = new TestWorkflowLogEmitter();
        var cmdExec = new TestCommandExecutor();
        var activities = new AgentActivities(
            connectionManager,
            cmdExec,
            scopeFactory,
            logEmitter,
            NullLogger<AgentActivities>.Instance);

        // 1. Offline mid-upgrade -> non-fatal AgentOffline = true
        var offlinePoll = await activities.PollPackageUpgradeStatusAsync(new AgentPollUpgradeInput(jobId, hostId, "node-01", LogOffset: 128));
        Assert.Equal("offline", offlinePoll.State);
        Assert.True(offlinePoll.AgentOffline);
        Assert.Equal(128, offlinePoll.NextLogOffset);

        // 2. Online running -> streams lines and advances offset
        connectionManager.Register(hostId, "node-01", new TestWebSocket());
        cmdExec.DetachedPollHandler = (_, jId, offset, _) => new AgentDetachedCommandResponse
        {
            JobId = jId,
            Accepted = true,
            State = "running",
            NextLogOffset = offset + 42,
            Lines = new List<string> { "Unpacking systemd...", "Setting up systemd..." }
        };

        var runningPoll = await activities.PollPackageUpgradeStatusAsync(new AgentPollUpgradeInput(jobId, hostId, "node-01", LogOffset: 128));
        Assert.Equal("running", runningPoll.State);
        Assert.False(runningPoll.AgentOffline);
        Assert.Equal(170, runningPoll.NextLogOffset);
        Assert.Contains(logEmitter.Logs, l => l.Stream == "stdout" && l.Line == "Unpacking systemd...");
        Assert.Contains(logEmitter.Logs, l => l.Stream == "stdout" && l.Line == "Setting up systemd...");

        // 3. Completed
        cmdExec.DetachedPollHandler = (_, jId, offset, _) => new AgentDetachedCommandResponse
        {
            JobId = jId,
            Accepted = true,
            State = "completed",
            ExitCode = 0,
            NextLogOffset = offset + 10,
            Lines = new List<string> { "Done." }
        };
        var completedPoll = await activities.PollPackageUpgradeStatusAsync(new AgentPollUpgradeInput(jobId, hostId, "node-01", LogOffset: 170));
        Assert.Equal("completed", completedPoll.State);
        Assert.Equal(0, completedPoll.ExitCode);
        Assert.Equal(180, completedPoll.NextLogOffset);

        // 4. Failed
        cmdExec.DetachedPollHandler = (_, jId, offset, _) => new AgentDetachedCommandResponse
        {
            JobId = jId,
            Accepted = true,
            State = "failed",
            ExitCode = 100,
            NextLogOffset = offset,
            Error = "dpkg returned error"
        };
        var failedPoll = await activities.PollPackageUpgradeStatusAsync(new AgentPollUpgradeInput(jobId, hostId, "node-01", LogOffset: 180));
        Assert.Equal("failed", failedPoll.State);
        Assert.Equal(100, failedPoll.ExitCode);
        Assert.Contains("dpkg returned error", failedPoll.Message);
    }

    [Fact]
    public async Task AgentActivities_CheckAgentReconnectedAsync_EnforcesBootIdChange_AndLegacyDisconnect()
    {
        var services = new ServiceCollection();
        services.AddSingleton(CreateDbContext());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var connectionManager = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var logEmitter = new TestWorkflowLogEmitter();
        var activities = new AgentActivities(
            connectionManager,
            new TestCommandExecutor(),
            scopeFactory,
            logEmitter,
            NullLogger<AgentActivities>.Instance);

        // Register agent with pre-reboot BootId
        connectionManager.Register(hostId, "node-01", new TestWebSocket());
        connectionManager.UpdateHeartbeat(hostId, new AgentHeartbeatMessage
        {
            Hostname = "node-01",
            BootId = "boot-aaa-111",
            SessionId = "sess-1",
            KernelVersion = "6.8.0-1"
        });

        // Same BootId -> MUST NOT report reconnected
        var sameBoot = await activities.CheckAgentReconnectedAsync(new AgentCheckReconnectedInput(
            jobId, hostId, "node-01", PreRebootKernel: "6.8.0-1", PreRebootBootId: "boot-aaa-111", PreRebootSessionId: "sess-1", RebootDispatchedAt: DateTimeOffset.UtcNow));
        Assert.False(sameBoot.Reconnected);
        Assert.True(sameBoot.AgentOnline);

        // Different BootId -> MUST report reconnected
        connectionManager.UpdateHeartbeat(hostId, new AgentHeartbeatMessage
        {
            Hostname = "node-01",
            BootId = "boot-bbb-222",
            SessionId = "sess-2",
            KernelVersion = "6.8.0-2"
        });
        var newBoot = await activities.CheckAgentReconnectedAsync(new AgentCheckReconnectedInput(
            jobId, hostId, "node-01", PreRebootKernel: "6.8.0-1", PreRebootBootId: "boot-aaa-111", PreRebootSessionId: "sess-1", RebootDispatchedAt: DateTimeOffset.UtcNow));
        Assert.True(newBoot.Reconnected);
        Assert.Equal("boot-bbb-222", newBoot.CurrentBootId);
        Assert.Equal("6.8.0-2", newBoot.KernelVersion);

        // Legacy agent (no BootId): must NOT report reconnected before disconnect is observed
        var legacyHostId = Guid.NewGuid();
        var ws1 = new TestWebSocket();
        connectionManager.Register(legacyHostId, "legacy-01", ws1);
        var dispatchedAt = DateTimeOffset.UtcNow;

        var beforeDisconnect = await activities.CheckAgentReconnectedAsync(new AgentCheckReconnectedInput(
            jobId, legacyHostId, "legacy-01", PreRebootKernel: "6.1.0", PreRebootBootId: null, PreRebootSessionId: "old-sess", RebootDispatchedAt: dispatchedAt, DisconnectObserved: false));
        Assert.False(beforeDisconnect.Reconnected);
        Assert.False(beforeDisconnect.DisconnectObserved);

        // Disconnect observed -> offline
        connectionManager.Unregister(legacyHostId, ws1);
        var whileOffline = await activities.CheckAgentReconnectedAsync(new AgentCheckReconnectedInput(
            jobId, legacyHostId, "legacy-01", PreRebootKernel: "6.1.0", PreRebootBootId: null, PreRebootSessionId: "old-sess", RebootDispatchedAt: dispatchedAt, DisconnectObserved: false));
        Assert.False(whileOffline.Reconnected);
        Assert.True(whileOffline.DisconnectObserved);

        // Reconnect with fresh session after disconnect
        await Task.Delay(15);
        connectionManager.Register(legacyHostId, "legacy-01", new TestWebSocket());
        connectionManager.UpdateHeartbeat(legacyHostId, new AgentHeartbeatMessage
        {
            Hostname = "legacy-01",
            SessionId = "new-sess",
            KernelVersion = "6.1.1"
        });

        var afterReconnect = await activities.CheckAgentReconnectedAsync(new AgentCheckReconnectedInput(
            jobId, legacyHostId, "legacy-01", PreRebootKernel: "6.1.0", PreRebootBootId: null, PreRebootSessionId: "old-sess", RebootDispatchedAt: dispatchedAt, DisconnectObserved: whileOffline.DisconnectObserved));
        Assert.True(afterReconnect.Reconnected);
    }

    [Fact]
    public async Task HealthProbeActivities_ThrowsRetryableInvalidOperationException_WhenAgentTransientlyOffline()
    {
        var services = new ServiceCollection();
        services.AddHttpClient();
        var sp = services.BuildServiceProvider();
        var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();

        var cmdExec = new TestCommandExecutor
        {
            Handler = (_, _) => new AgentCommandResult(false, -1, "Target host agent is offline.")
        };
        var logEmitter = new TestWorkflowLogEmitter();
        var activities = new HealthProbeActivities(
            cmdExec,
            httpClientFactory,
            logEmitter,
            NullLogger<HealthProbeActivities>.Instance);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            activities.RunHealthProbesAsync(new HealthProbeInput(Guid.NewGuid(), Guid.NewGuid(), "node-01", "ubuntu")));

        Assert.Contains("Transient agent connectivity issue", ex.Message);
    }

    private static HealthProbeActivities CreateHealthProbeActivities(
        TestCommandExecutor cmdExec,
        TestWorkflowLogEmitter logEmitter)
    {
        var services = new ServiceCollection();
        services.AddHttpClient();
        var sp = services.BuildServiceProvider();
        return new HealthProbeActivities(
            cmdExec,
            sp.GetRequiredService<IHttpClientFactory>(),
            logEmitter,
            NullLogger<HealthProbeActivities>.Instance);
    }

    [Fact]
    public async Task HealthProbeActivities_TcpProbeTimeout_ThrowsClearTimeoutExceptionNotCancellation()
    {
        // A host whose network stack is still settling post-reboot drops SYNs instead of
        // refusing: the probe must report an explicit timeout (retryable), never
        // "The operation was canceled." which previously aborted the workflow on attempt 1.
        using var saturated = new SaturatedBacklogListener();
        var logEmitter = new TestWorkflowLogEmitter();
        var activities = CreateHealthProbeActivities(new TestCommandExecutor(), logEmitter);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            activities.RunHealthProbesAsync(new HealthProbeInput(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "node-01",
                "ubuntu",
                ProbeUrls: new List<string> { $"tcp://127.0.0.1:{saturated.Port}" },
                ProbeTimeoutSeconds: 1)));

        Assert.Contains("timed out after", ex.Message);
        Assert.DoesNotContain("operation was canceled", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(logEmitter.Logs, l => l.Line.Contains("timed out after") && l.Line.Contains("Retrying"));
    }

    [Fact]
    public async Task HealthProbeActivities_TcpProbeConnectionRefused_ThrowsRetryableInvalidOperationException()
    {
        // Connection refused while the host is still booting is transient: the activity must
        // throw (so the Temporal RetryPolicy re-attempts) instead of returning a failed result.
        int closedPort;
        {
            var tmp = new TcpListener(IPAddress.Loopback, 0);
            tmp.Start();
            closedPort = ((IPEndPoint)tmp.LocalEndpoint).Port;
            tmp.Stop();
        }

        var logEmitter = new TestWorkflowLogEmitter();
        var activities = CreateHealthProbeActivities(new TestCommandExecutor(), logEmitter);

        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            activities.RunHealthProbesAsync(new HealthProbeInput(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "node-01",
                "ubuntu",
                ProbeUrls: new List<string> { $"tcp://127.0.0.1:{closedPort}" },
                ProbeTimeoutSeconds: 5)));

        Assert.Contains("failed transiently", ex.Message);
        Assert.Contains($"tcp://127.0.0.1:{closedPort}", ex.Message);
        Assert.Contains(logEmitter.Logs, l => l.Line.Contains("Retrying"));
    }

    [Fact]
    public async Task HealthProbeActivities_HttpProbeTimeout_ThrowsClearTimeoutExceptionNotCancellation()
    {
        // Server accepts the TCP connection but never responds: the HTTP probe must surface
        // an explicit per-probe timeout rather than a mislabeled cancellation.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        try
        {
            var logEmitter = new TestWorkflowLogEmitter();
            var activities = CreateHealthProbeActivities(new TestCommandExecutor(), logEmitter);

            var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
                activities.RunHealthProbesAsync(new HealthProbeInput(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    "node-01",
                    "ubuntu",
                    ProbeUrls: new List<string> { $"http://127.0.0.1:{port}/healthz" },
                    ProbeTimeoutSeconds: 1)));

            Assert.Contains("timed out after", ex.Message);
            Assert.DoesNotContain("operation was canceled", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(logEmitter.Logs, l => l.Line.Contains("timed out after") && l.Line.Contains("Retrying"));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task HealthProbeActivities_HttpProbe503_ThrowsRetryableInvalidOperationException()
    {
        // 503 while a service is still settling after reboot is retryable.
        using var server = new StatusStubServer("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        var logEmitter = new TestWorkflowLogEmitter();
        var activities = CreateHealthProbeActivities(new TestCommandExecutor(), logEmitter);

        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            activities.RunHealthProbesAsync(new HealthProbeInput(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "node-01",
                "ubuntu",
                ProbeUrls: new List<string> { $"http://127.0.0.1:{server.Port}/healthz" },
                ProbeTimeoutSeconds: 5)));

        Assert.Contains("failed transiently", ex.Message);
        Assert.Contains("503", ex.Message);
        Assert.Contains(logEmitter.Logs, l => l.Line.Contains("Retrying"));
    }

    [Fact]
    public async Task HealthProbeActivities_HttpProbe404_FailsFastWithoutRetry()
    {
        // A deterministic 4xx is a real configuration/deployment problem: fail fast
        // with HealthProbeResult(false) instead of burning the retry budget.
        using var server = new StatusStubServer("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        var logEmitter = new TestWorkflowLogEmitter();
        var activities = CreateHealthProbeActivities(new TestCommandExecutor(), logEmitter);

        var result = await activities.RunHealthProbesAsync(new HealthProbeInput(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "node-01",
            "ubuntu",
            ProbeUrls: new List<string> { $"http://127.0.0.1:{server.Port}/healthz" },
            ProbeTimeoutSeconds: 5));

        Assert.False(result.Success);
        Assert.Contains("404", result.Message);
        Assert.DoesNotContain("transiently", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(logEmitter.Logs, l => l.Line.Contains("Error") && l.Line.Contains("404"));
    }

    [Fact]
    public async Task HealthProbeActivities_SyntheticProbes_Succeed_OnHappyPath()
    {
        var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        var tcpPort = ((IPEndPoint)tcpListener.LocalEndpoint).Port;

        using var httpServer = new StatusStubServer("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK");

        try
        {
            var logEmitter = new TestWorkflowLogEmitter();
            var activities = CreateHealthProbeActivities(new TestCommandExecutor(), logEmitter);

            var result = await activities.RunHealthProbesAsync(new HealthProbeInput(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "node-01",
                "ubuntu",
                ProbeUrls: new List<string>
                {
                    $"tcp://127.0.0.1:{tcpPort}",
                    $"http://127.0.0.1:{httpServer.Port}/healthz"
                },
                ProbeTimeoutSeconds: 5));

            Assert.True(result.Success);
            Assert.Contains("All post-flight health verifications passed", result.Message);
            Assert.Contains(result.ProbeDetails, d => d.Contains($"TCP probe to 'tcp://127.0.0.1:{tcpPort}' succeeded"));
            Assert.Contains(result.ProbeDetails, d => d.Contains("HTTP probe to") && d.Contains("200 OK"));
            Assert.Contains(logEmitter.Logs, l => l.Line.Contains("Systemd health verified"));
        }
        finally
        {
            tcpListener.Stop();
        }
    }

    [Theory]
    [InlineData("192.168.1.50:8080")]      // missing scheme
    [InlineData("not a url at all")]      // garbage input
    [InlineData("tcp://192.168.1.50")]    // tcp:// without an explicit port
    [InlineData("ftp://192.168.1.50:21")] // unsupported scheme
    [InlineData("tcp://")]                // empty host
    public async Task HealthProbeActivities_MalformedProbeUrl_FailsFastWithoutRetry(string malformedUrl)
    {
        // Free-text probe URL entry in the launcher means operators can typo a URL. Malformed
        // URLs are deterministic configuration errors: the activity must fail fast with a clear
        // message instead of throwing retryable errors that burn the 5-attempt (~2.5 min) retry
        // budget before triggering a Proxmox snapshot rollback.
        var logEmitter = new TestWorkflowLogEmitter();
        var activities = CreateHealthProbeActivities(new TestCommandExecutor(), logEmitter);

        var result = await activities.RunHealthProbesAsync(new HealthProbeInput(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "node-01",
            "ubuntu",
            ProbeUrls: new List<string> { malformedUrl },
            ProbeTimeoutSeconds: 1));

        Assert.False(result.Success);
        Assert.Contains("Synthetic health probe error", result.Message);
        Assert.Contains(malformedUrl, result.Message);
        Assert.DoesNotContain("transiently", result.Message, StringComparison.OrdinalIgnoreCase);
        // No retry scheduling: fail-fast must not emit any "Retrying" log lines.
        Assert.DoesNotContain(logEmitter.Logs, l => l.Line.Contains("Retrying"));
        Assert.Contains(logEmitter.Logs, l => l.Line.Contains("Error") && l.Line.Contains(malformedUrl));
    }

    [Fact]
    public async Task HealthProbeActivities_MalformedUrl_FailsFast_BeforeValidProbesInSameList()
    {
        // A malformed URL later in the list still fails fast even when an earlier probe would
        // have succeeded — deterministic errors never consume retry attempts.
        var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        var tcpPort = ((IPEndPoint)tcpListener.LocalEndpoint).Port;

        try
        {
            var logEmitter = new TestWorkflowLogEmitter();
            var activities = CreateHealthProbeActivities(new TestCommandExecutor(), logEmitter);

            var result = await activities.RunHealthProbesAsync(new HealthProbeInput(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "node-01",
                "ubuntu",
                ProbeUrls: new List<string> { $"tcp://127.0.0.1:{tcpPort}", "missing-scheme:8080" },
                ProbeTimeoutSeconds: 1));

            Assert.False(result.Success);
            Assert.Contains("Synthetic health probe error", result.Message);
            Assert.DoesNotContain(logEmitter.Logs, l => l.Line.Contains("Retrying"));
        }
        finally
        {
            tcpListener.Stop();
        }
    }

    [Fact]
    public async Task HealthProbeActivities_PermanentTlsFailure_FailsFastWithoutRetry()
    {
        // A TLS certificate validation failure is deterministic: it must not be retried as if it
        // were a transient post-reboot connectivity issue.
        var logEmitter = new TestWorkflowLogEmitter();

        // Build an HttpRequestException carrying a TLS AuthenticationException in its inner chain,
        // the shape SocketsHttpHandler produces for certificate validation failures.
        var tlsFailure = new HttpRequestException(
            "SSL handshake failed",
            new IOException("AuthenticationException", new AuthenticationException("The remote certificate is invalid.")));

        var services = new ServiceCollection();
        services.AddHttpClient();
        var sp = services.BuildServiceProvider();
        var activities = new HealthProbeActivities(
            new TestCommandExecutor(),
            new ThrowingHttpClientFactory(tlsFailure),
            logEmitter,
            NullLogger<HealthProbeActivities>.Instance);

        var result = await activities.RunHealthProbesAsync(new HealthProbeInput(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "node-01",
            "ubuntu",
            ProbeUrls: new List<string> { "https://127.0.0.1:8443/healthz" },
            ProbeTimeoutSeconds: 5));

        Assert.False(result.Success);
        Assert.Contains("Synthetic health probe error", result.Message);
        Assert.DoesNotContain("transiently", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(logEmitter.Logs, l => l.Line.Contains("Retrying"));
    }

    private sealed class ThrowingHttpClientFactory : IHttpClientFactory
    {
        private readonly Exception _exception;

        public ThrowingHttpClientFactory(Exception exception) => _exception = exception;

        public HttpClient CreateClient(string? name = null) => new HttpClient(new ThrowingHandler(_exception));
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private readonly Exception _exception;

        public ThrowingHandler(Exception exception) => _exception = exception;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw _exception;
    }
}
