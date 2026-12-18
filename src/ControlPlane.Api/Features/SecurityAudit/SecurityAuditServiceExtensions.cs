using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// Shared dependency registration for the Security Audit Engine. Used by both the
/// cluster-mode API (Program.cs) and the standby CLI runner (dual-topology portability).
/// </summary>
public static class SecurityAuditServiceExtensions
{
    public static IServiceCollection AddSecurityAuditServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<SecurityAuditOptions>(
            configuration.GetSection(SecurityAuditOptions.SectionName));

        services.AddHttpClient(OsvClient.HttpClientName);
        services.AddHttpClient(KubernetesVulnerabilityScanner.ArtifactHubHttpClientName);

        services.AddScoped<IOsvClient, OsvClient>();
        services.AddScoped<IHostVulnerabilityScanner, HostVulnerabilityScanner>();
        services.AddScoped<IKubernetesVulnerabilityScanner, KubernetesVulnerabilityScanner>();
        services.AddScoped<IOpnsenseVulnerabilityScanner, OpnsenseVulnerabilityScanner>();
        services.AddScoped<ISecurityAuditService, SecurityAuditService>();
        services.AddHostedService<SecurityAuditWorker>();

        return services;
    }
}