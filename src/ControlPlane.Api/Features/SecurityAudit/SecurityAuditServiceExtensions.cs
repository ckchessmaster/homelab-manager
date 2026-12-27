using ControlPlane.Api.Features.SecurityAudit.Enrichment;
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

        // Enrichment feed clients (CISA KEV, FIRST EPSS, NVD v2, MSRC CVRF v3).
        services.AddHttpClient(CisaKevClient.HttpClientName);
        services.AddHttpClient(EpssClient.HttpClientName);
        services.AddHttpClient(NvdClient.HttpClientName);
        services.AddHttpClient(MsrcCvrfClient.HttpClientName);

        services.AddScoped<IOsvClient, OsvClient>();
        services.AddScoped<IHostVulnerabilityScanner, HostVulnerabilityScanner>();
        services.AddScoped<IKubernetesVulnerabilityScanner, KubernetesVulnerabilityScanner>();
        services.AddScoped<IOpnsenseVulnerabilityScanner, OpnsenseVulnerabilityScanner>();
        services.AddScoped<ISecurityAuditService, SecurityAuditService>();
        services.AddScoped<ICloudflareExposureSnapshotService, CloudflareExposureSnapshotService>();

        services.AddScoped<ICisaKevClient, CisaKevClient>();
        services.AddScoped<IEpssClient, EpssClient>();
        services.AddScoped<INvdClient, NvdClient>();
        services.AddScoped<IMsrcCvrfClient, MsrcCvrfClient>();
        services.AddScoped<IVulnerabilityEnrichmentService, VulnerabilityEnrichmentService>();

        services.AddHostedService<SecurityAuditWorker>();

        return services;
    }
}