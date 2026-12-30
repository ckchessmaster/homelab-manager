using ControlPlane.Api.Features.Agents;
using Xunit;

namespace ControlPlane.Api.Tests;

public class AgentVersionComparerTests
{
    [Theory]
    [InlineData("1.17.11", "1.17.11", 0)]
    [InlineData("v1.17.11", "1.17.11", 0)]
    [InlineData("1.13.1", "1.17.11", -1)]
    [InlineData("1.17.11", "1.13.1", 1)]
    [InlineData("1.9.9", "1.10.0", -1)]
    [InlineData("1.17.15-rc.1", "1.17.15", -1)]
    [InlineData("1.17.15", "1.17.15-rc.1", 1)]
    [InlineData("1.17.15-alpha.2", "1.17.15-alpha.10", -1)]
    [InlineData("1.17.15+build.1", "1.17.15+build.2", 0)]
    // 4th segment (revision) must participate in ordering, not be discarded.
    [InlineData("1.2.3.1", "1.2.3.2", -1)]
    [InlineData("1.2.3.2", "1.2.3.1", 1)]
    [InlineData("1.2.3.10", "1.2.3.9", 1)]
    [InlineData("1.2.3", "1.2.3.0", 0)]
    [InlineData("1.2.3.1", "1.2.3", 1)]
    [InlineData("1.2.3.1-rc.1", "1.2.3.2", -1)]
    public void Compare_ReturnsExpectedOrdering(string left, string right, int expectedSign)
    {
        var result = AgentVersionComparer.Compare(left, right);
        Assert.NotNull(result);
        Assert.Equal(expectedSign, Math.Sign(result!.Value));
    }

    [Theory]
    [InlineData(null, "1.17.15")]
    [InlineData("1.17.15", "")]
    [InlineData("dev", "1.17.15")]
    [InlineData("1.2", "1.2.0")]
    public void Compare_InvalidVersion_ReturnsNull(string? left, string? right)
    {
        Assert.Null(AgentVersionComparer.Compare(left, right));
    }

    [Theory]
    [InlineData("1.17.15", "1.17.11", true)]
    [InlineData("1.13.1", "1.17.11", false)]
    [InlineData("1.17.11", "1.17.11", false)]
    [InlineData(null, "1.17.11", false)]
    [InlineData("1.17.11.2", "1.17.11.1", true)]
    [InlineData("1.17.11.1", "1.17.11.2", false)]
    public void IsStrictlyNewer_EnforcesUpgradeOnly(string? candidate, string? current, bool expected)
    {
        Assert.Equal(expected, AgentVersionComparer.IsStrictlyNewer(candidate, current));
    }

    [Theory]
    [InlineData("1.17.11", "1.13.1", false)]
    [InlineData("1.17.11", "1.17.11", false)]
    [InlineData("1.10.1", "1.17.15", true)]
    [InlineData("1.17.11", null, false)]
    [InlineData(null, "1.17.15", true)]
    [InlineData("dev", "1.17.15", false)]
    public void MassAgentUpdateService_IsAgentOutdated_NeverDowngrades(string? agentVersion, string? targetVersion, bool expected)
    {
        Assert.Equal(expected, MassAgentUpdateService.IsAgentOutdated(agentVersion, targetVersion));
    }
}
