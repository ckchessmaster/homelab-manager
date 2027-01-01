namespace ControlPlane.Api.Features.Adapters.Kubernetes.Helm;

public interface IHelmUpdateService
{
    Task<HelmChartUpdateInfoDto> CheckChartUpdateAsync(
        string chartName,
        string currentVersion,
        string? currentAppVersion = null,
        string? repoUrl = null,
        bool forceRefresh = false,
        HelmRegistryAuthContext? auth = null,
        CancellationToken ct = default);

    Task<Dictionary<string, HelmChartUpdateInfoDto>> CheckReleasesAsync(
        IEnumerable<HelmReleaseSummaryDto> releases,
        bool forceRefresh = false,
        CancellationToken ct = default);

    Task<Dictionary<string, HelmChartUpdateInfoDto>> CheckReleasesAsync(
        IEnumerable<HelmReleaseSummaryDto> releases,
        IReadOnlyDictionary<string, string>? repoHints,
        bool forceRefresh = false,
        CancellationToken ct = default)
        => CheckReleasesAsync(releases, repoHints, null, forceRefresh, ct);

    /// <summary>
    /// Checks updates for a batch of releases using per-release registry auth contexts (keyed by
    /// "namespace/name") so private repositories resolve each release's own secret/credentials and
    /// different credentials never share cached results.
    /// </summary>
    Task<Dictionary<string, HelmChartUpdateInfoDto>> CheckReleasesAsync(
        IEnumerable<HelmReleaseSummaryDto> releases,
        IReadOnlyDictionary<string, string>? repoHints,
        IReadOnlyDictionary<string, HelmRegistryAuthContext>? authContexts,
        bool forceRefresh = false,
        CancellationToken ct = default);

    HelmChartUpdateInfoDto? GetCached(string chartName, string currentVersion, string? repoUrl = null, HelmRegistryAuthContext? auth = null);

    IReadOnlyDictionary<string, HelmChartUpdateInfoDto> GetAllCached();

    Task<List<string>> GetChartVersionsAsync(string chartName, string? repoUrl = null, CancellationToken ct = default);

    /// <summary>
    /// Removes cached update/version results for a chart (optionally scoped to a repository URL)
    /// across all auth scopes, so the next check hits upstream immediately after auth or repo changes.
    /// </summary>
    void Invalidate(string chartName, string? repoUrl = null);
}