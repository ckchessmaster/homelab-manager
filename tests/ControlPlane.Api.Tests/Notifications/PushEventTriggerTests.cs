using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Notifications;
using ControlPlane.Api.Features.Orchestration.Temporal;
using ControlPlane.Api.Hubs;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using EFCore.NamingConventions;
using Microsoft.AspNetCore.SignalR;
using ControlPlane.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests.Notifications;

public class PushEventTriggerTests : IDisposable
{
    private readonly SharedTestPostgres.TestPostgresDatabase _connection;
    private readonly ServiceProvider _provider;

    public PushEventTriggerTests()
    {
        _connection = SharedTestPostgres.CreateDatabase();
        _connection.Open();

        var services = new ServiceCollection();
        services.AddDbContext<ControlPlaneDbContext>(opts =>
            opts.UseNpgsql(_connection.ConnectionString).UseSnakeCaseNamingConvention());
        _provider = services.BuildServiceProvider();

        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
    }

    private sealed class RecordingPushService : IPushNotificationService
    {
        public List<(PushNotificationCategory Category, PushNotificationPayload Payload)> Sent { get; } = new();

        public Task<IReadOnlyList<PushSubscriptionDto>> ListForUserAsync(string userId, bool isAdmin, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PushSubscriptionDto>>(Array.Empty<PushSubscriptionDto>());

        public Task<PushSubscriptionDto> UpsertAsync(string userId, string userName, UpsertPushSubscriptionRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();

        public Task<PushSubscriptionDto?> UpdatePreferencesAsync(Guid id, string userId, bool isAdmin, UpdatePushPreferencesRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();

        public Task<bool> DeleteAsync(Guid id, string userId, bool isAdmin, CancellationToken ct = default)
            => throw new NotImplementedException();

        public Task<SendTestPushResponse?> SendTestAsync(Guid id, string userId, bool isAdmin, CancellationToken ct = default)
            => throw new NotImplementedException();

        public Task NotifyAsync(PushNotificationCategory category, PushNotificationPayload payload, CancellationToken ct = default)
        {
            lock (Sent)
            {
                Sent.Add((category, payload));
            }
            return Task.CompletedTask;
        }
    }

    private sealed class NullJobHubContext : IHubContext<JobLogHub, IJobClient>
    {
        private sealed class NullClients : IHubClients<IJobClient>, IJobClient
        {
            public IJobClient All => this;
            public IJobClient AllExcept(IReadOnlyList<string> excludedConnectionIds) => this;
            public IJobClient Client(string connectionId) => this;
            public IJobClient Clients(IReadOnlyList<string> connectionIds) => this;
            public IJobClient Group(string groupName) => this;
            public IJobClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => this;
            public IJobClient Groups(IReadOnlyList<string> groupNames) => this;
            public IJobClient User(string userId) => this;
            public IJobClient Users(IReadOnlyList<string> userIds) => this;
            public Task ReceiveLogLine(Guid jobId, long sequenceId, string streamType, string logLine, DateTimeOffset timestamp) => Task.CompletedTask;
            public Task JobStatusChanged(Guid jobId, string status, string? activeStep) => Task.CompletedTask;
        }

        public IHubClients<IJobClient> Clients { get; } = new NullClients();
        public IGroupManager Groups => throw new NotImplementedException();
    }

    [Fact]
    public async Task WorkflowLogEmitter_DispatchesOnTransitions_DeduplicatesAndSkipsAdhoc()
    {
        var hostId = Guid.NewGuid();
        var upgradeJobId = Guid.NewGuid();
        var adhocJobId = Guid.NewGuid();

        using (var scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Hosts.Add(new HostEntity
            {
                Id = hostId,
                Hostname = "pve-node-01",
                FriendlyName = "Proxmox Primary",
                IpAddress = "192.168.1.20",
                OsFamily = "linux_debian",
                TargetType = "baremetal"
            });
            db.UpdateJobs.Add(new UpdateJob
            {
                Id = upgradeJobId,
                TargetHostId = hostId,
                PipelineId = "temporal-host-upgrade",
                Status = "Running",
                StartedAt = DateTimeOffset.UtcNow
            });
            db.UpdateJobs.Add(new UpdateJob
            {
                Id = adhocJobId,
                TargetHostId = hostId,
                PipelineId = "adhoc-command",
                Status = "Running",
                StartedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var recorder = new RecordingPushService();
        var emitter = new WorkflowLogEmitter(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            new NullJobHubContext(),
            NullLogger<WorkflowLogEmitter>.Instance,
            messageBus: null,
            pushNotifications: recorder);

        // Transition to AwaitingApproval -> sends 1 notification
        await emitter.UpdateJobStatusAsync(upgradeJobId, "AwaitingApproval", "Reboot Approval Gate");
        // Repeated same status -> deduplicated
        await emitter.UpdateJobStatusAsync(upgradeJobId, "AwaitingApproval", "Reboot Approval Gate");
        // Transition to Completed -> sends WorkflowCompleted
        await emitter.UpdateJobStatusAsync(upgradeJobId, "Completed", null);
        // Ad-hoc command completion -> skipped
        await emitter.UpdateJobStatusAsync(adhocJobId, "Completed", null);

        Assert.Equal(2, recorder.Sent.Count);
        Assert.Equal(PushNotificationCategory.WorkflowApprovalRequired, recorder.Sent[0].Category);
        Assert.Equal("/?tab=workflows&approvals=open", recorder.Sent[0].Payload.Url);
        Assert.Contains("Proxmox Primary", recorder.Sent[0].Payload.Title);

        Assert.Equal(PushNotificationCategory.WorkflowCompleted, recorder.Sent[1].Category);
    }

    [Fact]
    public async Task AgentLivenessBackgroundService_NotifiesUnexpectedOffline_AndSuppressesDuringActiveJob()
    {
        var unexpectedOfflineHostId = Guid.NewGuid();
        var upgradingHostId = Guid.NewGuid();

        using (var scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var now = DateTimeOffset.UtcNow;

            db.Hosts.AddRange(
                new HostEntity
                {
                    Id = unexpectedOfflineHostId,
                    Hostname = "worker-01",
                    IpAddress = "192.168.1.31",
                    OsFamily = "linux_ubuntu",
                    TargetType = "proxmox_vm",
                    Agent = new AgentState { Installed = true, LastSeenAt = now }
                },
                new HostEntity
                {
                    Id = upgradingHostId,
                    Hostname = "worker-02",
                    IpAddress = "192.168.1.32",
                    OsFamily = "linux_ubuntu",
                    TargetType = "proxmox_vm",
                    Agent = new AgentState { Installed = true, LastSeenAt = now }
                });

            db.UpdateJobs.Add(new UpdateJob
            {
                Id = Guid.NewGuid(),
                TargetHostId = upgradingHostId,
                PipelineId = "standard-os-upgrade",
                Status = "AwaitingReconnect",
                StartedAt = now
            });

            await db.SaveChangesAsync();
        }

        var recorder = new RecordingPushService();
        var connMgr = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);
        connMgr.RegisterSimulated(unexpectedOfflineHostId, "worker-01");
        connMgr.RegisterSimulated(upgradingHostId, "worker-02");
        var service = new AgentLivenessBackgroundService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            connMgr,
            NullLogger<AgentLivenessBackgroundService>.Instance,
            recorder);

        // 1. Startup seed pass records online hosts without alerting
        await service.CheckLivenessAsync(seedOnly: true);
        Assert.Empty(recorder.Sent);

        // 2. Both hosts disconnect and miss heartbeats for > 60 seconds
        connMgr.Unregister(unexpectedOfflineHostId);
        connMgr.Unregister(upgradingHostId);
        using (var scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var stale = DateTimeOffset.UtcNow.AddSeconds(-90);
            foreach (var h in await db.Hosts.ToListAsync())
            {
                h.Agent.LastSeenAt = stale;
            }
            await db.SaveChangesAsync();
        }

        await service.CheckLivenessAsync(seedOnly: false);

        // Only worker-01 should notify; worker-02 is suppressed due to AwaitingReconnect job
        var alert = Assert.Single(recorder.Sent);
        Assert.Equal(PushNotificationCategory.HostOffline, alert.Category);
        Assert.Equal(unexpectedOfflineHostId, alert.Payload.HostId);
        Assert.Equal("/?tab=hosts", alert.Payload.Url);

        // 3. Repeated tick does not spam duplicate alert
        await service.CheckLivenessAsync(seedOnly: false);
        Assert.Single(recorder.Sent);
    }
}
