using ControlPlane.Api.Features.Orchestration.Temporal.Activities.Models;
using Temporalio.Activities;

namespace ControlPlane.Api.Features.Orchestration.Temporal.Activities;

public interface IKubernetesActivities
{
    [Activity]
    Task<KubernetesCordonResult> CordonNodeAsync(KubernetesNodeInput input);

    [Activity]
    Task<KubernetesDrainResult> DrainNodeAsync(KubernetesDrainInput input);

    [Activity]
    Task<KubernetesNodeReadyResult> AwaitNodeReadyAsync(KubernetesNodeInput input);

    [Activity]
    Task<KubernetesUncordonResult> UncordonNodeAsync(KubernetesNodeInput input);

    [Activity]
    Task<KubernetesTopologyResult> InspectClusterTopologyAsync();

    [Activity]
    Task<KubernetesCheckWorkloadsReadyResult> CheckCriticalWorkloadsReadyAsync(KubernetesCheckWorkloadsReadyInput input);
}
