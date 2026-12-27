using ControlPlane.Api.Features.Orchestration;
using ControlPlane.Api.Features.Orchestration.Temporal.Workflows;
using ControlPlane.Api.Features.Orchestration.Temporal.Workflows.Models;
using Xunit;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Verifies the configurable package-upgrade timeout plumbing: workflow input defaults
/// (Temporal replay safety for in-flight histories), deterministic clamping inside
/// HostUpgradeWorkflow, and forwarding from RollingUpgradeWorkflow to child workflows.
/// </summary>
public class HostUpgradeWorkflowTimeoutTests
{
    [Theory]
    [InlineData(0, 90)]     // Unset/legacy payloads fall back to the default.
    [InlineData(-1, 90)]
    [InlineData(10, 10)]   // Lower boundary.
    [InlineData(120, 120)]
    [InlineData(360, 360)] // Upper boundary.
    [InlineData(9, 10)]    // Clamped up to minimum.
    [InlineData(361, 360)] // Clamped down to maximum.
    [InlineData(9999, 360)]
    public void ResolveUpgradeTimeoutMinutes_ClampsDeterministically(int configured, int expected)
    {
        Assert.Equal(expected, HostUpgradeWorkflow.ResolveUpgradeTimeoutMinutes(configured));
    }

    [Fact]
    public void HostUpgradeWorkflowInput_DefaultsToNinetyMinutes()
    {
        // Replay safety: histories/JSON payloads serialized without the trailing field must
        // decode to the 90-minute default rather than 0 (which would mean "unset").
        var input = new HostUpgradeWorkflowInput(Guid.NewGuid(), Guid.NewGuid(), "win-tita-server");

        Assert.Equal(OrchestrationSettings.DefaultUpgradeTimeoutMinutes, input.UpgradeTimeoutMinutes);
        Assert.Equal(90, HostUpgradeWorkflow.ResolveUpgradeTimeoutMinutes(input.UpgradeTimeoutMinutes));
    }

    [Fact]
    public void RollingUpgradeWorkflowInput_DefaultsToNinetyMinutes()
    {
        var input = new RollingUpgradeWorkflowInput(Guid.NewGuid(), new List<RollingHostTarget>());

        Assert.Equal(OrchestrationSettings.DefaultUpgradeTimeoutMinutes, input.UpgradeTimeoutMinutes);
    }

    [Fact]
    public void BuildChildWorkflowInput_ForwardsTimeoutSnapshotAndIdentity()
    {
        var batchId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var childJobId = Guid.NewGuid();
        var target = new RollingHostTarget(hostId, "win-tita-server", "windows_server", "windows", "win-tita-server");
        var input = new RollingUpgradeWorkflowInput(
            batchId,
            new List<RollingHostTarget> { target },
            SnapshotPrefix: "pre-upgrade",
            UpgradeTimeoutMinutes: 120);

        var child = RollingUpgradeWorkflow.BuildChildWorkflowInput(target, input, childJobId);

        Assert.Equal(childJobId, child.JobId);
        Assert.Equal(hostId, child.HostId);
        Assert.Equal("win-tita-server", child.Hostname);
        Assert.Equal("windows", child.OsFamily);
        Assert.Equal("pre-upgrade-win-tita-server", child.SnapshotName);
        Assert.Equal("win-tita-server", child.K8sNodeName);
        Assert.Equal(120, child.UpgradeTimeoutMinutes);
    }

    [Fact]
    public void BuildChildWorkflowInput_WithoutSnapshotPrefix_FallsBackToHostnameK8sNode()
    {
        var target = new RollingHostTarget(Guid.NewGuid(), "node-a");
        var input = new RollingUpgradeWorkflowInput(Guid.NewGuid(), new List<RollingHostTarget> { target });

        var child = RollingUpgradeWorkflow.BuildChildWorkflowInput(target, input, Guid.NewGuid());

        Assert.Null(child.SnapshotName);
        Assert.Equal("node-a", child.K8sNodeName);
        Assert.Equal(90, child.UpgradeTimeoutMinutes);
    }
}