using ControlPlane.Api.Tests.Infrastructure;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Orchestration;
using ControlPlane.Api.Features.Orchestration.Pipelines;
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

public class DagOrchestrationTests
{
    private class DagTestAppFactory : WebApplicationFactory<Program>
    {
        private readonly string _tempDbFile = Path.Combine(Path.GetTempPath(), $"cp-test-dag-{Guid.NewGuid():N}.db");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Temporal:Enabled", "false");
        builder.UseSetting("ConnectionStrings:ControlPlaneDatabase", SharedTestPostgres.CreateDatabase().ConnectionString);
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
                    options.UseNpgsql(SharedTestPostgres.CreateDatabase().ConnectionString)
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

    private class TestWebSocket : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Text, true));
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    [Fact]
    public async Task PreflightHeartbeat_Fails_When_AgentOffline()
    {
        using var factory = new DagTestAppFactory();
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
            Hostname = "offline-node",
            IpAddress = "192.168.1.99",
            OsFamily = "linux_debian",
            TargetType = "baremetal",
            Agent = new AgentState
            {
                Installed = true,
                LastSeenAt = DateTimeOffset.UtcNow
            }
        };
        var job = new UpdateJob
        {
            Id = jobId,
            TargetHostId = hostId,
            Status = UpdateJobState.Pending
        };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        var context = new JobExecutionContext(
            job,
            host,
            scopeFactory,
            hubContext,
            new MockCommandExecutor(),
            connMgr,
            NullLogger.Instance
        );

        var step = new PreflightHeartbeatCheckStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("offline", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PreflightHeartbeat_Fails_When_HeartbeatStale()
    {
        using var factory = new DagTestAppFactory();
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
            Hostname = "stale-node",
            IpAddress = "192.168.1.11",
            OsFamily = "linux_debian",
            TargetType = "baremetal",
            Agent = new AgentState
            {
                Installed = true,
                LastSeenAt = DateTimeOffset.UtcNow.AddMinutes(-5) // Stale > 15s
            }
        };
        var job = new UpdateJob
        {
            Id = jobId,
            TargetHostId = hostId,
            Status = UpdateJobState.Pending
        };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        // Register active websocket connection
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

        var context = new JobExecutionContext(
            job,
            host,
            scopeFactory,
            hubContext,
            new MockCommandExecutor(),
            connMgr,
            NullLogger.Instance
        );

        var step = new PreflightHeartbeatCheckStep(TimeSpan.FromSeconds(15));
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("stale", result.Message, StringComparison.OrdinalIgnoreCase);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    [Fact]
    public async Task PreflightDiskHeadroom_Fails_When_FreeSpaceLessThan20Pct()
    {
        using var factory = new DagTestAppFactory();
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
            Hostname = "low-disk-node",
            IpAddress = "192.168.1.12",
            OsFamily = "linux_debian",
            TargetType = "baremetal"
        };
        var job = new UpdateJob
        {
            Id = jobId,
            TargetHostId = hostId,
            Status = UpdateJobState.Pending
        };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        // Simulate cached metrics with only 12% free disk space
        connMgr.Register(hostId, "low-disk-node", new ClientWebSocket());
        connMgr.UpdateMetrics(hostId, new AgentMetrics
        {
            CpuUsagePct = 10,
            MemoryUsagePct = 40,
            DiskFreePct = 12.0
        });

        var context = new JobExecutionContext(
            job,
            host,
            scopeFactory,
            hubContext,
            new MockCommandExecutor(),
            connMgr,
            NullLogger.Instance
        );

        var step = new PreflightDiskHeadroomCheckStep(minFreePct: 20.0);
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("Insufficient root filesystem headroom", result.Message);
        Assert.Contains("12.0%", result.Message);
    }

    [Fact]
    public async Task PreflightDiskHeadroom_Succeeds_When_StorageProbeConfirmsActualRequirementsMet_EvenWithLowFreePercentage()
    {
        using var factory = new DagTestAppFactory();
        var hostId = Guid.NewGuid();
        var jobId = Guid.NewGuid();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        await db.Database.EnsureCreatedAsync();
        var hubContext = scope.ServiceProvider.GetRequiredService<IHubContext<JobLogHub, IJobClient>>();
        var connMgr = scope.ServiceProvider.GetRequiredService<AgentConnectionManager>();
        var scopeFactory = scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>();

        var host = new HostEntity
        {
            Id = hostId,
            Hostname = "low-pct-high-capacity-node",
            IpAddress = "192.168.1.12",
            OsFamily = "linux_debian",
            TargetType = "baremetal"
        };
        var job = new UpdateJob
        {
            Id = jobId,
            TargetHostId = hostId,
            Status = UpdateJobState.Pending
        };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        // Add log simulating probe output: 3500 MB available, 1024 MB required, 7% free (well below 20%)
        db.StepLogs.Add(new StepLog
        {
            JobId = jobId,
            SequenceId = 1,
            StreamType = "stdout",
            LogLine = "STORAGE_CHECK|avail_mb=3500|req_mb=1024|total_mb=50000|free_pct=7",
            Timestamp = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        connMgr.Register(hostId, "low-pct-high-capacity-node", new TestWebSocket());

        var mockExecutor = new MockCommandExecutor
        {
            OnExecute = (hId, jId, cmd, args) => new AgentCommandResult(true, 0, "STORAGE_CHECK|avail_mb=3500|req_mb=1024|total_mb=50000|free_pct=7")
        };

        var context = new JobExecutionContext(
            job,
            host,
            scopeFactory,
            hubContext,
            mockExecutor,
            connMgr,
            NullLogger.Instance
        );

        var step = new PreflightDiskHeadroomCheckStep(minFreePct: 20.0);
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.True(result.Success, $"Expected success but got: {result.Message}");
        Assert.Contains("3500 MB available", result.Message);
        Assert.Contains("1024 MB required", result.Message);
    }

    [Fact]
    public async Task PreflightPackageLock_Fails_When_LockDetected()
    {
        using var factory = new DagTestAppFactory();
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
            Hostname = "locked-node",
            IpAddress = "192.168.1.13",
            OsFamily = "linux_debian",
            TargetType = "baremetal"
        };
        var job = new UpdateJob
        {
            Id = jobId,
            TargetHostId = hostId,
            Status = UpdateJobState.Pending
        };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        var mockExecutor = new MockCommandExecutor
        {
            OnExecute = (hId, jId, cmd, args) => new AgentCommandResult(false, 1, "Locked: /var/lib/dpkg/lock-frontend")
        };

        var context = new JobExecutionContext(
            job,
            host,
            scopeFactory,
            hubContext,
            mockExecutor,
            connMgr,
            NullLogger.Instance
        );

        var step = new PreflightPackageLockCheckStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("lock detected", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PreflightPackageLock_Windows_Succeeds_When_NoLockDetected()
    {
        using var factory = new DagTestAppFactory();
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
            Hostname = "windows-node",
            IpAddress = "192.168.1.15",
            OsFamily = "windows",
            TargetType = "proxmox_vm"
        };
        var job = new UpdateJob
        {
            Id = jobId,
            TargetHostId = hostId,
            Status = UpdateJobState.Pending
        };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        var mockExecutor = new MockCommandExecutor
        {
            OnExecute = (hId, jId, cmd, args) => new AgentCommandResult(true, 0, "No locks")
        };

        var context = new JobExecutionContext(
            job,
            host,
            scopeFactory,
            hubContext,
            mockExecutor,
            connMgr,
            NullLogger.Instance
        );

        var step = new PreflightPackageLockCheckStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("No active Windows installer locks detected", result.Message);
    }

    [Fact]
    public async Task PreflightPackageLock_Windows_Fails_When_ActiveLockDetected()
    {
        using var factory = new DagTestAppFactory();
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
            Hostname = "windows-locked-node",
            IpAddress = "192.168.1.16",
            OsFamily = "windows",
            TargetType = "proxmox_vm"
        };
        var job = new UpdateJob
        {
            Id = jobId,
            TargetHostId = hostId,
            Status = UpdateJobState.Pending
        };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        var mockExecutor = new MockCommandExecutor
        {
            OnExecute = (hId, jId, cmd, args) => new AgentCommandResult(false, 1, "Locked: TiWorker active")
        };

        var context = new JobExecutionContext(
            job,
            host,
            scopeFactory,
            hubContext,
            mockExecutor,
            connMgr,
            NullLogger.Instance
        );

        var step = new PreflightPackageLockCheckStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("Windows installer lock detected", result.Message);
    }

    [Fact]
    public async Task DagExecutionPipeline_Executes_AllSteps_And_MarksJobCompleted()
    {
        using var factory = new DagTestAppFactory();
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
            Hostname = "healthy-upgrade-node",
            IpAddress = "192.168.1.14",
            OsFamily = "linux_debian",
            TargetType = "baremetal",
            Agent = new AgentState
            {
                Installed = true,
                LastSeenAt = DateTimeOffset.UtcNow
            }
        };
        var job = new UpdateJob
        {
            Id = jobId,
            TargetHostId = hostId,
            Status = UpdateJobState.Pending
        };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        // Register online session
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

        connMgr.UpdateMetrics(hostId, new AgentMetrics { DiskFreePct = 45.0 });

        var mockExecutor = new MockCommandExecutor
        {
            OnExecute = (hId, jId, cmd, args) => new AgentCommandResult(true, 0, null)
        };

        var context = new JobExecutionContext(
            job,
            host,
            scopeFactory,
            hubContext,
            mockExecutor,
            connMgr,
            NullLogger.Instance
        );

        var pipeline = new DagExecutionPipeline(new IJobStep[]
        {
            new PreflightHeartbeatCheckStep(),
            new PreflightDiskHeadroomCheckStep(),
            new PreflightPackageLockCheckStep(),
            new PackageUpgradeStep()
        });

        var success = await pipeline.ExecuteAsync(context, CancellationToken.None);
        Assert.True(success);

        // Verify job state in database
        var updatedJob = await db.UpdateJobs.FirstOrDefaultAsync(j => j.Id == jobId);
        Assert.NotNull(updatedJob);
        Assert.Equal(UpdateJobState.Completed, updatedJob.Status);
        Assert.Null(updatedJob.ActiveStep);
        Assert.NotNull(updatedJob.CompletedAt);

        // Verify logs persisted
        var logs = await db.StepLogs.Where(l => l.JobId == jobId).ToListAsync();
        Assert.NotEmpty(logs);
        Assert.Contains(logs, l => l.LogLine.Contains("Preflight: Heartbeat Freshness"));
        Assert.Contains(logs, l => l.LogLine.Contains("Package upgrade completed successfully"));

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    [Fact]
    public async Task DagExecutionPipeline_RollsBack_When_StepFails()
    {
        using var factory = new DagTestAppFactory();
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
            Hostname = "rollback-node",
            IpAddress = "192.168.1.15",
            OsFamily = "linux_debian",
            TargetType = "baremetal"
        };
        var job = new UpdateJob
        {
            Id = jobId,
            TargetHostId = hostId,
            Status = UpdateJobState.Pending
        };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        var rolledBack = false;
        var step1 = new MockStep("Step 1", () => JobStepResult.Succeeded("Step 1 done"), () => { rolledBack = true; return Task.CompletedTask; });
        var step2 = new MockStep("Step 2", () => JobStepResult.Failed("Step 2 failed on purpose"), () => Task.CompletedTask);

        var context = new JobExecutionContext(
            job,
            host,
            scopeFactory,
            hubContext,
            new MockCommandExecutor(),
            connMgr,
            NullLogger.Instance
        );

        var pipeline = new DagExecutionPipeline(new IJobStep[] { step1, step2 });
        var success = await pipeline.ExecuteAsync(context, CancellationToken.None);

        Assert.False(success);
        Assert.True(rolledBack, "Step 1 should have been rolled back after Step 2 failed");

        var updatedJob = await db.UpdateJobs.FirstOrDefaultAsync(j => j.Id == jobId);
        Assert.NotNull(updatedJob);
        Assert.Equal(UpdateJobState.Failed, updatedJob.Status);
        Assert.Equal("Step 2 failed on purpose", updatedJob.FailureReason);
    }

    [Fact]
    public async Task JobEndpoints_CreateJob_And_GetJobById()
    {
        using var factory = new DagTestAppFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-ControlPlane-Key", "dev-secret-key-123");

        var hostId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Hosts.Add(new HostEntity
            {
                Id = hostId,
                Hostname = "api-job-node",
                IpAddress = "192.168.1.16",
                OsFamily = "linux_debian",
                TargetType = "baremetal"
            });
            await db.SaveChangesAsync();
        }

        // 1. Create Job via POST /api/v1/jobs
        var postResponse = await client.PostAsJsonAsync("/api/v1/jobs", new CreateJobRequest(hostId));
        Assert.Equal(HttpStatusCode.Accepted, postResponse.StatusCode);

        var jobSummary = await postResponse.Content.ReadFromJsonAsync<JobSummaryDto>();
        Assert.NotNull(jobSummary);
        Assert.Equal(hostId, jobSummary.TargetHostId);
        Assert.Equal(UpdateJobState.Pending, jobSummary.Status);

        // 2. Query Job via GET /api/v1/jobs/{id}
        var getResponse = await client.GetAsync($"/api/v1/jobs/{jobSummary.Id}");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);

        var fetchedJob = await getResponse.Content.ReadFromJsonAsync<JobSummaryDto>();
        Assert.NotNull(fetchedJob);
        Assert.Equal(jobSummary.Id, fetchedJob.Id);

        // 3. Query Jobs list via GET /api/v1/jobs?hostId={hostId}
        var listResponse = await client.GetFromJsonAsync<List<JobSummaryDto>>($"/api/v1/jobs?hostId={hostId}");
        Assert.NotNull(listResponse);
        Assert.Contains(listResponse, j => j.Id == jobSummary.Id);
    }

    [Fact]
    public void PipelineCatalog_ReturnsAllExpectedProfiles_And_RecommendsProperProfile()
    {
        var catalog = new PipelineCatalog();
        var profiles = catalog.GetProfiles();

        Assert.Equal(6, profiles.Count);
        Assert.Contains(profiles, p => p.Id == "standard-os-upgrade");
        Assert.Contains(profiles, p => p.Id == "k8s-node-rolling-upgrade");
        Assert.Contains(profiles, p => p.Id == "safe-reboot-verify");
        Assert.Contains(profiles, p => p.Id == "k8s-node-safe-reboot");
        Assert.Contains(profiles, p => p.Id == "preflight-dryrun");
        Assert.Contains(profiles, p => p.Id == "hypervisor-snapshot-only");

        // Step counts
        var standard = catalog.GetProfile("standard-os-upgrade")!;
        Assert.Equal(8, standard.Steps.Count);

        var k8s = catalog.GetProfile("k8s-node-rolling-upgrade")!;
        Assert.Equal(11, k8s.Steps.Count);

        var reboot = catalog.GetProfile("safe-reboot-verify")!;
        Assert.Equal(4, reboot.Steps.Count);

        var k8sReboot = catalog.GetProfile("k8s-node-safe-reboot")!;
        Assert.Equal(7, k8sReboot.Steps.Count);

        var dryrun = catalog.GetProfile("preflight-dryrun")!;
        Assert.Equal(3, dryrun.Steps.Count);

        var snapshot = catalog.GetProfile("hypervisor-snapshot-only")!;
        Assert.Equal(2, snapshot.Steps.Count);

        // Recommendation
        Assert.Equal("k8s-node-rolling-upgrade", catalog.GetRecommendedProfileId("k8s_node", "linux_debian"));
        Assert.Equal("standard-os-upgrade", catalog.GetRecommendedProfileId("proxmox_vm", "linux_debian"));
        Assert.Equal("standard-os-upgrade", catalog.GetRecommendedProfileId("baremetal", "linux_ubuntu"));

        // Reboot Recommendation
        Assert.Equal("k8s-node-safe-reboot", catalog.GetRecommendedRebootProfileId("k8s_node"));
        Assert.Equal("k8s-node-safe-reboot", catalog.GetRecommendedRebootProfileId("proxmox_vm", isKubernetesNode: true));
        Assert.Equal("safe-reboot-verify", catalog.GetRecommendedRebootProfileId("proxmox_vm"));
        Assert.Equal("safe-reboot-verify", catalog.GetRecommendedRebootProfileId("baremetal"));
    }

    [Fact]
    public void PipelineCatalog_BuildPipeline_ThrowsKeyNotFound_ForUnknownId()
    {
        var catalog = new PipelineCatalog();
        Assert.Throws<KeyNotFoundException>(() => catalog.BuildPipeline("non-existent-pipeline", null!));
    }

    [Fact]
    public async Task JobEndpoints_ListPipelines_ReturnsProfilesList()
    {
        using var factory = new DagTestAppFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-ControlPlane-Key", "dev-secret-key-123");

        var response = await client.GetAsync("/api/v1/pipelines");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var profiles = await response.Content.ReadFromJsonAsync<List<PipelineProfileDto>>();
        Assert.NotNull(profiles);
        Assert.Equal(6, profiles.Count);
        Assert.Contains(profiles, p => p.Id == "standard-os-upgrade" && p.Steps.Count == 8);
        Assert.Contains(profiles, p => p.Id == "k8s-node-rolling-upgrade" && p.Steps.Count == 11);
        Assert.Contains(profiles, p => p.Id == "safe-reboot-verify" && p.Steps.Count == 4);
        Assert.Contains(profiles, p => p.Id == "k8s-node-safe-reboot" && p.Steps.Count == 7);
    }

    [Fact]
    public async Task JobEndpoints_CreateJob_WithSpecificPipeline_PersistsAndAppliesProfile()
    {
        using var factory = new DagTestAppFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-ControlPlane-Key", "dev-secret-key-123");

        var hostId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Hosts.Add(new HostEntity
            {
                Id = hostId,
                Hostname = "k8s-worker-profile-node",
                IpAddress = "192.168.1.17",
                OsFamily = "linux_debian",
                TargetType = "k8s_node"
            });
            await db.SaveChangesAsync();
        }

        // 1. Trigger job with specific pipeline "safe-reboot-verify"
        var request = new CreateJobRequest(hostId, "safe-reboot-verify");
        var postResponse = await client.PostAsJsonAsync("/api/v1/jobs", request);
        Assert.Equal(HttpStatusCode.Accepted, postResponse.StatusCode);

        var jobSummary = await postResponse.Content.ReadFromJsonAsync<JobSummaryDto>();
        Assert.NotNull(jobSummary);
        Assert.Equal("safe-reboot-verify", jobSummary.PipelineId);

        // 2. Fetch job details
        var getResponse = await client.GetAsync($"/api/v1/jobs/{jobSummary.Id}");
        var fetchedJob = await getResponse.Content.ReadFromJsonAsync<JobSummaryDto>();
        Assert.NotNull(fetchedJob);
        Assert.Equal("safe-reboot-verify", fetchedJob.PipelineId);
    }

    [Fact]
    public async Task JobEndpoints_CreateJob_WithUnknownPipeline_ReturnsNotFound()
    {
        using var factory = new DagTestAppFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-ControlPlane-Key", "dev-secret-key-123");

        var hostId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Hosts.Add(new HostEntity
            {
                Id = hostId,
                Hostname = "unknown-pipe-node",
                IpAddress = "192.168.1.18",
                OsFamily = "linux_debian",
                TargetType = "baremetal"
            });
            await db.SaveChangesAsync();
        }

        var request = new CreateJobRequest(hostId, "invalid-pipeline-xyz");
        var postResponse = await client.PostAsJsonAsync("/api/v1/jobs", request);
        Assert.Equal(HttpStatusCode.NotFound, postResponse.StatusCode);
    }

    [Fact]
    public async Task PackageUpgradeStep_GeneratesResilientScript_WithNeedRestartAndAudit()
    {
        using var factory = new DagTestAppFactory();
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
            Hostname = "ubuntu-node-resilient",
            IpAddress = "192.168.1.18",
            OsFamily = "linux_ubuntu",
            TargetType = "baremetal",
            Agent = new AgentState
            {
                Installed = true,
                LastSeenAt = DateTimeOffset.UtcNow
            }
        };
        var job = new UpdateJob
        {
            Id = jobId,
            TargetHostId = hostId,
            Status = UpdateJobState.Running
        };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        string? executedScript = null;
        var mockExecutor = new MockCommandExecutor
        {
            OnExecute = (hId, jId, cmd, args) =>
            {
                executedScript = args.Length > 1 ? args[1] : null;
                return new AgentCommandResult(true, 0, null);
            }
        };

        var context = new JobExecutionContext(
            job,
            host,
            scopeFactory,
            hubContext,
            mockExecutor,
            connMgr,
            NullLogger.Instance
        );

        var step = new PackageUpgradeStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.NotNull(executedScript);
        Assert.DoesNotContain("NEEDRESTART_SUSPEND=1", executedScript);
        Assert.Contains("unset NEEDRESTART_SUSPEND", executedScript);
        Assert.Contains("NEEDRESTART_MODE=a", executedScript);
        Assert.Contains("APT_LISTCHANGES_FRONTEND=none", executedScript);
        Assert.Contains("UCF_FORCE_CONFOLD=1", executedScript);
        Assert.Contains("dpkg --configure -a", executedScript);
    }

    [Fact]
    public async Task PackageUpgradeStep_Fails_WhenExitCode100_And_AuditFails()
    {
        using var factory = new DagTestAppFactory();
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
            Hostname = "ubuntu-broken-node",
            IpAddress = "192.168.1.19",
            OsFamily = "linux_ubuntu",
            TargetType = "baremetal",
            Agent = new AgentState
            {
                Installed = true,
                LastSeenAt = DateTimeOffset.UtcNow
            }
        };
        var job = new UpdateJob
        {
            Id = jobId,
            TargetHostId = hostId,
            Status = UpdateJobState.Running
        };
        db.Hosts.Add(host);
        db.UpdateJobs.Add(job);
        await db.SaveChangesAsync();

        var mockExecutor = new MockCommandExecutor
        {
            OnExecute = (hId, jId, cmd, args) => new AgentCommandResult(false, 100, "Process exited with code 100")
        };

        var context = new JobExecutionContext(
            job,
            host,
            scopeFactory,
            hubContext,
            mockExecutor,
            connMgr,
            NullLogger.Instance
        );

        var step = new PackageUpgradeStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("Package upgrade failed with exit code 100", result.Message);
    }

    private class MockStep : IJobStep
    {
        private readonly Func<JobStepResult> _exec;
        private readonly Func<Task> _rollback;

        public string StepName { get; }

        public MockStep(string name, Func<JobStepResult> exec, Func<Task> rollback)
        {
            StepName = name;
            _exec = exec;
            _rollback = rollback;
        }

        public Task<JobStepResult> ExecuteAsync(JobExecutionContext context, CancellationToken ct) =>
            Task.FromResult(_exec());

        public Task RollbackAsync(JobExecutionContext context, CancellationToken ct) =>
            _rollback();
    }
}
