using ControlPlane.Api.Tests.Infrastructure;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using ControlPlane.Api.Features.Adapters.Kubernetes;
using ControlPlane.Api.Features.Orchestration.Temporal.Endpoints;
using ControlPlane.Api.Features.Orchestration.Temporal.Workflows;
using ControlPlane.Api.Features.Orchestration.Temporal.Workflows.Models;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using EFCore.NamingConventions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Temporalio.Client;
using Temporalio.Client.Interceptors;
using Temporalio.Exceptions;
using Xunit;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

public class RollingUpgradeWorkflowTests
{
    [Fact]
    public void RollingUpgradeWorkflow_InitialState_IsPending()
    {
        var workflow = new RollingUpgradeWorkflow();
        var state = workflow.GetWorkflowState();

        Assert.Equal("Pending", state.Status);
        Assert.Equal(0, state.TotalHosts);
        Assert.Equal(0, state.CompletedHosts);
        Assert.False(state.IsPaused);
        Assert.False(state.Cancelled);
    }

    [Fact]
    public async Task RollingUpgradeWorkflow_PauseAndResumeSignals_UpdateStateCorrectly()
    {
        var workflow = new RollingUpgradeWorkflow();

        await workflow.PauseAsync();
        var pausedState = workflow.GetWorkflowState();
        Assert.True(pausedState.IsPaused);

        await workflow.ResumeAsync();
        var resumedState = workflow.GetWorkflowState();
        Assert.False(resumedState.IsPaused);
    }

    [Fact]
    public async Task RollingUpgradeWorkflow_CancelSignal_SetsCancelledAndReason()
    {
        var workflow = new RollingUpgradeWorkflow();

        await workflow.CancelAsync("Emergency operator stop");
        var state = workflow.GetWorkflowState();

        Assert.True(state.Cancelled);
        Assert.Equal("Cancelled", state.Status);
        Assert.Equal("Emergency operator stop", state.CancelReason);
    }

    [Fact]
    public void RollingUpgradeWorkflowModels_InputAndResult_BindCorrectly()
    {
        var batchId = Guid.NewGuid();
        var hostId1 = Guid.NewGuid();
        var hostId2 = Guid.NewGuid();

        var targets = new List<RollingHostTarget>
        {
            new(hostId1, "k8s-node-01", "k8s", "ubuntu", "k8s-node-01"),
            new(hostId2, "k8s-node-02", "k8s", "ubuntu", "k8s-node-02"),
        };

        var input = new RollingUpgradeWorkflowInput(
            BatchId: batchId,
            TargetHosts: targets,
            MaxParallelism: 1,
            FailureStrategy: "StopOnFirstFailure",
            RequireApprovalBeforeReboot: true,
            RequireApprovalBetweenHosts: false,
            AlwaysReboot: true,
            ProbeUrls: new List<string> { "http://127.0.0.1:8080/healthz" },
            SnapshotPrefix: "test-snap",
            InitiatedBy: "TestOperator"
        );

        Assert.Equal(batchId, input.BatchId);
        Assert.Equal(2, input.TargetHosts.Count);
        Assert.Equal(1, input.MaxParallelism);
        Assert.Equal("StopOnFirstFailure", input.FailureStrategy);
        Assert.True(input.RequireApprovalBeforeReboot);
        Assert.True(input.AlwaysReboot);
        Assert.Single(input.ProbeUrls!);

        var result = new RollingUpgradeWorkflowResult(
            Success: true,
            Status: "Completed",
            TotalHosts: 2,
            CompletedHosts: 2,
            FailedHosts: 0
        );

        Assert.True(result.Success);
        Assert.Equal("Completed", result.Status);
        Assert.Equal(2, result.CompletedHosts);
    }

    [Fact]
    public void RollingHostProgress_PropertiesTrackCorrectly()
    {
        var hostId = Guid.NewGuid();
        var progress = new RollingHostProgress
        {
            HostId = hostId,
            Hostname = "pve-node-01",
            Status = "Running",
            ChildWorkflowId = $"host-upgrade-{hostId}",
            CurrentStep = "Preflight Checks",
            StartedAt = DateTimeOffset.UtcNow
        };

        Assert.Equal("Running", progress.Status);
        Assert.Equal("Preflight Checks", progress.CurrentStep);
        Assert.NotNull(progress.StartedAt);
        Assert.Null(progress.CompletedAt);
        Assert.Null(progress.ErrorMessage);
    }

    [Fact]
    public void SortTargetsOrchestratorLast_MovesActiveOrchestratorNodeToEnd()
    {
        var target1 = new RollingHostTarget(Guid.NewGuid(), "node-1", "k8s", "ubuntu", "node-1");
        var target2 = new RollingHostTarget(Guid.NewGuid(), "node-2", "k8s", "ubuntu", "node-2");
        var target3 = new RollingHostTarget(Guid.NewGuid(), "node-3", "k8s", "ubuntu", "node-3");

        var targets = new List<RollingHostTarget> { target1, target2, target3 };

        // Active orchestrator is on node-1
        var sorted = RollingUpgradeWorkflow.SortTargetsOrchestratorLast(targets, "node-1");

        Assert.Equal(3, sorted.Count);
        Assert.Equal("node-2", sorted[0].Hostname);
        Assert.Equal("node-3", sorted[1].Hostname);
        Assert.Equal("node-1", sorted[2].Hostname);
    }

    [Fact]
    public void SortTargetsOrchestratorLast_LeavesOrderUnchanged_WhenActiveNodeNotInList()
    {
        var target1 = new RollingHostTarget(Guid.NewGuid(), "node-1", "k8s", "ubuntu", "node-1");
        var target2 = new RollingHostTarget(Guid.NewGuid(), "node-2", "k8s", "ubuntu", "node-2");

        var targets = new List<RollingHostTarget> { target1, target2 };

        var sorted = RollingUpgradeWorkflow.SortTargetsOrchestratorLast(targets, "external-node");

        Assert.Equal("node-1", sorted[0].Hostname);
        Assert.Equal("node-2", sorted[1].Hostname);
    }

    [Fact]
    public void SelectNextBatch_RunsTier1WorkersInParallel_AndExcludesControlPlaneAndCriticalInfra()
    {
        var w1 = new RollingHostTarget(Guid.NewGuid(), "worker-1", "k8s", "ubuntu", "worker-1");
        var w2 = new RollingHostTarget(Guid.NewGuid(), "worker-2", "k8s", "ubuntu", "worker-2");
        var w3 = new RollingHostTarget(Guid.NewGuid(), "worker-3", "k8s", "ubuntu", "worker-3");
        var cp1 = new RollingHostTarget(Guid.NewGuid(), "cp-1", "k8s", "ubuntu", "cp-1");
        var infra1 = new RollingHostTarget(Guid.NewGuid(), "infra-1", "k8s", "ubuntu", "infra-1");
        var orch = new RollingHostTarget(Guid.NewGuid(), "orch-1", "k8s", "ubuntu", "orch-1");

        var remaining = new List<RollingHostTarget> { cp1, infra1, w1, orch, w2, w3 };
        var topology = new List<K8sNodeTopologyInfo>
        {
            new("worker-1", IsControlPlane: false, IsReady: true, Unschedulable: false, new()),
            new("worker-2", IsControlPlane: false, IsReady: true, Unschedulable: false, new()),
            new("worker-3", IsControlPlane: false, IsReady: true, Unschedulable: false, new()),
            new("cp-1", IsControlPlane: true, IsReady: true, Unschedulable: false, new()),
            new("infra-1", IsControlPlane: false, IsReady: true, Unschedulable: false, new()
            {
                new K8sCriticalWorkloadRef("temporal", "Deployment", "temporal-frontend", "temporal-frontend-abc")
            }),
            new("orch-1", IsControlPlane: false, IsReady: true, Unschedulable: false, new())
        };

        var batch1 = RollingUpgradeWorkflow.SelectNextBatch(remaining, maxParallelism: 2, topology, "orch-1");
        Assert.Equal(2, batch1.Count);
        Assert.Equal("worker-1", batch1[0].Hostname);
        Assert.Equal("worker-2", batch1[1].Hostname);

        foreach (var item in batch1) remaining.Remove(item);

        var batch2 = RollingUpgradeWorkflow.SelectNextBatch(remaining, maxParallelism: 2, topology, "orch-1");
        Assert.Single(batch2);
        Assert.Equal("worker-3", batch2[0].Hostname);
    }

    [Fact]
    public void SelectNextBatch_SerializesControlPlaneEtcdNodes_EvenWhenMaxParallelismIsHigh()
    {
        var cp1 = new RollingHostTarget(Guid.NewGuid(), "cp-1", "k8s", "ubuntu", "cp-1");
        var cp2 = new RollingHostTarget(Guid.NewGuid(), "cp-2", "k8s", "ubuntu", "cp-2");
        var cp3 = new RollingHostTarget(Guid.NewGuid(), "cp-3", "k8s", "ubuntu", "cp-3");

        var remaining = new List<RollingHostTarget> { cp1, cp2, cp3 };
        var topology = new List<K8sNodeTopologyInfo>
        {
            new("cp-1", IsControlPlane: true, IsReady: true, Unschedulable: false, new()),
            new("cp-2", IsControlPlane: true, IsReady: true, Unschedulable: false, new()),
            new("cp-3", IsControlPlane: true, IsReady: true, Unschedulable: false, new())
        };

        var order = new List<string>();
        while (remaining.Count > 0)
        {
            var batch = RollingUpgradeWorkflow.SelectNextBatch(remaining, maxParallelism: 3, topology, null);
            Assert.Single(batch);
            order.Add(batch[0].Hostname);
            remaining.Remove(batch[0]);
        }

        Assert.Equal(new[] { "cp-1", "cp-2", "cp-3" }, order);
    }

    [Fact]
    public void SelectNextBatch_SerializesCriticalInfraNodes_AndRunsActiveOrchestratorLast()
    {
        var infraIngress = new RollingHostTarget(Guid.NewGuid(), "node-ingress", "k8s", "ubuntu", "node-ingress");
        var infraTemporal = new RollingHostTarget(Guid.NewGuid(), "node-temporal", "k8s", "ubuntu", "node-temporal");
        var infraRedis = new RollingHostTarget(Guid.NewGuid(), "node-redis", "k8s", "ubuntu", "node-redis");
        var infraApi = new RollingHostTarget(Guid.NewGuid(), "node-api", "k8s", "ubuntu", "node-api");
        var orch = new RollingHostTarget(Guid.NewGuid(), "node-orch", "k8s", "ubuntu", "node-orch");

        var remaining = new List<RollingHostTarget> { orch, infraIngress, infraTemporal, infraRedis, infraApi };
        var topology = new List<K8sNodeTopologyInfo>
        {
            new("node-ingress", false, true, false, new() { new("ingress-nginx", "Deployment", "ingress-nginx-controller", "ingress-nginx-1") }),
            new("node-temporal", false, true, false, new() { new("temporal", "Deployment", "temporal-server", "temporal-1") }),
            new("node-redis", false, true, false, new() { new("controlplane", "StatefulSet", "redis-master", "redis-master-0") }),
            new("node-api", false, true, false, new() { new("controlplane", "Deployment", "controlplane-api", "controlplane-api-1") }),
            new("node-orch", false, true, false, new() { new("controlplane", "Deployment", "controlplane-api", "controlplane-api-2") })
        };

        var order = new List<string>();
        while (remaining.Count > 0)
        {
            var batch = RollingUpgradeWorkflow.SelectNextBatch(remaining, maxParallelism: 4, topology, "node-orch");
            Assert.Single(batch);
            order.Add(batch[0].Hostname);
            remaining.Remove(batch[0]);
        }

        Assert.Equal(new[] { "node-ingress", "node-temporal", "node-redis", "node-api", "node-orch" }, order);
    }

    [Fact]
    public void SelectNextBatch_DynamicallyPromotesRemainingNodeToTier3_WhenCriticalWorkloadMigratesOntoIt()
    {
        var nodeA = new RollingHostTarget(Guid.NewGuid(), "node-a", "k8s", "ubuntu", "node-a");
        var nodeB = new RollingHostTarget(Guid.NewGuid(), "node-b", "k8s", "ubuntu", "node-b");
        var nodeC = new RollingHostTarget(Guid.NewGuid(), "node-c", "k8s", "ubuntu", "node-c");

        var remaining = new List<RollingHostTarget> { nodeA, nodeB, nodeC };

        // Wave 1 topology: node-a holds temporal (Tier 3), node-b and node-c are standard workers (Tier 1)
        // Suppose node-a is already drained or let's simulate: node-a holds temporal, node-b & node-c are workers.
        // First wave picks node-b & node-c if maxParallelism=2; instead test starting with node-a (temporal) and node-b, node-c both initially Tier 2 control-plane, OR
        // test after wave 1 finishes node-a (temporal) and temporal reschedules onto node-b while node-c is still a worker:
        var wave1Topology = new List<K8sNodeTopologyInfo>
        {
            new("node-a", false, true, false, new() { new("temporal", "Deployment", "temporal", "temporal-1") }),
            new("node-b", false, true, false, new()),
            new("node-c", false, true, false, new())
        };

        // Initially node-b and node-c are Tier 1, so with maxParallelism=1 node-b goes first;
        // or test migration directly: node-a completed, now node-b and node-c remain, and temporal moved onto node-b!
        remaining.Remove(nodeA);

        var wave2Topology = new List<K8sNodeTopologyInfo>
        {
            new("node-b", false, true, false, new() { new("temporal", "Deployment", "temporal", "temporal-2") }),
            new("node-c", false, true, false, new())
        };

        // Even with maxParallelism=2, node-b is now Tier 3 (critical infra), so ONLY node-c (Tier 1) runs first, then node-b runs alone!
        var batch2 = RollingUpgradeWorkflow.SelectNextBatch(remaining, maxParallelism: 2, wave2Topology, null);
        Assert.Single(batch2);
        Assert.Equal("node-c", batch2[0].Hostname);
        remaining.Remove(batch2[0]);

        var batch3 = RollingUpgradeWorkflow.SelectNextBatch(remaining, maxParallelism: 2, wave2Topology, null);
        Assert.Single(batch3);
        Assert.Equal("node-b", batch3[0].Hostname);
    }

    [Fact]
    public async Task BatchEndpoints_ExpiredMissingWorkflow_MarksExpiredInsteadOfPending_AndTerminateAllAndPurgeCleanUp()
    {
        var tempDb = Path.Combine(Path.GetTempPath(), $"cp-batch-test-{Guid.NewGuid():N}.db");
        try
        {
            var expiredBatchId = Guid.NewGuid().ToString();
            var stuckBatchId = Guid.NewGuid().ToString();
            var hostId = Guid.NewGuid();

            var fakeClient = FakeTemporalClientProxy.Create(out var proxyState);
            proxyState.NotFoundWorkflowIds.Add($"rolling-upgrade-{expiredBatchId}");
            proxyState.RunningWorkflowIds.Add($"rolling-upgrade-{stuckBatchId}");

            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Temporal:Enabled", "false");
        builder.UseSetting("ConnectionStrings:ControlPlaneDatabase", SharedTestPostgres.CreateDatabase().ConnectionString);
                builder.UseSetting("Temporal:Enabled", "false");
                builder.UseSetting("ControlPlane:ApiKey", "test-key");
                builder.UseSetting("ConnectionStrings:PostgresDatabase", "");
                builder.UseEnvironment("Development");
                builder.ConfigureServices(services =>
                {
                    var dbDesc = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<ControlPlaneDbContext>));
                    if (dbDesc != null)
                    {
                        services.Remove(dbDesc);
                    }
                    services.AddDbContext<ControlPlaneDbContext>(options =>
                    {
                        options.UseNpgsql(SharedTestPostgres.CreateDatabase().ConnectionString)
                            .UseSnakeCaseNamingConvention();
                    });
                    services.RemoveAll<ITemporalClient>();
                    services.AddSingleton(fakeClient);
                });
            });

            // Seed two legacy rolling_batch:* rows (without LastKnownStatus) and an active UpdateJob
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
                await db.Database.EnsureCreatedAsync();

                db.Hosts.Add(new HostEntity
                {
                    Id = hostId,
                    Hostname = "kube-host-01",
                    IpAddress = "192.168.50.10"
                });

                db.SystemSettings.Add(new SystemSetting
                {
                    Key = $"rolling_batch:{expiredBatchId}",
                    ValueJson = JsonSerializer.Serialize(new StoredRollingBatch(
                        expiredBatchId,
                        $"rolling-upgrade-{expiredBatchId}",
                        new List<string> { hostId.ToString() },
                        new List<string> { "kube-host-01" },
                        1,
                        "StopOnFirstFailure",
                        "Operator",
                        DateTimeOffset.UtcNow.AddDays(-2)
                    )),
                    UpdatedAt = DateTimeOffset.UtcNow.AddDays(-2)
                });

                db.SystemSettings.Add(new SystemSetting
                {
                    Key = $"rolling_batch:{stuckBatchId}",
                    ValueJson = JsonSerializer.Serialize(new StoredRollingBatch(
                        stuckBatchId,
                        $"rolling-upgrade-{stuckBatchId}",
                        new List<string> { hostId.ToString() },
                        new List<string> { "kube-host-01" },
                        1,
                        "StopOnFirstFailure",
                        "Operator",
                        DateTimeOffset.UtcNow.AddMinutes(-30)
                    )),
                    UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-30)
                });

                db.UpdateJobs.Add(new UpdateJob
                {
                    Id = Guid.NewGuid(),
                    TargetHostId = hostId,
                    PipelineId = "temporal-host-upgrade",
                    InitiatedBy = "RollingUpgradeWorkflow",
                    Status = "Running",
                    StartedAt = DateTimeOffset.UtcNow.AddMinutes(-29)
                });

                await db.SaveChangesAsync();
            }

            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-ControlPlane-Key", "test-key");

            // 1. GET /batch should mark missing Temporal workflow as "Expired" (NOT "Pending") and running one as "Running"
            var batches = await client.GetFromJsonAsync<List<RollingBatchSummaryDto>>("/api/v1/orchestration/temporal/batch");
            Assert.NotNull(batches);
            Assert.Equal(2, batches!.Count);

            var expiredDto = batches.Single(b => b.BatchId == expiredBatchId);
            Assert.Equal("Expired", expiredDto.Status);

            var stuckDto = batches.Single(b => b.BatchId == stuckBatchId);
            Assert.Equal("Running", stuckDto.Status);

            // 2. POST /batch/terminate-all should force-terminate stuck parent & child workflows and cancel active UpdateJob
            var terminateResp = await client.PostAsJsonAsync("/api/v1/orchestration/temporal/batch/terminate-all", new { reason = "Cleanup stuck" });
            Assert.Equal(HttpStatusCode.OK, terminateResp.StatusCode);

            Assert.Contains($"rolling-upgrade-{stuckBatchId}", proxyState.TerminatedWorkflowIds);
            Assert.Contains($"host-upgrade-{hostId}-{stuckBatchId}", proxyState.TerminatedWorkflowIds);

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
                var jobs = await db.UpdateJobs.Where(j => j.TargetHostId == hostId).ToListAsync();
                Assert.All(jobs, j => Assert.Equal("Cancelled", j.Status));
            }

            // 3. GET /batch/active should now be null
            var activeResp = await client.GetAsync("/api/v1/orchestration/temporal/batch/active");
            Assert.Equal(HttpStatusCode.OK, activeResp.StatusCode);
            var activeBody = await activeResp.Content.ReadAsStringAsync();
            Assert.True(string.IsNullOrWhiteSpace(activeBody) || activeBody.Trim() == "null");

            // 4. POST /batch/purge should clear all terminal/expired batches
            var purgeResp = await client.PostAsync("/api/v1/orchestration/temporal/batch/purge", null);
            Assert.Equal(HttpStatusCode.OK, purgeResp.StatusCode);

            var afterPurge = await client.GetFromJsonAsync<List<RollingBatchSummaryDto>>("/api/v1/orchestration/temporal/batch");
            Assert.NotNull(afterPurge);
            Assert.Empty(afterPurge!);
        }
        finally
        {
            if (File.Exists(tempDb))
            {
                try { File.Delete(tempDb); } catch { }
            }
        }
    }

    private class FakeTemporalClientProxy : DispatchProxy
    {
        private FakeOutboundInterceptor _interceptor = null!;
        public HashSet<string> NotFoundWorkflowIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> RunningWorkflowIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> TerminatedWorkflowIds { get; } = new();

        public static ITemporalClient Create(out FakeTemporalClientProxy state)
        {
            var proxy = Create<ITemporalClient, FakeTemporalClientProxy>();
            state = (FakeTemporalClientProxy)(object)proxy;
            state._interceptor = new FakeOutboundInterceptor(state);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod?.Name ?? "";
            if (name == "get_OutboundInterceptor")
            {
                return _interceptor;
            }

            if (name == nameof(ITemporalClient.GetWorkflowHandle) && args?.Length >= 1)
            {
                var workflowId = args[0]?.ToString() ?? "";
                var returnType = targetMethod!.ReturnType;
                return Activator.CreateInstance(
                    returnType,
                    (ITemporalClient)(object)this,
                    workflowId,
                    null,
                    null,
                    null)!;
            }

            if (name == nameof(ITemporalClient.ListWorkflowsAsync))
            {
                return EmptyAsyncEnumerable();
            }

            throw new NotSupportedException($"Unexpected ITemporalClient call: {name}");
        }

        private static async IAsyncEnumerable<WorkflowExecution> EmptyAsyncEnumerable()
        {
            await Task.CompletedTask;
            yield break;
        }

        private class FakeOutboundInterceptor : ClientOutboundInterceptor
        {
            private readonly FakeTemporalClientProxy _owner;

            public FakeOutboundInterceptor(FakeTemporalClientProxy owner)
                : base(null!)
            {
                _owner = owner;
            }

            public override async Task<WorkflowExecutionDescription> DescribeWorkflowAsync(DescribeWorkflowInput input)
            {
                if (_owner.NotFoundWorkflowIds.Contains(input.Id))
                {
                    throw new RpcException(RpcException.StatusCode.NotFound, "Workflow not found", Array.Empty<byte>());
                }

                var raw = new Temporalio.Api.WorkflowService.V1.DescribeWorkflowExecutionResponse
                {
                    WorkflowExecutionInfo = new Temporalio.Api.Workflow.V1.WorkflowExecutionInfo
                    {
                        Execution = new Temporalio.Api.Common.V1.WorkflowExecution
                        {
                            WorkflowId = input.Id,
                            RunId = "run-1"
                        },
                        Status = _owner.RunningWorkflowIds.Contains(input.Id)
                            ? Temporalio.Api.Enums.V1.WorkflowExecutionStatus.Running
                            : Temporalio.Api.Enums.V1.WorkflowExecutionStatus.Completed
                    }
                };
                var fromProto = typeof(WorkflowExecutionDescription).GetMethod(
                    "FromProtoAsync",
                    BindingFlags.NonPublic | BindingFlags.Static)!;
                return await (Task<WorkflowExecutionDescription>)fromProto.Invoke(
                    null,
                    new object[] { raw, Temporalio.Converters.DataConverter.Default })!;
            }

            public override Task<TResult> QueryWorkflowAsync<TResult>(QueryWorkflowInput input)
            {
                throw new RpcException(RpcException.StatusCode.FailedPrecondition, "Query unavailable", Array.Empty<byte>());
            }

            public override Task TerminateWorkflowAsync(TerminateWorkflowInput input)
            {
                _owner.TerminatedWorkflowIds.Add(input.Id);
                _owner.RunningWorkflowIds.Remove(input.Id);
                return Task.CompletedTask;
            }
        }
    }
}
