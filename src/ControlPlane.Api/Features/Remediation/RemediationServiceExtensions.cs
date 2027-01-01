using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ControlPlane.Api.Features.Remediation;

/// <summary>
/// Shared dependency registration for the multi-host remediation engine:
/// options, the pluggable full-log archive store (SeaweedFS S3 / local disk),
/// the scoped script-run service, and the singleton execution dispatcher +
/// hosted service (orphan recovery + lease sweep).
/// </summary>
public static class RemediationServiceExtensions
{
    public static IServiceCollection AddRemediationServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<RemediationOptions>(
            configuration.GetSection(RemediationOptions.SectionName));

        // Named HttpClient for the SeaweedFS S3 gateway: homelab self-signed
        // certificates are tolerated via DangerousAcceptAnyServerCertificateValidator
        // (matching the repo's adapter conventions).
        services.AddHttpClient(SeaweedFsS3LogArchiveStore.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
            });

        services.AddSingleton<IScriptLogArchiveStore>(sp =>
        {
            var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<RemediationOptions>>();
            return ScriptLogArchiveStoreFactory.Create(
                options.Value,
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<ILogger<FileSystemScriptLogArchiveStore>>(),
                sp.GetRequiredService<ILogger<SeaweedFsS3LogArchiveStore>>());
        });

        services.AddScoped<IRemediationScriptService, RemediationScriptService>();

        // Singleton dispatcher + hosted service: in-flight run map, cancellation
        // tokens, lease renewal loops, and startup/periodic orphan recovery all
        // live across scopes; DB writes go through fresh DI scopes.
        services.AddSingleton<RemediationExecutionDispatcher>();
        services.AddSingleton<IRemediationExecutionDispatcher>(sp => sp.GetRequiredService<RemediationExecutionDispatcher>());
        services.AddHostedService(sp => sp.GetRequiredService<RemediationExecutionDispatcher>());

        return services;
    }
}