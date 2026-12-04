using System.Collections.Concurrent;
using ControlPlane.Api.Features.Notifications;
using ControlPlane.Api.Storage;
using Microsoft.EntityFrameworkCore;

namespace ControlPlane.Api.Features.Agents;

public class AgentLivenessBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AgentConnectionManager _connectionManager;
    private readonly IPushNotificationService? _pushNotifications;
    private readonly ILogger<AgentLivenessBackgroundService> _logger;
    private readonly TimeSpan _checkInterval = TimeSpan.FromSeconds(15);
    private readonly TimeSpan _offlineThreshold = TimeSpan.FromSeconds(30);
    private readonly TimeSpan _notificationOfflineThreshold = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<Guid, byte> _knownOnlineHostIds = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _notifiedOfflineHostIds = new();

    public AgentLivenessBackgroundService(
        IServiceScopeFactory scopeFactory,
        AgentConnectionManager connectionManager,
        ILogger<AgentLivenessBackgroundService> logger,
        IPushNotificationService? pushNotifications = null)
    {
        _scopeFactory = scopeFactory;
        _connectionManager = connectionManager;
        _logger = logger;
        _pushNotifications = pushNotifications;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Agent Liveness background service started");

        try
        {
            await CheckLivenessAsync(seedOnly: true, stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Initial agent liveness check failed during startup");
        }

        using var timer = new PeriodicTimer(_checkInterval);

        while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await CheckLivenessAsync(seedOnly: false, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error while checking agent liveness");
            }
        }

        _logger.LogInformation("Agent Liveness background service stopped");
    }

    public async Task CheckLivenessAsync(bool seedOnly = false, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var now = DateTimeOffset.UtcNow;
        var cutoff = now - _offlineThreshold;
        var notifyCutoff = now - _notificationOfflineThreshold;

        var allHosts = await db.Hosts
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        // Sync presence for any hosts recently seen by peer pods
        var activeThreshold = now - TimeSpan.FromSeconds(45);
        var recentlyActiveHosts = allHosts
            .Where(h => h.Agent?.Installed == true && h.Agent.LastSeenAt != null && h.Agent.LastSeenAt >= activeThreshold)
            .Select(h => (h.Id, h.Agent!.LastSeenAt!.Value));

        _connectionManager.SyncRemotePresence(recentlyActiveHosts);

        foreach (var host in allHosts)
        {
            if (host.Agent?.Installed != true) continue;

            var isOnlineNow = _connectionManager.IsOnline(host.Id) ||
                              (host.Agent.LastSeenAt != null && host.Agent.LastSeenAt >= cutoff);
            if (isOnlineNow)
            {
                _knownOnlineHostIds[host.Id] = 1;
                _notifiedOfflineHostIds.TryRemove(host.Id, out _);
            }
        }

        var offlineCandidateHosts = allHosts
            .Where(h => h.Agent?.Installed == true && h.Agent.LastSeenAt != null && h.Agent.LastSeenAt < cutoff)
            .ToList();

        if (seedOnly)
        {
            return;
        }

        HashSet<Guid>? hostsWithActiveJobs = null;

        foreach (var host in offlineCandidateHosts)
        {
            if (_connectionManager.IsOnline(host.Id))
            {
                // Active socket still registered, do not mark offline
                continue;
            }

            _logger.LogDebug(
                "Host {Hostname} ({HostId}) is offline (last seen: {LastSeenAt})",
                host.Hostname,
                host.Id,
                host.Agent.LastSeenAt
            );

            if (_pushNotifications is null ||
                host.Agent.LastSeenAt >= notifyCutoff ||
                !_knownOnlineHostIds.ContainsKey(host.Id) ||
                _notifiedOfflineHostIds.ContainsKey(host.Id))
            {
                continue;
            }

            hostsWithActiveJobs ??= (await db.UpdateJobs
                .AsNoTracking()
                .Where(j => new[] { "Pending", "Running", "Verifying", "AwaitingReconnect", "AwaitingApproval" }.Contains(j.Status))
                .Select(j => j.TargetHostId)
                .Distinct()
                .ToListAsync(cancellationToken))
                .ToHashSet();

            if (hostsWithActiveJobs.Contains(host.Id))
            {
                continue;
            }

            if (_notifiedOfflineHostIds.TryAdd(host.Id, now))
            {
                var hostLabel = string.IsNullOrWhiteSpace(host.FriendlyName) ? host.Hostname : host.FriendlyName;
                _ = _pushNotifications.NotifyAsync(
                    PushNotificationCategory.HostOffline,
                    new PushNotificationPayload(
                        Title: $"Host Offline: {hostLabel}",
                        Body: $"Agent on {host.Hostname} ({host.IpAddress}) stopped sending heartbeats.",
                        Url: "/?tab=hosts",
                        Tag: $"host-offline-{host.Id}",
                        HostId: host.Id
                    ),
                    CancellationToken.None);
            }
        }
    }
}
