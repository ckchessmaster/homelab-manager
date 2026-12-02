using ControlPlane.Api.Features.Orchestration.Temporal.Activities.Models;
using Temporalio.Activities;

namespace ControlPlane.Api.Features.Orchestration.Temporal.Activities;

public interface IAgentActivities
{
    [Activity]
    Task<AgentUpgradeResult> UpgradePackagesAsync(AgentUpgradeInput input);

    [Activity]
    Task<AgentStartUpgradeResult> StartPackageUpgradeAsync(AgentUpgradeInput input);

    [Activity]
    Task<AgentPollUpgradeResult> PollPackageUpgradeStatusAsync(AgentPollUpgradeInput input);

    [Activity]
    Task<AgentRebootResult> InitiateRebootAsync(AgentRebootInput input);

    [Activity]
    Task<AgentReconnectResult> AwaitReconnectionAsync(AgentReconnectInput input);

    [Activity]
    Task<AgentCheckReconnectedResult> CheckAgentReconnectedAsync(AgentCheckReconnectedInput input);
}
