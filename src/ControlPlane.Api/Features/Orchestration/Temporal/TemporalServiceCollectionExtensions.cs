using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Temporalio.Client;
using Temporalio.Extensions.Hosting;
using Temporalio.Workflows;
using ControlPlane.Api.Features.Orchestration.Temporal.Activities;
using ControlPlane.Api.Features.Orchestration.Temporal.Auth;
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

        var clientSecretResult = ResolveAuthSetting(
            configuration,
            "Temporal:Auth:ClientSecret",
            options.Auth.ClientSecret,
            "Temporal__Auth__ClientSecret",
            "temporal-client-secret",
            "TEMPORAL_CLIENT_SECRET",
            "TEMPORAL_AUTH_CLIENT_SECRET");

        var clientIdResult = ResolveAuthSetting(
            configuration,
            "Temporal:Auth:ClientId",
            options.Auth.ClientId,
            "Temporal__Auth__ClientId",
            "temporal-client-id",
            "TEMPORAL_CLIENT_ID");

        var tokenUrlResult = ResolveAuthSetting(
            configuration,
            "Temporal:Auth:TokenUrl",
            options.Auth.TokenUrl,
            "Temporal__Auth__TokenUrl",
            "temporal-token-url",
            "TEMPORAL_TOKEN_URL");

        options.Auth.ClientSecret = clientSecretResult.Value;
        options.Auth.ClientId = clientIdResult.Value;
        options.Auth.TokenUrl = tokenUrlResult.Value;

        var authDiagnostics = new TemporalAuthConfigDiagnostics(
            TokenUrlSourceKey: tokenUrlResult.SourceKey,
            TokenUrlUsedFallback: tokenUrlResult.UsedFallback,
            ClientIdSourceKey: clientIdResult.SourceKey,
            ClientIdUsedFallback: clientIdResult.UsedFallback,
            ClientSecretSourceKey: clientSecretResult.SourceKey,
            ClientSecretUsedFallback: clientSecretResult.UsedFallback,
            ClientSecretPresent: !string.IsNullOrWhiteSpace(clientSecretResult.Value));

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
            services.AddHttpClient(TemporalOAuth2TokenProvider.HttpClientName);
            services.AddSingleton<ITemporalTokenProvider, TemporalOAuth2TokenProvider>();
            services.AddSingleton(authDiagnostics);
            services.AddHostedService<TemporalTokenRefreshService>();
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

    private static (string Value, string? SourceKey, bool UsedFallback) ResolveAuthSetting(
        IConfiguration configuration,
        string sectionKey,
        string? sectionValue,
        params string[] fallbackKeys)
    {
        if (!string.IsNullOrWhiteSpace(sectionValue))
        {
            return (sectionValue.Trim(), sectionKey, false);
        }

        foreach (var key in fallbackKeys)
        {
            var candidate = configuration[key];
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return (candidate.Trim(), key, true);
            }
        }

        return (string.Empty, null, false);
    }
}

[Workflow]
public class SystemPingWorkflow
{
    [WorkflowRun]
    public Task<string> RunAsync() => Task.FromResult("pong");
}
