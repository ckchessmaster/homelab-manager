using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using ControlPlane.Api.Features.Adapters.Cloudflare;
using ControlPlane.Api.Features.Mcp;
using ControlPlane.Api.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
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
    public void EvaluateListPolicy_AppliesToNonCloudflareTools_AndDeniedWinsOverAllowed()
    {
        var opts = new McpAuthorizationOptions
        {
            AllowedTools = ["list_hosts", "reboot_host", "cf_list_zones"],
            DeniedTools = [" reboot_host "]
        };

        Assert.True(McpToolAuthorizationFilter.EvaluateListPolicy(opts, "list_hosts").Allowed);
        Assert.True(McpToolAuthorizationFilter.EvaluateListPolicy(opts, "cf_list_zones").Allowed);
        Assert.False(McpToolAuthorizationFilter.EvaluateListPolicy(opts, "reboot_host").Allowed);
        Assert.False(McpToolAuthorizationFilter.EvaluateListPolicy(opts, "power_cycle_uni_fi_port").Allowed);
    }

    [Fact]
    public async Task McpServerRequestFilters_EnforceAllowAndDenyListsOnAllTools()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ENABLE_MCP_SERVER"] = "true",
                ["ControlPlane:Mcp:AllowedTools:0"] = "list_hosts",
                ["ControlPlane:Mcp:AllowedTools:1"] = "reboot_host",
                ["ControlPlane:Mcp:DeniedTools:0"] = "reboot_host"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControlPlaneMcpServer(config);
        await using var sp = services.BuildServiceProvider();

        var mcpOpts = sp.GetRequiredService<IOptions<McpServerOptions>>().Value;
        Assert.NotEmpty(mcpOpts.Filters.Request.ListToolsFilters);
        Assert.NotEmpty(mcpOpts.Filters.Request.CallToolFilters);

        await using var server = McpServer.Create(
            new StreamServerTransport(Stream.Null, Stream.Null),
            mcpOpts,
            serviceProvider: sp);

        // Verify ListTools filter hides denied and non-allowlisted tools (including non-cf_* tools)
        var listHandler = mcpOpts.Filters.Request.ListToolsFilters[0]((_, _) =>
            ValueTask.FromResult(new ListToolsResult
            {
                Tools =
                [
                    new Tool { Name = "list_hosts" },
                    new Tool { Name = "reboot_host" },
                    new Tool { Name = "power_cycle_uni_fi_port" }
                ]
            }));

        var listCtx = new RequestContext<ListToolsRequestParams>(server, new JsonRpcRequest { Method = "tools/list" }, new ListToolsRequestParams()) { Services = sp };
        var filteredList = await listHandler(listCtx, CancellationToken.None);
        Assert.Equal(["list_hosts"], filteredList.Tools.Select(t => t.Name).ToArray());

        // Verify CallTool filter blocks denied and non-allowlisted non-cf_* tools without calling next
        var invokedTools = new List<string>();
        var callHandler = mcpOpts.Filters.Request.CallToolFilters[0]((ctx, _) =>
        {
            invokedTools.Add(ctx.Params!.Name);
            return ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = "ok" }] });
        });

        var deniedCtx = new RequestContext<CallToolRequestParams>(server, new JsonRpcRequest { Method = "tools/call" }, new CallToolRequestParams { Name = "reboot_host" }) { Services = sp };
        var deniedRes = await callHandler(deniedCtx, CancellationToken.None);
        Assert.True(deniedRes.IsError);
        var deniedText = Assert.IsType<TextContentBlock>(Assert.Single(deniedRes.Content)).Text;
        using (var doc = JsonDocument.Parse(deniedText))
        {
            Assert.Equal("forbidden", doc.RootElement.GetProperty("error").GetString());
            Assert.Equal("reboot_host", doc.RootElement.GetProperty("tool").GetString());
        }

        var unlistedCtx = new RequestContext<CallToolRequestParams>(server, new JsonRpcRequest { Method = "tools/call" }, new CallToolRequestParams { Name = "power_cycle_uni_fi_port" }) { Services = sp };
        var unlistedRes = await callHandler(unlistedCtx, CancellationToken.None);
        Assert.True(unlistedRes.IsError);

        var allowedCtx = new RequestContext<CallToolRequestParams>(server, new JsonRpcRequest { Method = "tools/call" }, new CallToolRequestParams { Name = "list_hosts" }) { Services = sp };
        var allowedRes = await callHandler(allowedCtx, CancellationToken.None);
        Assert.NotEqual(true, allowedRes.IsError);
        Assert.Equal(["list_hosts"], invokedTools);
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

    [Fact]
    public void SnapshotDiff_TransitionsBetweenSingleAndMultiValueRecordSets_WithoutChurn()
    {
        var existing = new CloudflareDnsRecordDto("id-existing", "app.example.com", "A", "203.0.113.10", 1, false, true, null, null, null);
        // Sorts lexicographically BEFORE 203.0.113.10 to verify index shifts don't churn unchanged records.
        var earlierIp = new CloudflareDnsRecordDto("id-earlier", "app.example.com", "A", "198.51.100.1", 1, false, true, null, null, null);

        // 1 -> 2 records: only the new record is Added
        var addDiff = CloudflareService.ComputeSnapshotDiff("z1", "single", "multi", [existing], [earlierIp, existing], null, null);
        Assert.Single(addDiff.Added);
        Assert.Equal("198.51.100.1", addDiff.Added[0].After?.Content);
        Assert.Empty(addDiff.Removed);
        Assert.Empty(addDiff.Modified);

        // 2 -> 1 records: only the removed record is Removed
        var removeDiff = CloudflareService.ComputeSnapshotDiff("z1", "multi", "single", [earlierIp, existing], [existing], null, null);
        Assert.Empty(removeDiff.Added);
        Assert.Single(removeDiff.Removed);
        Assert.Equal("198.51.100.1", removeDiff.Removed[0].Before?.Content);
        Assert.Empty(removeDiff.Modified);

        // Same content with recreated ID: unchanged record is still matched by (content, priority)
        var recreatedExisting = existing with { Id = "id-recreated" };
        var idChangeDiff = CloudflareService.ComputeSnapshotDiff("z1", "single", "multi-new-id", [existing], [earlierIp, recreatedExisting], null, null);
        Assert.Single(idChangeDiff.Added);
        Assert.Equal("198.51.100.1", idChangeDiff.Added[0].After?.Content);
        Assert.Empty(idChangeDiff.Removed);
        Assert.Empty(idChangeDiff.Modified);

        // Editing TTL on existing record while adding an earlier-sorting sibling reports only the TTL edit + the add
        var editedExisting = existing with { Ttl = 300 };
        var editAndAddDiff = CloudflareService.ComputeSnapshotDiff("z1", "single", "multi-edit", [existing], [earlierIp, editedExisting], null, null);
        Assert.Single(editAndAddDiff.Added);
        Assert.Equal("198.51.100.1", editAndAddDiff.Added[0].After?.Content);
        Assert.Empty(editAndAddDiff.Removed);
        var mod = Assert.Single(editAndAddDiff.Modified);
        Assert.Equal("id-existing", mod.RecordId);
        Assert.Contains(mod.Changes, c => c.Field == "ttl" && c.Before == "1" && c.After == "300");
    }
}
