using System.Security.Claims;
using System.Text.Json.Serialization;
using ControlPlane.Api.Features.Adapters.Authentik;
using ControlPlane.Api.Features.Adapters.Cloudflare;
using ControlPlane.Api.Features.Adapters.Config;
using ControlPlane.Api.Features.Adapters.Kubernetes;
using ControlPlane.Api.Features.Adapters.Kubernetes.Helm;
using ControlPlane.Api.Features.Adapters.Proxmox;
using ControlPlane.Api.Features.Adapters.Redfish;
using ControlPlane.Api.Features.Adapters.UniFi;
using ControlPlane.Api.Features.Adapters.OPNsense;
using ControlPlane.Api.Features.Adapters.Idrac;
using ControlPlane.Api.Features.Adapters.HomeAssistant;
using ControlPlane.Api.Features.Adoption;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Cluster;
using ControlPlane.Api.Features.Demo;
using ControlPlane.Api.Features.Discovery;
using ControlPlane.Api.Features.Hosts;
using ControlPlane.Api.Features.Hosts.WindowsLicense;
using ControlPlane.Api.Features.Jobs;
using ControlPlane.Api.Features.Mcp;
using ControlPlane.Api.Features.Notifications;
using ControlPlane.Api.Features.Orchestration;
using ControlPlane.Api.Features.Orchestration.Pipelines;
using ControlPlane.Api.Features.Orchestration.Temporal;
using ControlPlane.Api.Features.Orchestration.Temporal.Endpoints;
using ControlPlane.Api.Features.Orchestration.Temporal.Scheduling;
using ControlPlane.Api.Features.Remediation;
using ControlPlane.Api.Features.Security;
using ControlPlane.Api.Features.Security.Tokens;
using ControlPlane.Api.Features.SecurityAudit;
using ControlPlane.Api.Features.SystemLogs;
using ControlPlane.Api.Features.Workloads;
using ControlPlane.Api.Features.Workloads.ImageUpdates;
using ControlPlane.Api.Hubs;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using k8s;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

var systemLogBuffer = new SystemLogBuffer(capacity: 2500);
builder.Services.AddSingleton<ISystemLogBuffer>(systemLogBuffer);
builder.Logging.AddProvider(new SystemLogProvider(systemLogBuffer));

builder.AddServiceDefaults();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
builder.Services.AddControlPlaneStorage(builder.Configuration);
builder.Services.AddControlPlaneSecurity(builder.Configuration);
builder.Services.AddSignalR();
builder.Services.AddSingleton<IPodExecAuditLogger, PodExecAuditLogger>();
builder.Services.AddSingleton<PodTerminalSessionRegistry>();
builder.Services.AddAgentHubServices();
builder.Services.AddSingleton<ClusterState>();
builder.Services.AddSingleton<IAgentCommandExecutor, AgentCommandExecutor>();
builder.Services.AddSingleton<IStepLogConsumer, StepLogStreamConsumer>();
builder.Services.AddSingleton<IPipelineCatalog, PipelineCatalog>();
builder.Services.AddSingleton<JobOrchestratorService>();
builder.Services.AddTemporalOrchestration(builder.Configuration);
// When Temporal is disabled (standby runner / local dev / tests), run the recurring jobs
// (Cloudflare sync, security audit, snapshot retention, agent binary sync, Authentik sync)
// in-process. No-op when Temporal is enabled — schedules are owned by Temporal then.
builder.Services.AddRecurringJobFallbacks(builder.Configuration);

builder.Services.AddScoped<ISshBootstrapper, SshBootstrapper>();
builder.Services.AddScoped<NodeAdoptionService>();
builder.Services.AddScoped<HostService>();
builder.Services.AddScoped<ControlPlane.Api.Features.Hosts.Hardware.IHostHardwareService, ControlPlane.Api.Features.Hosts.Hardware.HostHardwareService>();
builder.Services.AddScoped<ControlPlane.Api.Features.Hosts.WindowsLicense.IWindowsLicenseService, ControlPlane.Api.Features.Hosts.WindowsLicense.WindowsLicenseService>();
builder.Services.AddScoped<IHostCorrelationService, HostCorrelationService>();
builder.Services.Configure<AgentBinarySyncOptions>(builder.Configuration.GetSection(AgentBinarySyncOptions.SectionName));
builder.Services.AddSingleton<AgentBinaryService>();
builder.Services.AddSingleton<IAgentBinarySyncService, AgentBinarySyncService>();
// NOTE: Agent binary sync is owned by the Temporal schedule (RecurringSyncActivities) when
// Temporal is enabled and by TemporalFallbackWorker when it is disabled (see #35). Do not
// re-register AgentBinaryBackgroundService here — it would duplicate the sync loop in both modes.
builder.Services.AddScoped<IOrchestrationSettingsService, OrchestrationSettingsService>();
builder.Services.AddScoped<MassAgentUpdateService>();
builder.Services.AddScoped<ProxmoxProbeService>();
builder.Services.Configure<ProxmoxOptions>(builder.Configuration.GetSection(ProxmoxOptions.SectionName));
builder.Services.Configure<SnapshotRetentionOptions>(builder.Configuration.GetSection(SnapshotRetentionOptions.SectionName));
builder.Services.Configure<SecurityOptions>(builder.Configuration.GetSection(SecurityOptions.SectionName));
builder.Services.AddSingleton<ISecurityKeyProvider, EnvironmentOrFileKeyProvider>();
builder.Services.AddSingleton<ISecretEncryptionService, SecretEncryptionService>();
builder.Services.AddPushNotifications(builder.Configuration);
builder.Services.AddHostedService<SecretsMigrationWorker>();
builder.Services.AddScoped<IAdapterConfigService, AdapterConfigService>();
builder.Services.AddScoped<ProxmoxTaskPoller>();
builder.Services.AddScoped<IProxmoxClientFactory, ProxmoxClientFactory>();
builder.Services.AddSingleton<ProxmoxVitalsCache>();
builder.Services.AddScoped<IProxmoxClient, ProxmoxClient>();
builder.Services.AddScoped<ISnapshotRetentionService, SnapshotRetentionService>();
builder.Services.AddScoped<ProxmoxPowerService>();
builder.Services.AddScoped<IRedfishClient, RedfishClient>();
builder.Services.AddScoped<AgentIpmiExecutor>();
builder.Services.AddScoped<IIdracClient, IdracClient>();
builder.Services.AddScoped<IIdracClientFactory, IdracClientFactory>();
builder.Services.AddScoped<IUniFiClient, UniFiClient>();
builder.Services.AddScoped<IUniFiClientFactory, UniFiClientFactory>();
builder.Services.AddScoped<IOPNsenseClient, OPNsenseClient>();
builder.Services.AddScoped<IOPNsenseClientFactory, OPNsenseClientFactory>();
builder.Services.AddScoped<IHomeAssistantClient, HomeAssistantClient>();
builder.Services.AddScoped<IHomeAssistantClientFactory, HomeAssistantClientFactory>();
builder.Services.AddScoped<ICloudflareClient, CloudflareClient>();
builder.Services.AddScoped<ICloudflareService, CloudflareService>();
builder.Services.AddScoped<ICloudflareDriftAuditService, CloudflareDriftAuditService>();
builder.Services.AddSingleton<CloudflareSyncWorker>();
builder.Services.AddScoped<IAuthentikReadClient, AuthentikReadClient>();
builder.Services.AddScoped<IAuthentikWriteClient, AuthentikWriteClient>();
builder.Services.AddScoped<IAuthentikDriftCorrelationService, AuthentikDriftCorrelationService>();
builder.Services.AddScoped<IAuthentikSyncService, AuthentikSyncService>();
builder.Services.AddScoped<IAuthentikOnboardingService, AuthentikOnboardingService>();
builder.Services.AddSingleton<IRegistryCredentialStore, RegistryCredentialStore>();
builder.Services.AddSingleton<IHelmRepoStore, HelmRepoStore>();
builder.Services.AddSingleton<IHelmClient, HelmClient>();
builder.Services.AddSingleton<IHelmCatalogService, HelmCatalogService>();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<IImageUpdateService, ImageUpdateService>();
builder.Services.AddSingleton<IHelmUpdateService, HelmUpdateService>();
builder.Services.AddScoped<IWorkloadService, WorkloadService>();
builder.Services.AddScoped<IDiscoveryService, DiscoveryService>();
builder.Services.AddSecurityAuditServices(builder.Configuration);
builder.Services.AddRemediationServices(builder.Configuration);
builder.Services.AddControlPlaneMcpServer(builder.Configuration);

builder.Services.Configure<KubernetesConfigOptions>(builder.Configuration.GetSection(KubernetesConfigOptions.SectionName));
builder.Services.AddScoped<IKubernetesClientFactory, KubernetesClientFactory>();
builder.Services.AddScoped<IKubernetes>(sp =>
{
    var factory = sp.GetRequiredService<IKubernetesClientFactory>();
    return factory.CreateClientAsync().GetAwaiter().GetResult();
});
builder.Services.AddScoped<IKubernetesAdapter>(sp =>
{
    var factory = sp.GetRequiredService<IKubernetesClientFactory>();
    return factory.CreateAdapterAsync().GetAwaiter().GetResult();
});
builder.Services.AddScoped<IPodExecService, KubernetesPodExecService>();

builder.Services.AddControlPlaneDemoMode(builder.Configuration);

builder.Services.AddHttpClient(ProxmoxProbeService.StandardHttpClientName);
builder.Services.AddHttpClient(ProxmoxProbeService.InsecureHttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
    });
builder.Services.AddHttpClient(RedfishClient.InsecureHttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
    });
builder.Services.AddHttpClient(UniFiClient.InsecureHttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
    });
builder.Services.AddHttpClient(OPNsenseClient.InsecureHttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
    });
builder.Services.AddHttpClient(IdracClient.InsecureHttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
    });
builder.Services.AddHttpClient(HomeAssistantClient.InsecureHttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
    });
builder.Services.AddHttpClient(CloudflareConstants.HttpClientName);
builder.Services.AddHttpClient(AuthentikConstants.HttpClientName);
builder.Services.AddHttpClient(AuthentikConstants.InsecureHttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
    });
builder.Services.AddHttpClient(ImageUpdateService.HttpClientName);
builder.Services.AddHttpClient(HelmUpdateService.HttpClientName);
builder.Services.AddHttpClient(AgentBinarySyncService.HttpClientName);


builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer((document, context, cancellationToken) =>
    {
        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        var scheme = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            Name = ApiKeyAuthenticationOptions.DefaultHeaderName,
            In = ParameterLocation.Header,
            Description = "API key authentication using the X-ControlPlane-Key header."
        };
        document.Components.SecuritySchemes.Add(ApiKeyAuthenticationOptions.DefaultScheme, scheme);

        var requirement = new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference(ApiKeyAuthenticationOptions.DefaultScheme, document)] = new List<string>()
        };
        document.Security ??= new List<OpenApiSecurityRequirement>();
        document.Security.Add(requirement);

        return Task.CompletedTask;
    });
});

var app = builder.Build();

var forwardedHeadersOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor |
                       Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto |
                       Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedHost
};
forwardedHeadersOptions.KnownIPNetworks.Clear();
forwardedHeadersOptions.KnownProxies.Clear();
app.UseForwardedHeaders(forwardedHeadersOptions);

app.MapDefaultEndpoints();
app.UseControlPlaneSecurity();
app.UseAgentHub();

await app.InitializeDatabaseAsync();

var demoOpts = app.Services.GetRequiredService<IOptions<DemoOptions>>().Value;
if (demoOpts.Enabled && demoOpts.AutoSeed)
{
    using var scope = app.Services.CreateScope();
    var seeder = scope.ServiceProvider.GetRequiredService<DemoDataSeeder>();
    await seeder.SeedAsync(forceReset: false);
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

app.MapGet("/", () => Results.Ok(new
{
    status = "healthy",
    service = "ControlPlane.Api",
    timestamp = DateTimeOffset.UtcNow
})).AllowAnonymous();

app.MapHealthChecks("/healthz", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = r => r.Tags.Contains("ready") || r.Tags.Contains("live")
}).AllowAnonymous();

app.MapHealthChecks("/healthz/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = r => r.Tags.Contains("live")
}).AllowAnonymous();

app.MapHealthChecks("/healthz/dependencies", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = r => r.Tags.Contains("dependencies")
}).AllowAnonymous();

app.MapGet("/api/storage/status", async (ControlPlaneDbContext db) =>
{
    var provider = db.Database.ProviderName;
    var hostCount = await db.Hosts.CountAsync();
    var leaseCount = await db.ClusterLeases.CountAsync();

    return Results.Ok(new
    {
        provider,
        hostCount,
        leaseCount,
        timestamp = DateTimeOffset.UtcNow
    });
}).AllowAnonymous();

app.MapGet("/api/v1/auth/config", (Microsoft.Extensions.Options.IOptions<ControlPlane.Api.Security.OidcJwtOptions> oidcOptions, IConfiguration config) =>
{
    var opts = oidcOptions.Value;
    var enabled = opts.IsConfigured;
    var authMode = config["AUTH_MODE"] ?? config["VITE_AUTH_MODE"] ?? (enabled ? "oidc" : "api_key");
    var podExecRequireAdmin = config.GetValue<bool>("ControlPlane:PodExecRequireAdmin", false) ||
                              config.GetValue<bool>("POD_EXEC_REQUIRE_ADMIN", false);

    return Results.Ok(new
    {
        authMode,
        podExecRequireAdmin,
        oidc = new
        {
            enabled,
            authority = opts.Authority ?? "",
            clientId = opts.ClientId ?? opts.Audience,
            displayName = opts.DisplayName,
            scope = opts.Scope,
            roleClaimType = opts.RoleClaimType,
            nameClaimType = opts.NameClaimType,
            roles = new
            {
                admin = opts.Roles.Admin,
                @operator = opts.Roles.Operator,
                viewer = opts.Roles.Viewer
            }
        }
    });
}).AllowAnonymous();

app.MapGet("/api/v1/auth/me", (ClaimsPrincipal user) =>
{
    var identity = user.Identity;
    var claims = user.Claims.Select(c => new { c.Type, c.Value }).ToList();

    return Results.Ok(new
    {
        isAuthenticated = identity?.IsAuthenticated ?? false,
        name = identity?.Name,
        roles = user.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList(),
        claims
    });
}).RequireAuthorization(AuthConstants.RequireViewer);

app.MapGet("/api/v1/admin/ping", (ClaimsPrincipal user) => Results.Ok(new
{
    message = "pong",
    user = user.Identity?.Name,
    role = "Admin"
})).RequireAuthorization(AuthConstants.RequireAdmin);

app.MapHostEndpoints();
app.MapWindowsLicenseEndpoints();
app.MapProxmoxEndpoints();
app.MapSnapshotRetentionEndpoints();
app.MapNodeAdoptionEndpoints();
app.MapAgentManagementEndpoints();
app.MapJobEndpoints();
app.MapJobLogEndpoints();
app.MapClusterEndpoints();
app.MapRedfishEndpoints();
app.MapIdracEndpoints();
app.MapUniFiEndpoints();
app.MapOPNsenseEndpoints();
app.MapHomeAssistantEndpoints();
app.MapCloudflareEndpoints();
app.MapAuthentikEndpoints();
app.MapKubernetesEndpoints();
app.MapWorkloadEndpoints();
app.MapDiscoveryEndpoints();
app.MapSecurityEndpoints();
app.MapSecurityAuditEndpoints();
app.MapHostSbomEndpoints();
app.MapHostInventoryEndpoints();
app.MapRemediationEndpoints();
app.MapAgentAuthEndpoints();
app.MapOrchestrationSettingsEndpoints();
app.MapApiTokenEndpoints();
app.MapPushNotificationEndpoints();
app.MapSystemEndpoints();
app.MapDemoEndpoints();
app.MapHub<JobLogHub>("/hubs/jobs");
app.MapHub<PodTerminalHub>("/hubs/pod-terminal")
    .RequireAuthorization(AuthConstants.RequirePodExec);
app.MapTemporalWorkflowEndpoints();
app.MapControlPlaneMcp(app.Configuration);

app.MapPost("/api/v1/debug/test-reboot", async (
    DebugRebootRequest request,
    ControlPlaneDbContext db,
    AgentConnectionManager connectionManager,
    CancellationToken ct) =>
{
    var host = await db.Hosts.FindAsync(new object[] { request.HostId }, ct);
    if (host == null)
    {
        return Results.NotFound(new { message = $"Host with ID '{request.HostId}' not found." });
    }

    if (!connectionManager.IsOnline(host.Id))
    {
        return Results.BadRequest(new { message = $"Host '{host.Hostname}' agent is currently offline." });
    }

    var jobId = Guid.NewGuid();
    var job = new UpdateJob
    {
        Id = jobId,
        TargetHostId = host.Id,
        InitiatedBy = "DebugOperator",
        Status = UpdateJobState.AwaitingReconnect,
        ActiveStep = "Deterministic Host Reboot",
        StartedAt = DateTimeOffset.UtcNow
    };

    db.UpdateJobs.Add(job);
    await db.SaveChangesAsync(ct);

    var envelope = new AgentCommandEnvelope
    {
        Type = "CMD_REBOOT",
        JobId = jobId,
        Command = "systemctl",
        Args = new[] { "reboot" }
    };

    var sent = await connectionManager.SendCommandAsync(host.Id, envelope, ct);
    if (!sent)
    {
        job.Status = UpdateJobState.Failed;
        job.FailureReason = "Failed to dispatch reboot command";
        job.CompletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.StatusCode(StatusCodes.Status502BadGateway);
    }

    return Results.Accepted($"/api/v1/jobs/{jobId}", new
    {
        jobId,
        hostId = host.Id,
        status = UpdateJobState.AwaitingReconnect,
        message = $"Deterministic reboot initiated for {host.Hostname}"
    });
}).RequireAuthorization(AuthConstants.RequireAdmin);

app.Run();

public record DebugRebootRequest(Guid HostId);

public partial class Program { }
