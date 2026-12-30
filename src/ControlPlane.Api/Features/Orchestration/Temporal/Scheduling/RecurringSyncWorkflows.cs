using Temporalio.Workflows;

namespace ControlPlane.Api.Features.Orchestration.Temporal.Scheduling;

/// <summary>
/// Thin Temporal workflows wrapping ControlPlane's recurring background jobs. Each workflow
/// delegates to a single scoped activity so all real work (DB, HTTP, leases) stays in the
/// activity layer. Inputs intentionally carry no secrets — schedules are visible in the
/// Temporal UI and workflow history.
/// </summary>
[Workflow]
public class CloudflareSyncWorkflow
{
    [WorkflowRun]
    public async Task<string> RunAsync()
    {
        await Workflow.ExecuteActivityAsync<ICloudflareActivities>(
            a => a.RunCloudflareSyncAsync(),
            new ActivityOptions { StartToCloseTimeout = TimeSpan.FromMinutes(30) });
        return "completed";
    }
}

[Workflow]
public class SecurityAuditWorkflow
{
    [WorkflowRun]
    public async Task<string> RunAsync()
    {
        // Reaping stale runs is the first activity step inside the scheduled scan so a
        // crashed previous run never blocks the schedule forever.
        await Workflow.ExecuteActivityAsync<ISecurityAuditActivities>(
            a => a.RunScheduledScanAsync(),
            new ActivityOptions { StartToCloseTimeout = TimeSpan.FromHours(2) });
        return "completed";
    }
}

[Workflow]
public class SnapshotRetentionWorkflow
{
    [WorkflowRun]
    public async Task<string> RunAsync()
    {
        await Workflow.ExecuteActivityAsync<ISnapshotRetentionActivities>(
            a => a.RunRetentionSweepAsync(),
            new ActivityOptions { StartToCloseTimeout = TimeSpan.FromMinutes(30) });
        return "completed";
    }
}

[Workflow]
public class AgentBinarySyncWorkflow
{
    [WorkflowRun]
    public async Task<string> RunAsync()
    {
        await Workflow.ExecuteActivityAsync<IAgentBinaryActivities>(
            a => a.RunAgentBinarySyncAsync(),
            new ActivityOptions { StartToCloseTimeout = TimeSpan.FromMinutes(30) });
        return "completed";
    }
}

[Workflow]
public class AuthentikSyncWorkflow
{
    [WorkflowRun]
    public async Task<string> RunAsync()
    {
        await Workflow.ExecuteActivityAsync<IAuthentikActivities>(
            a => a.RunAuthentikSyncAsync(),
            new ActivityOptions { StartToCloseTimeout = TimeSpan.FromMinutes(30) });
        return "completed";
    }
}