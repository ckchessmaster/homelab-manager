using System.Text.Json;
using ControlPlane.Api.Security;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ControlPlane.Api.Features.Mcp;

public static class McpServiceCollectionExtensions
{
    public const string EnableMcpServerKey = "ENABLE_MCP_SERVER";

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
