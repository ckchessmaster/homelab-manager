using ControlPlane.Api.Storage;
using Microsoft.EntityFrameworkCore;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Features.Adapters.Proxmox;

/// <summary>
/// Categorizes power-operation failures so REST endpoints and MCP tools can map them to
/// consistent HTTP status codes (404 / 400 / 409 / 502).
/// </summary>
public enum ProxmoxPowerErrorKind
{
    None,
    NotFound,
    BadRequest,
    Conflict,
    UpstreamError
}

public record ProxmoxPowerOperationResult(
    bool Success,
    ProxmoxPowerActionResponse? Response,
    string? Error,
    ProxmoxPowerErrorKind Kind)
{
    public static ProxmoxPowerOperationResult Accepted(ProxmoxPowerActionResponse response) =>
        new(true, response, null, ProxmoxPowerErrorKind.None);

    public static ProxmoxPowerOperationResult Failed(ProxmoxPowerErrorKind kind, string error) =>
        new(false, null, error, kind);
}

public record ProxmoxTaskStatusOperationResult(
    bool Success,
    ProxmoxTaskStatusDto? Status,
    string? Error,
    ProxmoxPowerErrorKind Kind)
{
    public static ProxmoxTaskStatusOperationResult Ok(ProxmoxTaskStatusDto status) =>
        new(true, status, null, ProxmoxPowerErrorKind.None);

    public static ProxmoxTaskStatusOperationResult Failed(ProxmoxPowerErrorKind kind, string error) =>
        new(false, null, error, kind);
}

/// <summary>
/// Executes and tracks power lifecycle actions (start, shutdown, reboot, stop, reset) for
/// Proxmox VE guests (QEMU VMs and LXC containers). Shared by the REST endpoints and MCP tools.
/// Physical Proxmox hypervisor nodes are intentionally out of scope — their hardware power is
/// managed through the existing BMC/iDRAC controls.
/// </summary>
public class ProxmoxPowerService
{
    private readonly ControlPlaneDbContext _db;
    private readonly IProxmoxClientFactory _clientFactory;
    private readonly ProxmoxVitalsCache _vitalsCache;
    private readonly ILogger<ProxmoxPowerService> _logger;

    public ProxmoxPowerService(
        ControlPlaneDbContext db,
        IProxmoxClientFactory clientFactory,
        ProxmoxVitalsCache vitalsCache,
        ILogger<ProxmoxPowerService> logger)
    {
        _db = db;
        _clientFactory = clientFactory;
        _vitalsCache = vitalsCache;
        _logger = logger;
    }

    public async Task<ProxmoxPowerOperationResult> ExecuteAsync(
        Guid hostId,
        string actionName,
        string initiatedBy,
        CancellationToken ct = default)
    {
        var host = await _db.Hosts.AsNoTracking().FirstOrDefaultAsync(h => h.Id == hostId, ct);
        if (host == null)
        {
            return ProxmoxPowerOperationResult.Failed(
                ProxmoxPowerErrorKind.NotFound,
                $"Host with ID '{hostId}' was not found.");
        }

        if (!IsProxmoxGuest(host))
        {
            return ProxmoxPowerOperationResult.Failed(
                ProxmoxPowerErrorKind.BadRequest,
                $"Host '{host.Hostname}' is not a managed Proxmox VM/LXC guest. Power actions apply only to Proxmox guests; use the BMC hardware power controls for physical hypervisor nodes.");
        }

        if (!ProxmoxPowerActionExtensions.TryParse(actionName, out var action))
        {
            return ProxmoxPowerOperationResult.Failed(
                ProxmoxPowerErrorKind.BadRequest,
                $"Unsupported power action '{actionName}'. Valid actions are: start, shutdown, reboot, stop, reset.");
        }

        var isLxc = string.Equals(host.TargetType, "proxmox_lxc", StringComparison.OrdinalIgnoreCase);
        var vmType = isLxc ? "lxc" : "qemu";

        if (isLxc && action.RequiresQemu())
        {
            return ProxmoxPowerOperationResult.Failed(
                ProxmoxPowerErrorKind.BadRequest,
                "Hard reset is only supported for QEMU virtual machines, not LXC containers.");
        }

        var node = host.Proxmox!.Node;
        var vmid = host.Proxmox.Vmid;

        _logger.LogInformation(
            "Dispatching Proxmox power action {Action} for {VmType} {Vmid} on node '{Node}' (HostId={HostId}, Hostname={Hostname}, InitiatedBy={InitiatedBy})",
            action.ToApiSegment(), vmType, vmid, node, host.Id, host.Hostname, initiatedBy);

        try
        {
            var client = await _clientFactory.GetClientAsync(host.Proxmox.InstanceId, ct);
            var upid = action switch
            {
                ProxmoxPowerAction.Start => await client.StartVmAsync(node, vmid, isLxc, ct),
                ProxmoxPowerAction.Shutdown => await client.ShutdownVmAsync(node, vmid, isLxc, ct),
                ProxmoxPowerAction.Stop => await client.StopVmAsync(node, vmid, isLxc, ct),
                ProxmoxPowerAction.Reboot => await client.RebootVmAsync(node, vmid, isLxc, ct),
                ProxmoxPowerAction.Reset => await client.ResetVmAsync(node, vmid, ct),
                _ => throw new InvalidOperationException($"Unhandled power action '{action}'.")
            };

            // Drop the cached cluster snapshot so the next inventory/vitals fetch reflects the new state.
            _vitalsCache.Invalidate(host.Proxmox.InstanceId);

            _logger.LogInformation(
                "Proxmox power action {Action} accepted for {VmType} {Vmid} on node '{Node}': UPID={Upid} (HostId={HostId}, InitiatedBy={InitiatedBy})",
                action.ToApiSegment(), vmType, vmid, node, upid, host.Id, initiatedBy);

            return ProxmoxPowerOperationResult.Accepted(new ProxmoxPowerActionResponse(
                HostId: host.Id,
                Hostname: host.Hostname,
                Node: node,
                Vmid: vmid,
                VmType: vmType,
                Action: action.ToApiSegment(),
                Upid: upid,
                InitiatedBy: initiatedBy,
                Message: $"Proxmox {action.ToApiSegment()} action accepted for '{host.Hostname}' ({vmType}/{vmid})."));
        }
        catch (HttpRequestException ex)
        {
            _vitalsCache.Invalidate(host.Proxmox.InstanceId);

            var message = ex.Message;
            if (IsStateConflict(message))
            {
                _logger.LogWarning(
                    ex,
                    "Proxmox rejected {Action} for {VmType} {Vmid} on node '{Node}' due to guest state conflict (HostId={HostId}, InitiatedBy={InitiatedBy})",
                    action.ToApiSegment(), vmType, vmid, node, host.Id, initiatedBy);
                return ProxmoxPowerOperationResult.Failed(ProxmoxPowerErrorKind.Conflict, message);
            }

            _logger.LogError(
                ex,
                "Proxmox upstream failure dispatching {Action} for {VmType} {Vmid} on node '{Node}' (HostId={HostId}, InitiatedBy={InitiatedBy})",
                action.ToApiSegment(), vmType, vmid, node, host.Id, initiatedBy);
            return ProxmoxPowerOperationResult.Failed(ProxmoxPowerErrorKind.UpstreamError, message);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(
                ex,
                "Proxmox power action {Action} for {VmType} {Vmid} on node '{Node}' did not return a task UPID (HostId={HostId}, InitiatedBy={InitiatedBy})",
                action.ToApiSegment(), vmType, vmid, node, host.Id, initiatedBy);
            return ProxmoxPowerOperationResult.Failed(ProxmoxPowerErrorKind.UpstreamError, ex.Message);
        }
    }

    public async Task<ProxmoxTaskStatusOperationResult> GetTaskStatusAsync(
        Guid hostId,
        string upid,
        CancellationToken ct = default)
    {
        var host = await _db.Hosts.AsNoTracking().FirstOrDefaultAsync(h => h.Id == hostId, ct);
        if (host == null)
        {
            return ProxmoxTaskStatusOperationResult.Failed(
                ProxmoxPowerErrorKind.NotFound,
                $"Host with ID '{hostId}' was not found.");
        }

        if (!IsProxmoxGuest(host))
        {
            return ProxmoxTaskStatusOperationResult.Failed(
                ProxmoxPowerErrorKind.BadRequest,
                $"Host '{host.Hostname}' is not a managed Proxmox VM/LXC guest; task tracking is unavailable.");
        }

        if (string.IsNullOrWhiteSpace(upid) || !upid.StartsWith("UPID:", StringComparison.OrdinalIgnoreCase))
        {
            return ProxmoxTaskStatusOperationResult.Failed(
                ProxmoxPowerErrorKind.BadRequest,
                $"'{upid}' is not a valid Proxmox task UPID (expected the 'UPID:' prefix).");
        }

        try
        {
            var client = await _clientFactory.GetClientAsync(host.Proxmox!.InstanceId, ct);
            var status = await client.GetTaskStatusAsync(host.Proxmox.Node, upid, ct);

            if (status.IsStopped)
            {
                // Task reached a terminal state — refresh cached cluster snapshot immediately.
                _vitalsCache.Invalidate(host.Proxmox.InstanceId);
            }

            return ProxmoxTaskStatusOperationResult.Ok(new ProxmoxTaskStatusDto(
                Upid: upid,
                Node: status.Node ?? host.Proxmox.Node,
                Status: status.Status,
                ExitStatus: status.ExitStatus,
                IsStopped: status.IsStopped,
                IsSuccess: status.IsSuccess,
                HasWarnings: status.HasWarnings,
                Type: status.Type,
                User: status.User,
                StartTime: status.StartTime));
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Failed querying Proxmox task status for UPID {Upid} (HostId={HostId})", upid, hostId);
            return ProxmoxTaskStatusOperationResult.Failed(ProxmoxPowerErrorKind.UpstreamError, ex.Message);
        }
    }

    private static bool IsProxmoxGuest(HostEntity host) =>
        host.Proxmox != null &&
        host.Proxmox.Vmid > 0 &&
        !string.Equals(host.TargetType, "proxmox_node", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(host.TargetType, "hypervisor", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Detects Proxmox VE guest-state rejections (the guest cannot accept the action because of
    /// its current power/lock state). Only phrases that unambiguously describe guest state are
    /// matched — generic failures that merely contain the word "cannot" (permission denials,
    /// allocation errors, TLS/DNS problems) must fall through to <see cref="ProxmoxPowerErrorKind.UpstreamError"/>
    /// so they surface as 502 rather than a misleading 409 Conflict.
    /// </summary>
    private static bool IsStateConflict(string message) =>
        message.Contains("already running", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("not running", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("is locked", StringComparison.OrdinalIgnoreCase);
}