using System.Collections.Concurrent;
using System.Text.Json;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;

namespace ControlPlane.Api.Features.Adapters.Kubernetes.Helm;

public interface IHelmRepoStore
{
    Task SaveReleaseRepoAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        string chartName,
        string repoUrl,
        CancellationToken ct = default);

    Task<string?> GetReleaseRepoAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        string? chartName = null,
        CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, string>> GetAllMappingsAsync(CancellationToken ct = default);
}

public class HelmRepoStore : IHelmRepoStore
{
    public const string SettingsKey = "Helm:ChartRepositories";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<HelmRepoStore> _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _mappings = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _hydrated;

    public HelmRepoStore(IServiceScopeFactory scopeFactory, ILogger<HelmRepoStore> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task SaveReleaseRepoAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        string chartName,
        string repoUrl,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoUrl)) return;

        await EnsureHydratedAsync(ct);

        var cleanUrl = repoUrl.Trim();
        var relKey = BuildReleaseKey(clusterId, namespaceName, releaseName);
        _mappings[relKey] = cleanUrl;

        if (!string.IsNullOrWhiteSpace(chartName) && !chartName.StartsWith("oci://", StringComparison.OrdinalIgnoreCase))
        {
            _mappings[BuildChartKey(chartName)] = cleanUrl;
        }

        await PersistAsync(ct);
    }

    public async Task<string?> GetReleaseRepoAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        string? chartName = null,
        CancellationToken ct = default)
    {
        await EnsureHydratedAsync(ct);

        var relKey = BuildReleaseKey(clusterId, namespaceName, releaseName);
        if (_mappings.TryGetValue(relKey, out var relRepo) && !string.IsNullOrWhiteSpace(relRepo))
        {
            return relRepo;
        }

        if (!string.IsNullOrWhiteSpace(chartName))
        {
            var chartKey = BuildChartKey(chartName);
            if (_mappings.TryGetValue(chartKey, out var chartRepo) && !string.IsNullOrWhiteSpace(chartRepo))
            {
                return chartRepo;
            }
        }

        return null;
    }

    public async Task<IReadOnlyDictionary<string, string>> GetAllMappingsAsync(CancellationToken ct = default)
    {
        await EnsureHydratedAsync(ct);
        return new Dictionary<string, string>(_mappings, StringComparer.OrdinalIgnoreCase);
    }

    public static string BuildReleaseKey(string clusterId, string namespaceName, string releaseName) =>
        $"rel:{(clusterId ?? "").Trim().ToLowerInvariant()}:{(namespaceName ?? "").Trim().ToLowerInvariant()}:{(releaseName ?? "").Trim().ToLowerInvariant()}";

    public static string BuildChartKey(string chartName) =>
        $"chart:{(chartName ?? "").Trim().ToLowerInvariant()}";

    private async Task EnsureHydratedAsync(CancellationToken ct)
    {
        if (_hydrated) return;

        await _writeLock.WaitAsync(ct);
        try
        {
            if (_hydrated) return;

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetService<ControlPlaneDbContext>();
            if (db == null)
            {
                _hydrated = true;
                return;
            }

            var setting = await db.SystemSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Key == SettingsKey, ct);

            if (setting != null && !string.IsNullOrWhiteSpace(setting.ValueJson))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(setting.ValueJson);
                if (parsed != null)
                {
                    foreach (var kv in parsed)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                        {
                            _mappings[kv.Key] = kv.Value;
                        }
                    }
                }
            }

            _hydrated = true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not hydrate Helm repository mappings from SystemSettings");
            _hydrated = true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task PersistAsync(CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetService<ControlPlaneDbContext>();
            if (db == null) return;

            var snapshot = new Dictionary<string, string>(_mappings, StringComparer.OrdinalIgnoreCase);
            var json = JsonSerializer.Serialize(snapshot);

            var existing = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == SettingsKey, ct);
            if (existing == null)
            {
                db.SystemSettings.Add(new SystemSetting
                {
                    Key = SettingsKey,
                    ValueJson = json,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
            }
            else
            {
                existing.ValueJson = json;
                existing.UpdatedAt = DateTimeOffset.UtcNow;
            }

            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist Helm repository mappings to SystemSettings");
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
