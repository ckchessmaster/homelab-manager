using ControlPlane.Api.Features.Jobs;

namespace ControlPlane.Api.Features.Agents;

public static class AgentExtensions
{
    public static IServiceCollection AddAgentHubServices(this IServiceCollection services)
    {
        services.AddSingleton<AgentConnectionManager>();
        services.AddSingleton<AgentHeartbeatHandler>();
        // Unified agent auth (Option A): single source of truth for the WS hub and
        // all agent HTTP upload endpoints, plus one-time per-host token issuance.
        services.AddSingleton<AgentAuthenticationService>();
        services.AddSingleton<AgentTokenService>();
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
