using System.Reflection;
using System.Security.Claims;
using ControlPlane.Api.Features.Adapters.Cloudflare;
using ControlPlane.Api.Features.Mcp;
using ControlPlane.Api.Security;
using ModelContextProtocol.Server;
using Xunit;

namespace ControlPlane.Api.Tests;

public class CloudflareMcpTests
{
    private static ClaimsPrincipal MakeUser(string role) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "tester"), new Claim(ClaimTypes.Role, role)], "Test"));

    [Fact]
    public void ExactTwelveCloudflareMcpTools_AreRegistered()
    {
        var toolNames = typeof(ControlPlaneMcpTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .Where(n => n != null && n.StartsWith("cf_", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        var expected = new[]
        {
            "cf_create_dns_record",
            "cf_delete_dns_record",
            "cf_diff_snapshots",
            "cf_get_drift_audit",
            "cf_get_zone_status",
            "cf_list_dns_records",
            "cf_list_snapshots",
            "cf_list_zones",
            "cf_purge_cache",
            "cf_restore_snapshot",
            "cf_sync_zone_now",
            "cf_update_dns_record"
        };

        Assert.Equal(expected, toolNames);
    }

    [Fact]
    public void AuthorizationFilter_BlocksUnauthenticatedAndEnforcesRolesAndWriteGate()
    {
        var defaultOpts = new McpAuthorizationOptions { AllowCloudflareWrites = false };
        var writesOn = new McpAuthorizationOptions { AllowCloudflareWrites = true };

        Assert.False(McpToolAuthorizationFilter.Evaluate(null, defaultOpts, "cf_list_zones", AuthConstants.RoleViewer, false).Allowed);
        Assert.True(McpToolAuthorizationFilter.Evaluate(MakeUser(AuthConstants.RoleViewer), defaultOpts, "cf_list_zones", AuthConstants.RoleViewer, false).Allowed);

        // Viewer blocked from write
        Assert.False(McpToolAuthorizationFilter.Evaluate(MakeUser(AuthConstants.RoleViewer), writesOn, "cf_create_dns_record", AuthConstants.RoleOperator, true).Allowed);

        // Admin blocked when write gate is false
        Assert.False(McpToolAuthorizationFilter.Evaluate(MakeUser(AuthConstants.RoleAdmin), defaultOpts, "cf_create_dns_record", AuthConstants.RoleOperator, true).Allowed);

        // Operator allowed for create when gate is true, blocked for restore (Admin-only)
        Assert.True(McpToolAuthorizationFilter.Evaluate(MakeUser(AuthConstants.RoleOperator), writesOn, "cf_create_dns_record", AuthConstants.RoleOperator, true).Allowed);
        Assert.False(McpToolAuthorizationFilter.Evaluate(MakeUser(AuthConstants.RoleOperator), writesOn, "cf_restore_snapshot", AuthConstants.RoleAdmin, true).Allowed);

        // Admin allowed for restore when gate is true
        Assert.True(McpToolAuthorizationFilter.Evaluate(MakeUser(AuthConstants.RoleAdmin), writesOn, "cf_restore_snapshot", AuthConstants.RoleAdmin, true).Allowed);

        // Explicit AllowedTools allowlist
        var allowlistOpts = new McpAuthorizationOptions { AllowCloudflareWrites = true, AllowedTools = ["cf_list_zones"] };
        Assert.True(McpToolAuthorizationFilter.Evaluate(MakeUser(AuthConstants.RoleAdmin), allowlistOpts, "cf_list_zones", AuthConstants.RoleViewer, false).Allowed);
        Assert.False(McpToolAuthorizationFilter.Evaluate(MakeUser(AuthConstants.RoleAdmin), allowlistOpts, "cf_get_drift_audit", AuthConstants.RoleViewer, false).Allowed);
    }

    [Fact]
    public void SnapshotContentHash_IsDeterministic_AndDiffDetectsChanges()
    {
        var r1 = new CloudflareDnsRecordDto("1", "a.example.com", "A", "203.0.113.10", 1, true, true, null, null, null);
        var r2 = new CloudflareDnsRecordDto("2", "b.example.com", "A", "203.0.113.20", 300, false, true, null, null, null);

        var h1 = CloudflareService.ComputeContentHash([r1, r2], "strict");
        var h2 = CloudflareService.ComputeContentHash([r2, r1], "strict");
        Assert.Equal(h1, h2);

        var r1Modified = r1 with { Proxied = false, Content = "203.0.113.99" };
        var r3Added = new CloudflareDnsRecordDto("3", "c.example.com", "CNAME", "a.example.com", 1, true, true, null, null, null);

        var diff = CloudflareService.ComputeSnapshotDiff(
            "z1", "snap1", "snap2",
            [r1, r2],
            [r1Modified, r3Added],
            new CloudflareZoneStateDto("full", null, null, null),
            new CloudflareZoneStateDto("strict", null, null, null));

        Assert.Single(diff.Added);
        Assert.Equal("c.example.com", diff.Added[0].Name);
        Assert.Single(diff.Removed);
        Assert.Equal("b.example.com", diff.Removed[0].Name);
        Assert.Single(diff.Modified);
        Assert.Equal("a.example.com", diff.Modified[0].Name);
        Assert.Equal("full", diff.ZoneStateDiff?.SslModeBefore);
        Assert.Equal("strict", diff.ZoneStateDiff?.SslModeAfter);
    }
}
