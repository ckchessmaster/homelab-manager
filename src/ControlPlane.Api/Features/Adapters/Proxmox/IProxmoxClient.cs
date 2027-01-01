namespace ControlPlane.Api.Features.Adapters.Proxmox;

/// <summary>
/// Proxmox VE REST client interface for hypervisor operations, snapshots, rollbacks, and task polling.
/// </summary>
public interface IProxmoxClient
{
    /// <summary>
    /// Triggers creation of a snapshot for a VM (QEMU) or LXC container. Returns the Proxmox task UPID.
    /// </summary>
    Task<string> CreateVmSnapshotAsync(
        string node,
        int vmid,
        string snapName,
        string? description = null,
        bool isLxc = false,
        CancellationToken ct = default);

    /// <summary>
    /// Triggers a rollback to a specified snapshot for a VM (QEMU) or LXC container. Returns the Proxmox task UPID.
    /// </summary>
    Task<string> RollbackVmSnapshotAsync(
        string node,
        int vmid,
        string snapName,
        bool isLxc = false,
        CancellationToken ct = default);

    /// <summary>
    /// Deletes a snapshot for a VM (QEMU) or LXC container. Returns the Proxmox task UPID.
    /// </summary>
    Task<string> DeleteVmSnapshotAsync(
        string node,
        int vmid,
        string snapName,
        bool isLxc = false,
        CancellationToken ct = default);

    /// <summary>
    /// Starts a VM (QEMU) or LXC container. Returns the Proxmox task UPID.
    /// </summary>
    Task<string> StartVmAsync(
        string node,
        int vmid,
        bool isLxc = false,
        CancellationToken ct = default) => Task.FromResult($"UPID:{node}:00000000:00000000:00000000:qmstart:{vmid}:root@pam:");

    /// <summary>
    /// Requests a graceful ACPI shutdown of a VM (QEMU) or LXC container. Returns the Proxmox task UPID.
    /// </summary>
    Task<string> ShutdownVmAsync(
        string node,
        int vmid,
        bool isLxc = false,
        CancellationToken ct = default);

    /// <summary>
    /// Force-stops (powers off) a VM (QEMU) or LXC container. Returns the Proxmox task UPID.
    /// </summary>
    Task<string> StopVmAsync(
        string node,
        int vmid,
        bool isLxc = false,
        CancellationToken ct = default);

    /// <summary>
    /// Requests a graceful reboot of a VM (QEMU) or LXC container. Returns the Proxmox task UPID.
    /// </summary>
    Task<string> RebootVmAsync(
        string node,
        int vmid,
        bool isLxc = false,
        CancellationToken ct = default);

    /// <summary>
    /// Hard-resets a QEMU VM. Not supported for LXC containers by Proxmox VE.
    /// Returns the Proxmox task UPID.
    /// </summary>
    Task<string> ResetVmAsync(
        string node,
        int vmid,
        CancellationToken ct = default);

    /// <summary>
    /// Queries the current status of an asynchronous Proxmox task by its UPID.
    /// </summary>
    Task<ProxmoxTaskStatus> GetTaskStatusAsync(
        string node,
        string upid,
        CancellationToken ct = default);

    /// <summary>
    /// Polls a Proxmox task until it transitions to 'stopped'.
    /// Throws TimeoutException if timeout is exceeded, or InvalidOperationException if task exitstatus is not OK.
    /// </summary>
    Task<ProxmoxTaskStatus> PollTaskCompletionAsync(
        string node,
        string upid,
        TimeSpan? timeout = null,
        CancellationToken ct = default);

    /// <summary>
    /// Discovers all VM and LXC resources across the Proxmox cluster.
    /// </summary>
    Task<List<ProxmoxClusterResourceDto>> DiscoverClusterResourcesAsync(CancellationToken ct = default);

    /// <summary>
    /// Attempts to query guest agent network interfaces or container IP address.
    /// </summary>
    Task<string?> TryGetGuestIpAddressAsync(
        string node,
        int vmid,
        bool isLxc = false,
        CancellationToken ct = default);

    /// <summary>
    /// Attempts to query all guest agent network IPv4 addresses across all interfaces.
    /// </summary>
    async Task<List<string>> TryGetGuestIpAddressesAsync(
        string node,
        int vmid,
        bool isLxc = false,
        CancellationToken ct = default)
    {
        var primary = await TryGetGuestIpAddressAsync(node, vmid, isLxc, ct);
        return string.IsNullOrWhiteSpace(primary) ? new List<string>() : new List<string> { primary };
    }

    /// <summary>
    /// Lists all snapshots currently existing for a VM (QEMU) or LXC container.
    /// </summary>
    Task<List<ProxmoxSnapshotItem>> ListVmSnapshotsAsync(
        string node,
        int vmid,
        bool isLxc = false,
        CancellationToken ct = default);

    /// <summary>
    /// Enumerates compute nodes in the Proxmox cluster or standalone host.
    /// </summary>
    Task<List<ProxmoxNodeDto>> ListNodesAsync(CancellationToken ct = default);

    /// <summary>
    /// Checks whether the active API token has VM.Audit or broader permissions to inspect VMs/LXCs.
    /// </summary>
    Task<bool> HasVmAuditPermissionAsync(CancellationToken ct = default);

    /// <summary>
    /// Checks whether the VM or container's storage backend supports snapshots.
    /// </summary>
    Task<bool> HasSnapshotFeatureAsync(string node, int vmid, bool isLxc = false, CancellationToken ct = default);

    /// <summary>
    /// Attempts to query guest OS information via QEMU guest agent (get-osinfo) or container/VM config.
    /// </summary>
    Task<string?> TryGetGuestOsTypeAsync(
        string node,
        int vmid,
        bool isLxc = false,
        CancellationToken ct = default) => Task.FromResult<string?>(null);

    /// <summary>
    /// Lists physical disks on a Proxmox node.
    /// </summary>
    Task<List<ProxmoxDiskItem>> GetNodeDisksAsync(string node, CancellationToken ct = default) => Task.FromResult(new List<ProxmoxDiskItem>());

    /// <summary>
    /// Lists ZFS pools on a Proxmox node.
    /// </summary>
    Task<List<ProxmoxZfsPoolItem>> GetNodeZfsPoolsAsync(string node, CancellationToken ct = default) => Task.FromResult(new List<ProxmoxZfsPoolItem>());
}
