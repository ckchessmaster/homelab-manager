using System.Text.Json.Serialization;

namespace ControlPlane.Api.Features.Adapters.Proxmox;

/// <summary>
/// Proxmox VE connection and adapter configuration options.
/// </summary>
public class ProxmoxOptions
{
    public const string SectionName = "Proxmox";

    public string BaseUrl { get; set; } = string.Empty;

    public string ApiTokenId { get; set; } = string.Empty;

    public string ApiTokenSecret { get; set; } = string.Empty;

    public bool AllowSelfSignedCert { get; set; } = true;

    public int TaskPollTimeoutSeconds { get; set; } = 300;

    public int TaskPollIntervalMilliseconds { get; set; } = 1000;
}

/// <summary>
/// Response returned by Proxmox asynchronous operations containing a task UPID.
/// </summary>
public record ProxmoxTaskResponse(
    [property: JsonPropertyName("data")] string Data
);

/// <summary>
/// Status descriptor for an asynchronous Proxmox task.
/// </summary>
public record ProxmoxTaskStatus(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("exitstatus")] string? ExitStatus = null,
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("node")] string? Node = null,
    [property: JsonPropertyName("type")] string? Type = null,
    [property: JsonPropertyName("user")] string? User = null,
    [property: JsonPropertyName("starttime")] long? StartTime = null
)
{
    [JsonIgnore]
    public bool IsStopped => string.Equals(Status, "stopped", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool HasWarnings => IsStopped && !string.IsNullOrWhiteSpace(ExitStatus) && ExitStatus.StartsWith("WARNINGS:", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsSuccess => IsStopped && (string.IsNullOrEmpty(ExitStatus) || string.Equals(ExitStatus, "OK", StringComparison.OrdinalIgnoreCase) || HasWarnings);
}

/// <summary>
/// Response envelope for task status queries.
/// </summary>
public record ProxmoxTaskStatusResponse(
    [property: JsonPropertyName("data")] ProxmoxTaskStatus Data
);

/// <summary>
/// Request payload for creating VM/LXC snapshots.
/// </summary>
public record ProxmoxSnapshotRequest(
    [property: JsonPropertyName("snapname")] string SnapName,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("vmstate")] bool? VmState = null
);

/// <summary>
/// Proxmox cluster resource descriptor returned by /cluster/resources.
/// </summary>
public record ProxmoxClusterResourceDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("node")] string Node,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("vmid")] int? Vmid = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("status")] string? Status = null,
    [property: JsonPropertyName("maxmem")] long? MaxMem = null,
    [property: JsonPropertyName("mem")] long? Mem = null,
    [property: JsonPropertyName("maxdisk")] long? MaxDisk = null,
    [property: JsonPropertyName("disk")] long? Disk = null,
    [property: JsonPropertyName("uptime")] long? Uptime = null,
    [property: JsonPropertyName("tags")] string? Tags = null,
    [property: JsonPropertyName("cpu")] double? Cpu = null,
    [property: JsonPropertyName("maxcpu")] int? MaxCpu = null
);

public record ProxmoxClusterResourcesResponse(
    [property: JsonPropertyName("data")] List<ProxmoxClusterResourceDto> Data
);

public record ProxmoxAgentIpAddress(
    [property: JsonPropertyName("ip-address")] string IpAddress,
    [property: JsonPropertyName("ip-address-type")] string IpAddressType
);

public record ProxmoxAgentNetworkInterface(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("ip-addresses")] List<ProxmoxAgentIpAddress>? IpAddresses = null
);

public record ProxmoxAgentNetworkData(
    [property: JsonPropertyName("result")] List<ProxmoxAgentNetworkInterface>? Result = null
);

public record ProxmoxAgentNetworkResponse(
    [property: JsonPropertyName("data")] ProxmoxAgentNetworkData? Data = null
);

public record ProxmoxSnapshotItem(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("snaptime")] long? SnapTime = null,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("vmstate")] int? VmState = null,
    [property: JsonPropertyName("parent")] string? Parent = null
);

public record ProxmoxSnapshotListResponse(
    [property: JsonPropertyName("data")] List<ProxmoxSnapshotItem> Data
);

public record ProxmoxDiskItem(
    [property: JsonPropertyName("devpath")] string DevPath,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("type")] string? Type = null,
    [property: JsonPropertyName("model")] string? Model = null,
    [property: JsonPropertyName("serial")] string? Serial = null,
    [property: JsonPropertyName("health")] string? Health = null,
    [property: JsonPropertyName("wearout")] object? Wearout = null
);

public record ProxmoxDiskListResponse(
    [property: JsonPropertyName("data")] List<ProxmoxDiskItem> Data
);

public record ProxmoxZfsPoolItem(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("alloc")] long Alloc,
    [property: JsonPropertyName("free")] long Free,
    [property: JsonPropertyName("health")] string Health,
    [property: JsonPropertyName("frag")] object? Frag = null
);

public record ProxmoxZfsListResponse(
    [property: JsonPropertyName("data")] List<ProxmoxZfsPoolItem> Data
);

/// <summary>
/// Power lifecycle actions supported for Proxmox VE guests (QEMU VMs and LXC containers).
/// </summary>
public enum ProxmoxPowerAction
{
    Start,
    Shutdown,
    Reboot,
    Stop,
    Reset
}

/// <summary>
/// Helpers for parsing and validating Proxmox power actions.
/// </summary>
public static class ProxmoxPowerActionExtensions
{
    /// <summary>
    /// Parses a user-supplied power action name case-insensitively.
    /// </summary>
    public static bool TryParse(string? action, out ProxmoxPowerAction parsed)
    {
        switch (action?.Trim().ToLowerInvariant())
        {
            case "start":
                parsed = ProxmoxPowerAction.Start;
                return true;
            case "shutdown":
                parsed = ProxmoxPowerAction.Shutdown;
                return true;
            case "reboot":
                parsed = ProxmoxPowerAction.Reboot;
                return true;
            case "stop":
                parsed = ProxmoxPowerAction.Stop;
                return true;
            case "reset":
                parsed = ProxmoxPowerAction.Reset;
                return true;
            default:
                parsed = ProxmoxPowerAction.Start;
                return false;
        }
    }

    /// <summary>
    /// Maps an action to its Proxmox VE REST API path segment
    /// (POST /nodes/{node}/{qemu|lxc}/{vmid}/status/{segment}).
    /// </summary>
    public static string ToApiSegment(this ProxmoxPowerAction action) => action switch
    {
        ProxmoxPowerAction.Start => "start",
        ProxmoxPowerAction.Shutdown => "shutdown",
        ProxmoxPowerAction.Reboot => "reboot",
        ProxmoxPowerAction.Stop => "stop",
        ProxmoxPowerAction.Reset => "reset",
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown Proxmox power action.")
    };

    /// <summary>
    /// Hard reset is only exposed by Proxmox VE for QEMU virtual machines; LXC containers do not support status/reset.
    /// </summary>
    public static bool RequiresQemu(this ProxmoxPowerAction action) => action == ProxmoxPowerAction.Reset;
}

/// <summary>
/// Request payload for triggering a power action on a Proxmox guest.
/// </summary>
public record ProxmoxPowerActionRequest(
    [property: JsonPropertyName("action")] string Action
);

/// <summary>
/// Response returned after a Proxmox power action was accepted by the hypervisor.
/// </summary>
public record ProxmoxPowerActionResponse(
    Guid HostId,
    string Hostname,
    string Node,
    int Vmid,
    string VmType,
    string Action,
    string Upid,
    string InitiatedBy,
    string Message
);

/// <summary>
/// Normalized status descriptor for a Proxmox asynchronous task, returned by the task-tracking endpoint.
/// </summary>
public record ProxmoxTaskStatusDto(
    string Upid,
    string Node,
    string Status,
    string? ExitStatus,
    bool IsStopped,
    bool IsSuccess,
    bool HasWarnings,
    string? Type,
    string? User,
    long? StartTime
);
