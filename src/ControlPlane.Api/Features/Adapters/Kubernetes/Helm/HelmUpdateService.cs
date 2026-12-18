using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace ControlPlane.Api.Features.Adapters.Kubernetes.Helm;

public class HelmUpdateService : IHelmUpdateService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<HelmUpdateService> _logger;
    private readonly IRegistryCredentialStore? _credentialStore;
    private readonly ConcurrentDictionary<string, HelmChartUpdateInfoDto> _latestResults = new(StringComparer.OrdinalIgnoreCase);

    public const string HttpClientName = "HelmRegistryClient";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan NegativeCacheDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IndexYamlTimeout = TimeSpan.FromSeconds(15);

    private static readonly Regex SemVerRegex = new(
        @"^v?(?<major>\d+)(?:\.(?<minor>\d+))?(?:\.(?<patch>\d+))?(?:\.(?<build>\d+))?(?<flavor>[-_].*)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PreReleaseRegex = new(
        @"(?:[-._](?:pre|preview|rc|beta|alpha|dev|nightly|canary|next|test|snapshot|edge)(?:$|[-._\d]))",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public HelmUpdateService(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ILogger<HelmUpdateService> logger,
        IRegistryCredentialStore? credentialStore = null)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
        _credentialStore = credentialStore;
    }

    public HelmChartUpdateInfoDto? GetCached(string chartName, string currentVersion, string? repoUrl = null)
    {
        if (string.IsNullOrWhiteSpace(chartName) || string.IsNullOrWhiteSpace(currentVersion)) return null;
        var effectiveRepoUrl = ResolveEffectiveRepoUrl(chartName.Trim(), repoUrl);
        var key = BuildKey(chartName, currentVersion, effectiveRepoUrl);

        if (_latestResults.TryGetValue(key, out var cached))
        {
            if (IsCacheEntryValid(cached))
            {
                return cached;
            }
            _latestResults.TryRemove(key, out _);
        }

        var cacheKey = $"helm-upd:{key}";
        if (_cache.TryGetValue<HelmChartUpdateInfoDto>(cacheKey, out var memCached) && memCached != null)
        {
            if (IsCacheEntryValid(memCached))
            {
                _latestResults[key] = memCached;
                return memCached;
            }
            _cache.Remove(cacheKey);
        }

        return null;
    }

    private static bool IsCacheEntryValid(HelmChartUpdateInfoDto entry)
    {
        if (!entry.CheckedAt.HasValue) return true;
        var ttl = string.IsNullOrWhiteSpace(entry.LatestVersion) ? NegativeCacheDuration : CacheDuration;
        return (DateTimeOffset.UtcNow - entry.CheckedAt.Value) <= ttl;
    }

    public IReadOnlyDictionary<string, HelmChartUpdateInfoDto> GetAllCached()
    {
        return _latestResults;
    }

    public async Task<List<string>> GetChartVersionsAsync(
        string chartName,
        string? repoUrl = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(chartName)) return new List<string>();
        var clean = chartName.Trim();
        var effectiveRepo = ResolveEffectiveRepoUrl(clean, repoUrl);
        if (string.IsNullOrWhiteSpace(effectiveRepo))
        {
            return new List<string>();
        }

        var cacheKey = $"helm-versions:{clean.ToLowerInvariant()}:{NormalizeRepoUrlForCache(effectiveRepo)}";
        if (_cache.TryGetValue<List<string>>(cacheKey, out var memCached) && memCached != null && memCached.Count > 0)
        {
            return memCached;
        }

        var versions = new List<string>();

        // 1. Primary (authoritative): query the pinned repository directly
        if (effectiveRepo.StartsWith("oci://", StringComparison.OrdinalIgnoreCase))
        {
            var (_, _, ociVersions) = await QueryOciTagsAsync(clean, effectiveRepo, allowPreRelease: true, ct);
            versions.AddRange(ociVersions);
        }
        else
        {
            var (_, _, yamlVersions) = await QueryIndexYamlAsync(clean, effectiveRepo, allowPreRelease: true, ct);
            versions.AddRange(yamlVersions);
        }

        // 2. Secondary (strictly repo-matched fallback): Artifact Hub only on exact repository URL match
        if (versions.Count == 0)
        {
            try
            {
                var (hubVersion, _, _, repoName) = await QueryArtifactHubAsync(clean, effectiveRepo, ct);
                if (!string.IsNullOrWhiteSpace(repoName))
                {
                    versions.AddRange(await QueryArtifactHubPackageVersionsAsync(repoName, clean, ct));
                }
                if (versions.Count == 0 && !string.IsNullOrWhiteSpace(hubVersion))
                {
                    versions.Add(hubVersion);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to get Artifact Hub versions for chart {Chart} in {Repo}", clean, effectiveRepo);
            }
        }

        var sorted = versions
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(v =>
            {
                var m = SemVerRegex.Match(v);
                return m.Success ? ParseSemVer(m) : (-1, -1, -1, -1);
            })
            .Take(50)
            .ToList();

        if (sorted.Count > 0)
        {
            _cache.Set(cacheKey, sorted, CacheDuration);
        }

        return sorted;
    }

    public Task<Dictionary<string, HelmChartUpdateInfoDto>> CheckReleasesAsync(
        IEnumerable<HelmReleaseSummaryDto> releases,
        bool forceRefresh = false,
        CancellationToken ct = default)
        => CheckReleasesAsync(releases, null, forceRefresh, ct);

    public async Task<Dictionary<string, HelmChartUpdateInfoDto>> CheckReleasesAsync(
        IEnumerable<HelmReleaseSummaryDto> releases,
        IReadOnlyDictionary<string, string>? repoHints,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        var releaseList = releases.ToList();
        var results = new Dictionary<string, HelmChartUpdateInfoDto>(StringComparer.OrdinalIgnoreCase);

        static string? ResolveHint(HelmReleaseSummaryDto r, IReadOnlyDictionary<string, string>? hints)
        {
            if (hints == null || hints.Count == 0) return null;
            var relKey = $"{r.Namespace}/{r.Name}";
            if (hints.TryGetValue(relKey, out var relUrl) && !string.IsNullOrWhiteSpace(relUrl))
                return relUrl;
            return null;
        }

        // Group by distinct ChartName + ChartVersion + RepoUrl hint to avoid redundant upstream requests
        var distinctCharts = releaseList
            .Where(r => !string.IsNullOrWhiteSpace(r.ChartName) && !string.IsNullOrWhiteSpace(r.ChartVersion))
            .Select(r => (Release: r, ChartName: r.ChartName.Trim(), Version: r.ChartVersion.Trim(), RepoUrl: ResolveHint(r, repoHints)?.Trim() ?? ""))
            .GroupBy(x => (x.ChartName, x.Version, x.RepoUrl),
                     x => x.Release,
                     (key, group) => (key.ChartName, key.Version, key.RepoUrl, Sample: group.First()))
            .ToList();

        var chartUpdates = new ConcurrentDictionary<(string ChartName, string Version, string RepoUrl), HelmChartUpdateInfoDto>();

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = 4,
            CancellationToken = ct
        };

        await Parallel.ForEachAsync(distinctCharts, parallelOptions, async (item, token) =>
        {
            try
            {
                var update = await CheckChartUpdateAsync(
                    item.ChartName,
                    item.Version,
                    item.Sample.AppVersion,
                    string.IsNullOrWhiteSpace(item.RepoUrl) ? null : item.RepoUrl,
                    forceRefresh,
                    token
                );
                chartUpdates[(item.ChartName, item.Version, item.RepoUrl)] = update;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error checking Helm update for chart {Chart}:{Version}", item.ChartName, item.Version);
            }
        });

        foreach (var r in releaseList)
        {
            var relKey = $"{r.Namespace}/{r.Name}";
            var hint = ResolveHint(r, repoHints)?.Trim() ?? "";
            if (chartUpdates.TryGetValue((r.ChartName.Trim(), r.ChartVersion.Trim(), hint), out var update))
            {
                results[relKey] = update;
            }
            else
            {
                // Fallback to cache lookup
                var cached = GetCached(r.ChartName, r.ChartVersion, string.IsNullOrWhiteSpace(hint) ? null : hint);
                if (cached != null)
                {
                    results[relKey] = cached;
                }
            }
        }

        return results;
    }

    public async Task<HelmChartUpdateInfoDto> CheckChartUpdateAsync(
        string chartName,
        string currentVersion,
        string? currentAppVersion = null,
        string? repoUrl = null,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(chartName))
        {
            return new HelmChartUpdateInfoDto("", currentVersion ?? "", null, null, null, false, null, null, "Empty chart name", DateTimeOffset.UtcNow);
        }

        var cleanChart = chartName.Trim();
        var cleanVer = (currentVersion ?? "").Trim();
        var effectiveRepoUrl = ResolveEffectiveRepoUrl(cleanChart, repoUrl);
        var key = BuildKey(cleanChart, cleanVer, effectiveRepoUrl);
        var cacheKey = $"helm-upd:{key}";

        if (!forceRefresh && GetCached(cleanChart, cleanVer, effectiveRepoUrl) is { } existing)
        {
            return existing;
        }

        if (string.IsNullOrWhiteSpace(effectiveRepoUrl))
        {
            var unverified = new HelmChartUpdateInfoDto(
                ChartName: cleanChart,
                CurrentVersion: cleanVer,
                LatestVersion: null,
                CurrentAppVersion: currentAppVersion,
                LatestAppVersion: null,
                IsOutdated: false,
                UpdateType: null,
                RepoUrl: null,
                Message: "No repository URL configured for this release. Set a repository URL to check for updates.",
                CheckedAt: DateTimeOffset.UtcNow,
                AvailableVersions: string.IsNullOrWhiteSpace(cleanVer) ? new List<string>() : new List<string> { cleanVer }
            );
            SaveToCache(key, cacheKey, unverified);
            return unverified;
        }

        try
        {
            bool isCurrentPreRelease = PreReleaseRegex.IsMatch(cleanVer);
            var resolvedRepoUrl = effectiveRepoUrl;
            var availableVersionsCacheKey = $"helm-versions:{cleanChart.ToLowerInvariant()}:{NormalizeRepoUrlForCache(resolvedRepoUrl)}";
            if (forceRefresh)
            {
                _cache.Remove(availableVersionsCacheKey);
            }

            string? candidateVersion = null;
            string? candidateAppVersion = null;

            // Step 1: Primary (authoritative) — query the pinned repository directly
            if (resolvedRepoUrl.StartsWith("oci://", StringComparison.OrdinalIgnoreCase))
            {
                var (ociVersion, ociAppVersion, ociVersions) = await QueryOciTagsAsync(cleanChart, resolvedRepoUrl, isCurrentPreRelease, ct);
                candidateVersion = ociVersion;
                candidateAppVersion = ociAppVersion;
                if (ociVersions.Count > 0)
                {
                    _cache.Set(availableVersionsCacheKey, ociVersions.Take(50).ToList(), CacheDuration);
                }
            }
            else
            {
                var (yamlVersion, yamlAppVersion, yamlVersions) = await QueryIndexYamlAsync(cleanChart, resolvedRepoUrl, isCurrentPreRelease, ct);
                candidateVersion = yamlVersion;
                candidateAppVersion = yamlAppVersion;
                if (yamlVersions.Count > 0)
                {
                    _cache.Set(availableVersionsCacheKey, yamlVersions.Take(50).ToList(), CacheDuration);
                }
            }

            // Step 2: Secondary (strictly repo-matched fallback) — Artifact Hub only on exact repository URL match
            if (string.IsNullOrWhiteSpace(candidateVersion))
            {
                var (hubVersion, hubAppVersion, _, hubRepoName) = await QueryArtifactHubAsync(cleanChart, resolvedRepoUrl, ct);
                candidateVersion = hubVersion;
                candidateAppVersion = hubAppVersion;

                if (!string.IsNullOrWhiteSpace(candidateVersion) &&
                    !isCurrentPreRelease &&
                    PreReleaseRegex.IsMatch(candidateVersion) &&
                    !string.IsNullOrWhiteSpace(hubRepoName))
                {
                    var hubVersions = await QueryArtifactHubPackageVersionsAsync(hubRepoName, cleanChart, ct);
                    if (hubVersions.Count > 0)
                    {
                        var sortedHubVersions = SortVersionsDescending(hubVersions);
                        _cache.Set(availableVersionsCacheKey, sortedHubVersions.Take(50).ToList(), CacheDuration);

                        var bestStable = sortedHubVersions.FirstOrDefault(v => !PreReleaseRegex.IsMatch(v));
                        if (!string.IsNullOrWhiteSpace(bestStable))
                        {
                            candidateVersion = bestStable;
                            if (!string.Equals(bestStable, hubVersion, StringComparison.OrdinalIgnoreCase))
                            {
                                candidateAppVersion = null;
                            }
                        }
                    }
                }
            }

            List<string> availableVersions;
            if (_cache.TryGetValue<List<string>>(availableVersionsCacheKey, out var cv) && cv != null && cv.Count > 0)
            {
                availableVersions = cv;
            }
            else
            {
                availableVersions = new List<string>();
                if (!string.IsNullOrWhiteSpace(candidateVersion)) availableVersions.Add(candidateVersion);
                if (!string.IsNullOrWhiteSpace(cleanVer) && !availableVersions.Contains(cleanVer, StringComparer.OrdinalIgnoreCase))
                {
                    availableVersions.Add(cleanVer);
                }
            }

            if (string.IsNullOrWhiteSpace(candidateVersion))
            {
                var notFound = new HelmChartUpdateInfoDto(
                    ChartName: cleanChart,
                    CurrentVersion: cleanVer,
                    LatestVersion: null,
                    CurrentAppVersion: currentAppVersion,
                    LatestAppVersion: null,
                    IsOutdated: false,
                    UpdateType: null,
                    RepoUrl: resolvedRepoUrl,
                    Message: $"Chart '{cleanChart}' not found in repository {resolvedRepoUrl}",
                    CheckedAt: DateTimeOffset.UtcNow,
                    AvailableVersions: availableVersions
                );
                SaveToCache(key, cacheKey, notFound);
                return notFound;
            }

            // Compare versions
            var curMatch = SemVerRegex.Match(cleanVer);
            var candMatch = SemVerRegex.Match(candidateVersion);

            if (!curMatch.Success || !candMatch.Success)
            {
                // Simple string equality if not standard SemVer
                bool isDiff = !cleanVer.Equals(candidateVersion, StringComparison.OrdinalIgnoreCase);
                var fallbackResult = new HelmChartUpdateInfoDto(
                    ChartName: cleanChart,
                    CurrentVersion: cleanVer,
                    LatestVersion: candidateVersion,
                    CurrentAppVersion: currentAppVersion,
                    LatestAppVersion: candidateAppVersion,
                    IsOutdated: isDiff,
                    UpdateType: isDiff ? "patch" : null,
                    RepoUrl: resolvedRepoUrl,
                    Message: isDiff ? $"Newer version available: {cleanVer} -> {candidateVersion}" : "Chart is up to date",
                    CheckedAt: DateTimeOffset.UtcNow,
                    AvailableVersions: availableVersions
                );
                SaveToCache(key, cacheKey, fallbackResult);
                return fallbackResult;
            }

            // Don't flag as outdated if candidate is pre-release but current is stable
            bool isCandidatePreRelease = PreReleaseRegex.IsMatch(candidateVersion);
            if (!isCurrentPreRelease && isCandidatePreRelease)
            {
                var stableResult = new HelmChartUpdateInfoDto(
                    ChartName: cleanChart,
                    CurrentVersion: cleanVer,
                    LatestVersion: cleanVer,
                    CurrentAppVersion: currentAppVersion,
                    LatestAppVersion: candidateAppVersion,
                    IsOutdated: false,
                    UpdateType: null,
                    RepoUrl: resolvedRepoUrl,
                    Message: "Chart is up to date (candidate is pre-release)",
                    CheckedAt: DateTimeOffset.UtcNow,
                    AvailableVersions: availableVersions
                );
                SaveToCache(key, cacheKey, stableResult);
                return stableResult;
            }

            var curV = ParseSemVer(curMatch);
            var candV = ParseSemVer(candMatch);

            int cmp = CompareVersions(candV, curV);
            if (cmp > 0)
            {
                string updateType = candV.Major > curV.Major
                    ? "major"
                    : candV.Minor > curV.Minor
                        ? "minor"
                        : "patch";

                var outdated = new HelmChartUpdateInfoDto(
                    ChartName: cleanChart,
                    CurrentVersion: cleanVer,
                    LatestVersion: candidateVersion,
                    CurrentAppVersion: currentAppVersion,
                    LatestAppVersion: candidateAppVersion,
                    IsOutdated: true,
                    UpdateType: updateType,
                    RepoUrl: resolvedRepoUrl,
                    Message: $"{char.ToUpper(updateType[0])}{updateType[1..]} update available: {cleanVer} -> {candidateVersion}",
                    CheckedAt: DateTimeOffset.UtcNow,
                    AvailableVersions: availableVersions
                );
                SaveToCache(key, cacheKey, outdated);
                return outdated;
            }
            else
            {
                var upToDate = new HelmChartUpdateInfoDto(
                    ChartName: cleanChart,
                    CurrentVersion: cleanVer,
                    LatestVersion: candidateVersion,
                    CurrentAppVersion: currentAppVersion,
                    LatestAppVersion: candidateAppVersion,
                    IsOutdated: false,
                    UpdateType: null,
                    RepoUrl: resolvedRepoUrl,
                    Message: "Chart is up to date",
                    CheckedAt: DateTimeOffset.UtcNow,
                    AvailableVersions: availableVersions
                );
                SaveToCache(key, cacheKey, upToDate);
                return upToDate;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to check Helm chart update for {Chart}:{Version}", cleanChart, cleanVer);
            var err = new HelmChartUpdateInfoDto(
                ChartName: cleanChart,
                CurrentVersion: cleanVer,
                LatestVersion: null,
                CurrentAppVersion: currentAppVersion,
                LatestAppVersion: null,
                IsOutdated: false,
                UpdateType: null,
                RepoUrl: effectiveRepoUrl,
                Message: $"Check failed: {ex.Message}",
                CheckedAt: DateTimeOffset.UtcNow,
                AvailableVersions: new List<string> { cleanVer }
            );
            SaveToCache(key, cacheKey, err);
            return err;
        }
    }

    private async Task<(string? Version, string? AppVersion, string? RepoUrl, string? RepoName)> QueryArtifactHubAsync(
        string chartName,
        string? requiredRepoUrl,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(requiredRepoUrl))
        {
            return (null, null, null, null);
        }

        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            client.Timeout = RequestTimeout;

            var searchUrl = $"https://artifacthub.io/api/v1/packages/search?kind=0&ts_query_web={Uri.EscapeDataString(chartName)}&limit=60&deprecated=false";
            using var request = new HttpRequestMessage(HttpMethod.Get, searchUrl);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("ControlPlane-HomelabManager/1.0");

            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return (null, null, null, null);
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("packages", out var packagesProp) ||
                packagesProp.ValueKind != JsonValueKind.Array)
            {
                return (null, null, null, null);
            }

            var matchingPackages = new List<ArtifactHubCandidate>();

            foreach (var item in packagesProp.EnumerateArray())
            {
                var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                var normalizedName = item.TryGetProperty("normalized_name", out var nn) ? nn.GetString() : null;
                if (!string.Equals(name, chartName, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(normalizedName, chartName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var version = item.TryGetProperty("version", out var v) ? v.GetString() : null;
                var appVersion = item.TryGetProperty("app_version", out var av) ? av.GetString() : null;
                var official = item.TryGetProperty("official", out var off) && off.GetBoolean();
                var deprecated = item.TryGetProperty("deprecated", out var dep) && dep.GetBoolean();
                var stars = item.TryGetProperty("stars", out var st) && st.TryGetInt32(out var s) ? s : 0;
                var prodOrgCount = item.TryGetProperty("production_organizations_count", out var poc) && poc.TryGetInt32(out var pCount) ? pCount : 0;

                string? repoUrl = null;
                string? repoName = null;
                if (item.TryGetProperty("repository", out var repoProp) && repoProp.ValueKind == JsonValueKind.Object)
                {
                    repoName = repoProp.TryGetProperty("name", out var rn) ? rn.GetString() : null;
                    repoUrl = repoProp.TryGetProperty("url", out var ru) ? ru.GetString() : null;
                }

                bool verifiedPublisher = item.TryGetProperty("repository", out var vpProp) &&
                    vpProp.TryGetProperty("verified_publisher", out var vp) && vp.GetBoolean();

                if (!string.IsNullOrWhiteSpace(version))
                {
                    matchingPackages.Add(new ArtifactHubCandidate(
                        Name: name ?? normalizedName!,
                        Version: version,
                        AppVersion: appVersion,
                        RepoUrl: repoUrl,
                        RepoName: repoName,
                        Official: official,
                        VerifiedPublisher: verifiedPublisher,
                        Deprecated: deprecated,
                        Stars: stars,
                        ProductionOrganizationsCount: prodOrgCount
                    ));
                }
            }

            if (matchingPackages.Count == 0) return (null, null, null, null);

            var activePackages = matchingPackages.Where(p => !p.Deprecated).ToList();
            var candidates = activePackages.Count > 0 ? activePackages : matchingPackages;

            var cleanRequired = NormalizeRepoUrlForComparison(requiredRepoUrl);
            var chosen = candidates.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.RepoUrl) &&
                NormalizeRepoUrlForComparison(p.RepoUrl) == cleanRequired);

            if (chosen == null)
            {
                return (null, null, null, null);
            }

            return (chosen.Version, chosen.AppVersion, chosen.RepoUrl, chosen.RepoName);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Artifact Hub search query failed for chart {Chart}", chartName);
            return (null, null, null, null);
        }
    }

    private async Task<List<string>> QueryArtifactHubPackageVersionsAsync(
        string repoName,
        string chartName,
        CancellationToken ct)
    {
        var versions = new List<string>();
        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            client.Timeout = RequestTimeout;
            var detailUrl = $"https://artifacthub.io/api/v1/packages/helm/{Uri.EscapeDataString(repoName)}/{Uri.EscapeDataString(chartName)}";
            using var detailReq = new HttpRequestMessage(HttpMethod.Get, detailUrl);
            detailReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            detailReq.Headers.UserAgent.ParseAdd("ControlPlane-HomelabManager/1.0");

            using var detailResp = await client.SendAsync(detailReq, ct);
            if (!detailResp.IsSuccessStatusCode) return versions;

            var detailJson = await detailResp.Content.ReadAsStringAsync(ct);
            using var detailDoc = JsonDocument.Parse(detailJson);
            if (detailDoc.RootElement.TryGetProperty("available_versions", out var avProp) && avProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var vObj in avProp.EnumerateArray())
                {
                    if (vObj.TryGetProperty("version", out var vVal))
                    {
                        var verStr = vVal.GetString();
                        if (!string.IsNullOrWhiteSpace(verStr))
                        {
                            versions.Add(verStr.Trim());
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to get Artifact Hub package detail versions for {Repo}/{Chart}", repoName, chartName);
        }

        return versions;
    }

    private async Task<(string? Version, string? AppVersion, List<string> Versions)> QueryIndexYamlAsync(
        string chartName,
        string repoUrl,
        bool allowPreRelease,
        CancellationToken ct)
    {
        var versions = new List<string>();
        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            client.Timeout = IndexYamlTimeout;

            var indexUrl = $"{repoUrl.TrimEnd('/')}/index.yaml";
            using var request = new HttpRequestMessage(HttpMethod.Get, indexUrl);
            request.Headers.UserAgent.ParseAdd("ControlPlane-HomelabManager/1.0");

            var repoHost = RegistryCredentialStore.NormalizeHost(repoUrl);
            if (!string.IsNullOrWhiteSpace(repoHost) && _credentialStore != null)
            {
                var creds = _credentialStore.TryGetCredentials(repoHost);
                if (creds != null && !string.IsNullOrWhiteSpace(creds.Value.Password))
                {
                    var basicAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{creds.Value.Username}:{creds.Value.Password}"));
                    request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicAuth);
                }
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) return (null, null, versions);

            using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);

            string? line;
            bool inEntriesSection = false;
            int? entriesChildIndent = null;
            bool inChartBlock = false;
            int? chartIndent = null;
            int? itemIndent = null;
            int? itemFieldIndent = null;
            int linesRead = 0;
            const int MaxIndexLines = 2_000_000;

            var entriesList = new List<(string Version, string? AppVersion)>();
            string? currentItemVersion = null;
            string? currentItemAppVersion = null;

            void FlushCurrentItem()
            {
                if (!string.IsNullOrWhiteSpace(currentItemVersion))
                {
                    entriesList.Add((currentItemVersion, currentItemAppVersion));
                }
                currentItemVersion = null;
                currentItemAppVersion = null;
            }

            var chartHeaderRegex = new Regex($@"^\s*[""']?{Regex.Escape(chartName)}[""']?:\s*$", RegexOptions.IgnoreCase);
            var versionRegex = new Regex(@"^\s*(?:-\s*)?version:\s*[""']?([^""'\s#]+)[""']?", RegexOptions.IgnoreCase);
            var appVersionRegex = new Regex(@"^\s*(?:-\s*)?appVersion:\s*[""']?([^""'\s#]+)[""']?", RegexOptions.IgnoreCase);

            while ((line = await reader.ReadLineAsync(ct)) != null && linesRead++ < MaxIndexLines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith('#')) continue;

                var indent = line.Length - trimmed.Length;

                if (!inEntriesSection)
                {
                    if (indent == 0 && trimmed.StartsWith("entries:", StringComparison.OrdinalIgnoreCase))
                    {
                        inEntriesSection = true;
                    }
                    continue;
                }

                if (indent == 0)
                {
                    // Exited top-level entries: section (e.g., generated:)
                    break;
                }

                if (!inChartBlock)
                {
                    entriesChildIndent ??= indent;
                    if (indent == entriesChildIndent && chartHeaderRegex.IsMatch(line))
                    {
                        inChartBlock = true;
                        chartIndent = indent;
                    }
                    continue;
                }

                // Inside the target chart's block
                if (indent <= chartIndent && !trimmed.StartsWith('-'))
                {
                    break;
                }

                bool isListDash = trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed == "-";
                if (isListDash)
                {
                    itemIndent ??= indent;
                    if (indent == itemIndent)
                    {
                        FlushCurrentItem();
                        itemFieldIndent = null;

                        var vm = versionRegex.Match(line);
                        if (vm.Success)
                        {
                            currentItemVersion = vm.Groups[1].Value.Trim();
                        }

                        var avm = appVersionRegex.Match(line);
                        if (avm.Success)
                        {
                            currentItemAppVersion = avm.Groups[1].Value.Trim();
                        }
                    }
                    continue;
                }

                if (itemIndent.HasValue && indent <= itemIndent && !isListDash)
                {
                    break;
                }

                if (itemIndent.HasValue && indent > itemIndent)
                {
                    itemFieldIndent ??= indent;
                    if (indent == itemFieldIndent)
                    {
                        var vm = versionRegex.Match(line);
                        if (vm.Success)
                        {
                            currentItemVersion = vm.Groups[1].Value.Trim();
                        }

                        var avm = appVersionRegex.Match(line);
                        if (avm.Success)
                        {
                            currentItemAppVersion = avm.Groups[1].Value.Trim();
                        }
                    }
                }
            }

            FlushCurrentItem();

            if (entriesList.Count == 0) return (null, null, versions);

            var sortedEntries = entriesList
                .GroupBy(e => e.Version, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderByDescending(e =>
                {
                    var m = SemVerRegex.Match(e.Version);
                    return m.Success ? ParseSemVer(m) : (-1, -1, -1, -1);
                })
                .ToList();

            versions = sortedEntries.Select(e => e.Version).ToList();

            var chosen = allowPreRelease
                ? sortedEntries.FirstOrDefault()
                : sortedEntries.FirstOrDefault(e => !PreReleaseRegex.IsMatch(e.Version));

            if (string.IsNullOrWhiteSpace(chosen.Version))
            {
                chosen = sortedEntries.FirstOrDefault();
            }

            return (chosen.Version, chosen.AppVersion, versions);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to query index.yaml from {RepoUrl} for chart {Chart}", repoUrl, chartName);
            return (null, null, versions);
        }
    }

    private async Task<(string? Version, string? AppVersion, List<string> Versions)> QueryOciTagsAsync(
        string chartName,
        string ociUrl,
        bool allowPreRelease,
        CancellationToken ct)
    {
        var versions = new List<string>();
        try
        {
            var raw = ociUrl;
            if (raw.StartsWith("oci://", StringComparison.OrdinalIgnoreCase))
            {
                raw = raw.Substring("oci://".Length);
            }
            raw = raw.TrimEnd('/');

            if (!raw.EndsWith($"/{chartName}", StringComparison.OrdinalIgnoreCase))
            {
                raw = $"{raw}/{chartName}";
            }

            var firstSlash = raw.IndexOf('/');
            if (firstSlash <= 0) return (null, null, versions);

            var rawRegistry = raw.Substring(0, firstSlash);
            var registry = rawRegistry.Equals("docker.io", StringComparison.OrdinalIgnoreCase) ||
                           rawRegistry.Equals("index.docker.io", StringComparison.OrdinalIgnoreCase)
                ? "registry-1.docker.io"
                : rawRegistry;
            var repository = raw.Substring(firstSlash + 1);

            var client = _httpClientFactory.CreateClient(HttpClientName);
            client.Timeout = RequestTimeout;

            var initialTagsUrl = $"https://{registry}/v2/{repository}/tags/list?n=1000";
            string? bearerToken = null;
            string? basicAuthHeader = null;

            // Probe first page & negotiate auth if needed
            using var probeReq = new HttpRequestMessage(HttpMethod.Get, initialTagsUrl);
            probeReq.Headers.UserAgent.ParseAdd("ControlPlane-HomelabManager/1.0");
            using var probeResp = await client.SendAsync(probeReq, ct);

            string? firstPageJson = null;
            string? nextPageUrl = null;

            if (probeResp.StatusCode == HttpStatusCode.Unauthorized)
            {
                var authHeader = probeResp.Headers.WwwAuthenticate.FirstOrDefault();
                if (authHeader != null && authHeader.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
                {
                    var param = authHeader.Parameter ?? "";
                    var realmMatch = Regex.Match(param, @"realm=""([^""]+)""", RegexOptions.IgnoreCase);
                    var serviceMatch = Regex.Match(param, @"service=""([^""]+)""", RegexOptions.IgnoreCase);
                    var scopeMatch = Regex.Match(param, @"scope=""([^""]+)""", RegexOptions.IgnoreCase);

                    if (realmMatch.Success)
                    {
                        var realm = realmMatch.Groups[1].Value;
                        var tokenUrlBuilder = new StringBuilder(realm);
                        var queryParams = new List<string>();
                        if (serviceMatch.Success) queryParams.Add($"service={Uri.EscapeDataString(serviceMatch.Groups[1].Value)}");
                        if (scopeMatch.Success) queryParams.Add($"scope={Uri.EscapeDataString(scopeMatch.Groups[1].Value)}");
                        else queryParams.Add($"scope=repository:{repository}:pull");

                        if (queryParams.Count > 0)
                        {
                            tokenUrlBuilder.Append(realm.Contains('?') ? "&" : "?");
                            tokenUrlBuilder.Append(string.Join("&", queryParams));
                        }

                        using var tokenReq = new HttpRequestMessage(HttpMethod.Get, tokenUrlBuilder.ToString());
                        tokenReq.Headers.UserAgent.ParseAdd("ControlPlane-HomelabManager/1.0");

                        if (_credentialStore != null)
                        {
                            var creds = _credentialStore.TryGetCredentials(registry) ?? _credentialStore.TryGetCredentials(rawRegistry);
                            if (creds != null && !string.IsNullOrWhiteSpace(creds.Value.Password))
                            {
                                var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{creds.Value.Username}:{creds.Value.Password}"));
                                tokenReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", encoded);
                            }
                        }

                        using var tokenResp = await client.SendAsync(tokenReq, ct);
                        if (tokenResp.IsSuccessStatusCode)
                        {
                            var tokenBody = await tokenResp.Content.ReadAsStringAsync(ct);
                            using var tokenDoc = JsonDocument.Parse(tokenBody);
                            if (tokenDoc.RootElement.TryGetProperty("token", out var tProp) ||
                                tokenDoc.RootElement.TryGetProperty("access_token", out tProp))
                            {
                                bearerToken = tProp.GetString();
                            }
                        }
                    }
                }
                else if (authHeader != null && authHeader.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase) && _credentialStore != null)
                {
                    var creds = _credentialStore.TryGetCredentials(registry) ?? _credentialStore.TryGetCredentials(rawRegistry);
                    if (creds != null && !string.IsNullOrWhiteSpace(creds.Value.Password))
                    {
                        basicAuthHeader = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{creds.Value.Username}:{creds.Value.Password}"));
                    }
                }

                if (string.IsNullOrWhiteSpace(bearerToken) && string.IsNullOrWhiteSpace(basicAuthHeader))
                {
                    return (null, null, versions);
                }

                using var authReq = new HttpRequestMessage(HttpMethod.Get, initialTagsUrl);
                authReq.Headers.UserAgent.ParseAdd("ControlPlane-HomelabManager/1.0");
                if (!string.IsNullOrWhiteSpace(bearerToken))
                    authReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
                else if (!string.IsNullOrWhiteSpace(basicAuthHeader))
                    authReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicAuthHeader);

                using var authResp = await client.SendAsync(authReq, ct);
                if (!authResp.IsSuccessStatusCode) return (null, null, versions);
                firstPageJson = await authResp.Content.ReadAsStringAsync(ct);
                nextPageUrl = ExtractNextOciLink(authResp, registry);
            }
            else if (!probeResp.IsSuccessStatusCode)
            {
                return (null, null, versions);
            }
            else
            {
                firstPageJson = await probeResp.Content.ReadAsStringAsync(ct);
                nextPageUrl = ExtractNextOciLink(probeResp, registry);
            }

            void CollectTagsFromJson(string jsonText)
            {
                using var doc = JsonDocument.Parse(jsonText);
                if (doc.RootElement.TryGetProperty("tags", out var tagsProp) && tagsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tagElem in tagsProp.EnumerateArray())
                    {
                        var tagStr = tagElem.GetString();
                        if (!string.IsNullOrWhiteSpace(tagStr) && SemVerRegex.IsMatch(tagStr))
                        {
                            versions.Add(tagStr.Trim());
                        }
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(firstPageJson))
            {
                CollectTagsFromJson(firstPageJson);
            }

            // Follow OCI Link pagination up to 4 additional pages
            int pageCount = 1;
            while (!string.IsNullOrWhiteSpace(nextPageUrl) && pageCount++ < 5)
            {
                using var pageReq = new HttpRequestMessage(HttpMethod.Get, nextPageUrl);
                pageReq.Headers.UserAgent.ParseAdd("ControlPlane-HomelabManager/1.0");
                if (!string.IsNullOrWhiteSpace(bearerToken))
                    pageReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
                else if (!string.IsNullOrWhiteSpace(basicAuthHeader))
                    pageReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicAuthHeader);

                using var pageResp = await client.SendAsync(pageReq, ct);
                if (!pageResp.IsSuccessStatusCode) break;

                var pageJson = await pageResp.Content.ReadAsStringAsync(ct);
                CollectTagsFromJson(pageJson);
                nextPageUrl = ExtractNextOciLink(pageResp, registry);
            }

            var sorted = SortVersionsDescending(versions);

            string? candidateVersion = allowPreRelease
                ? sorted.FirstOrDefault()
                : sorted.FirstOrDefault(v => !PreReleaseRegex.IsMatch(v)) ?? sorted.FirstOrDefault();

            return (candidateVersion, candidateVersion, sorted);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to query OCI tags from {RepoUrl} for chart {Chart}", ociUrl, chartName);
            return (null, null, versions);
        }
    }

    private static string? ExtractNextOciLink(HttpResponseMessage resp, string registry)
    {
        if (!resp.Headers.TryGetValues("Link", out var linkValues)) return null;
        foreach (var linkHeader in linkValues)
        {
            var match = Regex.Match(linkHeader, @"<([^>]+)>;\s*rel=""?next""?", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                var rel = match.Groups[1].Value.Trim();
                if (rel.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                {
                    return rel;
                }
                if (!rel.StartsWith('/')) rel = "/" + rel;
                return $"https://{registry}{rel}";
            }
        }
        return null;
    }

    private static List<string> SortVersionsDescending(IEnumerable<string> versions)
    {
        return versions
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(v =>
            {
                var m = SemVerRegex.Match(v);
                return m.Success ? ParseSemVer(m) : (-1, -1, -1, -1);
            })
            .ToList();
    }

    private static string? ResolveEffectiveRepoUrl(string chartName, string? repoUrl)
    {
        if (!string.IsNullOrWhiteSpace(repoUrl))
        {
            return repoUrl.Trim();
        }

        var catalogItem = HelmCatalogService.CuratedCatalog.FirstOrDefault(c =>
            c.ChartName.Equals(chartName, StringComparison.OrdinalIgnoreCase) ||
            c.Id.Equals(chartName, StringComparison.OrdinalIgnoreCase));
        return catalogItem?.RepoUrl;
    }

    private static string NormalizeRepoUrlForCache(string? url) =>
        string.IsNullOrWhiteSpace(url) ? "" : url.Trim().TrimEnd('/').ToLowerInvariant();

    private static string NormalizeRepoUrlForComparison(string url)
    {
        var trimmed = url.Trim().TrimEnd('/');
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return trimmed.Substring("https://".Length).ToLowerInvariant();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return trimmed.Substring("http://".Length).ToLowerInvariant();
        return trimmed.ToLowerInvariant();
    }

    private void SaveToCache(string key, string cacheKey, HelmChartUpdateInfoDto result)
    {
        var ttl = string.IsNullOrWhiteSpace(result.LatestVersion) ? NegativeCacheDuration : CacheDuration;
        _latestResults[key] = result;
        _cache.Set(cacheKey, result, ttl);
    }

    private static string BuildKey(string chartName, string version, string? effectiveRepoUrl) =>
        $"{chartName.Trim().ToLowerInvariant()}:{version.Trim().ToLowerInvariant()}:{NormalizeRepoUrlForCache(effectiveRepoUrl)}";

    private static (int Major, int Minor, int Patch, int Build) ParseSemVer(Match m)
    {
        var major = int.Parse(m.Groups["major"].Value);
        var minor = m.Groups["minor"].Success ? int.Parse(m.Groups["minor"].Value) : 0;
        var patch = m.Groups["patch"].Success ? int.Parse(m.Groups["patch"].Value) : 0;
        var build = m.Groups["build"].Success ? int.Parse(m.Groups["build"].Value) : 0;
        return (major, minor, patch, build);
    }

    private static int CompareVersions(
        (int Major, int Minor, int Patch, int Build) a,
        (int Major, int Minor, int Patch, int Build) b)
    {
        if (a.Major != b.Major) return a.Major.CompareTo(b.Major);
        if (a.Minor != b.Minor) return a.Minor.CompareTo(b.Minor);
        if (a.Patch != b.Patch) return a.Patch.CompareTo(b.Patch);
        return a.Build.CompareTo(b.Build);
    }

    private record ArtifactHubCandidate(
        string Name,
        string Version,
        string? AppVersion,
        string? RepoUrl,
        string? RepoName,
        bool Official,
        bool VerifiedPublisher,
        bool Deprecated,
        int Stars,
        int ProductionOrganizationsCount
    );
}
