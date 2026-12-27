using System.Reflection;
using ControlPlane.Api.Features.Orchestration;
using ControlPlane.Api.Features.Orchestration.Temporal;
using ControlPlane.Api.Hubs;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using ControlPlane.Api.Tests.Infrastructure;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Temporalio.Client;
using Xunit;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Unit tests for orphaned Temporal workflow reconciliation: jobs whose workflow vanished from
/// Temporal (retention expiry, reset, or failed start) must transition to Failed instead of
/// blocking the host forever, while rolling-upgrade child jobs and transient Temporal errors
/// must never be touched. Runs on SQLite so it is verifiable without Docker.
/// </summary>
public class TemporalOrphanReconciliationTests : IDisposable
{
    private readonly string _dbFile;
    private readonly DbContextOptions<ControlPlaneDbContext> _dbOptions;
    private readonly Guid _hostId;

    public TemporalOrphanReconciliationTests()
    {
        _dbFile = Path.Combine(Path.GetTempPath(), $"cp-orphan-recon-{Guid.NewGuid():N}.db");
        _dbOptions = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseSqlite($"Data Source={_dbFile}")
            .Options;

        using var db = new ControlPlaneDbContext(_dbOptions);
        db.Database.EnsureCreated();

        var host = new HostEntity
        {
            Id = Guid.NewGuid(),
            Hostname = "win-tita-server",
            IpAddress = "192.168.50.30",
            OsFamily = "windows"
        };
        db.Hosts.Add(host);
        db.SaveChanges();
        _hostId = host.Id;
    }

    public void Dispose()
    {
        if (File.Exists(_dbFile))
        {
            try { File.Delete(_dbFile); } catch { }
        }
    }

    private ControlPlaneDbContext CreateDbContext() => new(_dbOptions);

    private UpdateJob SeedJob(
        ControlPlaneDbContext db,
        string pipelineId = "temporal-host-upgrade",
        string initiatedBy = "Operator",
        string status = UpdateJobState.Running,
        TimeSpan? startedAgo = null)
    {
        var job = new UpdateJob
        {
            Id = Guid.NewGuid(),
            TargetHostId = _hostId,
            PipelineId = pipelineId,
            InitiatedBy = initiatedBy,
            Status = status,
            ActiveStep = "Package Upgrade Execution",
            StartedAt = DateTimeOffset.UtcNow.Subtract(startedAgo ?? TimeSpan.FromMinutes(5))
        };
        db.UpdateJobs.Add(job);
        db.SaveChanges();
        return job;
    }

    private static TemporalJobReconciler CreateReconciler(ITemporalClient? client) =>
        new(client, NullLogger<TemporalJobReconciler>.Instance);

    // ------------------------------------------------------------------
    // MarkJobOrphanedAsync
    // ------------------------------------------------------------------

    [Fact]
    public async Task MarkJobOrphaned_ActiveJob_TransitionsToFailedAndBroadcasts()
    {
        using var db = CreateDbContext();
        var hub = new RecordingHubContext();
        var job = SeedJob(db, status: UpdateJobState.Running);

        var reconciler = CreateReconciler(null);
        var reconciled = await reconciler.MarkJobOrphanedAsync(
            job.Id, "Failed to start Temporal workflow: connection refused", db, hub);

        Assert.True(reconciled);

        var reloaded = await db.UpdateJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal(UpdateJobState.Failed, reloaded.Status);
        Assert.Equal("Failed to start Temporal workflow: connection refused", reloaded.FailureReason);
        Assert.Null(reloaded.ActiveStep);
        Assert.NotNull(reloaded.CompletedAt);

        Assert.Contains(hub.StatusChanges, c =>
            c.JobId == job.Id && c.Status == UpdateJobState.Failed &&
            c.ActiveStep == "Failed to start Temporal workflow: connection refused");
    }

    [Fact]
    public async Task MarkJobOrphaned_TerminalJob_IsNoOp()
    {
        using var db = CreateDbContext();
        var hub = new RecordingHubContext();
        var job = SeedJob(db, status: UpdateJobState.Completed);

        var reconciler = CreateReconciler(null);
        var reconciled = await reconciler.MarkJobOrphanedAsync(job.Id, "stale reason", db, hub);

        Assert.False(reconciled);
        var reloaded = await db.UpdateJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal(UpdateJobState.Completed, reloaded.Status);
        Assert.Empty(hub.StatusChanges);
    }

    [Fact]
    public async Task MarkJobOrphaned_UnknownJob_ReturnsFalse()
    {
        using var db = CreateDbContext();
        var hub = new RecordingHubContext();
        var reconciler = CreateReconciler(null);

        var reconciled = await reconciler.MarkJobOrphanedAsync(Guid.NewGuid(), "missing", db, hub);

        Assert.False(reconciled);
        Assert.Empty(hub.StatusChanges);
    }

    // ------------------------------------------------------------------
    // TryReconcileIfNotFoundAsync
    // ------------------------------------------------------------------

    [Fact]
    public async Task TryReconcile_WorkflowNotFound_MarksJobFailed()
    {
        var fakeClient = FakeTemporalClientProxy.Create(out var proxyState);
        using var db = CreateDbContext();
        var hub = new RecordingHubContext();
        var job = SeedJob(db);
        proxyState.NotFoundWorkflowIds.Add($"host-upgrade-{job.Id}");

        var reconciler = CreateReconciler(fakeClient);
        var reconciled = await reconciler.TryReconcileIfNotFoundAsync(
            job.Id, $"host-upgrade-{job.Id}", db, hub);

        Assert.True(reconciled);
        var reloaded = await db.UpdateJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal(UpdateJobState.Failed, reloaded.Status);
        Assert.Contains("was not found", reloaded.FailureReason);
        Assert.Single(hub.StatusChanges);
    }

    [Fact]
    public async Task TryReconcile_WorkflowExists_LeavesJobUntouched()
    {
        var fakeClient = FakeTemporalClientProxy.Create(out var proxyState);
        proxyState.RunningWorkflowIds.Add("host-upgrade-running");
        using var db = CreateDbContext();
        var hub = new RecordingHubContext();
        var job = SeedJob(db);

        var reconciler = CreateReconciler(fakeClient);
        var reconciled = await reconciler.TryReconcileIfNotFoundAsync(
            job.Id, "host-upgrade-running", db, hub);

        Assert.False(reconciled);
        var reloaded = await db.UpdateJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal(UpdateJobState.Running, reloaded.Status);
        Assert.Empty(hub.StatusChanges);
    }

    [Fact]
    public async Task TryReconcile_TransientTemporalError_LeavesJobUntouched()
    {
        var fakeClient = FakeTemporalClientProxy.Create(out var proxyState);
        using var db = CreateDbContext();
        var hub = new RecordingHubContext();
        var job = SeedJob(db);
        proxyState.FaultWorkflowIds.Add($"host-upgrade-{job.Id}");

        var reconciler = CreateReconciler(fakeClient);
        var reconciled = await reconciler.TryReconcileIfNotFoundAsync(
            job.Id, $"host-upgrade-{job.Id}", db, hub);

        Assert.False(reconciled);
        var reloaded = await db.UpdateJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal(UpdateJobState.Running, reloaded.Status);
        Assert.Empty(hub.StatusChanges);
    }

    [Fact]
    public async Task TryReconcile_NoTemporalClient_ReturnsFalseWithoutChanges()
    {
        using var db = CreateDbContext();
        var hub = new RecordingHubContext();
        var job = SeedJob(db);

        var reconciler = CreateReconciler(null);
        var reconciled = await reconciler.TryReconcileIfNotFoundAsync(
            job.Id, $"host-upgrade-{job.Id}", db, hub);

        Assert.False(reconciled);
        var reloaded = await db.UpdateJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal(UpdateJobState.Running, reloaded.Status);
    }

    [Theory]
    [InlineData("temporal-host-upgrade", "RollingUpgradeWorkflow")]
    [InlineData("standard-os-upgrade", "Operator")]
    public async Task TryReconcile_NonStandaloneJob_WorkflowNotFound_LeavesJobUntouched(
        string pipelineId, string initiatedBy)
    {
        var fakeClient = FakeTemporalClientProxy.Create(out var proxyState);
        using var db = CreateDbContext();
        var hub = new RecordingHubContext();
        var job = SeedJob(db, pipelineId: pipelineId, initiatedBy: initiatedBy);
        proxyState.NotFoundWorkflowIds.Add($"host-upgrade-{job.Id}");

        var reconciler = CreateReconciler(fakeClient);
        var reconciled = await reconciler.TryReconcileIfNotFoundAsync(
            job.Id, $"host-upgrade-{job.Id}", db, hub);

        Assert.False(reconciled);
        var reloaded = await db.UpdateJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
        Assert.Equal(UpdateJobState.Running, reloaded.Status);
        Assert.Empty(hub.StatusChanges);
    }

    // ------------------------------------------------------------------
    // IsStandaloneHostUpgradeJob
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("temporal-host-upgrade", "Operator", true)]
    [InlineData("temporal-host-upgrade", "AI Agent via MCP", true)]
    [InlineData("temporal-host-upgrade", "RollingUpgradeWorkflow", false)]
    [InlineData("temporal-host-upgrade", "rollingupgradeworkflow", false)]
    [InlineData("standard-os-upgrade", "Operator", false)]
    public void IsStandaloneHostUpgradeJob_ClassifiesByPipelineAndInitiator(
        string pipelineId, string initiatedBy, bool expected)
    {
        var job = new UpdateJob
        {
            TargetHostId = _hostId,
            PipelineId = pipelineId,
            InitiatedBy = initiatedBy
        };

        Assert.Equal(expected, TemporalJobReconciler.IsStandaloneHostUpgradeJob(job));
    }

    // ------------------------------------------------------------------
    // ReconcileOrphanedJobsForHostAsync (POST /start 409 pre-check path)
    // ------------------------------------------------------------------

    [Fact]
    public async Task ReconcileForHost_OnlyFailsOrphanedStandaloneJobs()
    {
        var fakeClient = FakeTemporalClientProxy.Create(out var proxyState);
        using var db = CreateDbContext();
        var hub = new RecordingHubContext();

        var orphaned = SeedJob(db, initiatedBy: "Operator");
        var rollingChild = SeedJob(db, initiatedBy: "RollingUpgradeWorkflow");
        var healthy = SeedJob(db, initiatedBy: "Operator");

        proxyState.NotFoundWorkflowIds.Add($"host-upgrade-{orphaned.Id}");
        proxyState.NotFoundWorkflowIds.Add($"host-upgrade-{rollingChild.Id}");
        proxyState.RunningWorkflowIds.Add($"host-upgrade-{healthy.Id}");

        var reconciler = CreateReconciler(fakeClient);
        var reconciledAny = await reconciler.ReconcileOrphanedJobsForHostAsync(_hostId, db, hub);

        Assert.True(reconciledAny);

        var jobs = await db.UpdateJobs.AsNoTracking().Where(j => j.TargetHostId == _hostId).ToListAsync();
        Assert.Equal(UpdateJobState.Failed, jobs.Single(j => j.Id == orphaned.Id).Status);
        // Rolling-upgrade child jobs are owned by the parent workflow — never reconciled here.
        Assert.Equal(UpdateJobState.Running, jobs.Single(j => j.Id == rollingChild.Id).Status);
        // A standalone job whose workflow still exists must not be touched.
        Assert.Equal(UpdateJobState.Running, jobs.Single(j => j.Id == healthy.Id).Status);

        Assert.Single(hub.StatusChanges);
        Assert.Equal(orphaned.Id, hub.StatusChanges[0].JobId);
    }

    [Fact]
    public async Task ReconcileForHost_NoOrphans_ReturnsFalseAndChangesNothing()
    {
        var fakeClient = FakeTemporalClientProxy.Create(out var proxyState);
        using var db = CreateDbContext();
        var hub = new RecordingHubContext();

        var healthy = SeedJob(db);
        proxyState.RunningWorkflowIds.Add($"host-upgrade-{healthy.Id}");

        var reconciler = CreateReconciler(fakeClient);
        var reconciledAny = await reconciler.ReconcileOrphanedJobsForHostAsync(_hostId, db, hub);

        Assert.False(reconciledAny);
        var reloaded = await db.UpdateJobs.AsNoTracking().SingleAsync(j => j.Id == healthy.Id);
        Assert.Equal(UpdateJobState.Running, reloaded.Status);
        Assert.Empty(hub.StatusChanges);
    }

    [Fact]
    public async Task ReconcileForHost_IgnoresTerminalJobs()
    {
        var fakeClient = FakeTemporalClientProxy.Create(out var proxyState);
        using var db = CreateDbContext();
        var hub = new RecordingHubContext();

        var completed = SeedJob(db, status: UpdateJobState.Completed);
        proxyState.NotFoundWorkflowIds.Add($"host-upgrade-{completed.Id}");

        var reconciler = CreateReconciler(fakeClient);
        var reconciledAny = await reconciler.ReconcileOrphanedJobsForHostAsync(_hostId, db, hub);

        Assert.False(reconciledAny);
        var reloaded = await db.UpdateJobs.AsNoTracking().SingleAsync(j => j.Id == completed.Id);
        Assert.Equal(UpdateJobState.Completed, reloaded.Status);
    }

    // ------------------------------------------------------------------
    // DI registration (Temporal enabled)
    // ------------------------------------------------------------------

    [Fact]
    public void AddTemporalOrchestration_WhenEnabled_RegistersReconcilerAndWorker()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Temporal:Enabled"] = "true"
            })
            .Build();

        services.AddTemporalOrchestration(configuration);

        Assert.Contains(services, d =>
            d.ServiceType == typeof(IHostedService) &&
            d.ImplementationType == typeof(TemporalOrphanReconciliationWorker));

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetService<TemporalJobReconciler>());
    }

    /// <summary>
    /// Minimal SignalR hub context fake that records JobStatusChanged broadcasts per job group.
    /// </summary>
    private sealed class RecordingHubContext : IHubContext<JobLogHub, IJobClient>
    {
        public List<(Guid JobId, string Status, string? ActiveStep)> StatusChanges { get; } = new();

        public IHubClients<IJobClient> Clients { get; }

        // Reconciliation never manages SignalR groups server-side; only Clients.Group(...) broadcasts.
        public IGroupManager Groups { get; } = DispatchProxy.Create<IGroupManager, UnsupportedGroupManagerProxy>();

        public RecordingHubContext()
        {
            Clients = new RecordingHubClients(new RecordingJobClient(StatusChanges));
        }

        private sealed class RecordingJobClient : IJobClient
        {
            private readonly List<(Guid JobId, string Status, string? ActiveStep)> _sink;

            public RecordingJobClient(List<(Guid JobId, string Status, string? ActiveStep)> sink) => _sink = sink;

            public Task ReceiveLogLine(Guid jobId, long sequenceId, string streamType, string logLine, DateTimeOffset timestamp)
                => Task.CompletedTask;

            public Task JobStatusChanged(Guid jobId, string status, string? activeStep)
            {
                _sink.Add((jobId, status, activeStep));
                return Task.CompletedTask;
            }
        }

        private sealed class RecordingHubClients : IHubClients<IJobClient>
        {
            private readonly IJobClient _client;
            public RecordingHubClients(IJobClient client) => _client = client;

            public IJobClient All => _client;
            public IJobClient AllExcept(IReadOnlyList<string> excludedUsers) => _client;
            public IJobClient Client(string userId) => _client;
            public IJobClient Clients(IReadOnlyList<string> users) => _client;
            public IJobClient Group(string group) => _client;
            public IJobClient GroupExcept(string group, IReadOnlyList<string> excludedUsers) => _client;
            public IJobClient Groups(IReadOnlyList<string> groupNames) => _client;
            public IJobClient Others(string callerId) => _client;
            public IJobClient User(string userId) => _client;
            public IJobClient Users(IReadOnlyList<string> userIds) => _client;
        }

        // DispatchProxy requires an unsealed base type.
        private class UnsupportedGroupManagerProxy : DispatchProxy
        {
            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
                throw new NotSupportedException($"IGroupManager.{targetMethod?.Name} is not used by orphan reconciliation.");
        }
    }
}