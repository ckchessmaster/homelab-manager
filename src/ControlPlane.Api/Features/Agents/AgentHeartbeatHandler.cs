using System.Collections.Concurrent;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Storage;
using Microsoft.EntityFrameworkCore;

namespace ControlPlane.Api.Features.Agents;

public class AgentHeartbeatHandler
{
    private static readonly ConcurrentDictionary<(Guid HostId, string ReportedHostname), DateTimeOffset> LastMismatchWarning = new();
    private static readonly TimeSpan DefaultMismatchWarningInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// CamelCase (web-default) JSON options matching the agent WebSocket hub wire format,
    /// used to persist package snapshots for security audit enrichment.
    /// </summary>
    internal static readonly System.Text.Json.JsonSerializerOptions HeartbeatJsonOptions =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AgentConnectionManager _connectionManager;
    private readonly ILogger<AgentHeartbeatHandler> _logger;
    private readonly TimeSpan _mismatchWarningInterval;

    public AgentHeartbeatHandler(
        IServiceScopeFactory scopeFactory,
        AgentConnectionManager connectionManager,
        ILogger<AgentHeartbeatHandler> logger,
        TimeSpan? mismatchWarningInterval = null)
    {
        _scopeFactory = scopeFactory;
        _connectionManager = connectionManager;
        _logger = logger;
        _mismatchWarningInterval = mismatchWarningInterval ?? DefaultMismatchWarningInterval;
    }

    public async Task HandleHeartbeatAsync(Guid hostId, AgentHeartbeatMessage message, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var host = await db.Hosts.FirstOrDefaultAsync(h => h.Id == hostId, cancellationToken);
        if (host == null)
        {
            _logger.LogWarning("Received heartbeat for unknown host ID {HostId}", hostId);
            return;
        }

        host.Agent.Installed = true;
        host.Agent.LastSeenAt = DateTimeOffset.UtcNow;
        if (!string.IsNullOrWhiteSpace(message.AgentVersion))
        {
            host.Agent.Version = message.AgentVersion;
        }
        host.Agent.PendingReboot = message.PendingReboot;
        if (message.PackageSummary != null)
        {
            host.Agent.UpgradablePackagesCount = message.PackageSummary.UpgradableCount;
            host.Agent.SecurityPackagesCount = message.PackageSummary.SecurityCount;

            if (!string.IsNullOrWhiteSpace(message.PackageSummary.OsDistro))
            {
                host.Agent.OsDistro = message.PackageSummary.OsDistro;
            }
            if (!string.IsNullOrWhiteSpace(message.PackageSummary.OsVersion))
            {
                host.Agent.OsVersion = message.PackageSummary.OsVersion;
            }
            if (!string.IsNullOrWhiteSpace(message.PackageSummary.OsCodename))
            {
                host.Agent.OsCodename = message.PackageSummary.OsCodename;
            }
            if (message.PackageSummary.SecurityPackages is { Count: > 0 })
            {
                host.Agent.SecurityPackagesJson = System.Text.Json.JsonSerializer.Serialize(
                    message.PackageSummary.SecurityPackages,
                    HeartbeatJsonOptions);
            }
            else if (message.PackageSummary.SecurityPackages is not null
                     || message.PackageSummary.UpgradableCount == 0
                     || message.PackageSummary.SecurityCount == 0)
            {
                // Clear stale package snapshots when a patched host reports zero
                // upgradable/security packages or an explicit empty list.
                host.Agent.SecurityPackagesJson = null;
            }
        }

        if (!string.IsNullOrWhiteSpace(message.Hostname)
            && !string.Equals(host.Hostname, message.Hostname, StringComparison.OrdinalIgnoreCase))
        {
            if (ShouldEmitMismatchWarning(host.Id, message.Hostname, DateTimeOffset.UtcNow, _mismatchWarningInterval))
            {
                _logger.LogWarning(
                    "Agent hostname mismatch for host {HostId}: DB expects '{DbHostname}' but agent reported '{AgentHostname}' (subsequent mismatches throttled to Debug for {ThrottleInterval})",
                    host.Id, host.Hostname, message.Hostname, _mismatchWarningInterval);
            }
            else
            {
                _logger.LogDebug(
                    "Agent hostname mismatch for host {HostId}: DB expects '{DbHostname}' but agent reported '{AgentHostname}'",
                    host.Id, host.Hostname, message.Hostname);
            }
        }
        else if (!string.IsNullOrWhiteSpace(message.Hostname))
        {
            ClearMismatchWarningsForHost(host.Id);
        }

        // Auto-refine OsFamily if host was set to generic debian but agent reports Ubuntu kernel
        if (string.Equals(host.OsFamily, "linux_debian", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(message.KernelVersion)
            && message.KernelVersion.Contains("ubuntu", StringComparison.OrdinalIgnoreCase))
        {
            host.OsFamily = "linux_ubuntu";
            _logger.LogInformation("Refined OsFamily for host {Hostname} ({HostId}) to 'linux_ubuntu' based on kernel '{Kernel}'",
                host.Hostname, host.Id, message.KernelVersion);
        }

        host.UpdatedAt = DateTimeOffset.UtcNow;

        await db.SaveChangesAsync(cancellationToken);
        _connectionManager.UpdateHeartbeat(hostId, message);

        if (message.Hardware != null)
        {
            var hwService = scope.ServiceProvider.GetService<Features.Hosts.Hardware.IHostHardwareService>();
            if (hwService != null)
            {
                await hwService.ProcessAgentHardwareHeartbeatAsync(hostId, message.Hardware, cancellationToken);
            }
        }

        if (message.WindowsLicense != null)
        {
            var licenseService = scope.ServiceProvider.GetService<Features.Hosts.WindowsLicense.IWindowsLicenseService>();
            if (licenseService != null)
            {
                await licenseService.ProcessAgentWindowsLicenseHeartbeatAsync(hostId, message.WindowsLicense, cancellationToken);
            }
        }

        _logger.LogDebug(
            "Processed heartbeat for {Hostname} ({HostId}): RebootNeeded={Reboot}, UpgradablePkgs={Pkgs}",
            host.Hostname,
            host.Id,
            host.Agent.PendingReboot,
            host.Agent.UpgradablePackagesCount
        );
    }

    internal static bool ShouldEmitMismatchWarning(
        Guid hostId,
        string reportedHostname,
        DateTimeOffset now,
        TimeSpan throttleInterval)
    {
        var key = (hostId, reportedHostname.Trim().ToLowerInvariant());

        while (true)
        {
            if (!LastMismatchWarning.TryGetValue(key, out var lastLogged))
            {
                if (LastMismatchWarning.TryAdd(key, now))
                {
                    return true;
                }

                continue;
            }

            if (now - lastLogged < throttleInterval)
            {
                return false;
            }

            if (LastMismatchWarning.TryUpdate(key, now, lastLogged))
            {
                return true;
            }
        }
    }

    private static void ClearMismatchWarningsForHost(Guid hostId)
    {
        foreach (var key in LastMismatchWarning.Keys)
        {
            if (key.HostId == hostId)
            {
                LastMismatchWarning.TryRemove(key, out _);
            }
        }
    }
}
