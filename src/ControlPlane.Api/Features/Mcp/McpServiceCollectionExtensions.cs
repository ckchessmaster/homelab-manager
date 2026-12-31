using System.Text.Json;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ControlPlane.Api.Features.Mcp;

public static class McpServiceCollectionExtensions
{
    public const string EnableMcpServerKey = "ENABLE_MCP_SERVER";

    /// <summary>
    /// DI key for the MCP-facing AgentTokenService registration (the
    /// requireDeliverableRotation=false bricking-guard instance). MCP tools
    /// resolve THIS key so they never mutate host credentials undeliverably.
    /// </summary>
    public const string McpTokenServiceKey = "McpAgentTokenService";

    public static bool IsMcpServerEnabled(IConfiguration configuration)
    {
        var configVal = configuration[EnableMcpServerKey];
        if (!string.IsNullOrWhiteSpace(configVal) && bool.TryParse(configVal, out var parsed))
        {
            return parsed;
        }

        var envVal = Environment.GetEnvironmentVariable(EnableMcpServerKey);
        if (!string.IsNullOrWhiteSpace(envVal) && bool.TryParse(envVal, out var envParsed))
        {
            return envParsed;
        }

        return false;
    }

    public static IServiceCollection AddControlPlaneMcpServer(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<McpAuthorizationOptions>(configuration.GetSection(McpAuthorizationOptions.SectionName));
        services.AddHttpContextAccessor();
        services.AddScoped<McpToolAuthorizationFilter>();

        // Bricking guard (review fix): the MCP-facing AgentTokenService instance
        // is a SEPARATE registration with requireDeliverableRotation=false. MCP
        // can never deliver a raw token, so every issuance through it is
        // REFUSED (UndeliverableTokenRotationException) rather than risking the
        // eviction of a host's working credential. The singleton registered by
        // AddAgentHubServices remains the DELIVERABLE instance for Admin REST
        // rotation + adoption; this keyed registration is what MCP tools resolve.
        services.AddKeyedScoped<AgentTokenService>(
            McpTokenServiceKey,
            (sp, _) => new AgentTokenService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<ILogger<AgentTokenService>>(),
                requireDeliverableRotation: false,
                sp.GetRequiredService<IOptionsMonitor<ApiKeyAuthenticationOptions>>()));

        if (!IsMcpServerEnabled(configuration))
        {
            return services;
        }

        services.AddScoped<ControlPlaneMcpTools>();

        services.AddMcpServer(options =>
        {
            options.ServerInfo = new()
            {
                Name = "ControlPlane.McpServer",
                Version = "1.0.0"
            };
        })
        .WithHttpTransport()
        .WithTools<ControlPlaneMcpTools>()
        .WithRequestFilters(filters =>
        {
            // Enforce AllowedTools / DeniedTools globally across all MCP tools (existing + cf_* + future).
            filters.AddListToolsFilter(next => async (context, cancellationToken) =>
            {
                var result = await next(context, cancellationToken);
                var opts = context.Services?.GetService<IOptions<McpAuthorizationOptions>>()?.Value;
                if (opts != null && result.Tools is { Count: > 0 })
                {
                    result.Tools = result.Tools
                        .Where(t => McpToolAuthorizationFilter.EvaluateListPolicy(opts, t.Name).Allowed)
                        .ToList();
                }

                return result;
            });

            filters.AddCallToolFilter(next => async (context, cancellationToken) =>
            {
                var toolName = context.Params?.Name;
                var opts = context.Services?.GetService<IOptions<McpAuthorizationOptions>>()?.Value;
                if (!string.IsNullOrWhiteSpace(toolName) && opts != null)
                {
                    var decision = McpToolAuthorizationFilter.EvaluateListPolicy(opts, toolName);
                    if (!decision.Allowed)
                    {
                        var caller = context.Services?.GetService<IHttpContextAccessor>()?.HttpContext?.User?.Identity?.Name ?? "unknown";
                        var logger = context.Services?.GetService<ILogger<McpToolAuthorizationFilter>>();
                        logger?.LogWarning("MCP tool '{Tool}' denied for caller '{Caller}': {Reason}", toolName, caller, decision.Reason);

                        return new CallToolResult
                        {
                            IsError = true,
                            Content =
                            [
                                new TextContentBlock
                                {
                                    Text = JsonSerializer.Serialize(new { error = "forbidden", tool = toolName, reason = decision.Reason })
                                }
                            ]
                        };
                    }
                }

                return await next(context, cancellationToken);
            });
        });

        return services;
    }

    public static IEndpointRouteBuilder MapControlPlaneMcp(this IEndpointRouteBuilder endpoints, IConfiguration configuration)
    {
        if (!IsMcpServerEnabled(configuration))
        {
            return endpoints;
        }

        endpoints.MapMcp("/mcp")
            .RequireAuthorization(AuthConstants.RequireViewer);

        return endpoints;
    }
}
