using System.Collections.Concurrent;

namespace ControlPlane.Api.Features.Adapters.Proxmox;

/// <summary>
/// Short-TTL in-memory cache of Proxmox cluster VM/LXC resource snapshots so host listing and vitals
/// endpoints can provide hypervisor-level fallback telemetry without hammering Proxmox VE APIs.
/// </summary>
public class ProxmoxVitalsCache
{
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromMilliseconds(2500);

    private readonly ConcurrentDictionary<string, CachedEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<ProxmoxVitalsCache> _logger;

    private sealed record CachedEntry(DateTimeOffset FetchedAt, List<ProxmoxClusterResourceDto> Resources);

    public ProxmoxVitalsCache(ILogger<ProxmoxVitalsCache> logger)
    {
        _logger = logger;
    }

    public async Task<List<ProxmoxClusterResourceDto>> GetResourcesAsync(
        IProxmoxClientFactory factory,
        string? instanceId,
        CancellationToken ct = default)
    {
        var key = string.IsNullOrWhiteSpace(instanceId) ? "__default__" : instanceId.Trim();
        var now = DateTimeOffset.UtcNow;

        if (_cache.TryGetValue(key, out var existing) && now - existing.FetchedAt < DefaultTtl)
        {
            return existing.Resources;
        }

        var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (_cache.TryGetValue(key, out existing) && now - existing.FetchedAt < DefaultTtl)
            {
                return existing.Resources;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(FetchTimeout);

            var client = await factory.GetClientAsync(instanceId, timeoutCts.Token);
            var resources = await client.DiscoverClusterResourcesAsync(timeoutCts.Token);
            _cache[key] = new CachedEntry(DateTimeOffset.UtcNow, resources);
            return resources;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Proxmox fallback resource query failed for instance '{InstanceKey}'", key);
            if (_cache.TryGetValue(key, out existing))
            {
                return existing.Resources;
            }

            var empty = new List<ProxmoxClusterResourceDto>();
            _cache[key] = new CachedEntry(DateTimeOffset.UtcNow, empty);
            return empty;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Removes the cached resource snapshot for an instance so the next listing/vitals fetch
    /// re-queries Proxmox VE and reflects freshly dispatched power actions. Locks are intentionally
    /// kept so concurrent readers remain serialized against in-flight fetches.
    /// </summary>
    public void Invalidate(string? instanceId)
    {
        var key = string.IsNullOrWhiteSpace(instanceId) ? "__default__" : instanceId.Trim();
        _cache.TryRemove(key, out _);
        _logger.LogDebug("Invalidated Proxmox vitals cache entry for instance '{InstanceKey}'", key);
    }
}
