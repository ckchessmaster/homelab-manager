namespace ControlPlane.Api.Features.Adapters.OPNsense;

public record OPNsenseGatewayStatus(
    string Name,
    string Interface,
    string Status,
    double? LatencyMs,
    double? LossPercentage,
    string? Address
);

public record OPNsenseInterfaceInfo(
    string Name,
    string Device,
    string? IpAddress,
    string Status,
    string? Media,
    string? Description = null,
    string? MacAddress = null,
    int? Mtu = null,
    bool Enabled = true
);

public record OPNsenseServiceItem(
    string Id,
    string Name,
    string Description,
    bool Running,
    bool Enabled
);

public record OPNsenseDhcpLease(
    string Ip,
    string Mac,
    string? Hostname,
    string? Starts,
    string? Ends,
    string Status
);

public record OPNsenseFirmwareInfo(
    string Version,
    string Status,
    int UpdatesAvailable,
    List<string>? Packages,
    string? LastCheck,
    bool NeedsReboot = false,
    string? StatusMsg = null,
    string? UpgradeAction = null
);

public record OPNsenseVitalsInfo(
    double[] CpuLoadAverage,
    long MemoryTotalBytes,
    long MemoryUsedBytes,
    double MemoryUsagePercent,
    long DiskTotalBytes,
    long DiskUsedBytes,
    double DiskUsagePercent,
    long UptimeSeconds,
    string UptimeFormatted,
    Dictionary<string, double>? Temperatures,
    string? LastConfigChange
);

public record OPNsenseHAProxyBackendServer(
    string Name,
    string Address,
    int? Port,
    string Status,
    int? ActiveSessions,
    int? CheckDurationMs
);

public record OPNsenseHAProxyStatus(
    bool IsInstalled,
    bool Running,
    List<string> Frontends,
    List<OPNsenseHAProxyBackendServer> Backends,
    string? Message = null
);

public record OPNsenseAcmeCertificate(
    string Id,
    string Name,
    string Description,
    List<string> AltNames,
    string Status,
    DateTimeOffset? ValidFrom,
    DateTimeOffset? ValidTo,
    int? DaysRemaining,
    DateTimeOffset? LastUpdate
);

public record OPNsenseAcmeStatus(
    bool IsInstalled,
    List<OPNsenseAcmeCertificate> Certificates,
    string? Message = null
);

public record OPNsenseSecurityAlert(
    string Timestamp,
    string Threat,
    string Category,
    string Severity,
    string SourceIp,
    int? SourcePort,
    string DestinationIp,
    int? DestinationPort,
    string Protocol,
    string Action
);

public record OPNsenseSecurityStatus(
    bool IsInstalled,
    bool Running,
    string? Model,
    int ThreatCount24h,
    List<OPNsenseSecurityAlert> Alerts
);

/// <summary>
/// A single FreeBSD/OPNsense VuXML vulnerability reported by the firmware audit API.
/// </summary>
public record OPNsenseVuxmlVulnerability(
    string? Identifier,
    string? Title,
    string? Description,
    List<string>? CveIds,
    List<string>? References,
    string? Severity,
    string? Publisher,
    string? PackageVersion,
    string? Range
);

/// <summary>
/// Result of GET /api/core/firmware/audit on an OPNsense appliance.
/// </summary>
public record OPNsenseFirmwareAudit(
    bool Success,
    string? Version,
    List<OPNsenseVuxmlVulnerability> Vulnerabilities,
    string? Error = null
);

public record OPNsenseFirewallStats(
    int TotalFilterRules,
    int TotalAliases,
    int PfStatesCurrent,
    int PfStatesMax,
    double PfStatesPercent,
    int RecentBlockedPacketsCount
);

public record OPNsenseArpEntry(
    string Ip,
    string Mac,
    string Interface,
    string? Hostname,
    string? Manufacturer,
    bool Expired
);

public record OPNsenseTelemetryResponse(
    string Hostname,
    string Version,
    string Status,
    List<OPNsenseGatewayStatus> Gateways,
    List<OPNsenseInterfaceInfo> Interfaces,
    List<OPNsenseServiceItem> Services,
    DateTimeOffset Timestamp
);

public record OPNsenseRestartServiceRequest(
    string ServiceName
);

public record OPNsenseServiceActionResult(
    bool Success,
    string Message
);

public static class OPNsenseSourceStatus
{
    public const string Ok = "ok";
    public const string Unavailable = "unavailable";
    public const string Unsupported = "unsupported";
}

public record OPNsenseLayerFetchResult<T>(
    string SourceStatus,
    List<T> Items,
    string? Message = null
);

public record OPNsenseFilterRule(
    string? Uuid,
    string? Description,
    string? Interface,
    string? Action,
    string? Protocol,
    string? Source,
    string? Destination,
    string? DestinationPort,
    bool Enabled
);

public record OPNsenseNatRule(
    string? Uuid,
    string? Description,
    string? Interface,
    string? Protocol,
    string? ExternalPort,
    string? TargetIp,
    string? TargetPort,
    bool Enabled
);

public record OPNsenseWireGuardPeer(
    string Type,
    string? Name,
    string? PublicKey,
    string? Endpoint,
    string? AllowedIps,
    string? LatestHandshake,
    long? TransferRx,
    long? TransferTx
);
