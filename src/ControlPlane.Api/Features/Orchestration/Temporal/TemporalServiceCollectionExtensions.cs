using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Temporalio.Client;
using Temporalio.Extensions.Hosting;
using Temporalio.Workflows;
using ControlPlane.Api.Features.Orchestration.Temporal.Activities;
using ControlPlane.Api.Features.Orchestration.Temporal.Scheduling;
using ControlPlane.Api.Features.Orchestration.Temporal.Workflows;

namespace ControlPlane.Api.Features.Orchestration.Temporal;

public static class TemporalServiceCollectionExtensions
{
    public static IServiceCollection AddTemporalOrchestration(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var options = configuration.GetSection(TemporalOptions.SectionName).Get<TemporalOptions>() ?? new TemporalOptions();

        // Always register ITemporalScheduleService so callers can inject it safely when
        // Temporal is disabled (it becomes a structured-log no-op).
        services.AddSingleton<ITemporalScheduleService>(sp =>
            new TemporalScheduleService(
                sp.GetService<ITemporalClient>(),
                sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<TemporalOptions>>(),
                sp.GetRequiredService<ILogger<TemporalScheduleService>>()));

        if (!options.Enabled)
        {
            return services;
        }

        // Fall back to common environment variables if not bound via section
        if (string.IsNullOrWhiteSpace(options.Auth.ClientSecret))
        {
            options.Auth.ClientSecret = configuration["Temporal__Auth__ClientSecret"]
                ?? configuration["client-secret"]
                ?? configuration["clientSecret"]
                ?? configuration["client_secret"]
                ?? configuration["temporal-client-secret"]
                ?? configuration["TEMPORAL_CLIENT_SECRET"]
                ?? configuration["TEMPORAL_AUTH_CLIENT_SECRET"]
                ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(options.Auth.ClientId))
        {
            options.Auth.ClientId = configuration["Temporal__Auth__ClientId"]
                ?? configuration["client-id"]
                ?? configuration["clientId"]
                ?? configuration["temporal-client-id"]
                ?? configuration["TEMPORAL_CLIENT_ID"]
                ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(options.Auth.TokenUrl))
        {
            options.Auth.TokenUrl = configuration["Temporal__Auth__TokenUrl"]
                ?? configuration["token-url"]
                ?? configuration["tokenUrl"]
                ?? configuration["temporal-token-url"]
                ?? configuration["TEMPORAL_TOKEN_URL"]
                ?? string.Empty;
        }

        options.Auth.ClientId = (options.Auth.ClientId ?? string.Empty).Trim();
        options.Auth.ClientSecret = (options.Auth.ClientSecret ?? string.Empty).Trim();
        options.Auth.TokenUrl = (options.Auth.TokenUrl ?? string.Empty).Trim();

        services.Configure<TemporalOptions>(opts =>
        {
            configuration.GetSection(TemporalOptions.SectionName).Bind(opts);
            if (string.IsNullOrWhiteSpace(opts.Auth.ClientSecret))
            {
                opts.Auth.ClientSecret = options.Auth.ClientSecret;
            }
            if (string.IsNullOrWhiteSpace(opts.Auth.ClientId))
            {
                opts.Auth.ClientId = options.Auth.ClientId;
            }
            if (string.IsNullOrWhiteSpace(opts.Auth.TokenUrl))
            {
                opts.Auth.TokenUrl = options.Auth.TokenUrl;
            }

            opts.Auth.ClientId = (opts.Auth.ClientId ?? string.Empty).Trim();
            opts.Auth.ClientSecret = (opts.Auth.ClientSecret ?? string.Empty).Trim();
            opts.Auth.TokenUrl = (opts.Auth.TokenUrl ?? string.Empty).Trim();
        });

        var targetHost = options.Endpoint;
        if (string.IsNullOrWhiteSpace(targetHost))
        {
            targetHost = "localhost:7233";
        }
        // Normalize if targetHost contains protocol
        if (targetHost.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            targetHost = targetHost["http://".Length..];
        }
        else if (targetHost.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            targetHost = targetHost["https://".Length..];
        }

        services.AddSingleton<IWorkflowLogEmitter, WorkflowLogEmitter>();
        services.AddScoped<IPreflightActivities, PreflightActivities>();
        services.AddScoped<IProxmoxActivities, ProxmoxActivities>();
        services.AddScoped<IKubernetesActivities, KubernetesActivities>();
        services.AddScoped<IAgentActivities, AgentActivities>();
        services.AddScoped<IHealthProbeActivities, HealthProbeActivities>();
        services.AddScoped<IUpdateJobActivities, UpdateJobActivities>();
        services.AddScoped<IWindowsLicenseActivities, WindowsLicenseActivities>();
        services.AddScoped<ICloudflareActivities, CloudflareActivities>();
        services.AddScoped<ISecurityAuditActivities, SecurityAuditActivities>();
        services.AddScoped<ISnapshotRetentionActivities, SnapshotRetentionActivities>();
        services.AddScoped<IAgentBinaryActivities, AgentBinaryActivities>();
        services.AddScoped<IAuthentikActivities, AuthentikActivities>();

        // Register OAuth2 M2M Auth services if enabled
        if (options.Auth.Enabled)
        {
            services.AddHttpClient<ControlPlane.Api.Features.Orchestration.Temporal.Auth.ITemporalTokenProvider, ControlPlane.Api.Features.Orchestration.Temporal.Auth.TemporalOAuth2TokenProvider>();
            services.AddHostedService<ControlPlane.Api.Features.Orchestration.Temporal.Auth.TemporalTokenRefreshService>();
        }

        services.AddTemporalClient(clientOptions =>
        {
            clientOptions.TargetHost = targetHost;
            clientOptions.Namespace = options.Namespace;
        });

        services.AddHostedService<TemporalStartupDiagnosticsService>();

        services.AddHostedTemporalWorker(options.TaskQueue)
            .AddWorkflow<Workflows.HostUpgradeWorkflow>()
            .AddWorkflow<Workflows.RollingUpgradeWorkflow>()
            .AddWorkflow<Workflows.WindowsLicenseRearmWorkflow>()
            .AddWorkflow<SystemPingWorkflow>()
            .AddWorkflow<CloudflareSyncWorkflow>()
            .AddWorkflow<SecurityAuditWorkflow>()
            .AddWorkflow<SnapshotRetentionWorkflow>()
            .AddWorkflow<AgentBinarySyncWorkflow>()
            .AddWorkflow<AuthentikSyncWorkflow>()
            .AddScopedActivities<Activities.PreflightActivities>()
            .AddScopedActivities<Activities.ProxmoxActivities>()
            .AddScopedActivities<Activities.KubernetesActivities>()
            .AddScopedActivities<Activities.AgentActivities>()
            .AddScopedActivities<Activities.HealthProbeActivities>()
            .AddScopedActivities<Activities.UpdateJobActivities>()
            .AddScopedActivities<Activities.WindowsLicenseActivities>()
            .AddScopedActivities<CloudflareActivities>()
            .AddScopedActivities<SecurityAuditActivities>()
            .AddScopedActivities<SnapshotRetentionActivities>()
            .AddScopedActivities<AgentBinaryActivities>()
            .AddScopedActivities<AuthentikActivities>();

        services.AddHostedService<TemporalScheduleReconciler>();

        services.AddHealthChecks().AddCheck<TemporalHealthCheck>("temporal", tags: ["dependencies"]);

        // Orphaned workflow reconciliation: fails DB jobs whose Temporal workflow vanished
        // (retention expiry / failed start) so hosts are never permanently blocked by 409s.
        services.AddScoped<TemporalJobReconciler>();
        services.AddHostedService<TemporalOrphanReconciliationWorker>();

        return services;
    }
}

[Workflow]
public class SystemPingWorkflow
{
    [WorkflowRun]
    public Task<string> RunAsync() => Task.FromResult("pong");
}
