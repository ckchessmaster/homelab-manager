using ControlPlane.Api.Tests.Infrastructure;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using ControlPlane.Api.Features.Adapters.Proxmox;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Orchestration;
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
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

public class DeterministicRebootTests
{
    private class MockCommandExecutor : IAgentCommandExecutor
    {
        public Func<Guid, Guid, string, string[], AgentCommandResult>? OnExecute { get; set; }

        public Task<AgentCommandResult> ExecuteCommandAsync(
            Guid hostId,
            Guid jobId,
            string command,
            string[] args,
            CancellationToken cancellationToken = default)
        {
            var res = OnExecute?.Invoke(hostId, jobId, command, args)
                      ?? new AgentCommandResult(true, 0, null);
            return Task.FromResult(res);
        }

        public void NotifyFrame(Guid hostId, AgentFrameData frame) { }
    }

    private class MockProxmoxClient : IProxmoxClient
    {
        public List<string> CreatedSnapshots { get; } = new();
        public List<string> RolledBackSnapshots { get; } = new();

        public Task<string> CreateVmSnapshotAsync(string node, int vmid, string snapName, string? description = null, bool isLxc = false, CancellationToken ct = default)
        {
            CreatedSnapshots.Add(snapName);
            return Task.FromResult($"UPID:{node}:snap:{snapName}");
        }

        public Task<string> RollbackVmSnapshotAsync(string node, int vmid, string snapName, bool isLxc = false, CancellationToken ct = default)
        {
            RolledBackSnapshots.Add(snapName);
            return Task.FromResult($"UPID:{node}:rollback:{snapName}");
        }

        public Task<string> DeleteVmSnapshotAsync(string node, int vmid, string snapName, bool isLxc = false, CancellationToken ct = default) =>
            Task.FromResult($"UPID:{node}:del:{snapName}");

        public Task<List<ProxmoxSnapshotItem>> ListVmSnapshotsAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) =>
            Task.FromResult(new List<ProxmoxSnapshotItem>());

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

        public Task<ProxmoxTaskStatus> PollTaskCompletionAsync(string node, string upid, TimeSpan? timeout = null, CancellationToken ct = default) =>
            Task.FromResult(new ProxmoxTaskStatus("stopped", "OK", "100", node, "qmsnapshot"));

        public Task<List<ProxmoxClusterResourceDto>> DiscoverClusterResourcesAsync(CancellationToken ct = default) =>
            Task.FromResult(new List<ProxmoxClusterResourceDto>());

        public Task<List<ProxmoxNodeDto>> ListNodesAsync(CancellationToken ct = default) =>
            Task.FromResult(new List<ProxmoxNodeDto>());

        public Task<string?> TryGetGuestIpAddressAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public Task<bool> HasSnapshotFeatureAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default) =>
            Task.FromResult(true);

        public Task<bool> HasVmAuditPermissionAsync(CancellationToken ct = default) =>
            Task.FromResult(true);
    }

    private class RebootAppFactory : WebApplicationFactory<Program>
    {
        private readonly string _tempDbFile = Path.Combine(Path.GetTempPath(), $"cp-test-det-reboot-{Guid.NewGuid():N}.db");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Temporal:Enabled", "false");
        var pgConnStr = SharedTestPostgres.CreateDatabase().ConnectionString;
            builder.UseSetting("ConnectionStrings:ControlPlaneDatabase", pgConnStr);
            builder.UseSetting("ControlPlane:ApiKey", "dev-secret-key-123");
            builder.UseSetting("ConnectionStrings:PostgresDatabase", "");
            builder.UseEnvironment("Development");

            builder.ConfigureServices(services =>
            {
                var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<ControlPlaneDbContext>));
                if (descriptor != null)
                {
                    services.Remove(descriptor);
                }

                services.AddDbContext<ControlPlaneDbContext>(options =>
                {
                    options.UseNpgsql(pgConnStr)
                        .UseSnakeCaseNamingConvention();
                });
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (File.Exists(_tempDbFile))
            {
                try { File.Delete(_tempDbFile); } catch { }
            }
        }
    }

    // =========================================================================
    // 1. DeterministicRebootStep Tests
    // =========================================================================

    [Fact]
    [Trait("Category", "RebootIntegration")]
    public async Task DeterministicRebootStep_Skips_WhenHostDoesNotNeedReboot()
    {
        using var factory = new RebootAppFactory();
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var hubContext = scope.ServiceProvider.GetRequiredService<IHubContext<JobLogHub, IJobClient>>();
        var connMgr = scope.ServiceProvider.GetRequiredService<AgentConnectionManager>();
        var scopeFactory = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>();

        var host = new HostEntity
        {
            Id = hostId,
            Hostname = "no-reboot-node",
            IpAddress = "192.168.1.130",
            OsFamily = "linux_debian",
            TargetType = "baremetal",
            Agent = new AgentState { Installed = true, PendingReboot = false }
        };
        var job = new UpdateJob { Id = jobId, TargetHostId = hostId, Status = UpdateJobState.Running };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        var context = new JobExecutionContext(
            job, host, scopeFactory, hubContext, new MockCommandExecutor(), connMgr, NullLogger.Instance
        );

        var step = new DeterministicRebootStep(alwaysReboot: false);
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Skipped", result.Message);
        Assert.True(context.State.ContainsKey("RebootSkipped"));
    }

    [Fact]
    [Trait("Category", "RebootIntegration")]
    public async Task DeterministicRebootStep_LiveProbe_DetectsNeedrestartFlag()
    {
        using var factory = new RebootAppFactory();
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var hubContext = scope.ServiceProvider.GetRequiredService<IHubContext<JobLogHub, IJobClient>>();
        var connMgr = scope.ServiceProvider.GetRequiredService<AgentConnectionManager>();
        var scopeFactory = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>();

        var host = new HostEntity
        {
            Id = hostId,
            Hostname = "needrestart-node",
            IpAddress = "192.168.1.139",
            OsFamily = "linux_debian",
            TargetType = "baremetal",
            Agent = new AgentState { Installed = true, PendingReboot = false, LastSeenAt = DateTimeOffset.UtcNow }
        };
        var job = new UpdateJob { Id = jobId, TargetHostId = hostId, Status = UpdateJobState.Running };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        // Connect online agent websocket
        var wsClient = factory.Server.CreateWebSocketClient();
        var ws = await wsClient.ConnectAsync(
            new Uri(factory.Server.BaseAddress, $"/agent-hub?token=dev-secret-key-123&hostId={hostId}"),
            CancellationToken.None
        );
        for (var i = 0; i < 100 && !connMgr.IsOnline(hostId); i++) { await Task.Delay(50); }
        Assert.True(connMgr.IsOnline(hostId));

        string? executedProbe = null;
        var mockExecutor = new MockCommandExecutor
        {
            OnExecute = (hId, jId, cmd, args) =>
            {
                executedProbe = args.Length > 1 ? args[1] : null;
                // Return success (probe detected needrestart or reboot-required)
                return new AgentCommandResult(true, 0, null);
            }
        };

        var context = new JobExecutionContext(
            job, host, scopeFactory, hubContext, mockExecutor, connMgr, NullLogger.Instance
        );

        var step = new DeterministicRebootStep(alwaysReboot: false);
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);

        Assert.NotNull(executedProbe);
        Assert.Contains("needrestart", executedProbe);
        Assert.Contains("NEEDRESTART-KSTA: [23]", executedProbe);
        Assert.True(result.Success);
        Assert.Equal(UpdateJobState.AwaitingReconnect, result.TargetState);
    }

    [Fact]
    [Trait("Category", "RebootIntegration")]
    public async Task DeterministicRebootStep_Fails_WhenAgentIsOffline()
    {
        using var factory = new RebootAppFactory();
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var hubContext = scope.ServiceProvider.GetRequiredService<IHubContext<JobLogHub, IJobClient>>();
        var connMgr = scope.ServiceProvider.GetRequiredService<AgentConnectionManager>();
        var scopeFactory = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>();

        var host = new HostEntity
        {
            Id = hostId,
            Hostname = "offline-reboot-node",
            IpAddress = "192.168.1.131",
            OsFamily = "linux_debian",
            TargetType = "baremetal",
            Agent = new AgentState { Installed = true, PendingReboot = true }
        };
        var job = new UpdateJob { Id = jobId, TargetHostId = hostId, Status = UpdateJobState.Running };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        var context = new JobExecutionContext(
            job, host, scopeFactory, hubContext, new MockCommandExecutor(), connMgr, NullLogger.Instance
        );

        var step = new DeterministicRebootStep(alwaysReboot: true);
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("offline", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "RebootIntegration")]
    public async Task DeterministicRebootStep_DispatchesReboot_AndSets_AwaitingReconnect()
    {
        using var factory = new RebootAppFactory();
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var hubContext = scope.ServiceProvider.GetRequiredService<IHubContext<JobLogHub, IJobClient>>();
        var connMgr = scope.ServiceProvider.GetRequiredService<AgentConnectionManager>();
        var scopeFactory = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>();

        var host = new HostEntity
        {
            Id = hostId,
            Hostname = "online-reboot-node",
            IpAddress = "192.168.1.132",
            OsFamily = "linux_debian",
            TargetType = "baremetal",
            Agent = new AgentState { Installed = true, PendingReboot = true, LastSeenAt = DateTimeOffset.UtcNow }
        };
        var job = new UpdateJob { Id = jobId, TargetHostId = hostId, Status = UpdateJobState.Running };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        // Connect online agent websocket
        var wsClient = factory.Server.CreateWebSocketClient();
        var ws = await wsClient.ConnectAsync(
            new Uri(factory.Server.BaseAddress, $"/agent-hub?token=dev-secret-key-123&hostId={hostId}"),
            CancellationToken.None
        );
        for (var i = 0; i < 100 && !connMgr.IsOnline(hostId); i++)
        {
            await Task.Delay(50);
        }
        Assert.True(connMgr.IsOnline(hostId));

        connMgr.UpdateHeartbeat(hostId, new AgentHeartbeatMessage
        {
            Hostname = host.Hostname,
            KernelVersion = "6.1.0-20-amd64",
            BootId = "boot-pre-111",
            SessionId = "sess-pre-111",
            PendingReboot = true
        });

        // Simulate agent acknowledging REBOOT_COMMENCING in background
        _ = Task.Run(async () =>
        {
            await Task.Delay(50);
            connMgr.NotifyRebootCommencing(hostId, jobId.ToString());
        });

        var context = new JobExecutionContext(
            job, host, scopeFactory, hubContext, new MockCommandExecutor(), connMgr, NullLogger.Instance
        );

        var step = new DeterministicRebootStep(alwaysReboot: true, handshakeTimeout: TimeSpan.FromSeconds(2));
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(UpdateJobState.AwaitingReconnect, result.TargetState);
        Assert.Equal(UpdateJobState.AwaitingReconnect, job.Status);
        Assert.Equal("6.1.0-20-amd64", context.State["PreRebootKernel"]);
        Assert.Equal("boot-pre-111", context.State["PreRebootBootId"]);
        Assert.Equal("sess-pre-111", context.State["PreRebootSessionId"]);
        Assert.IsType<DateTimeOffset>(context.State["RebootDispatchedAt"]);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    // =========================================================================
    // 2. AwaitReconnectionStep Tests
    // =========================================================================

    [Fact]
    [Trait("Category", "RebootIntegration")]
    public async Task AwaitReconnectionStep_Skips_WhenRebootWasSkipped()
    {
        using var factory = new RebootAppFactory();
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var hubContext = scope.ServiceProvider.GetRequiredService<IHubContext<JobLogHub, IJobClient>>();
        var connMgr = scope.ServiceProvider.GetRequiredService<AgentConnectionManager>();
        var scopeFactory = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>();

        var host = new HostEntity { Id = hostId, Hostname = "skip-wait-node", IpAddress = "192.168.1.133", OsFamily = "linux_debian", TargetType = "baremetal" };
        var job = new UpdateJob { Id = jobId, TargetHostId = hostId, Status = UpdateJobState.AwaitingReconnect };

        var context = new JobExecutionContext(job, host, scopeFactory, hubContext, new MockCommandExecutor(), connMgr, NullLogger.Instance);
        context.State["RebootSkipped"] = true;

        var step = new AwaitReconnectionStep(TimeSpan.FromSeconds(5));
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Skipped", result.Message);
    }

    [Fact]
    [Trait("Category", "RebootIntegration")]
    public async Task AwaitReconnectionStep_AwaitsReconnect_ComparesKernel_AndTransitionsToVerifying()
    {
        using var factory = new RebootAppFactory();
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var hubContext = scope.ServiceProvider.GetRequiredService<IHubContext<JobLogHub, IJobClient>>();
        var connMgr = scope.ServiceProvider.GetRequiredService<AgentConnectionManager>();
        var scopeFactory = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>();

        var host = new HostEntity
        {
            Id = hostId,
            Hostname = "reconnected-node",
            IpAddress = "192.168.1.134",
            OsFamily = "linux_debian",
            TargetType = "baremetal"
        };
        var job = new UpdateJob { Id = jobId, TargetHostId = hostId, Status = UpdateJobState.AwaitingReconnect };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        var context = new JobExecutionContext(job, host, scopeFactory, hubContext, new MockCommandExecutor(), connMgr, NullLogger.Instance);
        context.State["PreRebootKernel"] = "6.1.0-20-amd64";
        context.State["RebootDispatchedAt"] = DateTimeOffset.UtcNow;

        var step = new AwaitReconnectionStep(TimeSpan.FromSeconds(10));

        // Background task reconnecting after 50ms with updated kernel
        using var wsCts = new CancellationTokenSource();
        var reconnectTask = Task.Run(async () =>
        {
            await Task.Delay(50);
            var wsClient = factory.Server.CreateWebSocketClient();
            var ws = await wsClient.ConnectAsync(
                new Uri(factory.Server.BaseAddress, $"/agent-hub?token=dev-secret-key-123&hostId={hostId}"),
                CancellationToken.None
            );

            // Wait for Register to complete on server
            for (var i = 0; i < 200 && !connMgr.IsOnline(hostId); i++)
            {
                await Task.Delay(25);
            }

            // Send heartbeat with updated kernel
            connMgr.UpdateHeartbeat(hostId, new AgentHeartbeatMessage
            {
                Hostname = host.Hostname,
                KernelVersion = "6.1.0-25-amd64",
                PendingReboot = false
            });

            try { await Task.Delay(Timeout.Infinite, wsCts.Token); } catch (OperationCanceledException) { }
            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None); } catch { }
        });

        var result = await step.ExecuteAsync(context, CancellationToken.None);
        wsCts.Cancel();
        try { await reconnectTask; } catch { }

        Assert.True(result.Success);
        Assert.Equal(UpdateJobState.Verifying, result.TargetState);

        // Verify logs recorded kernel progression
        var logs = await db.StepLogs.Where(l => l.JobId == jobId).ToListAsync();
        Assert.Contains(logs, l => l.LogLine.Contains("Kernel updated to: 6.1.0-25-amd64"));
    }

    [Fact]
    [Trait("Category", "RebootIntegration")]
    public async Task AwaitReconnectionStep_Fails_WhenReconnectionTimesOut()
    {
        using var factory = new RebootAppFactory();
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var hubContext = scope.ServiceProvider.GetRequiredService<IHubContext<JobLogHub, IJobClient>>();
        var connMgr = scope.ServiceProvider.GetRequiredService<AgentConnectionManager>();
        var scopeFactory = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>();

        var host = new HostEntity { Id = hostId, Hostname = "hung-reboot-node", IpAddress = "192.168.1.135", OsFamily = "linux_debian", TargetType = "baremetal" };
        var job = new UpdateJob { Id = jobId, TargetHostId = hostId, Status = UpdateJobState.AwaitingReconnect };

        var context = new JobExecutionContext(job, host, scopeFactory, hubContext, new MockCommandExecutor(), connMgr, NullLogger.Instance);

        var step = new AwaitReconnectionStep(TimeSpan.FromMilliseconds(150));
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("timeout", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // 3. PostFlightHealthProbeStep Tests
    // =========================================================================

    [Fact]
    [Trait("Category", "RebootIntegration")]
    public async Task PostFlightHealthProbeStep_Succeeds_WhenZeroFailedUnits()
    {
        using var factory = new RebootAppFactory();
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var hubContext = scope.ServiceProvider.GetRequiredService<IHubContext<JobLogHub, IJobClient>>();
        var connMgr = scope.ServiceProvider.GetRequiredService<AgentConnectionManager>();
        var scopeFactory = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>();

        var host = new HostEntity { Id = hostId, Hostname = "healthy-probes-node", IpAddress = "192.168.1.136", OsFamily = "linux_debian", TargetType = "baremetal" };
        var job = new UpdateJob { Id = jobId, TargetHostId = hostId, Status = UpdateJobState.Verifying };

        var mockExecutor = new MockCommandExecutor
        {
            OnExecute = (hId, jId, cmd, args) => new AgentCommandResult(true, 0, null)
        };

        var context = new JobExecutionContext(job, host, scopeFactory, hubContext, mockExecutor, connMgr, NullLogger.Instance);

        var step = new PostFlightHealthProbeStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(UpdateJobState.Completed, result.TargetState);
    }

    [Fact]
    [Trait("Category", "RebootIntegration")]
    public async Task PostFlightHealthProbeStep_Fails_WhenFailedUnitsDetected()
    {
        using var factory = new RebootAppFactory();
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var hubContext = scope.ServiceProvider.GetRequiredService<IHubContext<JobLogHub, IJobClient>>();
        var connMgr = scope.ServiceProvider.GetRequiredService<AgentConnectionManager>();
        var scopeFactory = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>();

        var host = new HostEntity { Id = hostId, Hostname = "failing-units-node", IpAddress = "192.168.1.137", OsFamily = "linux_debian", TargetType = "baremetal" };
        var job = new UpdateJob { Id = jobId, TargetHostId = hostId, Status = UpdateJobState.Verifying };

        var mockExecutor = new MockCommandExecutor
        {
            OnExecute = (hId, jId, cmd, args) => new AgentCommandResult(false, 1, "Failed units: containerd.service")
        };

        var context = new JobExecutionContext(job, host, scopeFactory, hubContext, mockExecutor, connMgr, NullLogger.Instance);

        var step = new PostFlightHealthProbeStep(failOnFailedServices: true);
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("Failed units: containerd.service", result.Message);
    }

    /// <summary>
    /// Lightweight DI harness for PostFlightHealthProbeStep tests that does not require the
    /// full WebApplicationFactory host (keeps these tests fast and sandbox-friendly).
    /// </summary>
    private sealed class ProbeStepHarness : IDisposable
    {
        private readonly string _dbFile;
        private readonly ServiceProvider _serviceProvider;

        public JobExecutionContext Context { get; }

        public ProbeStepHarness(HostEntity host, UpdateJob job, IAgentCommandExecutor executor)
        {
            _dbFile = Path.Combine(Path.GetTempPath(), $"cp-test-probe-{Guid.NewGuid():N}.db");

            var pgConn_1 = SharedTestPostgres.CreateDatabase().ConnectionString;
            var seedOptions = new DbContextOptionsBuilder<ControlPlaneDbContext>()
                .UseNpgsql(pgConn_1)
                .UseSnakeCaseNamingConvention()
                .Options;
            using (var db = new ControlPlaneDbContext(seedOptions))
            {
                db.Database.EnsureCreated();
                db.Hosts.Add(host);
                db.UpdateJobs.Add(job);
                db.SaveChanges();
            }

            var services = new ServiceCollection();
            services.AddSignalR();
            services.AddHttpClient();
            services.AddDbContext<ControlPlaneDbContext>(options => options.UseNpgsql(pgConn_1).UseSnakeCaseNamingConvention());
            _serviceProvider = services.BuildServiceProvider();

            Context = new JobExecutionContext(
                job,
                host,
                _serviceProvider.GetRequiredService<IServiceScopeFactory>(),
                _serviceProvider.GetRequiredService<IHubContext<JobLogHub, IJobClient>>(),
                executor,
                new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance),
                NullLogger.Instance);
        }

        public void Dispose()
        {
            _serviceProvider.Dispose();
            if (File.Exists(_dbFile))
            {
                try { File.Delete(_dbFile); } catch { }
            }
        }
    }

    [Fact]
    [Trait("Category", "RebootIntegration")]
    public async Task PostFlightHealthProbeStep_RetriesTransientTcpRefusal_AndSucceedsOnLaterAttempt()
    {
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var host = new HostEntity { Id = hostId, Hostname = "settling-probe-node", IpAddress = "192.168.1.150", OsFamily = "linux_debian", TargetType = "baremetal" };
        var job = new UpdateJob { Id = jobId, TargetHostId = hostId, Status = UpdateJobState.Verifying };
        var mockExecutor = new MockCommandExecutor
        {
            OnExecute = (hId, jId, cmd, args) => new AgentCommandResult(true, 0, null)
        };

        using var harness = new ProbeStepHarness(host, job, mockExecutor);

        // Reserve a port then release it: the first probe attempt is refused while the
        // (simulated) host is still settling post-reboot. A listener started mid-retry
        // window must let a later attempt succeed instead of failing the pipeline.
        int port;
        {
            var tmp = new TcpListener(IPAddress.Loopback, 0);
            tmp.Start();
            port = ((IPEndPoint)tmp.LocalEndpoint).Port;
            tmp.Stop();
        }

        using var lateListener = new TcpListener(IPAddress.Loopback, port);
        _ = Task.Run(async () =>
        {
            await Task.Delay(100);
            try { lateListener.Start(); } catch { }
        });

        var step = new PostFlightHealthProbeStep(
            probeUrls: new[] { $"tcp://127.0.0.1:{port}" },
            probeTimeout: TimeSpan.FromSeconds(2),
            maxProbeAttempts: 3,
            probeRetryDelay: TimeSpan.FromMilliseconds(300));

        var result = await step.ExecuteAsync(harness.Context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(UpdateJobState.Completed, result.TargetState);
    }

    [Fact]
    [Trait("Category", "RebootIntegration")]
    public async Task PostFlightHealthProbeStep_PersistentProbeTimeout_FailsWithClearTimeoutMessage()
    {
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var host = new HostEntity { Id = hostId, Hostname = "hung-probe-node", IpAddress = "192.168.1.151", OsFamily = "linux_debian", TargetType = "baremetal" };
        var job = new UpdateJob { Id = jobId, TargetHostId = hostId, Status = UpdateJobState.Verifying };
        var mockExecutor = new MockCommandExecutor
        {
            OnExecute = (hId, jId, cmd, args) => new AgentCommandResult(true, 0, null)
        };

        using var harness = new ProbeStepHarness(host, job, mockExecutor);

        // Silent server: accepts the TCP connection but never responds, so every probe
        // attempt hits the local per-probe timeout.
        var silentListener = new TcpListener(IPAddress.Loopback, 0);
        silentListener.Start();
        var port = ((IPEndPoint)silentListener.LocalEndpoint).Port;

        try
        {
            var step = new PostFlightHealthProbeStep(
                probeUrls: new[] { $"http://127.0.0.1:{port}/healthz" },
                probeTimeout: TimeSpan.FromSeconds(1),
                maxProbeAttempts: 2,
                probeRetryDelay: TimeSpan.FromMilliseconds(50));

            var result = await step.ExecuteAsync(harness.Context, CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("timed out after", result.Message);
            Assert.DoesNotContain("The operation was canceled", result.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            silentListener.Stop();
        }
    }

    [Fact]
    [Trait("Category", "RebootIntegration")]
    public async Task PostFlightHealthProbeStep_PropagatesCallerCancellation()
    {
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var host = new HostEntity { Id = hostId, Hostname = "cancelled-probe-node", IpAddress = "192.168.1.152", OsFamily = "linux_debian", TargetType = "baremetal" };
        var job = new UpdateJob { Id = jobId, TargetHostId = hostId, Status = UpdateJobState.Verifying };
        var mockExecutor = new MockCommandExecutor
        {
            OnExecute = (hId, jId, cmd, args) => new AgentCommandResult(true, 0, null)
        };

        using var harness = new ProbeStepHarness(host, job, mockExecutor);

        // Silent server keeps the HTTP probe blocked until the caller cancels.
        var silentListener = new TcpListener(IPAddress.Loopback, 0);
        silentListener.Start();
        var port = ((IPEndPoint)silentListener.LocalEndpoint).Port;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var step = new PostFlightHealthProbeStep(
                probeUrls: new[] { $"http://127.0.0.1:{port}/healthz" },
                probeTimeout: TimeSpan.FromSeconds(30),
                maxProbeAttempts: 5,
                probeRetryDelay: TimeSpan.FromMilliseconds(50));

            // Caller cancellation must propagate cleanly (TaskCanceledException is an
            // OperationCanceledException) instead of being swallowed or mislabeled.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                step.ExecuteAsync(harness.Context, cts.Token));
        }
        finally
        {
            silentListener.Stop();
        }
    }

    // =========================================================================
    // 4. Debug Endpoint & Full DAG Reboot / Rollback Integration
    // =========================================================================

    [Fact]
    [Trait("Category", "RebootIntegration")]
    public async Task DebugRebootEndpoint_ReturnsAccepted_WhenAgentIsOnline()
    {
        using var factory = new RebootAppFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-ControlPlane-Key", "dev-secret-key-123");

        var hostId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Hosts.Add(new HostEntity
            {
                Id = hostId,
                Hostname = "debug-reboot-node",
                IpAddress = "192.168.1.138",
                OsFamily = "linux_debian",
                TargetType = "baremetal",
                Agent = new AgentState { Installed = true, PendingReboot = true, LastSeenAt = DateTimeOffset.UtcNow }
            });
            await db.SaveChangesAsync();
        }

        // Connect agent WebSocket
        var wsClient = factory.Server.CreateWebSocketClient();
        var ws = await wsClient.ConnectAsync(
            new Uri(factory.Server.BaseAddress, $"/agent-hub?token=dev-secret-key-123&hostId={hostId}"),
            CancellationToken.None
        );

        var connMgr = factory.Services.GetRequiredService<AgentConnectionManager>();
        for (var i = 0; i < 100 && !connMgr.IsOnline(hostId); i++)
        {
            await Task.Delay(50);
        }
        Assert.True(connMgr.IsOnline(hostId));

        var response = await client.PostAsJsonAsync("/api/v1/debug/test-reboot", new DebugRebootRequest(hostId));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(UpdateJobState.AwaitingReconnect, doc.RootElement.GetProperty("status").GetString());

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    [Fact]
    [Trait("Category", "RebootIntegration")]
    public async Task DagExecutionPipeline_RebootTimeout_TriggersProxmoxRollback()
    {
        using var factory = new RebootAppFactory();
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var hubContext = scope.ServiceProvider.GetRequiredService<IHubContext<JobLogHub, IJobClient>>();
        var connMgr = scope.ServiceProvider.GetRequiredService<AgentConnectionManager>();
        var scopeFactory = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>();

        var host = new HostEntity
        {
            Id = hostId,
            Hostname = "vm-timeout-node",
            IpAddress = "192.168.1.139",
            OsFamily = "linux_debian",
            TargetType = "proxmox_vm",
            Proxmox = new ProxmoxTarget { Node = "pve-01", Vmid = 220 },
            Agent = new AgentState { Installed = true, PendingReboot = true, LastSeenAt = DateTimeOffset.UtcNow }
        };
        var job = new UpdateJob { Id = jobId, TargetHostId = hostId, Status = UpdateJobState.Pending };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        var wsClient = factory.Server.CreateWebSocketClient();
        var ws = await wsClient.ConnectAsync(
            new Uri(factory.Server.BaseAddress, $"/agent-hub?token=dev-secret-key-123&hostId={hostId}"),
            CancellationToken.None
        );
        for (var i = 0; i < 100 && !connMgr.IsOnline(hostId); i++)
        {
            await Task.Delay(50);
        }
        Assert.True(connMgr.IsOnline(hostId));

        connMgr.UpdateMetrics(hostId, new AgentMetrics { DiskFreePct = 40.0 });

        var mockExecutor = new MockCommandExecutor
        {
            OnExecute = (hId, jId, cmd, args) =>
            {
                if (cmd.Contains("reboot"))
                {
                    _ = Task.Run(async () =>
                    {
                        try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "rebooting", CancellationToken.None); } catch { }
                    });
                }
                return new AgentCommandResult(true, 0, null);
            }
        };

        var mockProxmox = new MockProxmoxClient();

        var context = new JobExecutionContext(job, host, scopeFactory, hubContext, mockExecutor, connMgr, NullLogger.Instance);

        // Simulated pipeline with short 100ms reboot reconnect timeout (host fails to come back up)
        var pipeline = new DagExecutionPipeline(new IJobStep[]
        {
            new PreflightHeartbeatCheckStep(),
            new PreflightDiskHeadroomCheckStep(),
            new PreflightPackageLockCheckStep(),
            new ProxmoxSnapshotStep(mockProxmox),
            new PackageUpgradeStep(),
            new DeterministicRebootStep(alwaysReboot: true, handshakeTimeout: TimeSpan.FromMilliseconds(50)),
            new AwaitReconnectionStep(timeout: TimeSpan.FromMilliseconds(100)),
            new PostFlightHealthProbeStep()
        });

        var success = await pipeline.ExecuteAsync(context, CancellationToken.None);

        // Pipeline should fail due to reconnection timeout
        Assert.False(success);

        // Snapshot was taken
        Assert.Single(mockProxmox.CreatedSnapshots);
        var createdSnap = mockProxmox.CreatedSnapshots[0];

        // Hypervisor rollback was triggered!
        Assert.Single(mockProxmox.RolledBackSnapshots);
        Assert.Equal(createdSnap, mockProxmox.RolledBackSnapshots[0]);

        // Job status in database is RolledBack
        var updatedJob = await db.UpdateJobs.FirstOrDefaultAsync(j => j.Id == jobId);
        Assert.NotNull(updatedJob);
        Assert.Equal(UpdateJobState.RolledBack, updatedJob.Status);
    }

    [Fact]
    [Trait("Category", "RebootIntegration")]
    public async Task AwaitReconnectionStep_IgnoresStaleBootId_AndSucceedsOnChangedBootId()
    {
        using var factory = new RebootAppFactory();
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var hubContext = scope.ServiceProvider.GetRequiredService<IHubContext<JobLogHub, IJobClient>>();
        var connMgr = scope.ServiceProvider.GetRequiredService<AgentConnectionManager>();
        var scopeFactory = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>();

        var host = new HostEntity
        {
            Id = hostId,
            Hostname = "bootid-node",
            IpAddress = "192.168.1.145",
            OsFamily = "linux_debian",
            TargetType = "baremetal"
        };
        var job = new UpdateJob { Id = jobId, TargetHostId = hostId, Status = UpdateJobState.AwaitingReconnect };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        // Connect with pre-reboot BootId already online
        var wsClient = factory.Server.CreateWebSocketClient();
        var ws = await wsClient.ConnectAsync(
            new Uri(factory.Server.BaseAddress, $"/agent-hub?token=dev-secret-key-123&hostId={hostId}"),
            CancellationToken.None);
        for (var i = 0; i < 100 && !connMgr.IsOnline(hostId); i++) { await Task.Delay(50); }
        Assert.True(connMgr.IsOnline(hostId));

        connMgr.UpdateHeartbeat(hostId, new AgentHeartbeatMessage
        {
            Hostname = host.Hostname,
            KernelVersion = "6.8.0-1",
            BootId = "boot-old-1"
        });

        var context = new JobExecutionContext(job, host, scopeFactory, hubContext, new MockCommandExecutor(), connMgr, NullLogger.Instance);
        context.State["PreRebootKernel"] = "6.8.0-1";
        context.State["PreRebootBootId"] = "boot-old-1";
        context.State["RebootDispatchedAt"] = DateTimeOffset.UtcNow;

        // First: short timeout with stale BootId MUST fail
        var staleStep = new AwaitReconnectionStep(TimeSpan.FromMilliseconds(150));
        var staleResult = await staleStep.ExecuteAsync(context, CancellationToken.None);
        Assert.False(staleResult.Success);

        // Second: update BootId in background -> MUST succeed
        _ = Task.Run(async () =>
        {
            await Task.Delay(80);
            connMgr.UpdateHeartbeat(hostId, new AgentHeartbeatMessage
            {
                Hostname = host.Hostname,
                KernelVersion = "6.8.0-2",
                BootId = "boot-new-2"
            });
        });

        var step = new AwaitReconnectionStep(TimeSpan.FromSeconds(5));
        var result = await step.ExecuteAsync(context, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal(UpdateJobState.Verifying, result.TargetState);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }
}
