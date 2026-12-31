using System.Collections.Concurrent;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ControlPlane.Api.Features.Agents;

public class MassAgentUpdateService
{
    private readonly ControlPlaneDbContext _db;
    private readonly AgentConnectionManager _connectionManager;
    private readonly AgentBinaryService _binaryService;
    private readonly IConfiguration _configuration;
    private readonly ILogger<MassAgentUpdateService> _logger;

    private static readonly ConcurrentDictionary<Guid, MassUpdateBatchResult> ActiveBatches = new();

    public MassAgentUpdateService(
        ControlPlaneDbContext db,
        AgentConnectionManager connectionManager,
        AgentBinaryService binaryService,
        IConfiguration configuration,
        ILogger<MassAgentUpdateService> logger)
    {
        _db = db;
        _connectionManager = connectionManager;
        _binaryService = binaryService;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<AgentVersionInfoDto> GetVersionInfoAsync(CancellationToken ct = default)
    {
        var targetVersion = _binaryService.GetSyncedTargetVersion();
        var supportedArchitectures = _binaryService.GetAvailableArchitectures();
        var binariesAvailable = !string.IsNullOrWhiteSpace(targetVersion) && supportedArchitectures.Count > 0;
        var hosts = await _db.Hosts.AsNoTracking().Where(h => h.Agent.Installed).ToListAsync(ct);

        var outdatedList = new List<OutdatedHostSummaryDto>();
        var onlineOutdatedCount = 0;

        if (binariesAvailable)
        {
            foreach (var host in hosts)
            {
                var isOutdated = IsAgentOutdated(host.Agent.Version, targetVersion);

                if (isOutdated)
                {
                    var isOnline = _connectionManager.IsOnline(host.Id);
                    if (isOnline) onlineOutdatedCount++;

                    outdatedList.Add(new OutdatedHostSummaryDto(
                        host.Id,
                        host.Hostname,
                        host.Agent.Version ?? "unknown",
                        isOnline
                    ));
                }
            }
        }

        return new AgentVersionInfoDto(
            ServerVersion: binariesAvailable ? targetVersion : null,
            SupportedArchitectures: supportedArchitectures,
            TotalInstalledAgents: hosts.Count,
            OutdatedAgentsCount: outdatedList.Count,
            OnlineOutdatedCount: onlineOutdatedCount,
            OutdatedHosts: outdatedList,
            BinariesAvailable: binariesAvailable
        );
    }

    public async Task<MassUpdateBatchResult> TriggerMassUpdateAsync(
        MassUpdateRequest request,
        string serverBaseUrl,
        CancellationToken ct = default)
    {
        var targetVersion = _binaryService.GetSyncedTargetVersion();
        var availableArchs = _binaryService.GetAvailableArchitectures();
        var batchId = Guid.NewGuid();

        if (string.IsNullOrWhiteSpace(targetVersion) || availableArchs.Count == 0)
        {
            _logger.LogWarning("Mass agent update batch {BatchId} rejected: agent binaries are not synced on this server.", batchId);
            return new MassUpdateBatchResult(
                BatchId: batchId,
                TotalTargeted: 0,
                DispatchedCount: 0,
                SkippedOfflineCount: 0,
                Details: new List<HostUpdateStatusDto>(),
                BinariesUnavailable: true,
                ErrorMessage: "Agent binaries are not synced yet. Sync binaries in Settings before dispatching updates."
            );
        }

        _logger.LogInformation("Initiating mass agent update batch {BatchId} to version {TargetVersion}...", batchId, targetVersion);

        var query = _db.Hosts.AsNoTracking().Where(h => h.Agent.Installed);

        if (request.HostIds != null && request.HostIds.Count > 0)
        {
            query = query.Where(h => request.HostIds.Contains(h.Id));
        }

        var targets = await query.ToListAsync(ct);
        if ((request.HostIds == null || request.HostIds.Count == 0) && request.AllOutdated)
        {
            targets = targets.Where(h => IsAgentOutdated(h.Agent.Version, targetVersion)).ToList();
        }
        var details = new List<HostUpdateStatusDto>();
        var dispatched = 0;
        var skippedOffline = 0;

        foreach (var host in targets)
        {
            var isOnline = _connectionManager.IsOnline(host.Id);
            if (!isOnline)
            {
                skippedOffline++;
                details.Add(new HostUpdateStatusDto(
                    host.Id,
                    host.Hostname,
                    host.Agent.Version ?? "unknown",
                    targetVersion,
                    "SkippedOffline",
                    "Agent is currently offline; update cannot be dispatched in-band."
                ));
                continue;
            }

            // Determine architecture
            var arch = (host.OsFamily?.Contains("arm", StringComparison.OrdinalIgnoreCase) ?? false)
                ? "linux-arm64"
                : (host.OsFamily?.Contains("windows", StringComparison.OrdinalIgnoreCase) ?? false)
                    ? "windows-amd64"
                    : "linux-amd64";

            if (_binaryService.GetBinaryPath(arch) == null)
            {
                details.Add(new HostUpdateStatusDto(
                    host.Id,
                    host.Hostname,
                    host.Agent.Version ?? "unknown",
                    targetVersion,
                    "SkippedMissingBinary",
                    $"Agent binary for '{arch}' is not available on this server. Sync binaries in Settings."
                ));
                continue;
            }

            if (!IsAgentOutdated(host.Agent.Version, targetVersion))
            {
                details.Add(new HostUpdateStatusDto(
                    host.Id,
                    host.Hostname,
                    host.Agent.Version ?? "unknown",
                    targetVersion,
                    "SkippedNotNewer",
                    $"Agent v{host.Agent.Version?.TrimStart('v', 'V') ?? "unknown"} is already at or newer than target v{targetVersion}; downgrades are blocked."
                ));
                continue;
            }

            var session = _connectionManager.GetSession(host.Id);
            string effectiveBaseUrl;
            if (!string.IsNullOrWhiteSpace(session?.InboundHost))
            {
                var scheme = !string.IsNullOrWhiteSpace(session.InboundScheme) ? session.InboundScheme : "http";
                if (scheme.Equals("wss", StringComparison.OrdinalIgnoreCase)) scheme = "https";
                else if (scheme.Equals("ws", StringComparison.OrdinalIgnoreCase)) scheme = "http";

                var hubUrl = _configuration["ControlPlane:HubUrl"];
                if (!string.IsNullOrWhiteSpace(hubUrl) && Uri.TryCreate(hubUrl, UriKind.Absolute, out var hubUri))
                {
                    if (hubUri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase) || hubUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                    {
                        scheme = "https";
                    }
                }

                effectiveBaseUrl = $"{scheme}://{session.InboundHost}";
            }
            else
            {
                effectiveBaseUrl = ResolveLanAddress(serverBaseUrl, _configuration);
            }
            var downloadUrl = $"{effectiveBaseUrl.TrimEnd('/')}/api/v1/agents/binaries/{arch}?version={Uri.EscapeDataString(targetVersion)}";
            var jobId = Guid.NewGuid();

            var envelope = new AgentCommandEnvelope
            {
                Type = "CMD_SELF_UPDATE",
                JobId = jobId,
                Command = downloadUrl,
                Args = new[] { targetVersion },
                DownloadUrl = downloadUrl,
                TargetVersion = targetVersion
            };

            var sent = await _connectionManager.SendCommandAsync(host.Id, envelope, ct);
            if (sent)
            {
                dispatched++;
                details.Add(new HostUpdateStatusDto(
                    host.Id,
                    host.Hostname,
                    host.Agent.Version ?? "unknown",
                    targetVersion,
                    "Dispatched",
                    $"Self-update command dispatched to agent (target {targetVersion})."
                ));
            }
            else
            {
                details.Add(new HostUpdateStatusDto(
                    host.Id,
                    host.Hostname,
                    host.Agent.Version ?? "unknown",
                    targetVersion,
                    "Failed",
                    "Failed to transmit self-update envelope over active WebSocket."
                ));
            }
        }

        var batchResult = new MassUpdateBatchResult(
            BatchId: batchId,
            TotalTargeted: targets.Count,
            DispatchedCount: dispatched,
            SkippedOfflineCount: skippedOffline,
            Details: details
        );

        ActiveBatches[batchId] = batchResult;
        return batchResult;
    }

    public MassUpdateBatchResult? GetBatchStatus(Guid batchId)
    {
        ActiveBatches.TryGetValue(batchId, out var result);
        return result;
    }

    public static bool IsAgentOutdated(string? agentVersion, string? targetVersion)
    {
        if (string.IsNullOrWhiteSpace(targetVersion))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(agentVersion))
        {
            return true;
        }

        var cmp = AgentVersionComparer.Compare(agentVersion, targetVersion);
        return cmp.HasValue && cmp.Value < 0;
    }

    public static string ResolveLanAddress(string defaultUrl, IConfiguration? config = null)
    {
        var hubUrl = config?["ControlPlane:HubUrl"];
        if (!string.IsNullOrWhiteSpace(hubUrl) && Uri.TryCreate(hubUrl, UriKind.Absolute, out var hubUri))
        {
            var scheme = hubUri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
            return $"{scheme}://{hubUri.Authority}";
        }

        if (!defaultUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) && !defaultUrl.Contains("127.0.0.1"))
        {
            return defaultUrl;
        }

        try
        {
            using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, 0);
            socket.Connect("8.8.8.8", 65530);
            if (socket.LocalEndPoint is System.Net.IPEndPoint endPoint)
            {
                var uri = new Uri(defaultUrl);
                var path = (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/") ? "" : uri.AbsolutePath;
                return $"{uri.Scheme}://{endPoint.Address}:{uri.Port}{path}";
            }
        }
        catch
        {
            // fallback
        }
        return defaultUrl;
    }
}

public record MassUpdateRequest(
    List<Guid>? HostIds = null,
    bool AllOutdated = true
);

public record HostUpdateStatusDto(
    Guid HostId,
    string Hostname,
    string CurrentVersion,
    string TargetVersion,
    string Status,
    string? Message
);

public record MassUpdateBatchResult(
    Guid BatchId,
    int TotalTargeted,
    int DispatchedCount,
    int SkippedOfflineCount,
    List<HostUpdateStatusDto> Details,
    bool BinariesUnavailable = false,
    string? ErrorMessage = null
);

public record AgentVersionInfoDto(
    string? ServerVersion,
    IReadOnlyList<string> SupportedArchitectures,
    int TotalInstalledAgents,
    int OutdatedAgentsCount,
    int OnlineOutdatedCount,
    List<OutdatedHostSummaryDto> OutdatedHosts,
    bool BinariesAvailable = false
);

public record OutdatedHostSummaryDto(
    Guid HostId,
    string Hostname,
    string CurrentVersion,
    bool IsOnline
);
