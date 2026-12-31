using ControlPlane.Api.Features.Jobs;
using ControlPlane.Api.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ControlPlane.Api.Features.Agents;

public static class AgentExtensions
{
    public static IServiceCollection AddAgentHubServices(this IServiceCollection services)
    {
        services.AddSingleton<AgentConnectionManager>();
        services.AddSingleton<AgentHeartbeatHandler>();
        // Unified agent auth (Option A): single source of truth for the WS hub and
        // all agent HTTP upload endpoints, plus one-time per-host token issuance.
        // The singleton AgentTokenService is the DELIVERABLE-rotation instance
        // (Admin REST rotation + adoption): it may issue tokens whose replacement
        // secret is displayed/injected by those callers. MCP-driven rotation is
        // served by a SEPARATE requireDeliverableRotation=false instance that
        // REFUSES undeliverable issuance (bricking guard) — see ControlPlaneMcpTools.
        services.AddSingleton<AgentAuthenticationService>();
        services.AddSingleton<AgentTokenService>(sp => new AgentTokenService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILogger<AgentTokenService>>(),
            requireDeliverableRotation: true,
            sp.GetRequiredService<IOptionsMonitor<ApiKeyAuthenticationOptions>>()));
        services.AddHostedService<AgentLivenessBackgroundService>();
        services.AddHostedService<JobLogHubBridge>();
        return services;
    }

    public static IApplicationBuilder UseAgentHub(this IApplicationBuilder app)
    {
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(15)
        });
        app.UseMiddleware<AgentHubMiddleware>();
        return app;
    }
}
