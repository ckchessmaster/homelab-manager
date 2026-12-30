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
        services.AddHttpClient(SyftBinaryService.HttpClientName);

        // Enrichment feed clients (CISA KEV, FIRST EPSS, NVD v2, MSRC CVRF v3).
        // Registered as SINGLETONS on purpose: CisaKevClient._lastGoodCatalog (stale
        // fallback), NvdClient._rateGate/_nextAllowedUtc (shared rate limiting) and the
        // IMemoryCache-backed caches must live across scans/scopes — a scoped lifetime
        // would reset the stale catalog and defeat the NVD rate limiter on every scan.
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

        services.AddSingleton<ICisaKevClient, CisaKevClient>();
        services.AddSingleton<IEpssClient, EpssClient>();
        services.AddSingleton<INvdClient, NvdClient>();
        services.AddSingleton<IMsrcCvrfClient, MsrcCvrfClient>();
        services.AddSingleton<IVulnerabilityEnrichmentService, VulnerabilityEnrichmentService>();

        // Managed syft companion-binary cache (singleton: shared per-arch download
        // coalescing + on-disk cache must live across scopes).
        services.AddSingleton<ISyftBinaryService, SyftBinaryService>();

        // Shared SBOM collection dispatcher (singleton: in-flight dedup map +
        // fire-and-forget background tasks; DB writes go through fresh DI scopes).
        services.AddSingleton<ISbomCollectionDispatcher, SbomCollectionDispatcher>();

        services.AddSingleton<SecurityAuditWorker>();
        services.AddHostedService<SecurityAuditStartupReaper>();

        return services;
    }
}