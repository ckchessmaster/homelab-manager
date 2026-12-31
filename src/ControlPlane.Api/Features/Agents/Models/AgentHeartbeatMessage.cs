namespace ControlPlane.Api.Features.Agents.Models;

public class AgentHeartbeatMessage
{
    public string Type { get; set; } = "HEARTBEAT";
    public string NodeId { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string? AgentVersion { get; set; }
    public string? KernelVersion { get; set; }
    public bool PendingReboot { get; set; }
    public string? PackageManager { get; set; }
    public string? BootId { get; set; }
    public string? SessionId { get; set; }
    public List<string>? Capabilities { get; set; }
    public AgentMetrics? Metrics { get; set; }
    public AgentPackageSummary? PackageSummary { get; set; }
    public AgentHardwareSummary? Hardware { get; set; }
    public AgentWindowsLicenseSummary? WindowsLicense { get; set; }
}

public class AgentWindowsLicenseSummary
{
    public bool IsEvaluation { get; set; }
    public string Edition { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string LicenseStatus { get; set; } = string.Empty;
    public long GracePeriodMinutes { get; set; }
    public int DaysRemaining { get; set; }
    public int HoursRemaining { get; set; }
    public string? ExpirationDate { get; set; }
    /// <summary>
    /// Null when Windows CIM did not report a rearm count (property null or the
    /// SoftwareLicensingService query failed). Distinct from a verified 0, which
    /// means the evaluation rearm budget is exhausted.
    /// </summary>
    public int? RearmsRemaining { get; set; }
    public string? PartialProductKey { get; set; }
    public bool IsExpiringSoon { get; set; }
    public bool IsCritical { get; set; }
    public string? CollectedAt { get; set; }
    public string? Error { get; set; }
}

public class AgentGpuMetrics
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Vendor { get; set; }
    public double? UtilizationPct { get; set; }
    public double? MemoryUsedMB { get; set; }
    public double? MemoryTotalMB { get; set; }
    public double? TemperatureCelsius { get; set; }
    public double? PowerDrawWatts { get; set; }
}

public class AgentMetrics
{
    public double CpuUsagePct { get; set; }
    public double MemoryUsagePct { get; set; }
    public double DiskFreePct { get; set; }
    public double? GpuUsagePct { get; set; }
    public double? GpuMemoryUsagePct { get; set; }
    public double? GpuTemperatureCelsius { get; set; }
    public List<AgentGpuMetrics>? Gpus { get; set; }
}

public class AgentPackageSummary
{
    public string PackageManager { get; set; } = string.Empty;
    public int UpgradableCount { get; set; }
    public int SecurityCount { get; set; }

    /// <summary>
    /// OS distribution reported by the agent, e.g. 'ubuntu', 'debian', 'fedora', 'windows'.
    /// </summary>
    public string? OsDistro { get; set; }

    /// <summary>
    /// OS version, e.g. '24.04', '40', '10.0.26100'.
    /// </summary>
    public string? OsVersion { get; set; }

    /// <summary>
    /// OS codename, e.g. 'noble', 'bookworm'.
    /// </summary>
    public string? OsCodename { get; set; }

    /// <summary>
    /// Upgradable/security package details with native CVE and advisory data where the
    /// platform provides it. Bounded by the agent (max ~200 entries per heartbeat).
    /// </summary>
    public List<AgentSecurityPackage>? SecurityPackages { get; set; }
}

/// <summary>
/// A single upgradable package entry reported by the node agent's package inspector.
/// </summary>
public class AgentSecurityPackage
{
    public string Name { get; set; } = string.Empty;
    public string? InstalledVersion { get; set; }
    public string? CandidateVersion { get; set; }
    public bool IsSecurity { get; set; }

    /// <summary>
    /// Native severity when provided (Critical/Important/Moderate/Low for MSRC & dnf;
    /// free-form otherwise). Normalized later by the security audit engine.
    /// </summary>
    public string? Severity { get; set; }

    /// <summary>
    /// Native advisory id (USN-*, RHSA-*, FEDORA-*, KB*, ELBA-*, DSA-*).
    /// </summary>
    public string? AdvisoryId { get; set; }

    public List<string>? CveIds { get; set; }

    public string? Title { get; set; }
}

public class AgentHardwareSummary
{
    public List<AgentPhysicalDisk> Disks { get; set; } = new();
    public List<AgentGpuDevice>? Gpus { get; set; }
    public string? CollectedAt { get; set; }
    public string? ScanDuration { get; set; }
}

public class AgentGpuDevice
{
    public string DeviceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Vendor { get; set; }
    public string? PciBusId { get; set; }
    public string? Driver { get; set; }
    public string? DriverVersion { get; set; }
    public string? SerialNumber { get; set; }
    public double? VramTotalMB { get; set; }
    public double? VramUsedMB { get; set; }
    public double? UtilizationPct { get; set; }
    public double? TemperatureCelsius { get; set; }
    public double? PowerDrawWatts { get; set; }
    public double? PowerLimitWatts { get; set; }
    public double? FanSpeedPct { get; set; }
    public string Status { get; set; } = "Ok";
    public bool IsPassthrough { get; set; }
    public string? Source { get; set; }
    public Dictionary<string, string>? Attributes { get; set; }
}

public class AgentPhysicalDisk
{
    public string DeviceId { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Model { get; set; }
    public string? SerialNumber { get; set; }
    public string MediaType { get; set; } = "Unknown";
    public long SizeBytes { get; set; }
    public string Status { get; set; } = "Ok";
    public double? WearOutPercentage { get; set; }
    public double? TemperatureCelsius { get; set; }
    public string? SmartHealthStatus { get; set; }
    public Dictionary<string, string>? Attributes { get; set; }
}
