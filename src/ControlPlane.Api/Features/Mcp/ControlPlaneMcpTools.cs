using Microsoft.Extensions.DependencyInjection;
using System.ComponentModel;
using System.Text.Json;
using ControlPlane.Api.Features.Adapters.Authentik;
using ControlPlane.Api.Features.Adapters.Cloudflare;
using ControlPlane.Api.Features.Adapters.Config;
using ControlPlane.Api.Features.Adapters.Idrac;
using ControlPlane.Api.Features.Adapters.Kubernetes;
using ControlPlane.Api.Features.Adapters.Kubernetes.Helm;
using ControlPlane.Api.Features.Adapters.OPNsense;
using ControlPlane.Api.Features.Adapters.Proxmox;
using ControlPlane.Api.Features.Adapters.UniFi;
using ControlPlane.Api.Features.Adapters.HomeAssistant;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Discovery;
using ControlPlane.Api.Features.Hosts;
using ControlPlane.Api.Features.Orchestration;
using ControlPlane.Api.Features.Orchestration.Pipelines;
using ControlPlane.Api.Features.SystemLogs;
using ControlPlane.Api.Features.Workloads;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace ControlPlane.Api.Features.Mcp;

/// <summary>
/// Tools exposed over the Model Context Protocol (MCP) enabling AI agents to query logs, interact with compute hosts, and orchestrate infrastructure adapters.
/// </summary>
[McpServerToolType]
public class ControlPlaneMcpTools
{
    private readonly ControlPlaneDbContext _db;
    private readonly HostService _hostService;
    private readonly IDiscoveryService _discoveryService;
    private readonly IPipelineCatalog _pipelineCatalog;
    private readonly JobOrchestratorService _jobOrchestrator;
    private readonly AgentConnectionManager _connectionManager;
    private readonly IAdapterConfigService? _adapterConfigService;
    private readonly IWorkloadService? _workloadService;
    private readonly IUniFiClientFactory? _unifiClientFactory;
    private readonly IOPNsenseClientFactory? _opnsenseClientFactory;
    private readonly IIdracClientFactory? _idracClientFactory;
    private readonly IKubernetesClientFactory? _kubernetesClientFactory;
    private readonly IProxmoxClientFactory? _proxmoxClientFactory;
    private readonly IHostCorrelationService? _hostCorrelationService;
    private readonly IHomeAssistantClientFactory? _homeAssistantClientFactory;
    private readonly IAgentBinarySyncService? _agentBinarySyncService;
    private readonly ISystemLogBuffer? _systemLogBuffer;
    private readonly Features.Hosts.Hardware.IHostHardwareService? _hostHardwareService;
    private readonly Features.Hosts.WindowsLicense.IWindowsLicenseService? _windowsLicenseService;
    private readonly Features.SecurityAudit.ISecurityAuditService? _securityAuditService;
    private readonly ICloudflareService? _cloudflareService;
    private readonly ICloudflareDriftAuditService? _cloudflareDriftAuditService;
    private readonly IAuthentikSyncService? _authentikSyncService;
    private readonly IAuthentikOnboardingService? _authentikOnboardingService;
    private readonly IAuthentikReadClient? _authentikReadClient;
    private readonly Features.Security.ISecretEncryptionService? _secretEncryption;
    private readonly McpToolAuthorizationFilter? _mcpAuthFilter;
    private readonly Features.SecurityAudit.ISbomCollectionDispatcher? _sbomDispatcher;
    private readonly AgentTokenService? _agentTokenService;
    private readonly Features.Remediation.IRemediationScriptService? _remediationService;
    private readonly Features.Adapters.Proxmox.ProxmoxPowerService? _proxmoxPowerService;

    public ControlPlaneMcpTools(
        ControlPlaneDbContext db,
        HostService hostService,
        IDiscoveryService discoveryService,
        IPipelineCatalog pipelineCatalog,
        JobOrchestratorService jobOrchestrator,
        AgentConnectionManager connectionManager,
        IAdapterConfigService? adapterConfigService = null,
        IWorkloadService? workloadService = null,
        IUniFiClientFactory? unifiClientFactory = null,
        IOPNsenseClientFactory? opnsenseClientFactory = null,
        IIdracClientFactory? idracClientFactory = null,
        IKubernetesClientFactory? kubernetesClientFactory = null,
        IProxmoxClientFactory? proxmoxClientFactory = null,
        IHostCorrelationService? hostCorrelationService = null,
        IHomeAssistantClientFactory? homeAssistantClientFactory = null,
        IHelmUpdateService? helmUpdateService = null,
        IAgentBinarySyncService? agentBinarySyncService = null,
        ISystemLogBuffer? systemLogBuffer = null,
        Features.Hosts.Hardware.IHostHardwareService? hostHardwareService = null,
        Features.Hosts.WindowsLicense.IWindowsLicenseService? windowsLicenseService = null,
        Features.SecurityAudit.ISecurityAuditService? securityAuditService = null,
        ICloudflareService? cloudflareService = null,
        ICloudflareDriftAuditService? cloudflareDriftAuditService = null,
        IAuthentikSyncService? authentikSyncService = null,
        IAuthentikOnboardingService? authentikOnboardingService = null,
        IAuthentikReadClient? authentikReadClient = null,
        Features.Security.ISecretEncryptionService? secretEncryption = null,
        McpToolAuthorizationFilter? mcpAuthFilter = null,
        Features.SecurityAudit.ISbomCollectionDispatcher? sbomDispatcher = null,
        [FromKeyedServices(McpServiceCollectionExtensions.McpTokenServiceKey)] AgentTokenService? agentTokenService = null,
        Features.Remediation.IRemediationScriptService? remediationService = null,
        Features.Adapters.Proxmox.ProxmoxPowerService? proxmoxPowerService = null)
    {
        _db = db;
        _hostService = hostService;
        _discoveryService = discoveryService;
        _pipelineCatalog = pipelineCatalog;
        _jobOrchestrator = jobOrchestrator;
        _connectionManager = connectionManager;
        _adapterConfigService = adapterConfigService;
        _workloadService = workloadService;
        _unifiClientFactory = unifiClientFactory;
        _opnsenseClientFactory = opnsenseClientFactory;
        _idracClientFactory = idracClientFactory;
        _kubernetesClientFactory = kubernetesClientFactory;
        _proxmoxClientFactory = proxmoxClientFactory;
        _hostCorrelationService = hostCorrelationService;
        _homeAssistantClientFactory = homeAssistantClientFactory;
        _ = helmUpdateService;
        _agentBinarySyncService = agentBinarySyncService;
        _systemLogBuffer = systemLogBuffer;
        _hostHardwareService = hostHardwareService;
        _windowsLicenseService = windowsLicenseService;
        _securityAuditService = securityAuditService;
        _cloudflareService = cloudflareService;
        _cloudflareDriftAuditService = cloudflareDriftAuditService;
        _authentikSyncService = authentikSyncService;
        _authentikOnboardingService = authentikOnboardingService;
        _authentikReadClient = authentikReadClient;
        _secretEncryption = secretEncryption;
        _mcpAuthFilter = mcpAuthFilter;
        _sbomDispatcher = sbomDispatcher;
        _agentTokenService = agentTokenService;
        _remediationService = remediationService;
        _proxmoxPowerService = proxmoxPowerService;
    }

    /// <summary>
    /// Resolves the target cluster for MCP tools that accept an optional clusterId.
    /// An explicit id is used as-is; when omitted, the first configured Kubernetes
    /// cluster is used instead of falling through to the in-cluster default
    /// ServiceAccount (which is forbidden for cluster-scoped operations).
    /// </summary>
    private async Task<string> ResolveClusterIdAsync(string? clusterId, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(clusterId))
        {
            return clusterId.Trim();
        }

        if (_adapterConfigService != null)
        {
            try
            {
                var clusters = await _adapterConfigService.GetKubernetesClustersAsync(ct);
                if (clusters.Count > 0)
                {
                    return clusters[0].Id;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Fall through: the workload service will surface its own resolution error.
            }
        }

        return string.Empty;
    }

    [McpServerTool]
    [Description("Query backend system application logs with optional level, category, and text search filters.")]
    public Task<object> QuerySystemLogs(
        [Description("Optional log level filter (e.g. 'Information', 'Warning', 'Error', 'Debug').")] string? level = null,
        [Description("Optional minimum log level filter (e.g. 'Warning' to get Warning, Error, and Critical).")] string? minLevel = null,
        [Description("Optional category substring filter (e.g. 'ControlPlane.Api.Features').")] string? category = null,
        [Description("Optional search string matching message, category, or exception.")] string? search = null,
        [Description("Optional sequence ID to only fetch logs generated after this ID.")] long? sinceId = null,
        [Description("Maximum number of log entries to return (default 100, max 1000).")] int limit = 100,
        CancellationToken ct = default)
    {
        if (_systemLogBuffer == null)
        {
            return Task.FromResult<object>(new { error = "System log buffer service is unavailable." });
        }

        var result = _systemLogBuffer.Query(level, minLevel, category, search, sinceId, limit, tail: true);
        return Task.FromResult<object>(result);
    }

    [McpServerTool]
    [Description("Clear in-memory backend system logs buffer.")]
    public Task<object> ClearSystemLogs(CancellationToken ct = default)
    {
        if (_systemLogBuffer == null)
        {
            return Task.FromResult<object>(new { error = "System log buffer service is unavailable." });
        }

        _systemLogBuffer.Clear();
        return Task.FromResult<object>(new { message = "System log buffer cleared successfully.", timestamp = DateTimeOffset.UtcNow });
    }

    [McpServerTool]
    [Description("Query sequence-ordered console and execution logs for an update or debug job.")]
    public async Task<object> QueryJobLogs(
        [Description("The GUID of the job whose logs to query.")] Guid jobId,
        [Description("Optional starting sequence ID (defaults to 0 for beginning of stream).")] long fromSequenceId = 0,
        [Description("Maximum number of log lines to return (default 100, max 1000).")] int limit = 100,
        CancellationToken ct = default)
    {
        var effectiveLimit = Math.Clamp(limit, 1, 1000);
        var logs = await _db.StepLogs
            .AsNoTracking()
            .Where(l => l.JobId == jobId && l.SequenceId >= fromSequenceId)
            .OrderBy(l => l.SequenceId)
            .Take(effectiveLimit)
            .Select(l => new
            {
                sequenceId = l.SequenceId,
                stream = l.StreamType,
                line = l.LogLine,
                timestamp = l.Timestamp
            })
            .ToListAsync(ct);

        var totalCount = await _db.StepLogs
            .AsNoTracking()
            .Where(l => l.JobId == jobId)
            .CountAsync(ct);

        return new
        {
            jobId,
            fromSequenceId,
            count = logs.Count,
            totalAvailable = totalCount,
            logs
        };
    }

    [McpServerTool]
    [Description("Get status, current step, and execution details for an update job.")]
    public async Task<object?> GetJob(
        [Description("The GUID of the job to inspect.")] Guid jobId,
        CancellationToken ct = default)
    {
        var job = await _db.UpdateJobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Id == jobId, ct);

        if (job == null) return null;

        var host = await _db.Hosts
            .AsNoTracking()
            .FirstOrDefaultAsync(h => h.Id == job.TargetHostId, ct);

        var logCount = await _db.StepLogs
            .AsNoTracking()
            .Where(l => l.JobId == jobId)
            .CountAsync(ct);

        return new
        {
            id = job.Id,
            targetHostId = job.TargetHostId,
            targetHostname = host?.Hostname,
            targetIp = host?.IpAddress,
            pipelineId = job.PipelineId,
            status = job.Status,
            activeStep = job.ActiveStep,
            initiatedBy = job.InitiatedBy,
            startedAt = job.StartedAt,
            completedAt = job.CompletedAt,
            failureReason = job.FailureReason,
            totalLogs = logCount
        };
    }

    [McpServerTool]
    [Description("List recent update jobs across the fleet with optional status or host filtering.")]
    public async Task<object> ListJobs(
        [Description("Maximum number of jobs to return (default 20, max 100).")] int limit = 20,
        [Description("Optional status filter (e.g. 'Running', 'Completed', 'Failed', 'RolledBack').")] string? status = null,
        [Description("Optional target host GUID filter.")] Guid? hostId = null,
        CancellationToken ct = default)
    {
        var effectiveLimit = Math.Clamp(limit, 1, 100);
        var query = _db.UpdateJobs.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(j => j.Status.ToLower() == status.Trim().ToLower());
        }

        if (hostId.HasValue)
        {
            query = query.Where(j => j.TargetHostId == hostId.Value);
        }

        var jobs = await query
            .OrderByDescending(j => j.StartedAt)
            .Take(effectiveLimit)
            .Select(j => new
            {
                id = j.Id,
                targetHostId = j.TargetHostId,
                pipelineId = j.PipelineId,
                status = j.Status,
                activeStep = j.ActiveStep,
                initiatedBy = j.InitiatedBy,
                startedAt = j.StartedAt,
                completedAt = j.CompletedAt,
                failureReason = j.FailureReason
            })
            .ToListAsync(ct);

        return new
        {
            total = jobs.Count,
            jobs
        };
    }

    [McpServerTool]
    [Description("List managed compute hosts in the inventory with agent and package update status.")]
    public async Task<object> ListHosts(
        [Description("Optional OS family filter (e.g. 'linux_debian', 'linux_rhel', 'windows').")] string? osFamily = null,
        [Description("Optional target type filter (e.g. 'baremetal', 'proxmox_vm', 'proxmox_lxc').")] string? targetType = null,
        [Description("Optional filter for agent online state (true/false).")] bool? isOnline = null,
        CancellationToken ct = default)
    {
        var filter = new HostFilterQuery(
            OsFamily: osFamily,
            TargetType: targetType,
            PendingReboot: null,
            HasUpdates: null
        );

        var hosts = await _hostService.ListHostsAsync(filter, ct);

        var enriched = hosts.Select(h =>
        {
            var online = _connectionManager.IsOnline(h.Id);
            return new
            {
                id = h.Id,
                hostname = h.Hostname,
                friendlyName = h.FriendlyName,
                ipAddress = h.IpAddress,
                osFamily = h.OsFamily,
                targetType = h.TargetType,
                isOnline = online,
                agentInstalled = h.Agent.Installed,
                pendingReboot = h.Agent.PendingReboot,
                upgradablePackagesCount = h.Agent.UpgradablePackagesCount,
                agentVersion = h.Agent.Version,
                proxmoxNode = h.Proxmox?.Node,
                proxmoxVmid = h.Proxmox?.Vmid
            };
        }).Where(h => !isOnline.HasValue || h.isOnline == isOnline.Value)
          .ToList();

        return new
        {
            count = enriched.Count,
            hosts = enriched
        };
    }

    [McpServerTool]
    [Description("Get detailed information for a managed compute host including hardware targets and active jobs.")]
    public async Task<object?> GetHostDetails(
        [Description("The GUID of the host to inspect.")] Guid? hostId = null,
        CancellationToken ct = default)
    {
        if (!hostId.HasValue || hostId.Value == Guid.Empty)
        {
            return new { error = "The 'hostId' parameter is required." };
        }

        var host = await _hostService.GetHostByIdAsync(hostId.Value, ct);
        if (host == null) return null;

        var isOnline = _connectionManager.IsOnline(host.Id);
        var activeJobs = await _db.UpdateJobs
            .AsNoTracking()
            .Where(j => j.TargetHostId == host.Id && (j.Status == "Running" || j.Status == "Pending" || j.Status == "Verifying"))
            .OrderByDescending(j => j.StartedAt)
            .Select(j => new
            {
                id = j.Id,
                pipelineId = j.PipelineId,
                status = j.Status,
                activeStep = j.ActiveStep,
                startedAt = j.StartedAt
            })
            .ToListAsync(ct);

        return new
        {
            host,
            isOnline,
            activeJobs
        };
    }

    [McpServerTool]
    [Description("Get live resource vitals (CPU %, RAM %, disk free %, GPU utilization/VRAM/temp/power, BMC thermal & power draw) for a managed compute host.")]
    public async Task<object?> GetHostVitals(
        [Description("The GUID of the host to inspect.")] Guid hostId,
        CancellationToken ct = default)
    {
        var host = await _db.Hosts.AsNoTracking().FirstOrDefaultAsync(h => h.Id == hostId, ct);
        if (host == null)
        {
            return new { error = $"Host with ID '{hostId}' was not found." };
        }

        var vitals = await _hostService.GetHostVitalsAsync(hostId, ct);
        return new
        {
            hostId = host.Id,
            hostname = host.Hostname,
            vitals
        };
    }

    [McpServerTool]
    [Description("Scan infrastructure (Proxmox VE, Kubernetes, UniFi, and OPNsense) to discover unmanaged compute candidates.")]
    public async Task<object> ScanDiscovery(
        [Description("Whether to include Proxmox VE scan (default true).")] bool includeProxmox = true,
        [Description("Whether to include Kubernetes cluster scan (default true).")] bool includeKubernetes = true,
        [Description("Whether to include Ubiquiti UniFi network scan (default true).")] bool includeUniFi = true,
        [Description("Whether to include OPNsense firewall DHCP lease scan (default true).")] bool includeOPNsense = true,
        CancellationToken ct = default)
    {
        var result = await _discoveryService.ScanAsync(includeProxmox, includeKubernetes, includeUniFi, includeOPNsense, ct);
        return result;
    }

    [McpServerTool]
    [Description("Import a discovered compute candidate directly into managed host inventory.")]
    public async Task<object> ImportCandidateHost(
        [Description("Hostname for the new host.")] string name,
        [Description("IP address or resolvable FQDN for the host.")] string ipAddress,
        [Description("Target type: 'baremetal', 'proxmox_vm', or 'proxmox_lxc'.")] string targetType,
        [Description("OS family: 'linux_debian', 'linux_rhel', or 'windows'.")] string osFamily,
        [Description("Optional friendly display name.")] string? friendlyName = null,
        [Description("Optional Proxmox hypervisor node name.")] string? proxmoxNode = null,
        [Description("Optional Proxmox VMID.")] int? proxmoxVmid = null,
        CancellationToken ct = default)
    {
        var request = new ImportCandidateRequest(
            Name: name,
            IpAddress: ipAddress,
            TargetType: targetType,
            OsFamily: osFamily,
            FriendlyName: friendlyName,
            ProxmoxNode: proxmoxNode,
            ProxmoxVmid: proxmoxVmid
        );

        var result = await _discoveryService.ImportCandidateAsync(request, ct);
        return result;
    }

    [McpServerTool]
    [Description("List all modular maintenance and upgrade pipeline profiles available in the catalog.")]
    public object ListPipelines()
    {
        var profiles = _pipelineCatalog.GetProfiles().Select(p => new
        {
            id = p.Id,
            name = p.Name,
            description = p.Description,
            icon = p.Icon,
            compatibleTargetTypes = p.CompatibleTargetTypes,
            steps = p.Steps.Select(s => new { name = s.Name, description = s.Description }).ToList()
        });

        return new { pipelines = profiles };
    }

    [McpServerTool]
    [Description("Trigger an upgrade or maintenance job on a target host using a pipeline profile.")]
    public async Task<object> TriggerUpgradeJob(
        [Description("The GUID of the target host to upgrade.")] Guid hostId,
        [Description("Optional pipeline ID (e.g. 'linux-standard-upgrade', 'proxmox-pve-upgrade'). If omitted, catalog picks matching pipeline.")] string? pipelineId = null,
        [Description("Identifier of operator/agent initiating the job (default 'AI Agent via MCP').")] string initiatedBy = "AI Agent via MCP",
        CancellationToken ct = default)
    {
        var host = await _db.Hosts.FindAsync(new object[] { hostId }, ct);
        if (host == null)
        {
            return new { success = false, error = $"Host {hostId} not found." };
        }

        var activeJob = await _db.UpdateJobs
            .AnyAsync(j => j.TargetHostId == hostId && (j.Status == "Running" || j.Status == "Pending" || j.Status == "Verifying"), ct);

        if (activeJob)
        {
            return new { success = false, error = $"Host '{host.Hostname}' already has an active update job running." };
        }

        var (job, error) = await _jobOrchestrator.CreateAndStartJobAsync(hostId, pipelineId, initiatedBy, ct);
        if (job == null)
        {
            return new { success = false, error = error ?? "Failed to create and start job." };
        }

        return new
        {
            success = true,
            jobId = job.Id,
            pipelineId = job.PipelineId,
            status = job.Status,
            targetHostname = host.Hostname,
            targetIp = host.IpAddress
        };
    }

    [McpServerTool]
    [Description("Trigger a safe orchestrated reboot DAG pipeline on a target host (verifies heartbeat freshness, evaluates hypervisor/Kubernetes impact warnings, handles Kubernetes cordon/drain if applicable, executes deterministic reboot, monitors reconnection, and verifies post-boot health).")]
    public async Task<object> RebootHost(
        [Description("The GUID of the target host to reboot.")] Guid hostId,
        [Description("Optional pipeline ID (e.g. 'safe-reboot-verify', 'k8s-node-safe-reboot'). If omitted, catalog picks matching reboot pipeline.")] string? pipelineId = null,
        [Description("Force reboot even if hypervisor has running VMs or Kubernetes quorum is at risk (default false).")] bool force = false,
        [Description("Identifier of operator/agent initiating the job (default 'AI Agent via MCP').")] string initiatedBy = "AI Agent via MCP",
        CancellationToken ct = default)
    {
        var host = await _db.Hosts.FindAsync(new object[] { hostId }, ct);
        if (host == null)
        {
            return new { success = false, error = $"Host {hostId} not found." };
        }

        if (!_connectionManager.IsOnline(host.Id))
        {
            return new { success = false, error = $"Agent for host '{host.Hostname}' is currently offline. Cannot initiate reboot." };
        }

        if (_hostCorrelationService != null)
        {
            var impact = await _hostCorrelationService.GetRebootImpactAsync(host.Id, ct);
            if (impact.RequiresConfirmation && !force)
            {
                return new
                {
                    success = false,
                    requiresConfirmation = true,
                    error = $"Reboot confirmation required: {string.Join(" ", impact.WarningMessages)}",
                    impact
                };
            }
        }

        var isK8s = host.Kubernetes != null || string.Equals(host.TargetType, "k8s_node", StringComparison.OrdinalIgnoreCase);
        var effectivePipelineId = !string.IsNullOrWhiteSpace(pipelineId)
            ? pipelineId
            : _pipelineCatalog.GetRecommendedRebootProfileId(host.TargetType, host.OsFamily, isK8s);

        var (job, error) = await _jobOrchestrator.CreateAndStartJobAsync(hostId, effectivePipelineId, initiatedBy, ct);
        if (job == null)
        {
            return new { success = false, error = error ?? "Failed to create and start reboot job." };
        }

        return new
        {
            success = true,
            jobId = job.Id,
            pipelineId = job.PipelineId,
            status = job.Status,
            targetHostname = host.Hostname,
            targetIp = host.IpAddress,
            message = $"Safe reboot DAG pipeline '{job.PipelineId}' initiated for {host.Hostname}"
        };
    }

    [McpServerTool(Name = "execute_proxmox_power_action")]
    [Description("Dispatch a power lifecycle action to a managed Proxmox VE guest (QEMU VM or LXC container): 'start' an offline guest, 'shutdown' (graceful ACPI), 'reboot' (graceful), 'stop' (force power off), or 'reset' (hard reset, QEMU VMs only — not supported for LXC). Returns the Proxmox task UPID; physical hypervisor nodes are managed via BMC hardware power tools.")]
    public async Task<object> ExecuteProxmoxPowerAction(
        [Description("Unique GUID of the managed Proxmox VM/LXC guest host.")] Guid hostId,
        [Description("Power action: 'start', 'shutdown', 'reboot', 'stop', or 'reset' (QEMU only).")] string action,
        CancellationToken ct = default)
    {
        if (_mcpAuthFilter != null)
        {
            var decision = _mcpAuthFilter.CheckToolAccess("execute_proxmox_power_action", AuthConstants.RoleOperator);
            if (!decision.Allowed)
            {
                return new { success = false, error = "forbidden", reason = decision.Reason };
            }
        }

        if (_proxmoxPowerService == null)
        {
            return new { success = false, error = "Proxmox power service is unavailable." };
        }

        var result = await _proxmoxPowerService.ExecuteAsync(hostId, action, McpToolAuthorizationFilter.McpAuditActor, ct);
        if (!result.Success || result.Response == null)
        {
            return new { success = false, error = result.Error, errorCode = result.Kind.ToString().ToLowerInvariant() };
        }

        var response = result.Response;
        return new
        {
            success = true,
            initiatedBy = response.InitiatedBy,
            hostId = response.HostId,
            hostname = response.Hostname,
            node = response.Node,
            vmid = response.Vmid,
            vmType = response.VmType,
            action = response.Action,
            upid = response.Upid,
            message = response.Message
        };
    }

    [McpServerTool]
    [Description("Retrieve Windows Server evaluation/activation license status and remaining rearms for a managed host.")]
    public async Task<object?> GetWindowsLicense(
        [Description("The GUID of the target Windows host.")] Guid hostId,
        [Description("Whether to trigger an on-demand license refresh from the agent.")] bool refresh = false,
        CancellationToken ct = default)
    {
        if (_windowsLicenseService == null)
        {
            return new { success = false, error = "Windows license service is unavailable." };
        }

        var license = await _windowsLicenseService.GetWindowsLicenseAsync(hostId, refresh, ct);
        if (license == null)
        {
            return new { success = false, message = "Windows license information not found or target host is not a Windows machine." };
        }

        return new
        {
            success = true,
            hostId,
            license
        };
    }

    [McpServerTool]
    [Description("Execute slmgr.vbs /rearm via Temporal workflow on a managed Windows Server node and optionally reboot it.")]
    public async Task<object> RearmWindowsLicense(
        [Description("The GUID of the target Windows host.")] Guid hostId,
        [Description("Whether to reboot the host after executing rearm (recommended to apply grace period).")] bool rebootAfter = false,
        CancellationToken ct = default)
    {
        if (_windowsLicenseService == null)
        {
            return new { success = false, error = "Windows license service is unavailable." };
        }

        var result = await _windowsLicenseService.RearmWindowsLicenseAsync(
            hostId,
            rebootAfter,
            initiatedBy: "AI Agent via MCP",
            ct: ct);

        return new
        {
            success = result.Success,
            jobId = result.JobId,
            workflowId = result.WorkflowId,
            status = result.Status,
            message = result.Message
        };
    }

    [McpServerTool]
    [Description("Dispatch an ad-hoc shell command to an online node agent and stream output to job console.")]
    public async Task<object> ExecuteDebugCommand(
        [Description("The GUID of the target host.")] Guid hostId,
        [Description("Command to execute (e.g. 'uptime', 'df -h', 'systemctl status').")] string command,
        [Description("Optional argument list.")] string[]? args = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return new { success = false, error = "Command cannot be empty." };
        }

        var host = await _db.Hosts.FindAsync(new object[] { hostId }, ct);
        if (host == null)
        {
            return new { success = false, error = $"Host {hostId} not found." };
        }

        if (!_connectionManager.IsOnline(host.Id))
        {
            return new { success = false, error = $"Agent for host '{host.Hostname}' is currently offline." };
        }

        var jobId = Guid.NewGuid();
        var job = new UpdateJob
        {
            Id = jobId,
            TargetHostId = host.Id,
            PipelineId = "adhoc-command",
            InitiatedBy = "AI Agent via MCP",
            Status = "Running",
            ActiveStep = ($"{command} {string.Join(' ', args ?? Array.Empty<string>())}").Length > 100
                ? ($"{command} {string.Join(' ', args ?? Array.Empty<string>())}")[..97] + "..."
                : $"{command} {string.Join(' ', args ?? Array.Empty<string>())}",
            StartedAt = DateTimeOffset.UtcNow
        };

        _db.UpdateJobs.Add(job);
        await _db.SaveChangesAsync(ct);

        var cmdEnvelope = new AgentCommandEnvelope
        {
            Type = "EXECUTE_COMMAND",
            JobId = jobId,
            Command = command,
            Args = args ?? Array.Empty<string>()
        };

        var dispatched = await _connectionManager.SendCommandAsync(host.Id, cmdEnvelope, ct);
        if (!dispatched)
        {
            job.Status = "Failed";
            job.FailureReason = "Failed to dispatch command to connected agent.";
            job.CompletedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            return new { success = false, error = "Failed to dispatch command to agent." };
        }

        return new
        {
            success = true,
            jobId,
            hostId = host.Id,
            hostname = host.Hostname,
            command,
            status = "Running"
        };
    }

    [McpServerTool]
    [Description("List all configured infrastructure adapters (Proxmox, Kubernetes, UniFi, OPNsense, iDRAC) with target counts and connection status.")]
    public async Task<object> ListAdapters(CancellationToken ct = default)
    {
        if (_adapterConfigService == null)
        {
            return new { error = "Adapter configuration service is not available." };
        }

        var proxmox = await _adapterConfigService.GetProxmoxInstancesAsync(ct);
        var k8s = await _adapterConfigService.GetKubernetesClustersAsync(ct);
        var unifi = await _adapterConfigService.GetUniFiInstancesAsync(ct);
        var opnsense = await _adapterConfigService.GetOPNsenseInstancesAsync(ct);
        var idrac = await _adapterConfigService.GetIdracInstancesAsync(ct);

        return new
        {
            summary = new
            {
                totalAdapters = proxmox.Count + k8s.Count + unifi.Count + opnsense.Count + idrac.Count,
                proxmoxCount = proxmox.Count,
                k8sClusterCount = k8s.Count,
                unifiControllerCount = unifi.Count,
                opnsenseFirewallCount = opnsense.Count,
                idracBmcCount = idrac.Count
            },
            adapters = new
            {
                proxmox = proxmox.Select(p => new { p.Id, p.Name, p.BaseUrl, p.HasSecret }),
                kubernetes = k8s.Select(k => new { k.Id, k.Name, k.HasKubeConfig, k.HasToken }),
                unifi = unifi.Select(u => new { u.Id, u.Name, u.ControllerUrl, u.Site, u.AuthType, u.HasPassword, u.HasApiKey }),
                opnsense = opnsense.Select(o => new { o.Id, o.Name, o.BaseUrl, o.HasSecret }),
                idrac = idrac.Select(i => new { i.Id, i.Name, i.BmcUrl, i.Username, i.HasPassword })
            }
        };
    }

    [McpServerTool]
    [Description("Test connectivity and health for a specific infrastructure adapter instance.")]
    public async Task<object> TestAdapterConnection(
        [Description("Adapter category: 'proxmox', 'kubernetes' (or 'k8s'), 'unifi', 'opnsense', or 'idrac' (or 'redfish').")] string adapterType,
        [Description("ID of the instance to test. If omitted or 'default', tests the primary instance.")] string? instanceId = null,
        CancellationToken ct = default)
    {
        var type = adapterType.Trim().ToLowerInvariant();
        try
        {
            switch (type)
            {
                case "proxmox":
                    if (_proxmoxClientFactory == null) return new { success = false, error = "Proxmox factory not available." };
                    var pClient = await _proxmoxClientFactory.GetClientAsync(instanceId, ct);
                    var nodes = await pClient.ListNodesAsync(ct);
                    return new { success = true, adapterType = "proxmox", instanceId, nodeCount = nodes.Count, nodes = nodes.Select(n => n.Node) };

                case "kubernetes":
                case "k8s":
                    if (_kubernetesClientFactory == null) return new { success = false, error = "Kubernetes factory not available." };
                    var kAdapter = await _kubernetesClientFactory.CreateAdapterAsync(instanceId, ct);
                    var kRes = await kAdapter.TestConnectionAsync(ct);
                    return new { success = kRes.Success, adapterType = "kubernetes", instanceId, serverVersion = kRes.ServerVersion, nodeCount = kRes.NodeCount, latencyMs = kRes.LatencyMs, message = kRes.Message };

                case "unifi":
                    if (_unifiClientFactory == null) return new { success = false, error = "UniFi factory not available." };
                    var (uClient, uConfig, uPass, uApiKey) = await _unifiClientFactory.ResolveAsync(instanceId ?? "default", ct);
                    var uRes = await uClient.TestConnectionAsync(uConfig.ControllerUrl, uConfig.Username, uPass, uConfig.Site, uApiKey, ct);
                    return new { success = uRes.Success, adapterType = "unifi", instanceId = uConfig.Id, latencyMs = uRes.LatencyMs, message = uRes.Message, version = uRes.ControllerVersion };

                case "opnsense":
                    if (_opnsenseClientFactory == null) return new { success = false, error = "OPNsense factory not available." };
                    var (oClient, oConfig, oSecret) = await _opnsenseClientFactory.ResolveAsync(instanceId ?? "default", ct);
                    var oRes = await oClient.TestConnectionAsync(oConfig.BaseUrl, oConfig.ApiKey, oSecret, oConfig.AllowSelfSignedCert, ct);
                    return new { success = oRes.Success, adapterType = "opnsense", instanceId = oConfig.Id, latencyMs = oRes.LatencyMs, message = oRes.Message, version = oRes.Version };

                case "idrac":
                case "redfish":
                    if (_idracClientFactory == null) return new { success = false, error = "iDRAC factory not available." };
                    var (iClient, iConfig, iPass) = await _idracClientFactory.ResolveAsync(instanceId ?? "default", ct);
                    var iRes = await iClient.TestInstanceAsync(iConfig, iPass, ct);
                    return new { success = iRes.Success, adapterType = "idrac", instanceId = iConfig.Id, latencyMs = iRes.LatencyMs, message = iRes.Message, model = iRes.Model };

                case "homeassistant":
                case "home-assistant":
                    if (_homeAssistantClientFactory == null) return new { success = false, error = "Home Assistant factory not available." };
                    var (haClient, haConfig, haToken) = await _homeAssistantClientFactory.ResolveAsync(instanceId ?? "default", ct);
                    var haRes = await haClient.TestConnectionAsync(haConfig.BaseUrl, haToken, haConfig.AllowSelfSignedCert, ct);
                    return new { success = haRes.Success, adapterType = "homeassistant", instanceId = haConfig.Id, latencyMs = haRes.LatencyMs, message = haRes.Message, coreVersion = haRes.CoreVersion, osVersion = haRes.OsVersion };

                default:
                    return new { success = false, error = $"Unknown adapter type '{adapterType}'. Valid types: 'proxmox', 'kubernetes', 'unifi', 'opnsense', 'idrac', 'homeassistant'." };
            }
        }
        catch (Exception ex)
        {
            return new { success = false, adapterType, instanceId, error = ex.Message };
        }
    }

    [McpServerTool]
    [Description("List aggregated Kubernetes workloads (Deployments, StatefulSets, DaemonSets) across clusters and namespaces with replica status, live CPU/memory usage (when metrics-server is available), and container resource requests/limits.")]
    public async Task<object> ListWorkloads(
        [Description("Optional Kubernetes cluster ID filter.")] string? clusterId = null,
        [Description("Optional namespace filter (e.g. 'default', 'kube-system').")] string? namespaceName = null,
        CancellationToken ct = default)
    {
        if (_workloadService == null) return new { error = "Workload service not available." };
        var workloads = await _workloadService.GetAggregatedWorkloadsAsync(clusterId, namespaceName, ct);
        return new { count = workloads.Items.Count, totalDeployments = workloads.TotalDeployments, healthyDeployments = workloads.HealthyDeployments, workloads = workloads.Items };
    }

    [McpServerTool]
    [Description("Trigger a rolling rollout restart of a Kubernetes deployment.")]
    public async Task<object> RestartWorkload(
        [Description("Kubernetes cluster ID hosting the workload.")] string clusterId,
        [Description("Namespace where the workload resides.")] string namespaceName,
        [Description("Name of the deployment workload to restart.")] string name,
        CancellationToken ct = default)
    {
        if (_workloadService == null) return new { success = false, error = "Workload service not available." };
        var success = await _workloadService.RestartWorkloadAsync(clusterId, namespaceName, name, ct);
        return new { success, clusterId, namespaceName, name, message = success ? $"Workload '{name}' restart initiated." : "Failed to restart workload." };
    }

    [McpServerTool]
    [Description("Scale the replica count of a Kubernetes deployment workload.")]
    public async Task<object> ScaleWorkload(
        [Description("Kubernetes cluster ID hosting the workload.")] string clusterId,
        [Description("Namespace where the workload resides.")] string namespaceName,
        [Description("Name of the deployment workload to scale.")] string name,
        [Description("Desired number of replicas.")] int replicas,
        CancellationToken ct = default)
    {
        if (_workloadService == null) return new { success = false, error = "Workload service not available." };
        var success = await _workloadService.ScaleWorkloadAsync(clusterId, namespaceName, name, replicas, ct);
        return new { success, clusterId, namespaceName, name, replicas, message = success ? $"Workload '{name}' scaled to {replicas} replicas." : "Failed to scale workload." };
    }

    [McpServerTool]
    [Description("List UniFi network devices (switches, access points, gateways) including PoE power draw and port status.")]
    public async Task<object> ListUniFiDevices(
        [Description("Optional UniFi controller instance ID.")] string? instanceId = null,
        CancellationToken ct = default)
    {
        if (_unifiClientFactory == null) return new { error = "UniFi factory not available." };
        var (client, config, pass, apiKey) = await _unifiClientFactory.ResolveAsync(instanceId ?? "default", ct);
        var devices = await client.GetDevicesAsync(config.ControllerUrl, config.Username, pass, config.Site, apiKey, ct);
        return new { controllerId = config.Id, count = devices.Count, devices };
    }

    [McpServerTool]
    [Description("Power-cycle a PoE port on a UniFi switch to reboot a connected device (e.g. camera, access point, Pi).")]
    public async Task<object> PowerCycleUniFiPort(
        [Description("MAC address of the target UniFi switch.")] string switchMac,
        [Description("Port index/number on the switch (1-based).")] int portNumber,
        [Description("Optional UniFi controller instance ID.")] string? instanceId = null,
        [Description("Power bounce off duration in seconds (default 5).")] int delaySeconds = 5,
        CancellationToken ct = default)
    {
        if (_unifiClientFactory == null) return new { success = false, error = "UniFi factory not available." };
        var (client, config, pass, apiKey) = await _unifiClientFactory.ResolveAsync(instanceId ?? "default", ct);
        var result = await client.CyclePoEPortAsync(config.ControllerUrl, config.Username, pass, switchMac, portNumber, config.Site, delaySeconds, apiKey, ct);
        return new { success = result.Success, switchMac, portNumber, message = result.Message };
    }

    [McpServerTool]
    [Description("Query OPNsense firewall gateway status, WAN/LAN health, system vitals, interfaces, and active DHCP leases.")]
    public async Task<object> GetOPNsenseStatus(
        [Description("Optional OPNsense firewall instance ID.")] string? instanceId = null,
        CancellationToken ct = default)
    {
        if (_opnsenseClientFactory == null) return new { error = "OPNsense factory not available." };
        var (client, config, secret) = await _opnsenseClientFactory.ResolveAsync(instanceId ?? "default", ct);
        var gateways = await client.GetGatewaysAsync(config.BaseUrl, config.ApiKey, secret, config.AllowSelfSignedCert, ct);
        var interfaces = await client.GetInterfacesAsync(config.BaseUrl, config.ApiKey, secret, config.AllowSelfSignedCert, ct);
        var leases = await client.GetDhcpLeasesAsync(config.BaseUrl, config.ApiKey, secret, config.AllowSelfSignedCert, ct);
        var firmware = await client.GetFirmwareStatusAsync(config.BaseUrl, config.ApiKey, secret, config.AllowSelfSignedCert, ct);
        var vitals = await client.GetVitalsAsync(config.BaseUrl, config.ApiKey, secret, config.AllowSelfSignedCert, ct);
        return new
        {
            firewallId = config.Id,
            firewallName = config.Name,
            gateways,
            interfaces,
            vitals,
            dhcpLeaseCount = leases.Count,
            dhcpLeases = leases.Take(50),
            firmwareStatus = firmware.Status,
            productVersion = firmware.Version,
            updatesAvailable = firmware.UpdatesAvailable,
            needsReboot = firmware.NeedsReboot
        };
    }

    [McpServerTool]
    [Description("Trigger a fresh firmware and update check on an OPNsense firewall and return available package updates.")]
    public async Task<object> CheckOPNsenseUpdates(
        [Description("Optional OPNsense firewall instance ID.")] string? instanceId = null,
        CancellationToken ct = default)
    {
        if (_opnsenseClientFactory == null) return new { error = "OPNsense factory not available." };
        var (client, config, secret) = await _opnsenseClientFactory.ResolveAsync(instanceId ?? "default", ct);
        var fw = await client.CheckFirmwareUpdatesAsync(config.BaseUrl, config.ApiKey, secret, config.AllowSelfSignedCert, ct);
        return new
        {
            firewallId = config.Id,
            firewallName = config.Name,
            version = fw.Version,
            status = fw.Status,
            updatesAvailable = fw.UpdatesAvailable,
            packages = fw.Packages,
            needsReboot = fw.NeedsReboot,
            lastCheck = fw.LastCheck,
            statusMsg = fw.StatusMsg
        };
    }

    [McpServerTool]
    [Description("Query out-of-band BMC (Redfish / Dell iDRAC / in-band host IPMI) system health, power state, and thermal/fan vitals.")]
    public async Task<object> GetHardwareSensors(
        [Description("Optional iDRAC instance ID.")] string? instanceId = null,
        [Description("Optional host BMC IP address to look up instance.")] string? hostBmcIp = null,
        [Description("Optional baremetal host GUID.")] Guid? hostId = null,
        CancellationToken ct = default)
    {
        if (_idracClientFactory == null) return new { error = "iDRAC factory not available." };

        IIdracClient client;
        IdracStoredInstance config;
        string password;

        if (hostId.HasValue)
        {
            var resolvedHost = await _idracClientFactory.ResolveByHostIdAsync(hostId.Value, ct);
            if (resolvedHost == null) return new { error = $"No BMC instance configured for host ID '{hostId.Value}'." };
            (client, config, password) = resolvedHost.Value;
        }
        else if (!string.IsNullOrWhiteSpace(hostBmcIp))
        {
            if (Guid.TryParse(hostBmcIp, out var parsedHostGuid))
            {
                var resolvedHost = await _idracClientFactory.ResolveByHostIdAsync(parsedHostGuid, ct);
                if (resolvedHost != null)
                {
                    (client, config, password) = resolvedHost.Value;
                    var vit = await client.GetInstanceVitalsAsync(config, password, ct);
                    return new { bmcUrl = config.BmcUrl, vitals = vit };
                }
            }

            var resolved = await _idracClientFactory.ResolveByHostBmcIpAsync(hostBmcIp, ct);
            if (resolved == null) return new { error = $"No iDRAC instance configured for BMC IP '{hostBmcIp}'." };
            var (c, bmcUrl, username, pass, allowSelfSigned) = resolved.Value;
            var vitals = await c.GetVitalsAsync(bmcUrl, username, pass, allowSelfSigned, ct);
            return new { bmcUrl, vitals };
        }
        else
        {
            var (c, conf, pass) = await _idracClientFactory.ResolveAsync(instanceId ?? "default", ct);
            client = c;
            config = conf;
            password = pass;
        }

        var vitalsResult = await client.GetInstanceVitalsAsync(config, password, ct);
        return new { bmcUrl = config.BmcUrl, vitals = vitalsResult };
    }

    [McpServerTool]
    [Description("Dispatch an out-of-band power action to server hardware via BMC/Redfish/iDRAC or in-band host IPMI.")]
    public async Task<object> ExecuteHardwarePowerAction(
        [Description("Power action: 'On', 'ForceOff', 'GracefulShutdown', 'GracefulRestart', or 'ForceRestart'.")] string resetType,
        [Description("Optional iDRAC instance ID.")] string? instanceId = null,
        [Description("Optional host BMC IP address.")] string? hostBmcIp = null,
        [Description("Optional baremetal host GUID.")] Guid? hostId = null,
        CancellationToken ct = default)
    {
        if (_idracClientFactory == null) return new { success = false, error = "iDRAC factory not available." };

        IIdracClient client;
        IdracStoredInstance config;
        string password;

        if (hostId.HasValue)
        {
            var resolvedHost = await _idracClientFactory.ResolveByHostIdAsync(hostId.Value, ct);
            if (resolvedHost == null) return new { success = false, error = $"No BMC instance configured for host ID '{hostId.Value}'." };
            (client, config, password) = resolvedHost.Value;
        }
        else if (!string.IsNullOrWhiteSpace(hostBmcIp))
        {
            if (Guid.TryParse(hostBmcIp, out var parsedHostGuid))
            {
                var resolvedHost = await _idracClientFactory.ResolveByHostIdAsync(parsedHostGuid, ct);
                if (resolvedHost != null)
                {
                    (client, config, password) = resolvedHost.Value;
                    var res = await client.ResetInstanceSystemAsync(config, password, resetType, ct);
                    return new { success = res.Success, bmcUrl = config.BmcUrl, resetType, message = res.Message };
                }
            }

            var resolved = await _idracClientFactory.ResolveByHostBmcIpAsync(hostBmcIp, ct);
            if (resolved == null) return new { success = false, error = $"No iDRAC instance configured for BMC IP '{hostBmcIp}'." };
            var (c, bmcUrl, username, pass, allowSelfSigned) = resolved.Value;
            var resLegacy = await c.ResetSystemAsync(bmcUrl, username, pass, resetType, allowSelfSigned, ct);
            return new { success = resLegacy.Success, bmcUrl, resetType, message = resLegacy.Message };
        }
        else
        {
            var (c, conf, pass) = await _idracClientFactory.ResolveAsync(instanceId ?? "default", ct);
            client = c;
            config = conf;
            password = pass;
        }

        var result = await client.ResetInstanceSystemAsync(config, password, resetType, ct);
        return new { success = result.Success, bmcUrl = config.BmcUrl, resetType, message = result.Message };
    }

    [McpServerTool]
    [Description("Control server chassis fan speeds (e.g. set manual speed duty cycle percentage or restore automatic BMC thermal control).")]
    public async Task<object> SetHardwareFanControl(
        [Description("Mode: 'Auto' to restore automatic dynamic BMC cooling curve, or 'Manual' to set static speed percentage.")] string mode = "Manual",
        [Description("Fan speed duty cycle percentage (10 to 100). Default is 37.")] int? percentage = 37,
        [Description("Optional iDRAC instance ID.")] string? instanceId = null,
        [Description("Optional host BMC IP address.")] string? hostBmcIp = null,
        [Description("Optional baremetal host GUID.")] Guid? hostId = null,
        CancellationToken ct = default)
    {
        if (_idracClientFactory == null) return new { success = false, error = "iDRAC factory not available." };

        IIdracClient client;
        IdracStoredInstance config;
        string password;

        if (hostId.HasValue)
        {
            var resolvedHost = await _idracClientFactory.ResolveByHostIdAsync(hostId.Value, ct);
            if (resolvedHost == null) return new { success = false, error = $"No BMC instance configured for host ID '{hostId.Value}'." };
            (client, config, password) = resolvedHost.Value;
        }
        else if (!string.IsNullOrWhiteSpace(hostBmcIp))
        {
            if (Guid.TryParse(hostBmcIp, out var parsedHostGuid))
            {
                var resolvedHost = await _idracClientFactory.ResolveByHostIdAsync(parsedHostGuid, ct);
                if (resolvedHost != null)
                {
                    (client, config, password) = resolvedHost.Value;
                    var res = await client.SetInstanceFanControlAsync(config, password, mode, percentage, ct);
                    return new { success = res.Success, bmcUrl = config.BmcUrl, mode = res.Mode, percentage = res.Percentage, message = res.Message };
                }
            }

            var resolved = await _idracClientFactory.ResolveByHostBmcIpAsync(hostBmcIp, ct);
            if (resolved == null) return new { success = false, error = $"No iDRAC instance configured for BMC IP '{hostBmcIp}'." };
            var (c, bmcUrl, username, pass, allowSelfSigned) = resolved.Value;
            var resLegacy = await c.SetFanControlAsync(bmcUrl, username, pass, mode, percentage, allowSelfSigned, ct);
            return new { success = resLegacy.Success, bmcUrl, mode = resLegacy.Mode, percentage = resLegacy.Percentage, message = resLegacy.Message };
        }
        else
        {
            var (c, conf, pass) = await _idracClientFactory.ResolveAsync(instanceId ?? "default", ct);
            client = c;
            config = conf;
            password = pass;
        }

        var result = await client.SetInstanceFanControlAsync(config, password, mode, percentage, ct);
        return new { success = result.Success, bmcUrl = config.BmcUrl, mode = result.Mode, percentage = result.Percentage, message = result.Message };
    }

    [McpServerTool]
    [Description("Control physical chassis locator / UID beacon LED (blink, turn on, or turn off) to locate a server in a rack.")]
    public async Task<object> SetChassisIndicatorLed(
        [Description("State: 'Blink', 'On', or 'Off'.")] string state = "Blink",
        [Description("Duration in seconds if blinking/temporary (default 15).")] int durationSeconds = 15,
        [Description("Optional iDRAC instance ID.")] string? instanceId = null,
        [Description("Optional host BMC IP address.")] string? hostBmcIp = null,
        [Description("Optional baremetal host GUID.")] Guid? hostId = null,
        CancellationToken ct = default)
    {
        if (_idracClientFactory == null) return new { success = false, error = "iDRAC factory not available." };

        IIdracClient client;
        IdracStoredInstance config;
        string password;

        if (hostId.HasValue)
        {
            var resolvedHost = await _idracClientFactory.ResolveByHostIdAsync(hostId.Value, ct);
            if (resolvedHost == null) return new { success = false, error = $"No BMC instance configured for host ID '{hostId.Value}'." };
            (client, config, password) = resolvedHost.Value;
        }
        else if (!string.IsNullOrWhiteSpace(hostBmcIp))
        {
            if (Guid.TryParse(hostBmcIp, out var parsedHostGuid))
            {
                var resolvedHost = await _idracClientFactory.ResolveByHostIdAsync(parsedHostGuid, ct);
                if (resolvedHost != null)
                {
                    (client, config, password) = resolvedHost.Value;
                    var res = await client.SetInstanceChassisIdentifyAsync(config, password, state, durationSeconds, ct);
                    return new { success = res.Success, bmcUrl = config.BmcUrl, state = res.State, message = res.Message };
                }
            }

            var resolved = await _idracClientFactory.ResolveByHostBmcIpAsync(hostBmcIp, ct);
            if (resolved == null) return new { success = false, error = $"No iDRAC instance configured for BMC IP '{hostBmcIp}'." };
            var (c, bmcUrl, username, pass, allowSelfSigned) = resolved.Value;
            var resLegacy = await c.SetChassisIdentifyAsync(bmcUrl, username, pass, state, durationSeconds, allowSelfSigned, ct);
            return new { success = resLegacy.Success, bmcUrl, state = resLegacy.State, message = resLegacy.Message };
        }
        else
        {
            var (c, conf, pass) = await _idracClientFactory.ResolveAsync(instanceId ?? "default", ct);
            client = c;
            config = conf;
            password = pass;
        }

        var result = await client.SetInstanceChassisIdentifyAsync(config, password, state, durationSeconds, ct);
        return new { success = result.Success, bmcUrl = config.BmcUrl, state = result.State, message = result.Message };
    }

    [McpServerTool]
    [Description("Set one-time next boot device override for baremetal server (e.g. reboot into BIOS setup, PXE network boot, or disk).")]
    public async Task<object> SetNextBootDevice(
        [Description("Target: 'BiosSetup' (or 'bios'), 'Pxe', 'Disk', 'Cdrom'.")] string target = "BiosSetup",
        [Description("Optional iDRAC instance ID.")] string? instanceId = null,
        [Description("Optional host BMC IP address.")] string? hostBmcIp = null,
        [Description("Optional baremetal host GUID.")] Guid? hostId = null,
        CancellationToken ct = default)
    {
        if (_idracClientFactory == null) return new { success = false, error = "iDRAC factory not available." };

        IIdracClient client;
        IdracStoredInstance config;
        string password;

        if (hostId.HasValue)
        {
            var resolvedHost = await _idracClientFactory.ResolveByHostIdAsync(hostId.Value, ct);
            if (resolvedHost == null) return new { success = false, error = $"No BMC instance configured for host ID '{hostId.Value}'." };
            (client, config, password) = resolvedHost.Value;
        }
        else if (!string.IsNullOrWhiteSpace(hostBmcIp))
        {
            if (Guid.TryParse(hostBmcIp, out var parsedHostGuid))
            {
                var resolvedHost = await _idracClientFactory.ResolveByHostIdAsync(parsedHostGuid, ct);
                if (resolvedHost != null)
                {
                    (client, config, password) = resolvedHost.Value;
                    var res = await client.SetInstanceBootOverrideAsync(config, password, target, ct);
                    return new { success = res.Success, bmcUrl = config.BmcUrl, target = res.Target, message = res.Message };
                }
            }

            var resolved = await _idracClientFactory.ResolveByHostBmcIpAsync(hostBmcIp, ct);
            if (resolved == null) return new { success = false, error = $"No iDRAC instance configured for BMC IP '{hostBmcIp}'." };
            var (c, bmcUrl, username, pass, allowSelfSigned) = resolved.Value;
            var resLegacy = await c.SetBootOverrideAsync(bmcUrl, username, pass, target, allowSelfSigned, ct);
            return new { success = resLegacy.Success, bmcUrl, target = resLegacy.Target, message = resLegacy.Message };
        }
        else
        {
            var (c, conf, pass) = await _idracClientFactory.ResolveAsync(instanceId ?? "default", ct);
            client = c;
            config = conf;
            password = pass;
        }

        var result = await client.SetInstanceBootOverrideAsync(config, password, target, ct);
        return new { success = result.Success, bmcUrl = config.BmcUrl, target = result.Target, message = result.Message };
    }

    [McpServerTool]
    [Description("Evaluate the impact of rebooting a host, including affected running VMs on a Proxmox hypervisor and Kubernetes cluster quorum/health risks.")]
    public async Task<object> GetHostRebootImpact(
        [Description("The GUID of the host to evaluate.")] Guid hostId,
        CancellationToken ct = default)
    {
        if (_hostCorrelationService == null)
        {
            return new { error = "Host correlation service is not available." };
        }

        try
        {
            var impact = await _hostCorrelationService.GetRebootImpactAsync(hostId, ct);
            return impact;
        }
        catch (KeyNotFoundException)
        {
            return new { error = $"Host with ID '{hostId}' was not found." };
        }
        catch (Exception ex)
        {
            return new { error = ex.Message };
        }
    }

    [McpServerTool]
    [Description("Get hypervisor, hosted VMs, and Kubernetes correlation details for a managed host.")]
    public async Task<object> GetHostCorrelation(
        [Description("The GUID of the host to inspect.")] Guid hostId,
        CancellationToken ct = default)
    {
        if (_hostCorrelationService == null)
        {
            return new { error = "Host correlation service is not available." };
        }

        try
        {
            var correlation = await _hostCorrelationService.GetHostCorrelationAsync(hostId, ct);
            return correlation;
        }
        catch (KeyNotFoundException)
        {
            return new { error = $"Host with ID '{hostId}' was not found." };
        }
        catch (Exception ex)
        {
            return new { error = ex.Message };
        }
    }

    [McpServerTool]
    [Description("Synchronize Proxmox hypervisor and Kubernetes cluster correlations across inventory hosts and persist them to the database.")]
    public async Task<object> SyncHostCorrelations(CancellationToken ct = default)
    {
        if (_hostCorrelationService == null)
        {
            return new { error = "Host correlation service is not available." };
        }

        return await _hostCorrelationService.SyncHostCorrelationsAsync(ct);
    }

    [McpServerTool]
    [Description("List Helm releases deployed in a Kubernetes cluster or specific namespace.")]
    public async Task<object> list_helm_releases(
        [Description("Target cluster ID (or null/empty for first active cluster)")] string? clusterId = null,
        [Description("Optional namespace filter")] string? namespaceName = null,
        CancellationToken cancellationToken = default)
    {
        if (_workloadService == null)
        {
            return new { error = "Workload service is not available." };
        }

        var resolvedClusterId = await ResolveClusterIdAsync(clusterId, cancellationToken);
        return await _workloadService.ListHelmReleasesAsync(resolvedClusterId, namespaceName, cancellationToken);
    }

    [McpServerTool]
    [Description("Get the curated homelab Helm charts catalog containing popular pre-configured infrastructure charts.")]
    public object get_helm_catalog()
    {
        if (_workloadService == null)
        {
            return new { error = "Workload service is not available." };
        }

        return _workloadService.GetHelmCatalog();
    }

    [McpServerTool]
    [Description("Install or upgrade a Helm chart on a Kubernetes cluster with optional values YAML.")]
    public async Task<object> install_helm_chart(
        [Description("Release name (e.g. ingress-nginx)")] string releaseName,
        [Description("Chart name or reference (e.g. ingress-nginx, cert-manager, or oci://ghcr.io/org/chart)")] string chartName,
        [Description("Target cluster ID (or null/empty for first active cluster)")] string? clusterId = null,
        [Description("Namespace to install into")] string? namespaceName = "default",
        [Description("Repository URL if not a standard chart (e.g. https://kubernetes.github.io/ingress-nginx or oci://ghcr.io/org)")] string? repoUrl = null,
        [Description("Specific chart version (or null for latest)")] string? version = null,
        [Description("User-supplied values YAML configuration")] string? valuesYaml = null,
        [Description("Username for private Helm repository or OCI registry authentication")] string? registryUsername = null,
        [Description("Password or Personal Access Token (PAT) for private Helm repository or OCI registry authentication")] string? registryPassword = null,
        [Description("Name of existing Kubernetes secret containing registry credentials (e.g. dockerconfigjson)")] string? registrySecretName = null,
        CancellationToken cancellationToken = default)
    {
        if (_workloadService == null)
        {
            return new { error = "Workload service is not available." };
        }

        var req = new InstallHelmReleaseRequestDto(
            ReleaseName: releaseName,
            Namespace: string.IsNullOrWhiteSpace(namespaceName) ? "default" : namespaceName,
            ChartName: chartName,
            RepoUrl: repoUrl,
            Version: version,
            ValuesYaml: valuesYaml,
            CreateNamespace: true,
            RegistryUsername: registryUsername,
            RegistryPassword: registryPassword,
            RegistrySecretName: registrySecretName
        );

        var resolvedClusterId = await ResolveClusterIdAsync(clusterId, cancellationToken);
        return await _workloadService.InstallOrUpgradeHelmReleaseAsync(resolvedClusterId, req, cancellationToken);
    }

    [McpServerTool]
    [Description("Set, update, or clear the persisted registry authentication used for a Helm release's private repository update checks and upgrades. Persists a Cluster Secret reference (resolved live from Kubernetes) or encrypted username/token credentials (AES-256-GCM at rest, never returned in plaintext). Triggers an immediate update re-check with the new authentication.")]
    public async Task<object> set_helm_release_auth(
        [Description("Namespace of the Helm release")] string namespaceName,
        [Description("Helm release name")] string releaseName,
        [Description("Authentication type: 'none' (clear saved auth), 'secret' (Kubernetes dockerconfigjson Secret), or 'credentials' (username + token/password)")] string authType,
        [Description("Target cluster ID (or null/empty for first active cluster)")] string? clusterId = null,
        [Description("Name of the Kubernetes Secret containing registry credentials (required when authType is 'secret')")] string? registrySecretName = null,
        [Description("Registry username (required when authType is 'credentials')")] string? registryUsername = null,
        [Description("Registry token or password (required when authType is 'credentials' unless a token is already saved for this release)")] string? registryPassword = null,
        CancellationToken cancellationToken = default)
    {
        if (_workloadService == null)
        {
            return new { error = "Workload service is not available." };
        }

        var req = new SetHelmReleaseAuthRequestDto(
            AuthType: authType,
            RegistrySecretName: registrySecretName,
            RegistryUsername: registryUsername,
            RegistryPassword: registryPassword);

        var resolvedClusterId = await ResolveClusterIdAsync(clusterId, cancellationToken);
        return await _workloadService.SetHelmReleaseAuthAsync(resolvedClusterId, namespaceName, releaseName, req, cancellationToken);
    }

    [McpServerTool]
    [Description("Uninstall a Helm release from a Kubernetes cluster.")]
    public async Task<object> uninstall_helm_release(
        [Description("Namespace where release is installed")] string namespaceName,
        [Description("Release name to uninstall")] string releaseName,
        [Description("Target cluster ID (or null/empty for first active cluster)")] string? clusterId = null,
        CancellationToken cancellationToken = default)
    {
        if (_workloadService == null)
        {
            return new { error = "Workload service is not available." };
        }

        var resolvedClusterId = await ResolveClusterIdAsync(clusterId, cancellationToken);
        return await _workloadService.UninstallHelmReleaseAsync(resolvedClusterId, namespaceName, releaseName, cancellationToken);
    }

    [McpServerTool]
    [Description("Check if deployed Helm chart releases have newer versions available in remote repositories or Artifact Hub.")]
    public async Task<object> check_helm_updates(
        [Description("Target cluster ID (or null/empty for first active cluster)")] string? clusterId = null,
        [Description("Force a fresh network check bypassing cache")] bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (_workloadService == null)
        {
            return new { error = "Workload service is not available." };
        }

        var resolvedClusterId = await ResolveClusterIdAsync(clusterId, cancellationToken);
        return await _workloadService.CheckHelmUpdatesAsync(resolvedClusterId, force, null, cancellationToken);
    }

    [McpServerTool]
    [Description("Apply raw or multi-document YAML manifests (Secrets, ConfigMaps, PVCs, Deployments, Services) to a Kubernetes cluster.")]
    public async Task<object> apply_kubernetes_manifest(
        [Description("Raw Kubernetes YAML manifest to apply")] string yamlContent,
        [Description("Target cluster ID (or null/empty for first active cluster)")] string? clusterId = null,
        [Description("Whether to perform a dry-run validation without persisting changes")] bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        if (_workloadService == null)
        {
            return new { success = false, error = "Workload service is not available." };
        }

        var resolvedClusterId = await ResolveClusterIdAsync(clusterId, cancellationToken);
        var result = await _workloadService.ApplyManifestYamlAsync(resolvedClusterId, yamlContent, dryRun, cancellationToken);
        return result;
    }

    [McpServerTool]
    [Description("Create or update a Kubernetes Secret (e.g. for database passwords, API tokens, TLS certificates before Helm install).")]
    public async Task<object> create_kubernetes_secret(
        [Description("Target namespace")] string namespaceName,
        [Description("Name of the secret")] string name,
        [Description("Dictionary of string key-value pairs for stringData")] Dictionary<string, string> stringData,
        [Description("Target cluster ID (or null/empty for first active cluster)")] string? clusterId = null,
        [Description("Secret type (e.g. Opaque, kubernetes.io/tls, kubernetes.io/dockerconfigjson)")] string type = "Opaque",
        CancellationToken cancellationToken = default)
    {
        if (_workloadService == null)
        {
            return new { success = false, error = "Workload service is not available." };
        }

        var resolvedClusterId = await ResolveClusterIdAsync(clusterId, cancellationToken);
        var req = new K8sCreateSecretRequestDto(name, namespaceName, type, stringData);
        var result = await _workloadService.CreateSecretAsync(resolvedClusterId, namespaceName, req, cancellationToken);
        return new { success = result.Success, name, namespaceName, clusterId = resolvedClusterId, message = result.Message };
    }

    [McpServerTool]
    [Description("List Kubernetes Secrets in a namespace (metadata, keys, and age with sensitive values masked).")]
    public async Task<object> list_kubernetes_secrets(
        [Description("Target namespace (or null for all namespaces)")] string? namespaceName = null,
        [Description("Target cluster ID (or null/empty for first active cluster)")] string? clusterId = null,
        CancellationToken cancellationToken = default)
    {
        if (_workloadService == null)
        {
            return new { error = "Workload service is not available." };
        }

        var resolvedClusterId = await ResolveClusterIdAsync(clusterId, cancellationToken);
        var secrets = await _workloadService.ListSecretsAsync(resolvedClusterId, namespaceName, cancellationToken);
        return new { count = secrets.Count, secrets };
    }

    [McpServerTool]
    [Description("Create or update a Kubernetes ConfigMap.")]
    public async Task<object> create_kubernetes_configmap(
        [Description("Target namespace")] string namespaceName,
        [Description("Name of the config map")] string name,
        [Description("Dictionary of key-value configuration data")] Dictionary<string, string> data,
        [Description("Target cluster ID (or null/empty for first active cluster)")] string? clusterId = null,
        CancellationToken cancellationToken = default)
    {
        if (_workloadService == null)
        {
            return new { success = false, error = "Workload service is not available." };
        }

        var resolvedClusterId = await ResolveClusterIdAsync(clusterId, cancellationToken);
        var req = new K8sCreateConfigMapRequestDto(name, namespaceName, data);
        var result = await _workloadService.CreateConfigMapAsync(resolvedClusterId, namespaceName, req, cancellationToken);
        return new { success = result.Success, name, namespaceName, clusterId = resolvedClusterId, message = result.Message };
    }

    [McpServerTool]
    [Description("Update an existing Kubernetes Secret.")]
    public async Task<object> update_kubernetes_secret(
        [Description("Target namespace")] string namespaceName,
        [Description("Name of the secret to update")] string name,
        [Description("Dictionary of string key-value pairs for secret data")] Dictionary<string, string> stringData,
        [Description("Target cluster ID (or null/empty for first active cluster)")] string? clusterId = null,
        [Description("Secret type (e.g. Opaque, kubernetes.io/tls)")] string type = "Opaque",
        CancellationToken cancellationToken = default)
    {
        if (_workloadService == null)
        {
            return new { success = false, error = "Workload service is not available." };
        }

        var resolvedClusterId = await ResolveClusterIdAsync(clusterId, cancellationToken);
        var req = new K8sCreateSecretRequestDto(name, namespaceName, type, stringData);
        var result = await _workloadService.UpdateSecretAsync(resolvedClusterId, namespaceName, name, req, cancellationToken);
        return new { success = result.Success, name, namespaceName, clusterId = resolvedClusterId, message = result.Message };
    }

    [McpServerTool]
    [Description("Update an existing Kubernetes ConfigMap.")]
    public async Task<object> update_kubernetes_configmap(
        [Description("Target namespace")] string namespaceName,
        [Description("Name of the config map to update")] string name,
        [Description("Dictionary of key-value configuration data")] Dictionary<string, string> data,
        [Description("Target cluster ID (or null/empty for first active cluster)")] string? clusterId = null,
        CancellationToken cancellationToken = default)
    {
        if (_workloadService == null)
        {
            return new { success = false, error = "Workload service is not available." };
        }

        var resolvedClusterId = await ResolveClusterIdAsync(clusterId, cancellationToken);
        var req = new K8sCreateConfigMapRequestDto(name, namespaceName, data);
        var result = await _workloadService.UpdateConfigMapAsync(resolvedClusterId, namespaceName, name, req, cancellationToken);
        return new { success = result.Success, name, namespaceName, clusterId = resolvedClusterId, message = result.Message };
    }

    [McpServerTool]
    [Description("Get details and raw YAML of an existing Kubernetes Ingress.")]
    public async Task<object> get_kubernetes_ingress(
        [Description("Target namespace")] string namespaceName,
        [Description("Name of the Ingress")] string name,
        [Description("Target cluster ID (or null/empty for first active cluster)")] string? clusterId = null,
        CancellationToken cancellationToken = default)
    {
        if (_workloadService == null)
        {
            return new { success = false, error = "Workload service is not available." };
        }

        var resolvedClusterId = await ResolveClusterIdAsync(clusterId, cancellationToken);
        var ingress = await _workloadService.GetIngressAsync(resolvedClusterId, namespaceName, name, cancellationToken);
        return ingress != null
            ? new { success = true, ingress }
            : (object)new { success = false, error = $"Ingress '{name}' not found in namespace '{namespaceName}'." };
    }

    [McpServerTool]
    [Description("Update an existing Kubernetes Ingress via raw YAML or structured fields.")]
    public async Task<object> update_kubernetes_ingress(
        [Description("Target namespace")] string namespaceName,
        [Description("Name of the Ingress to update")] string name,
        [Description("Optional raw YAML manifest of the Ingress")] string? rawYaml = null,
        [Description("Optional Ingress class name (e.g. nginx, traefik)")] string? ingressClass = null,
        [Description("Optional list of host domains")] List<string>? hosts = null,
        [Description("Optional enable TLS")] bool? tlsEnabled = null,
        [Description("Optional TLS secret name")] string? tlsSecretName = null,
        [Description("Optional annotations dictionary")] Dictionary<string, string>? annotations = null,
        [Description("Target cluster ID (or null/empty for first active cluster)")] string? clusterId = null,
        CancellationToken cancellationToken = default)
    {
        if (_workloadService == null)
        {
            return new { success = false, error = "Workload service is not available." };
        }

        var req = new K8sUpdateIngressRequestDto(
            RawYaml: rawYaml,
            IngressClass: ingressClass,
            Hosts: hosts,
            TlsEnabled: tlsEnabled,
            TlsSecretName: tlsSecretName,
            Annotations: annotations
        );

        var resolvedClusterId = await ResolveClusterIdAsync(clusterId, cancellationToken);
        var result = await _workloadService.UpdateIngressAsync(resolvedClusterId, namespaceName, name, req, cancellationToken);
        return new { success = result.Success, name, namespaceName, clusterId = resolvedClusterId, message = result.Message };
    }

    [McpServerTool]
    [Description("Get details and clean raw YAML for an existing Kubernetes Service.")]
    public async Task<object> get_kubernetes_service(
        [Description("Target namespace")] string namespaceName,
        [Description("Name of the Service")] string name,
        [Description("Target cluster ID (or null/empty for first active cluster)")] string? clusterId = null,
        CancellationToken cancellationToken = default)
    {
        if (_workloadService == null)
        {
            return new { success = false, error = "Workload service is not available." };
        }

        var resolvedClusterId = await ResolveClusterIdAsync(clusterId, cancellationToken);
        var service = await _workloadService.GetServiceAsync(resolvedClusterId, namespaceName, name, cancellationToken);
        return service != null
            ? new { success = true, service }
            : (object)new { success = false, error = $"Service '{name}' not found in namespace '{namespaceName}'." };
    }

    [McpServerTool]
    [Description("Update an existing Kubernetes Service via raw YAML or structured fields.")]
    public async Task<object> update_kubernetes_service(
        [Description("Target namespace")] string namespaceName,
        [Description("Name of the Service to update")] string name,
        [Description("Optional raw YAML manifest of the Service")] string? rawYaml = null,
        [Description("Optional Service type (e.g. ClusterIP, NodePort, LoadBalancer)")] string? type = null,
        [Description("Optional selector labels")] Dictionary<string, string>? selector = null,
        [Description("Optional annotations dictionary")] Dictionary<string, string>? annotations = null,
        [Description("Optional labels dictionary")] Dictionary<string, string>? labels = null,
        [Description("Target cluster ID (or null/empty for first active cluster)")] string? clusterId = null,
        CancellationToken cancellationToken = default)
    {
        if (_workloadService == null)
        {
            return new { success = false, error = "Workload service is not available." };
        }

        var req = new K8sUpdateServiceRequestDto(
            RawYaml: rawYaml,
            Type: type,
            Selector: selector,
            Annotations: annotations,
            Labels: labels
        );

        var resolvedClusterId = await ResolveClusterIdAsync(clusterId, cancellationToken);
        var result = await _workloadService.UpdateServiceAsync(resolvedClusterId, namespaceName, name, req, cancellationToken);
        return new { success = result.Success, name, namespaceName, clusterId = resolvedClusterId, message = result.Message };
    }

    [McpServerTool]
    [Description("List all configured Home Assistant / HAOS appliance instances.")]
    public async Task<object> list_home_assistant_instances(CancellationToken ct = default)
    {
        if (_adapterConfigService == null) return new { error = "Adapter config service not available." };
        var instances = await _adapterConfigService.GetHomeAssistantInstancesAsync(ct);
        return new { count = instances.Count, instances };
    }

    [McpServerTool]
    [Description("Get aggregated telemetry, versions, and backup history from a Home Assistant appliance.")]
    public async Task<object> get_home_assistant_overview(
        [Description("Optional instance ID (or null for first instance).")] string? instanceId = null,
        CancellationToken ct = default)
    {
        if (_homeAssistantClientFactory == null || _adapterConfigService == null)
            return new { error = "Home Assistant factory or config service not available." };

        string targetId;
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            var instances = await _adapterConfigService.GetHomeAssistantInstancesAsync(ct);
            if (instances.Count == 0) return new { error = "No Home Assistant instances configured." };
            targetId = instances[0].Id;
        }
        else
        {
            targetId = instanceId;
        }

        try
        {
            var (client, config, token) = await _homeAssistantClientFactory.ResolveAsync(targetId, ct);
            var hostTask = client.GetHostInfoAsync(config.BaseUrl, token, config.AllowSelfSignedCert, ct);
            var osTask = client.GetOsInfoAsync(config.BaseUrl, token, config.AllowSelfSignedCert, ct);
            var coreTask = client.GetCoreInfoAsync(config.BaseUrl, token, config.AllowSelfSignedCert, ct);
            var supTask = client.GetSupervisorInfoAsync(config.BaseUrl, token, config.AllowSelfSignedCert, ct);
            var backupsTask = client.ListBackupsAsync(config.BaseUrl, token, config.AllowSelfSignedCert, ct);

            await Task.WhenAll(hostTask, osTask, coreTask, supTask, backupsTask);

            return new
            {
                instanceId = config.Id,
                name = config.Name,
                baseUrl = config.BaseUrl,
                host = await hostTask,
                os = await osTask,
                core = await coreTask,
                supervisor = await supTask,
                recentBackups = (await backupsTask).Take(5).ToList()
            };
        }
        catch (Exception ex)
        {
            return new { error = ex.Message };
        }
    }

    [McpServerTool]
    [Description("Run a configuration check on Home Assistant Core before updating or restarting.")]
    public async Task<object> check_home_assistant_core_config(
        [Description("Optional instance ID.")] string? instanceId = null,
        CancellationToken ct = default)
    {
        if (_homeAssistantClientFactory == null || _adapterConfigService == null)
            return new { error = "Home Assistant factory not available." };

        var targetId = instanceId;
        if (string.IsNullOrWhiteSpace(targetId))
        {
            var instances = await _adapterConfigService.GetHomeAssistantInstancesAsync(ct);
            if (instances.Count == 0) return new { error = "No Home Assistant instances configured." };
            targetId = instances[0].Id;
        }

        try
        {
            var (client, config, token) = await _homeAssistantClientFactory.ResolveAsync(targetId, ct);
            return await client.CheckCoreConfigAsync(config.BaseUrl, token, config.AllowSelfSignedCert, ct);
        }
        catch (Exception ex)
        {
            return new { isValid = false, errors = ex.Message };
        }
    }

    [McpServerTool]
    [Description("Create a full snapshot backup of a Home Assistant instance before maintenance.")]
    public async Task<object> create_home_assistant_backup(
        [Description("Optional backup name tag.")] string? name = null,
        [Description("Optional instance ID.")] string? instanceId = null,
        CancellationToken ct = default)
    {
        if (_homeAssistantClientFactory == null || _adapterConfigService == null)
            return new { error = "Home Assistant factory not available." };

        var targetId = instanceId;
        if (string.IsNullOrWhiteSpace(targetId))
        {
            var instances = await _adapterConfigService.GetHomeAssistantInstancesAsync(ct);
            if (instances.Count == 0) return new { error = "No Home Assistant instances configured." };
            targetId = instances[0].Id;
        }

        try
        {
            var (client, config, token) = await _homeAssistantClientFactory.ResolveAsync(targetId, ct);
            var backupName = !string.IsNullOrWhiteSpace(name) ? name : $"ControlPlane-Backup-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}";
            return await client.CreateBackupAsync(config.BaseUrl, token, backupName, null, config.AllowSelfSignedCert, ct);
        }
        catch (Exception ex)
        {
            return new { success = false, message = ex.Message };
        }
    }

    [McpServerTool]
    [Description("Reboot the Home Assistant host operating system cleanly via the Supervisor API.")]
    public async Task<object> reboot_home_assistant_host(
        [Description("Optional instance ID.")] string? instanceId = null,
        CancellationToken ct = default)
    {
        if (_homeAssistantClientFactory == null || _adapterConfigService == null)
            return new { error = "Home Assistant factory not available." };

        var targetId = instanceId;
        if (string.IsNullOrWhiteSpace(targetId))
        {
            var instances = await _adapterConfigService.GetHomeAssistantInstancesAsync(ct);
            if (instances.Count == 0) return new { error = "No Home Assistant instances configured." };
            targetId = instances[0].Id;
        }

        try
        {
            var (client, config, token) = await _homeAssistantClientFactory.ResolveAsync(targetId, ct);
            var success = await client.RebootHostAsync(config.BaseUrl, token, config.AllowSelfSignedCert, ct);
            return new { success, instanceId = config.Id, message = success ? "Host OS reboot initiated." : "Failed to reboot host OS." };
        }
        catch (Exception ex)
        {
            return new { success = false, error = ex.Message };
        }
    }

    [McpServerTool]
    [Description("Trigger an official Home Assistant OS (HAOS) OTA system update via the Supervisor API.")]
    public async Task<object> trigger_home_assistant_update(
        [Description("Optional instance ID.")] string? instanceId = null,
        CancellationToken ct = default)
    {
        if (_homeAssistantClientFactory == null || _adapterConfigService == null)
            return new { error = "Home Assistant factory not available." };

        var targetId = instanceId;
        if (string.IsNullOrWhiteSpace(targetId))
        {
            var instances = await _adapterConfigService.GetHomeAssistantInstancesAsync(ct);
            if (instances.Count == 0) return new { error = "No Home Assistant instances configured." };
            targetId = instances[0].Id;
        }

        try
        {
            var (client, config, token) = await _homeAssistantClientFactory.ResolveAsync(targetId, ct);
            var success = await client.UpdateOsAsync(config.BaseUrl, token, config.AllowSelfSignedCert, ct);
            return new { success, instanceId = config.Id, message = success ? "Home Assistant OS OTA update initiated." : "Failed to trigger OS update." };
        }
        catch (Exception ex)
        {
            return new { success = false, error = ex.Message };
        }
    }

    [McpServerTool]
    [Description("Get status of compute node agent binaries across platforms (linux-amd64, linux-arm64, windows-amd64) and check auto-sync status.")]
    public async Task<object> GetAgentBinaryStatus(CancellationToken ct = default)
    {
        if (_agentBinarySyncService == null)
            return new { error = "Agent binary sync service is not available." };

        return await _agentBinarySyncService.GetStatusAsync(ct);
    }

    [McpServerTool]
    [Description("Describe any Kubernetes resource (Pod, Deployment, StatefulSet, DaemonSet, Node, Service, Ingress, PVC, StorageClass, ConfigMap, Secret, or CRD) with live status, conditions, container states, related pods, and scoped events. Secret data is always redacted.")]
    public async Task<object> describe_kubernetes_resource(
        [Description("Kubernetes resource kind (e.g. Pod, Deployment, Node, PersistentVolumeClaim, Certificate)")] string kind,
        [Description("Resource name")] string name,
        [Description("Namespace name (omit or null for cluster-scoped resources)")] string? namespaceName = null,
        [Description("Target cluster ID (or null/empty for first active cluster)")] string? clusterId = null,
        [Description("Optional API version (e.g. cert-manager.io/v1) for disambiguating CRDs")] string? apiVersion = null,
        [Description("Include full live YAML with .status intact (default false for concise output)")] bool includeLiveYaml = false,
        CancellationToken cancellationToken = default)
    {
        if (_workloadService == null)
        {
            return new { error = "Workload service is not available." };
        }

        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(name))
        {
            return new { error = "Both 'kind' and 'name' are required." };
        }

        var resolvedClusterId = await ResolveClusterIdAsync(clusterId, cancellationToken);
        var result = await _workloadService.DescribeResourceAsync(resolvedClusterId, kind, name, namespaceName, apiVersion, cancellationToken);
        if (result == null)
        {
            return new { error = $"Resource {kind} '{name}' not found." };
        }

        if (includeLiveYaml)
        {
            return result;
        }

        return new
        {
            result.ClusterId,
            result.Kind,
            result.ApiVersion,
            result.Name,
            result.Namespace,
            result.IsClusterScoped,
            result.Uid,
            result.CreationTimestamp,
            result.StatusSummary,
            result.StatusSeverity,
            result.Labels,
            result.Annotations,
            result.OwnerReferences,
            result.Conditions,
            result.Sections,
            result.ContainerStatuses,
            result.InitContainerStatuses,
            result.RelatedPods,
            result.Events,
            result.SecretsMasked
        };
    }

    [McpServerTool]
    [Description("Trigger on-demand synchronization and download of the latest compute node agent binaries from GitHub releases.")]
    public async Task<object> SyncAgentBinaries(
        [Description("Force re-download even if current version is already downloaded and up to date.")] bool force = false,
        CancellationToken ct = default)
    {
        if (_agentBinarySyncService == null)
            return new { error = "Agent binary sync service is not available." };

        return await _agentBinarySyncService.SyncBinariesAsync(force, ct);
    }

    [McpServerTool]
    [Description("Get hardware health and telemetry inventory for a managed host (physical disks, SMART status, wear-out %, GPUs & accelerators, storage controllers, PSUs, memory modules/DIMMs, ZFS pools).")]
    public async Task<object> GetHostHardwareInventory(
        [Description("Unique GUID of the host.")] Guid? hostId = null,
        [Description("Force refresh telemetry from agent and adapters instead of using cache.")] bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (!hostId.HasValue || hostId.Value == Guid.Empty)
            return new { error = "The 'hostId' parameter is required." };

        if (_hostHardwareService == null)
            return new { error = "Host hardware service is not available." };

        var inventory = await _hostHardwareService.GetHardwareInventoryAsync(hostId.Value, forceRefresh, ct);
        if (inventory == null)
            return new { error = $"Host with ID '{hostId.Value}' not found." };

        return inventory;
    }

    [McpServerTool]
    [Description("Trigger an on-demand hardware telemetry scan across host agent, BMC (iDRAC/Redfish), and Proxmox VE hypervisor.")]
    public async Task<object> TriggerHardwareScan(
        [Description("Unique GUID of the host.")] Guid? hostId = null,
        CancellationToken ct = default)
    {
        if (!hostId.HasValue || hostId.Value == Guid.Empty)
            return new { error = "The 'hostId' parameter is required." };

        if (_hostHardwareService == null)
            return new { error = "Host hardware service is not available." };

        try
        {
            var result = await _hostHardwareService.TriggerHardwareScanAsync(hostId.Value, ct);
            return new { success = true, hostId = hostId.Value, hardware = result };
        }
        catch (Exception ex)
        {
            return new { success = false, error = ex.Message };
        }
    }

    // --- Security Audit Engine tools ---

    [McpServerTool]
    [Description("Get a security posture summary: open Critical/High/Medium/Low vulnerability counts, CISA KEV-listed count, internet-facing count, Kubernetes misconfiguration count, rule-suppressed count, affected assets, fix-available count, newly detected findings, and the latest security scan run status.")]
    public async Task<object> GetSecuritySummary(CancellationToken ct = default)
    {
        if (_securityAuditService is null)
            return new { error = "Security audit service is not available." };

        var summary = await _securityAuditService.GetSummaryAsync(ct);
        var assets = await _securityAuditService.GetAssetSummariesAsync(assetType: null, ct);

        return new
        {
            summary.CriticalCount,
            summary.HighCount,
            summary.MediumCount,
            summary.LowCount,
            summary.UnknownCount,
            summary.TotalOpen,
            summary.NewSinceLastScan,
            summary.AffectedAssets,
            summary.FixAvailableCount,
            summary.KevCount,
            summary.InternetFacingCount,
            summary.MisconfigCount,
            summary.SuppressedCount,
            LastScan = summary.LastScan,
            TopAffectedAssets = assets.Take(10)
        };
    }

    [McpServerTool]
    [Description("List security findings (vulnerabilities and Kubernetes misconfigurations) with filters by asset type ('host', 'workload', 'helm_release', 'appliance'), severity, status ('Open', 'Resolved', 'Ignored'), finding type, CISA KEV listing, internet exposure, free-text search, and fix availability. Findings are sorted KEV-first, then composite risk score, then severity.")]
    public async Task<object> ListVulnerabilities(
        [Description("Filter by asset type: host, workload, helm_release, or appliance.")] string? assetType = null,
        [Description("Filter by severity: Critical, High, Medium, Low, or Unknown (comma-separated for multiple).")] string? severity = null,
        [Description("Filter by lifecycle status: Open (default), Resolved, or Ignored.")] string? status = null,
        [Description("Free-text search across title, package, asset name, CVE id, and advisory id.")] string? search = null,
        [Description("Only return findings where a fixed version / upgrade is available.")] bool? fixAvailable = null,
        [Description("Filter by finding type: 'vulnerability' or 'misconfiguration'.")] string? findingType = null,
        [Description("Only return findings listed in the CISA Known Exploited Vulnerabilities catalog.")] bool? kevOnly = null,
        [Description("Only return findings on internet-facing assets (correlated with cached Cloudflare DNS / Ingress hostnames).")] bool? internetFacingOnly = null,
        [Description("Include findings ignored by suppression rules alongside the requested status.")] bool includeSuppressed = false,
        [Description("Maximum number of findings to return (default 25, max 200).")] int limit = 25,
        [Description("Filter by exact CVE id (case-insensitive, e.g. 'CVE-2024-1234').")] string? cveId = null,
        CancellationToken ct = default)
    {
        if (_securityAuditService is null)
            return new { error = "Security audit service is not available." };

        var result = await _securityAuditService.QueryFindingsAsync(
            assetType: assetType,
            severity: severity,
            status: status,
            search: search,
            fixAvailable: fixAvailable,
            findingType: findingType,
            isKev: kevOnly,
            isInternetFacing: internetFacingOnly,
            includeSuppressed: includeSuppressed,
            page: 1,
            pageSize: Math.Clamp(limit, 1, 200),
            cveId: cveId,
            ct: ct);

        return new
        {
            result.TotalCount,
            Findings = result.Items
        };
    }

    [McpServerTool]
    [Description("Trigger an on-demand security audit scan across hosts, Kubernetes workloads/images, Helm releases, and OPNsense appliances. Returns the scan run details; poll with get_security_summary for completion.")]
    public async Task<object> TriggerSecurityScan(
        [Description("Scan scope: 'all' (default), 'hosts', 'kubernetes', 'appliances', 'sbom' (host SBOM collection + central trivy sbom pass), or 'misconfigs' (trivy k8s misconfiguration pass).")] string? scope = null,
        CancellationToken ct = default)
    {
        if (_securityAuditService is null)
            return new { error = "Security audit service is not available." };

        try
        {
            var response = await _securityAuditService.StartScanAsync(scope, triggeredBy: "Manual", ct: ct);
            if (response is null)
            {
                return new { success = false, error = "A security scan is already running." };
            }

            return new
            {
                success = true,
                initiatedBy = "AI Agent via MCP",
                message = response.Message,
                run = response.Run
            };
        }
        catch (Exception ex)
        {
            return new { success = false, error = ex.Message };
        }
    }

    [McpServerTool]
    [Description("Update the lifecycle status of a security finding: 'Ignored' (triage/snooze, optional reason recorded), 'Resolved' (acknowledge remediated), or 'Open' (reopen).")]
    public async Task<object> UpdateVulnerabilityStatus(
        [Description("Unique GUID of the security finding to update.")] Guid findingId,
        [Description("New status: Open, Resolved, or Ignored.")] string status = "Ignored",
        [Description("Optional justification recorded when ignoring a finding (max 500 chars).")] string? reason = null,
        CancellationToken ct = default)
    {
        if (_securityAuditService is null)
            return new { error = "Security audit service is not available." };

        try
        {
            var finding = await _securityAuditService.UpdateFindingStatusAsync(findingId, status, reason, ct);
            return finding is null
                ? new { success = false, error = $"Security finding '{findingId}' not found." }
                : new { success = true, statusUpdatedBy = "AI Agent via MCP", finding };
        }
        catch (ArgumentException ex)
        {
            return new { success = false, error = ex.Message };
        }
    }

    private object? GuardCloudflareTool(string toolName, string requiredRole, bool isWrite)
    {
        if (_mcpAuthFilter == null)
        {
            return null;
        }

        var decision = _mcpAuthFilter.CheckToolAccess(toolName, requiredRole, isWrite);
        return decision.Allowed
            ? null
            : new { error = "forbidden", tool = toolName, reason = decision.Reason };
    }

    // --- Cloudflare Read / Audit Tools (6) ---

    [McpServerTool(Name = "cf_list_zones")]
    [Description("List all auto-discovered Cloudflare zones, sync state, and record counts.")]
    public async Task<object> cf_list_zones(CancellationToken ct = default)
    {
        if (GuardCloudflareTool("cf_list_zones", AuthConstants.RoleViewer, false) is { } denied) return denied;
        if (_cloudflareService == null) return new { error = "Cloudflare service is unavailable." };
        return await _cloudflareService.ListZonesAsync(ct);
    }

    [McpServerTool(Name = "cf_list_dns_records")]
    [Description("List DNS records for a Cloudflare zone from cache or live API, with optional search, type, and proxy filters.")]
    public async Task<object> cf_list_dns_records(
        [Description("Cloudflare zone ID.")] string zoneId,
        [Description("Data source: 'cache' (default) or 'live'.")] string source = "cache",
        [Description("Optional substring filter for record name, content, or comment.")] string? search = null,
        [Description("Optional DNS record type filter (A, AAAA, CNAME, TXT, MX, SRV, CAA, NS).")] string? type = null,
        [Description("Optional filter for Cloudflare proxy state (true = Proxied, false = DNS-only).")] bool? proxied = null,
        CancellationToken ct = default)
    {
        if (GuardCloudflareTool("cf_list_dns_records", AuthConstants.RoleViewer, false) is { } denied) return denied;
        if (_cloudflareService == null) return new { error = "Cloudflare service is unavailable." };
        try
        {
            return await _cloudflareService.GetDnsRecordsAsync(zoneId, source, search, type, proxied, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { error = ex.Message };
        }
    }

    [McpServerTool(Name = "cf_get_zone_status")]
    [Description("Get SSL/TLS mode, certificate expiry, 24h edge analytics, record counts, and last sync status for a Cloudflare zone.")]
    public async Task<object> cf_get_zone_status(
        [Description("Cloudflare zone ID.")] string zoneId,
        CancellationToken ct = default)
    {
        if (GuardCloudflareTool("cf_get_zone_status", AuthConstants.RoleViewer, false) is { } denied) return denied;
        if (_cloudflareService == null) return new { error = "Cloudflare service is unavailable." };
        var status = await _cloudflareService.GetZoneStatusAsync(zoneId, ct);
        return status is null ? new { error = $"Zone '{zoneId}' not found." } : status;
    }

    [McpServerTool(Name = "cf_get_drift_audit")]
    [Description("Run high-signal misconfiguration & exposure audit reporting actionable findings (proxy_warning, unexpected_exposure, target_mismatch). Resolves CNAME chains across zones, honors external/ignored exposure overrides, and skips Cloudflare originless proxy placeholder IPs (192.0.2.1 / 100::) to avoid false positives.")]
    public async Task<object> cf_get_drift_audit(
        [Description("Optional Cloudflare zone ID to scope the audit.")] string? zoneId = null,
        CancellationToken ct = default)
    {
        if (GuardCloudflareTool("cf_get_drift_audit", AuthConstants.RoleViewer, false) is { } denied) return denied;
        if (_cloudflareDriftAuditService == null) return new { error = "Cloudflare drift audit service is unavailable." };
        return await _cloudflareDriftAuditService.RunDriftAuditAsync(zoneId, ct);
    }

    [McpServerTool(Name = "cf_list_snapshots")]
    [Description("List up to 30 retained DNS/SSL snapshots for a Cloudflare zone.")]
    public async Task<object> cf_list_snapshots(
        [Description("Cloudflare zone ID.")] string zoneId,
        CancellationToken ct = default)
    {
        if (GuardCloudflareTool("cf_list_snapshots", AuthConstants.RoleViewer, false) is { } denied) return denied;
        if (_cloudflareService == null) return new { error = "Cloudflare service is unavailable." };
        return await _cloudflareService.ListSnapshotsAsync(zoneId, ct);
    }

    [McpServerTool(Name = "cf_diff_snapshots")]
    [Description("Diff two Cloudflare zone snapshots, or compare a snapshot against live DNS records when toSnapshotId is omitted.")]
    public async Task<object> cf_diff_snapshots(
        [Description("Cloudflare zone ID.")] string zoneId,
        [Description("Source snapshot GUID.")] Guid fromSnapshotId,
        [Description("Optional target snapshot GUID. Omit to diff against live Cloudflare DNS.")] Guid? toSnapshotId = null,
        CancellationToken ct = default)
    {
        if (GuardCloudflareTool("cf_diff_snapshots", AuthConstants.RoleViewer, false) is { } denied) return denied;
        if (_cloudflareService == null) return new { error = "Cloudflare service is unavailable." };
        try
        {
            return await _cloudflareService.DiffSnapshotsAsync(zoneId, fromSnapshotId, toSnapshotId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { error = ex.Message };
        }
    }

    // --- Cloudflare Gated Write Tools (6) ---

    [McpServerTool(Name = "cf_create_dns_record")]
    [Description("Create a new DNS record in a Cloudflare zone (gated write; captures pre_change snapshot).")]
    public async Task<object> cf_create_dns_record(
        [Description("Cloudflare zone ID.")] string zoneId,
        [Description("DNS record name (FQDN or '@').")] string name,
        [Description("Record type (A, AAAA, CNAME, TXT, MX, SRV, CAA, NS).")] string type,
        [Description("Record content / target value.")] string content,
        [Description("TTL in seconds (1 = Auto).")] int ttl = 1,
        [Description("Whether to proxy traffic through Cloudflare (orange cloud).")] bool proxied = false,
        [Description("Optional priority for MX/SRV records.")] int? priority = null,
        [Description("Optional record comment.")] string? comment = null,
        CancellationToken ct = default)
    {
        if (GuardCloudflareTool("cf_create_dns_record", AuthConstants.RoleOperator, true) is { } denied) return denied;
        if (_cloudflareService == null) return new { error = "Cloudflare service is unavailable." };
        try
        {
            var created = await _cloudflareService.CreateDnsRecordAsync(
                zoneId,
                new UpsertCloudflareDnsRecordRequest(name, type, content, ttl, proxied, priority, comment),
                McpToolAuthorizationFilter.McpAuditActor,
                ct);
            return new { success = true, initiatedBy = McpToolAuthorizationFilter.McpAuditActor, record = created };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { success = false, error = ex.Message };
        }
    }

    [McpServerTool(Name = "cf_update_dns_record")]
    [Description("Update an existing DNS record or proxy state in a Cloudflare zone (gated write; captures pre_change snapshot).")]
    public async Task<object> cf_update_dns_record(
        [Description("Cloudflare zone ID.")] string zoneId,
        [Description("Cloudflare DNS record ID to update.")] string recordId,
        [Description("DNS record name.")] string name,
        [Description("Record type (A, AAAA, CNAME, TXT, MX, SRV, CAA, NS).")] string type,
        [Description("Record content / target value.")] string content,
        [Description("TTL in seconds (1 = Auto).")] int ttl = 1,
        [Description("Whether to proxy traffic through Cloudflare (orange cloud).")] bool proxied = false,
        [Description("Optional priority for MX/SRV records.")] int? priority = null,
        [Description("Optional record comment.")] string? comment = null,
        CancellationToken ct = default)
    {
        if (GuardCloudflareTool("cf_update_dns_record", AuthConstants.RoleOperator, true) is { } denied) return denied;
        if (_cloudflareService == null) return new { error = "Cloudflare service is unavailable." };
        try
        {
            var updated = await _cloudflareService.UpdateDnsRecordAsync(
                zoneId,
                recordId,
                new UpsertCloudflareDnsRecordRequest(name, type, content, ttl, proxied, priority, comment),
                McpToolAuthorizationFilter.McpAuditActor,
                ct);
            return new { success = true, initiatedBy = McpToolAuthorizationFilter.McpAuditActor, record = updated };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { success = false, error = ex.Message };
        }
    }

    [McpServerTool(Name = "cf_delete_dns_record")]
    [Description("Delete a DNS record from a Cloudflare zone (gated write; captures pre_change snapshot).")]
    public async Task<object> cf_delete_dns_record(
        [Description("Cloudflare zone ID.")] string zoneId,
        [Description("Cloudflare DNS record ID to delete.")] string recordId,
        CancellationToken ct = default)
    {
        if (GuardCloudflareTool("cf_delete_dns_record", AuthConstants.RoleOperator, true) is { } denied) return denied;
        if (_cloudflareService == null) return new { error = "Cloudflare service is unavailable." };
        try
        {
            var deleted = await _cloudflareService.DeleteDnsRecordAsync(
                zoneId, recordId, McpToolAuthorizationFilter.McpAuditActor, ct);
            return new { success = deleted, initiatedBy = McpToolAuthorizationFilter.McpAuditActor, recordId };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { success = false, error = ex.Message };
        }
    }

    [McpServerTool(Name = "cf_purge_cache")]
    [Description("Purge Cloudflare edge cache (everything, specific URLs, or hostnames) for a zone (gated write).")]
    public async Task<object> cf_purge_cache(
        [Description("Cloudflare zone ID.")] string zoneId,
        [Description("Set true to purge entire zone cache.")] bool purgeEverything = false,
        [Description("Optional list of specific URLs to purge.")] List<string>? files = null,
        [Description("Optional list of hostnames to purge.")] List<string>? hosts = null,
        CancellationToken ct = default)
    {
        if (GuardCloudflareTool("cf_purge_cache", AuthConstants.RoleOperator, true) is { } denied) return denied;
        if (_cloudflareService == null) return new { error = "Cloudflare service is unavailable." };
        try
        {
            var res = await _cloudflareService.PurgeCacheAsync(
                zoneId,
                new CloudflarePurgeCacheRequest(purgeEverything, files, hosts),
                McpToolAuthorizationFilter.McpAuditActor,
                ct);
            return new { initiatedBy = McpToolAuthorizationFilter.McpAuditActor, result = res };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { success = false, error = ex.Message };
        }
    }

    [McpServerTool(Name = "cf_sync_zone_now")]
    [Description("Trigger an immediate sync of DNS records, SSL/TLS mode, certificate expiry, and 24h edge metrics for a Cloudflare zone (gated write).")]
    public async Task<object> cf_sync_zone_now(
        [Description("Cloudflare zone ID.")] string zoneId,
        CancellationToken ct = default)
    {
        if (GuardCloudflareTool("cf_sync_zone_now", AuthConstants.RoleOperator, true) is { } denied) return denied;
        if (_cloudflareService == null) return new { error = "Cloudflare service is unavailable." };
        try
        {
            return await _cloudflareService.SyncZoneAsync(zoneId, "manual", McpToolAuthorizationFilter.McpAuditActor, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { success = false, error = ex.Message };
        }
    }

    [McpServerTool(Name = "cf_restore_snapshot")]
    [Description("Restore DNS records for a Cloudflare zone to a previous snapshot (Admin gated write; supports dryRun diff preview; DNS-only).")]
    public async Task<object> cf_restore_snapshot(
        [Description("Cloudflare zone ID.")] string zoneId,
        [Description("Target snapshot GUID to restore.")] Guid snapshotId,
        [Description("If true, returns a diff preview without mutating Cloudflare DNS.")] bool dryRun = true,
        [Description("Optional list of record keys from preview to apply. Omit to apply all.")] List<string>? includeRecordKeys = null,
        [Description("If true (default), deletes records added after the snapshot (full reconciliation).")] bool deleteAdditions = true,
        CancellationToken ct = default)
    {
        if (GuardCloudflareTool("cf_restore_snapshot", AuthConstants.RoleAdmin, true) is { } denied) return denied;
        if (_cloudflareService == null) return new { error = "Cloudflare service is unavailable." };
        try
        {
            if (dryRun)
            {
                var preview = await _cloudflareService.PreviewRestoreAsync(zoneId, snapshotId, ct);
                return new { applied = false, dryRun = true, preview };
            }

            var result = await _cloudflareService.RestoreSnapshotAsync(
                zoneId,
                snapshotId,
                new CloudflareRestoreRequest(includeRecordKeys, deleteAdditions),
                McpToolAuthorizationFilter.McpAuditActor,
                ct);
            return new { applied = true, dryRun = false, result };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { success = false, error = ex.Message };
        }
    }

    private object? GuardAuthentikTool(string toolName, string requiredRole, McpWriteGate writeGate)
    {
        if (_mcpAuthFilter == null)
        {
            return null;
        }

        var decision = _mcpAuthFilter.CheckToolAccess(toolName, requiredRole, writeGate);
        return decision.Allowed
            ? null
            : new { error = "forbidden", tool = toolName, reason = decision.Reason };
    }

    // --- Authentik Read / Audit Tools (5) ---

    [McpServerTool(Name = "authentik_list_apps")]
    [Description("List cached Authentik applications with provider type, launch URL, bound groups, and protected-app flag.")]
    public async Task<object> authentik_list_apps(CancellationToken ct = default)
    {
        if (GuardAuthentikTool("authentik_list_apps", AuthConstants.RoleViewer, McpWriteGate.None) is { } denied) return denied;

        var rows = await _db.AuthentikAppsCache.AsNoTracking().OrderBy(a => a.Name).ToListAsync(ct);
        return rows.Select(a => new
        {
            appSlug = a.AppSlug,
            appPk = a.AppPk,
            name = a.Name,
            launchUrl = a.LaunchUrl,
            description = a.Description,
            providerPk = a.ProviderPk,
            providerType = a.ProviderType,
            clientId = a.ClientId,
            clientType = a.ClientType,
            redirectUris = JsonSerializer.Deserialize<List<AuthentikRedirectUriItem>>(a.RedirectUrisJson) ?? [],
            signingKeyName = a.SigningKeyName,
            scopeNames = JsonSerializer.Deserialize<List<string>>(a.ScopeNamesJson) ?? [],
            boundGroups = JsonSerializer.Deserialize<List<string>>(a.BoundGroupsJson) ?? [],
            isProtected = a.IsProtected,
            syncedAt = a.SyncedAt
        }).ToList<object>();
    }

    [McpServerTool(Name = "authentik_list_providers")]
    [Description("List cached Authentik OAuth2/OIDC providers with client ID, client type, redirect URIs, signing key, and bound app.")]
    public async Task<object> authentik_list_providers(CancellationToken ct = default)
    {
        if (GuardAuthentikTool("authentik_list_providers", AuthConstants.RoleViewer, McpWriteGate.None) is { } denied) return denied;

        var rows = await _db.AuthentikAppsCache.AsNoTracking()
            .Where(a => a.ProviderPk != null)
            .OrderBy(a => a.Name)
            .ToListAsync(ct);
        return rows.Select(a => new
        {
            providerPk = a.ProviderPk,
            providerType = a.ProviderType,
            appSlug = a.AppSlug,
            appName = a.Name,
            clientId = a.ClientId,
            clientType = a.ClientType,
            redirectUris = JsonSerializer.Deserialize<List<AuthentikRedirectUriItem>>(a.RedirectUrisJson) ?? [],
            signingKeyName = a.SigningKeyName,
            isProtected = a.IsProtected
        }).ToList<object>();
    }

    [McpServerTool(Name = "authentik_get_health_status")]
    [Description("Return Authentik outpost health, signing cert expiry warnings, failed-login spike metrics, last sync status, and drift finding count.")]
    public async Task<object> authentik_get_health_status(CancellationToken ct = default)
    {
        if (GuardAuthentikTool("authentik_get_health_status", AuthConstants.RoleViewer, McpWriteGate.None) is { } denied) return denied;

        var cfg = await _db.AuthentikConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Id == 1, ct);
        if (cfg == null)
        {
            return new { configured = false, driftCount = 0 };
        }

        // SQLite cannot translate DateTimeOffset ORDER BY (dual-topology invariant);
        // snapshots are bounded to MaxSnapshots rows, so order in memory.
        var recentSnapshots = await _db.AuthentikSnapshots.AsNoTracking().ToListAsync(ct);
        var latest = recentSnapshots.OrderByDescending(s => s.CapturedAt).FirstOrDefault();
        var driftCount = await _db.NetworkDriftFindings.CountAsync(f => f.Source == "authentik", ct);

        if (latest == null)
        {
            return new
            {
                configured = true,
                lastSyncAt = (DateTimeOffset?)null,
                lastSyncStatus = (string?)null,
                lastError = (string?)null,
                appCount = 0,
                providerCount = 0,
                outposts = Array.Empty<AuthentikOutpostSummaryDto>(),
                certificates = Array.Empty<AuthentikCertSummaryDto>(),
                events = (AuthentikEventMetricsDto?)null,
                driftCount
            };
        }

        var outposts = JsonSerializer.Deserialize<List<AuthentikOutpostSummaryDto>>(latest.OutpostSummaryJson) ?? [];
        var certs = JsonSerializer.Deserialize<List<AuthentikCertSummaryDto>>(latest.CertSummaryJson) ?? [];
        var events = JsonSerializer.Deserialize<AuthentikEventMetricsDto>(latest.EventMetricsJson);

        return new
        {
            configured = true,
            latest.CapturedAt,
            latest.Status,
            latest.ErrorMessage,
            latest.AppCount,
            latest.ProviderCount,
            outposts,
            certificates = certs,
            events,
            driftCount
        };
    }

    [McpServerTool(Name = "authentik_get_drift_audit")]
    [Description("Return Authentik-related findings from the unified network drift table (cert expiry, failed-login spike, redirect URI hygiene, orphaned OIDC apps).")]
    public async Task<object> authentik_get_drift_audit(CancellationToken ct = default)
    {
        if (GuardAuthentikTool("authentik_get_drift_audit", AuthConstants.RoleViewer, McpWriteGate.None) is { } denied) return denied;

        // SQLite cannot translate DateTimeOffset ORDER BY (dual-topology invariant);
        // authentik findings are bounded per sync, so order in memory.
        var findings = await _db.NetworkDriftFindings.AsNoTracking()
            .Where(f => f.Source == "authentik")
            .ToListAsync(ct);
        return findings.OrderByDescending(f => f.LastSeenAt).ToList();
    }

    [McpServerTool(Name = "authentik_list_groups")]
    [Description("List Authentik groups available for OIDC policy/group bindings (live read-only API call).")]
    public async Task<object> authentik_list_groups(CancellationToken ct = default)
    {
        if (GuardAuthentikTool("authentik_list_groups", AuthConstants.RoleViewer, McpWriteGate.None) is { } denied) return denied;
        if (_authentikReadClient == null || _secretEncryption == null)
        {
            return new { error = "Authentik read client is unavailable." };
        }

        var cfg = await _db.AuthentikConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Id == 1, ct);
        if (cfg == null || string.IsNullOrWhiteSpace(cfg.ReadTokenEncrypted))
        {
            return new { error = "Authentik is not configured (missing read-only token)." };
        }

        try
        {
            var token = _secretEncryption.Decrypt(cfg.ReadTokenEncrypted);
            return await _authentikReadClient.ListGroupsAsync(cfg.BaseUrl, token, cfg.AllowSelfSignedCert, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { error = ex.Message };
        }
    }

    [McpServerTool(Name = "authentik_sync_now")]
    [Description("Trigger an immediate read-only Authentik sync snapshot and refresh cross-layer drift findings.")]
    public async Task<object> authentik_sync_now(CancellationToken ct = default)
    {
        if (GuardAuthentikTool("authentik_sync_now", AuthConstants.RoleOperator, McpWriteGate.None) is { } denied) return denied;
        if (_authentikSyncService == null)
        {
            return new { error = "Authentik sync service is unavailable." };
        }

        try
        {
            var snapshot = await _authentikSyncService.SyncNowAsync(
                trigger: "manual",
                initiatedBy: McpToolAuthorizationFilter.McpAuditActor,
                ct: ct);
            return new { initiatedBy = McpToolAuthorizationFilter.McpAuditActor, snapshot };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { success = false, error = ex.Message };
        }
    }

    // --- Authentik Gated Write Tools (2, behind ControlPlane:Mcp:AllowAuthentikWrites) ---

    [McpServerTool(Name = "authentik_create_oidc_app")]
    [Description("Atomically create an OAuth2/OIDC Provider + Application + Group Binding(s) in Authentik (gated write). The raw client secret is NEVER returned over MCP: confidential clients get a client_id plus Authentik UI handoff instructions so secrets never enter LLM/agent logs.")]
    public async Task<object> authentik_create_oidc_app(
        [Description("Human-readable application name.")] string name,
        [Description("Optional application slug; derived from the name when omitted.")] string? slug = null,
        [Description("Optional application launch URL.")] string? launchUrl = null,
        [Description("Optional application description.")] string? description = null,
        [Description("Optional application icon URL.")] string? iconUrl = null,
        [Description("Strict https:// redirect URIs for the OAuth2 provider.")] List<string>? redirectUris = null,
        [Description("Optional Authentik group IDs to bind as allowed access.")] List<string>? allowedGroupIds = null,
        [Description("'confidential' (default) or 'public' (PKCE, no secret).")] string clientType = "confidential",
        CancellationToken ct = default)
    {
        if (GuardAuthentikTool("authentik_create_oidc_app", AuthConstants.RoleOperator, McpWriteGate.Authentik) is { } denied) return denied;
        if (_authentikOnboardingService == null)
        {
            return new { error = "Authentik onboarding service is unavailable." };
        }

        try
        {
            var result = await _authentikOnboardingService.CreateOidcAppAsync(
                new OidcAppPreviewRequest(
                    name,
                    slug,
                    launchUrl,
                    description,
                    iconUrl,
                    redirectUris ?? [],
                    allowedGroupIds ?? [],
                    clientType),
                McpToolAuthorizationFilter.McpAuditActor,
                ct);

            if (!result.Success)
            {
                return new
                {
                    success = false,
                    error = result.Error,
                    failedStep = result.FailedStep,
                    rollbackStatus = result.RollbackStatus,
                    orphanedResources = result.OrphanedResources
                };
            }

            // Secret policy (Option B): the one-time client secret produced by Authentik is
            // deliberately dropped here so it can never enter MCP/LLM/AgentMesh logs.
            var wasConfidential = !string.IsNullOrEmpty(result.ClientSecret);
            return new
            {
                success = true,
                initiatedBy = McpToolAuthorizationFilter.McpAuditActor,
                appSlug = result.AppSlug,
                providerPk = result.ProviderPk,
                clientId = result.ClientId,
                issuerUrl = result.IssuerUrl,
                secretHandoffNote = wasConfidential
                    ? "The one-time client secret was intentionally withheld from MCP responses so it never enters agent logs. Retrieve or rotate it in the Authentik admin UI (Providers), or recreate the app as a public (PKCE) client via MCP."
                    : "Public (PKCE) clients do not use a client secret.",
                orphanedResources = result.OrphanedResources
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { success = false, error = ex.Message };
        }
    }

    [McpServerTool(Name = "authentik_update_oidc_redirect_uris")]
    [Description("Full-replace redirect URIs on an existing Authentik OAuth2/OIDC provider after strict HTTPS validation (gated write). Protected apps require an explicit confirmation flag to prevent self-lockout.")]
    public async Task<object> authentik_update_oidc_redirect_uris(
        [Description("Authentik OAuth2 provider primary key.")] int providerPk,
        [Description("New strict https:// redirect URIs (full replace).")] List<string>? redirectUris = null,
        [Description("Must be true to modify a protected application (self-lockout guardrail).")] bool confirmProtectedApp = false,
        CancellationToken ct = default)
    {
        if (GuardAuthentikTool("authentik_update_oidc_redirect_uris", AuthConstants.RoleOperator, McpWriteGate.Authentik) is { } denied) return denied;
        if (_authentikOnboardingService == null)
        {
            return new { error = "Authentik onboarding service is unavailable." };
        }

        try
        {
            var result = await _authentikOnboardingService.UpdateRedirectUrisAsync(
                providerPk,
                new UpdateRedirectUrisRequest(redirectUris ?? [], confirmProtectedApp),
                McpToolAuthorizationFilter.McpAuditActor,
                ct);

            if (result.RequiresProtectedConfirmation)
            {
                return new
                {
                    success = false,
                    requiresProtectedConfirmation = true,
                    appSlug = result.AppSlug,
                    warning = result.Warning,
                    hint = "This application is protected (self-lockout guardrail). Re-run with confirmProtectedApp=true only after confirming the redirect change will not lock users out."
                };
            }

            return new
            {
                success = result.Success,
                initiatedBy = McpToolAuthorizationFilter.McpAuditActor,
                appSlug = result.AppSlug,
                warning = result.Warning,
                errors = result.Errors,
                redirectUris = result.RedirectUris
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { success = false, error = ex.Message };
        }
    }

    // ------------------------------------------------------------------
    // Host SBOM chunks / auth health / Tier 1 OS inventory tools
    // ------------------------------------------------------------------

    private object? GuardHostSecurityTool(string toolName, string requiredRole, McpWriteGate writeGate)
    {
        if (_mcpAuthFilter == null)
        {
            return null;
        }

        var decision = _mcpAuthFilter.CheckToolAccess(toolName, requiredRole, writeGate);
        return decision.Allowed
            ? null
            : new { error = "forbidden", tool = toolName, reason = decision.Reason };
    }

    private async Task<Storage.Entities.Host?> ResolveHostAsync(Guid? hostId, string? hostname, CancellationToken ct)
    {
        if (hostId is not null)
        {
            return await _db.Hosts.FirstOrDefaultAsync(h => h.Id == hostId.Value, ct);
        }

        if (!string.IsNullOrWhiteSpace(hostname))
        {
            var normalized = hostname.Trim().ToLowerInvariant();
            return await _db.Hosts.FirstOrDefaultAsync(h => h.Hostname.ToLower() == normalized, ct);
        }

        return null;
    }

    [McpServerTool(Name = "get_host_sbom_chunks")]
    [Description("Per-chunk telemetry for a host's chunked syft SBOM collection: overall rollup (Completed/Partial/Failed), run id, and every chunk's root path, status, duration, bytes, component count, skipped paths (reparse points/junctions/broken symlinks/OneDrive placeholders), warning samples (e.g. 'Access is denied'), and error summaries. Never a silent coverage drop.")]
    public async Task<object> get_host_sbom_chunks(
        [Description("Unique GUID of the host.")] Guid? hostId = null,
        [Description("Hostname (alternative to hostId).")] string? hostname = null,
        [Description("Optional run id; defaults to the host's most recent chunked run.")] Guid? runId = null,
        [Description("Include bounded per-chunk warning samples (default true).")] bool includeWarnings = true,
        CancellationToken ct = default)
    {
        if (GuardHostSecurityTool("get_host_sbom_chunks", AuthConstants.RoleViewer, McpWriteGate.None) is { } denied) return denied;

        var host = await ResolveHostAsync(hostId, hostname, ct);
        if (host is null)
        {
            return new { error = $"Host '{hostId?.ToString() ?? hostname}' not found." };
        }

        Guid? targetRunId = runId ?? host.Agent.LastSbomRunId;
        if (targetRunId is null)
        {
            targetRunId = await _db.HostSbomChunks
                .AsNoTracking()
                .Where(c => c.HostId == host.Id)
                .OrderByDescending(c => c.CompletedAt ?? c.StartedAt ?? DateTimeOffset.MinValue)
                .Select(c => (Guid?)c.RunId)
                .FirstOrDefaultAsync(ct);
        }

        var query = _db.HostSbomChunks.AsNoTracking().Where(c => c.HostId == host.Id);
        if (targetRunId is not null)
        {
            var filtered = targetRunId.Value;
            query = query.Where(c => c.RunId == filtered);
        }

        var chunks = await query
            .OrderBy(c => c.ChunkId)
            .Select(c => new
            {
                c.Id,
                c.RunId,
                c.ChunkId,
                c.RootPath,
                c.Status,
                c.StartedAt,
                c.CompletedAt,
                c.DurationMs,
                c.CompressedBytes,
                c.UncompressedBytes,
                c.ComponentCount,
                c.SkippedPathsCount,
                c.WarningCount,
                c.SampleWarningsJson,
                c.ErrorSummary,
                c.SyftVersion,
                c.DefenderExclusionStatus
            })
            .ToListAsync(ct);

        var completed = chunks.Count(c => string.Equals(c.Status, Features.SecurityAudit.SbomChunkStatuses.Completed, StringComparison.Ordinal));
        var failed = chunks.Count(c =>
            string.Equals(c.Status, Features.SecurityAudit.SbomChunkStatuses.Failed, StringComparison.Ordinal) ||
            string.Equals(c.Status, Features.SecurityAudit.SbomChunkStatuses.TimedOut, StringComparison.Ordinal));

        return new
        {
            hostId = host.Id,
            hostname = host.Hostname,
            runId = targetRunId,
            overallStatus = host.Agent.LastSbomOverallStatus ??
                Features.SecurityAudit.HostSbomEndpoints.ComputeOverallStatus(completed, failed, chunks.Count),
            chunksCompleted = completed,
            chunksFailed = failed,
            chunksTotal = chunks.Count,
            defenderTempExclusionStatus = host.Agent.DefenderTempExclusionStatus,
            chunks = chunks.Select(c => new
            {
                chunkId = c.ChunkId,
                rootPath = c.RootPath,
                status = c.Status,
                startedAt = c.StartedAt,
                completedAt = c.CompletedAt,
                durationMs = c.DurationMs,
                compressedBytes = c.CompressedBytes,
                uncompressedBytes = c.UncompressedBytes,
                componentCount = c.ComponentCount,
                skippedPathsCount = c.SkippedPathsCount,
                warningCount = c.WarningCount,
                sampleWarnings = includeWarnings ? Features.SecurityAudit.HostSbomEndpoints.DeserializeSampleWarnings(c.SampleWarningsJson) : null,
                errorSummary = c.ErrorSummary,
                syftVersion = c.SyftVersion,
                defenderExclusionStatus = c.DefenderExclusionStatus
            }).ToList()
        };
    }

    [McpServerTool(Name = "get_host_auth_health")]
    [Description("WS vs. HTTP agent auth-mode telemetry (Option A unified auth): per-host wsAuthMode/httpAuthMode ('HostToken', 'ApiKey', 'HostGuidLegacy', 'Bypass', 'Rejected'), authMismatchDetected flag (legacy GUID WebSocket + HTTP 401 uploads — the WIN-TITA-SERVER failure mode), token prefix hint, last upload status/error, and remediation guidance. NEVER returns token hashes or raw tokens. Omit hostId/hostname for a fleet summary; set onlyMismatched to filter.")]
    public async Task<object> get_host_auth_health(
        [Description("Optional unique GUID of a single host.")] Guid? hostId = null,
        [Description("Optional hostname (alternative to hostId).")] string? hostname = null,
        [Description("Only return hosts whose WebSocket and HTTP credentials disagree (default false).")] bool onlyMismatched = false,
        CancellationToken ct = default)
    {
        if (GuardHostSecurityTool("get_host_auth_health", AuthConstants.RoleViewer, McpWriteGate.None) is { } denied) return denied;

        var query = _db.Hosts.AsNoTracking().Where(h => h.Agent.Installed);

        if (hostId is not null)
        {
            var id = hostId.Value;
            query = query.Where(h => h.Id == id);
        }
        else if (!string.IsNullOrWhiteSpace(hostname))
        {
            var normalized = hostname.Trim().ToLowerInvariant();
            query = query.Where(h => h.Hostname.ToLower() == normalized);
        }

        if (onlyMismatched)
        {
            query = query.Where(h => h.Agent.AuthMismatchDetected);
        }

        var hosts = await query
            .OrderBy(h => h.Hostname)
            .Select(h => new
            {
                h.Id,
                h.Hostname,
                h.FriendlyName,
                h.Agent.LastWsAuthMode,
                h.Agent.LastHttpAuthMode,
                h.Agent.AuthMismatchDetected,
                h.Agent.AgentTokenPrefix,
                h.Agent.AgentTokenIssuedAt,
                h.Agent.AgentTokenRevokedAt,
                h.Agent.LastHttpUploadStatus,
                h.Agent.LastHttpUploadAt,
                h.Agent.LastHttpUploadError,
                h.Agent.DefenderTempExclusionStatus
            })
            .ToListAsync(ct);

        return new
        {
            hosts = hosts.Select(h => new
            {
                hostId = h.Id,
                hostname = h.Hostname,
                friendlyName = h.FriendlyName,
                wsAuthMode = h.LastWsAuthMode,
                httpAuthMode = h.LastHttpAuthMode,
                authMismatchDetected = h.AuthMismatchDetected,
                tokenPrefix = h.AgentTokenPrefix,
                tokenIssuedAt = h.AgentTokenIssuedAt,
                tokenRevokedAt = h.AgentTokenRevokedAt,
                lastHttpUploadStatus = h.LastHttpUploadStatus,
                lastHttpUploadAt = h.LastHttpUploadAt,
                lastHttpUploadError = h.LastHttpUploadError,
                defenderTempExclusionStatus = h.DefenderTempExclusionStatus,
                remediation = AgentAuthEndpoints.BuildRemediation(h.LastWsAuthMode, h.LastHttpUploadStatus, h.AuthMismatchDetected)
            }).ToList()
        };
    }

    [McpServerTool(Name = "get_host_os_inventory")]
    [Description("Tier 1 fast native OS installed-software inventory for a host (Windows Registry + winget, Linux dpkg/rpm/apk) — decoupled from the deep syft SBOM scan. Returns lastInventoryAt, sources, packageCount, OS distro/version, staleness (>24h), and collection warnings; optionally a filtered/paginated package list.")]
    public async Task<object> get_host_os_inventory(
        [Description("Unique GUID of the host.")] Guid? hostId = null,
        [Description("Hostname (alternative to hostId).")] string? hostname = null,
        [Description("Optional case-insensitive package name filter.")] string? search = null,
        [Description("Optional source filter ('registry', 'winget', 'dpkg', 'rpm', 'apk').")] string? source = null,
        [Description("Maximum packages to return when includePackages=true (default 100, max 500).")] int limit = 100,
        [Description("Include the filtered package list (default false).")] bool includePackages = false,
        CancellationToken ct = default)
    {
        if (GuardHostSecurityTool("get_host_os_inventory", AuthConstants.RoleViewer, McpWriteGate.None) is { } denied) return denied;

        var host = await ResolveHostAsync(hostId, hostname, ct);
        if (host is null)
        {
            return new { error = $"Host '{hostId?.ToString() ?? hostname}' not found." };
        }

        var inventory = await _db.HostOsInventories.AsNoTracking().FirstOrDefaultAsync(i => i.HostId == host.Id, ct);
        if (inventory is null)
        {
            return new
            {
                hostId = host.Id,
                hostname = host.Hostname,
                lastInventoryAt = (DateTimeOffset?)null,
                sources = Array.Empty<string>(),
                packageCount = 0,
                isStale = true,
                message = "No Tier 1 inventory collected yet; dispatch collect_inventory or enable it on the next SBOM run."
            };
        }

        var sources = Features.SecurityAudit.HostInventoryEndpoints.DeserializeJsonList(inventory.SourcesJson);
        var warnings = Features.SecurityAudit.HostInventoryEndpoints.DeserializeWarnings(inventory.WarningsJson);

        List<object>? packages = null;
        if (includePackages)
        {
            var effectiveLimit = Math.Clamp(limit, 1, 500);
            var all = Features.SecurityAudit.HostInventoryEndpoints.DecompressInventoryPackages(
                inventory.PayloadGzip, 50L * 1024 * 1024);

            packages = all
                .Where(p => string.IsNullOrWhiteSpace(search) || (p.Name?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))
                .Where(p => string.IsNullOrWhiteSpace(source) || string.Equals(p.Source, source, StringComparison.OrdinalIgnoreCase))
                .Take(effectiveLimit)
                .Select(p => new { name = p.Name, version = p.Version, publisher = p.Publisher, architecture = p.Architecture, source = p.Source, installDate = p.InstallDate })
                .ToList<object>();
        }

        return new
        {
            hostId = host.Id,
            hostname = host.Hostname,
            lastInventoryAt = inventory.CollectedAt,
            sources,
            packageCount = inventory.PackageCount,
            osDistro = inventory.OsDistro,
            osVersion = inventory.OsVersion,
            isStale = inventory.CollectedAt < DateTimeOffset.UtcNow - TimeSpan.FromHours(24),
            warnings,
            packages
        };
    }

    [McpServerTool(Name = "trigger_host_sbom_collection")]
    [Description("Dispatch an agent-side SBOM collection (chunked syft Tier 2) for one host, optionally targeting specific roots/chunk ids, per-chunk timeout (0 = unlimited, uncapped), chunk concurrency, Windows user-dir splitting, and the Tier 1 fast inventory. Requires the host agent to be online. Audited as 'AI Agent via MCP'. Gated by ControlPlane:Mcp:AllowSbomWrites (default deny).")]
    public async Task<object> trigger_host_sbom_collection(
        [Description("Unique GUID of the host.")] Guid? hostId = null,
        [Description("Hostname (alternative to hostId).")] string? hostname = null,
        [Description("Optional chunk roots to scan (e.g. 'C:\\Program Files', '/usr').")] IReadOnlyList<string>? roots = null,
        [Description("Optional chunk ids to retry (e.g. 'win-c-program-files').")] IReadOnlyList<string>? chunkIds = null,
        [Description("Per-chunk timeout in minutes: 0 = unlimited (no deadline), >= 1 uncapped.")] int? perChunkTimeoutMinutes = null,
        [Description("Per-host chunk concurrency (min 1).")] int? chunkConcurrency = null,
        [Description("Split C:\\Users\\* into per-user chunks for this run.")] bool? splitUserDirs = null,
        [Description("Run the Tier 1 fast OS inventory first for this run.")] bool? includeTier1Inventory = null,
        CancellationToken ct = default)
    {
        if (GuardHostSecurityTool("trigger_host_sbom_collection", AuthConstants.RoleOperator, McpWriteGate.Sbom) is { } denied) return denied;

        if (_sbomDispatcher is null)
        {
            return new { error = "SBOM collection dispatcher is not available." };
        }

        if (perChunkTimeoutMinutes is < 0)
        {
            return new { error = "perChunkTimeoutMinutes must be 0 (unlimited) or a positive integer." };
        }

        var host = await ResolveHostAsync(hostId, hostname, ct);
        if (host is null)
        {
            return new { error = $"Host '{hostId?.ToString() ?? hostname}' not found." };
        }

        if (!_connectionManager.IsOnline(host.Id))
        {
            return new { error = $"Host '{host.Hostname}' agent is offline; SBOM collection requires a live WebSocket session." };
        }

        if (!host.Agent.SbomScanEnabled)
        {
            return new { error = $"SBOM scanning is disabled for '{host.Hostname}'." };
        }

        var options = new Features.SecurityAudit.SbomCollectOptions
        {
            Roots = roots,
            ChunkIds = chunkIds,
            PerChunkTimeoutMinutes = perChunkTimeoutMinutes,
            ChunkConcurrency = chunkConcurrency is int cc && cc >= 1 ? cc : null,
            SplitUserDirs = splitUserDirs,
            IncludeTier1Inventory = includeTier1Inventory,
        };

        var dispatched = _sbomDispatcher.TryDispatch(host.Id, host.Hostname, "mcp", options);
        return new
        {
            success = dispatched,
            initiatedBy = McpToolAuthorizationFilter.McpAuditActor,
            hostId = host.Id,
            hostname = host.Hostname,
            dispatched,
            message = dispatched
                ? $"SBOM collection dispatched to '{host.Hostname}'; per-chunk telemetry lands in get_host_sbom_chunks."
                : $"SBOM collection is already in progress for '{host.Hostname}'."
        };
    }

    [McpServerTool(Name = "rotate_host_auth_token")]
    [Description("Prepares a per-host scoped agent token rotation ('cpat_...') for a host. SECURITY: the RAW token is NEVER returned through MCP, so this tool NEVER revokes the host's working token on its own — revoking without a delivery path would brick the host until an Admin re-rotates in the UI. Default behavior (revokeExisting omitted): the previous token keeps authenticating (zero-downtime retention) and the response carries guidance for delivering the replacement via the Admin UI one-time rotation or server-side re-adoption. Explicit revokeExisting=true is REFUSED unless a delivery path exists (re-adopt via the Admin UI / POST /api/v1/hosts/{hostId}/re-adopt). Audited as 'AI Agent via MCP'. Gated by ControlPlane:Mcp:AllowHostAuthWrites (default deny).")]
    public async Task<object> rotate_host_auth_token(
        [Description("Unique GUID of the host.")] Guid? hostId = null,
        [Description("Hostname (alternative to hostId).")] string? hostname = null,
        [Description("Revoke the previously issued token. DEFAULT false (retention). Explicit true is REFUSED without a delivery path — revoking via MCP discards the replacement secret and bricks the host.")] bool revokeExisting = false,
        [Description("Re-adopt remotely to deliver the replacement token server-side. MCP holds no SSH/WinRM credentials, so guidance pointing at the Admin UI / POST /api/v1/hosts/{hostId}/re-adopt is returned (default false).")] bool reAdoptViaRemote = false,
        CancellationToken ct = default)
    {
        if (GuardHostSecurityTool("rotate_host_auth_token", AuthConstants.RoleAdmin, McpWriteGate.HostAuth) is { } denied) return denied;

        if (_agentTokenService is null)
        {
            return new { error = "Agent token service is not available." };
        }

        // Bricking guard (review fix, root cause): MCP can NEVER deliver a raw
        // token, so ANY issuance through this tool risks stranding the host's
        // working credential — keyless hosts would be locked out of GUID auth
        // (setting AgentTokenHash flips keyless off), and HostToken hosts could
        // have their working hash evicted by a retention cascade across
        // repeated calls. The AgentTokenService instance wired for MCP is
        // constructed with requireDeliverableRotation=false, which REFUSES
        // every issuance; this tool surfaces that refusal as guidance instead
        // of mutating the host. Explicit revocation is refused outright.
        if (revokeExisting)
        {
            return new
            {
                rotated = false,
                revokedActiveToken = false,
                error = "Refusing to revoke the active token via MCP: the replacement secret cannot be delivered through MCP (raw tokens are never returned), which would brick the host's auth until an Admin re-rotates. " +
                    "Deliver the replacement via the authenticated Admin UI rotation modal (host row → Auth → Rotate Token) or server-side re-adoption (POST /api/v1/hosts/{hostId}/re-adopt). No token was issued or revoked."
            };
        }

        var host = await ResolveHostAsync(hostId, hostname, ct);
        if (host is null)
        {
            return new { error = $"Host '{hostId?.ToString() ?? hostname}' not found." };
        }

        try
        {
            // The MCP-wired token service refuses undeliverable issuance
            // (UndeliverableTokenRotationException); the success path below is
            // defensive completeness only.
            var issued = await _agentTokenService.IssueHostTokenAsync(
                host.Id, McpToolAuthorizationFilter.McpAuditActor, revokeExisting: false, ct);

            var steps = new List<string>
            {
                "Per-host token prepared (SHA-256 hash stored; raw token intentionally NOT returned via MCP).",
                "The host's PREVIOUS token keeps authenticating (zero-downtime retention) — the host is NOT affected by this call.",
                "To actually apply the replacement, deliver it via the authenticated Admin UI: host row → Auth → Rotate Token shows the one-time copyable Windows/Linux re-enroll command.",
                "Or use server-side re-adoption: POST /api/v1/hosts/{hostId}/re-adopt (Admin) injects a freshly minted token over SSH/WinRM.",
            };

            if (reAdoptViaRemote)
            {
                steps.Add("Remote re-adoption was requested, but MCP holds no SSH/WinRM credentials — use the Admin UI 'Re-adopt Host Now' action (POST /api/v1/hosts/{hostId}/re-adopt) which injects a freshly minted token during adoption.");
            }

            return new
            {
                rotated = true,
                revokedActiveToken = false,
                initiatedBy = McpToolAuthorizationFilter.McpAuditActor,
                hostId = host.Id,
                hostname = host.Hostname,
                tokenPrefix = issued.TokenPrefix,
                issuedAt = issued.IssuedAt,
                reAdoptionSucceeded = false,
                steps
            };
        }
        catch (UndeliverableTokenRotationException ex)
        {
            return new
            {
                rotated = false,
                revokedActiveToken = false,
                hostId = host.Id,
                hostname = host.Hostname,
                error = ex.Message,
                steps = new List<string>
                {
                    "No token was issued or revoked — the host's current credential is unchanged and keeps authenticating.",
                    "Rotate via the authenticated Admin UI: host row → Auth → Rotate Token (one-time copyable Windows/Linux re-enroll command).",
                    "Or use server-side re-adoption: POST /api/v1/hosts/{hostId}/re-adopt (Admin) injects a freshly minted token over SSH/WinRM.",
                }
            };
        }
        catch (KeyNotFoundException)
        {
            return new { error = $"Host '{hostId?.ToString() ?? hostname}' not found." };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { success = false, error = ex.Message };
        }
    }
    // ------------------------------------------------------------------
    // Multi-host remediation script run tools
    // ------------------------------------------------------------------

    private object? GuardRemediationTool(string toolName, string requiredRole, McpWriteGate writeGate)
    {
        if (_mcpAuthFilter == null)
        {
            return null;
        }

        var decision = _mcpAuthFilter.CheckToolAccess(toolName, requiredRole, writeGate);
        return decision.Allowed
            ? null
            : new { error = "forbidden", tool = toolName, reason = decision.Reason };
    }

    private static IReadOnlyList<Guid>? ParseIdList(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
        {
            return null;
        }

        var parsed = csv
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(entry => Guid.TryParse(entry, out var id) ? id : (Guid?)null)
            .ToList();

        if (parsed.Any(id => id is null))
        {
            throw new ArgumentException("All ids must be GUIDs (comma-separated).");
        }

        return parsed.Select(id => id!.Value).ToList();
    }

    [McpServerTool(Name = "list_script_runs")]
    [Description("List remediation script runs with optional status ('PendingApproval', 'Approved', 'Running', 'Completed', 'CompletedWithErrors', 'Failed', 'Cancelled'), osType ('windows'/'linux'), hostId, cveId, and findingId filters. Returns paginated run summaries (per-host status counts, SHA-256 digest, rollout policy, creator) plus the fleet-wide pending-approval count.")]
    public async Task<object> list_script_runs(
        [Description("Filter by run status.")] string? status = null,
        [Description("Filter by target OS: 'windows' or 'linux'.")] string? osType = null,
        [Description("Filter to runs targeting this host id.")] Guid? hostId = null,
        [Description("Filter to runs linked to this exact CVE id.")] string? cveId = null,
        [Description("Filter to runs linked to this security finding id.")] Guid? findingId = null,
        [Description("Page number (1-based, default 1).")] int page = 1,
        [Description("Page size (default 25, max 100).")] int pageSize = 25,
        CancellationToken ct = default)
    {
        if (GuardRemediationTool("list_script_runs", AuthConstants.RoleViewer, McpWriteGate.None) is { } denied) return denied;
        if (_remediationService is null)
        {
            return new { error = "Remediation service is not available." };
        }

        try
        {
            var result = await _remediationService.ListRunsAsync(new Features.Remediation.ScriptRunListFilter
            {
                Status = status,
                OsType = osType,
                HostId = hostId,
                CveId = cveId,
                FindingId = findingId,
                Page = Math.Max(1, page),
                PageSize = Math.Clamp(pageSize, 1, 100),
            }, ct);

            return new
            {
                result.TotalCount,
                result.Page,
                result.PageSize,
                result.PendingApprovalCount,
                Runs = result.Items,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { success = false, error = ex.Message };
        }
    }

    [McpServerTool(Name = "get_script_run")]
    [Description("Get full remediation script run detail: the immutable script body, its SHA-256 digest, rollout policy (canary-first, max concurrency, failure threshold), linked CVE/finding ids, audit actors, and per-host rows with status, exit code, duration, bounded 64 KiB stdout/stderr previews (truncation flags + exact total bytes), full-log archive state/download URLs, and post-scan run ids.")]
    public async Task<object> get_script_run(
        [Description("Unique GUID of the script run.")] Guid runId,
        CancellationToken ct = default)
    {
        if (GuardRemediationTool("get_script_run", AuthConstants.RoleViewer, McpWriteGate.None) is { } denied) return denied;
        if (_remediationService is null)
        {
            return new { error = "Remediation service is not available." };
        }

        var run = await _remediationService.GetRunAsync(runId, ct);
        if (run is null)
        {
            return new { error = $"Script run '{runId}' not found." };
        }

        return new
        {
            run.Run,
            run.ScriptBody,
            Hosts = run.Hosts.Select(h => new
            {
                h.Id,
                h.HostId,
                h.HostnameSnapshot,
                h.Status,
                h.IsCanary,
                h.ExitCode,
                h.DurationMs,
                h.Stdout,
                h.Stderr,
                h.StdoutTruncated,
                h.StderrTruncated,
                h.StdoutTotalBytes,
                h.StderrTotalBytes,
                h.LogArchiveStatus,
                h.LogArchiveProvider,
                stdoutDownloadUrl = $"/api/v1/security/remediations/{runId}/hosts/{h.HostId}/logs/stdout",
                stderrDownloadUrl = $"/api/v1/security/remediations/{runId}/hosts/{h.HostId}/logs/stderr",
                h.PostScanTriggered,
                h.PostScanRunId,
                h.ErrorMessage,
                h.StartedAt,
                h.CompletedAt,
            }),
        };
    }

    [McpServerTool(Name = "get_cve_affected_hosts")]
    [Description("Resolve a CVE to its deduplicated affected hosts (host assets only) grouped by normalized OS, with agent online/auth-health signals and per-package findings — the direct input for staging a remediation script run without pagination guesswork.")]
    public async Task<object> get_cve_affected_hosts(
        [Description("Exact CVE id (case-insensitive, e.g. 'CVE-2024-1234').")] string cveId,
        [Description("Optional OS filter: 'windows' or 'linux'.")] string? osType = null,
        [Description("Finding lifecycle status to match (default 'Open').")] string status = "Open",
        CancellationToken ct = default)
    {
        if (GuardRemediationTool("get_cve_affected_hosts", AuthConstants.RoleViewer, McpWriteGate.None) is { } denied) return denied;
        if (_securityAuditService is null)
        {
            return new { error = "Security audit service is not available." };
        }

        try
        {
            var result = await _securityAuditService.GetCveAffectedHostsAsync(cveId, osType, status, ct);
            return new
            {
                result.CveId,
                result.Status,
                result.TotalHosts,
                result.WindowsHostCount,
                result.LinuxHostCount,
                Hosts = result.Hosts.Select(h => new
                {
                    h.HostId,
                    h.Hostname,
                    h.OsFamily,
                    h.OsType,
                    h.AgentOnline,
                    h.AuthHealthy,
                    h.Findings,
                }),
            };
        }
        catch (ArgumentException ex)
        {
            return new { success = false, error = ex.Message };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { success = false, error = ex.Message };
        }
    }

    [McpServerTool(Name = "stage_script_run")]
    [Description("Stage an immutable PendingApproval remediation script run (NEVER executes directly): the exact script body, its SHA-256 digest, target OS/shell, resolved host snapshot, and rollout policy are persisted and require explicit human approval (Admin when runElevated=true, Operator otherwise) presenting the exact digest before any host executes. Gated by ControlPlane:Mcp:AllowRemediationScriptWrites (default-deny). Recorded as initiated by 'AI Agent via MCP'.")]
    public async Task<object> stage_script_run(
        [Description("Short run title (max 200 chars).")] string title,
        [Description("Target OS: 'windows' or 'linux'.")] string osType,
        [Description("Shell: 'powershell'/'pwsh' (windows) or 'bash'/'sh' (linux).")] string shell,
        [Description("Script body (max 256 KiB); line endings are normalized before hashing.")] string scriptBody,
        [Description("Optional comma-separated target host GUIDs. When no selector is given, every host matching osType is targeted.")] string? hostIds = null,
        [Description("Optional comma-separated security finding GUIDs whose host assets join the target set.")] string? findingIds = null,
        [Description("Optional comma-separated CVE ids whose affected hosts join the target set.")] string? cveIds = null,
        [Description("Optional run description (max 2000 chars).")] string? description = null,
        [Description("Audit/risk flag: true requires Admin approval (v1 executes under the agent service account regardless).")] bool runElevated = false,
        [Description("Per-host execution budget in seconds (10..3600, default 300).")] int timeoutSeconds = 300,
        [Description("Parallel hosts per rollout wave (1..10, default 1).")] int maxConcurrency = 1,
        [Description("Dispatch the canary host first and require exit 0 before the remaining hosts (default true).")] bool canaryFirst = true,
        [Description("Optional explicit canary host GUID (must be inside the resolved target set).")] string? canaryHostId = null,
        [Description("Stop scheduling further hosts once this many hosts failed/timed out/offline/auth-failed (min 1, default 1).")] int stopOnFailureThreshold = 1,
        [Description("Trigger a targeted post-run SBOM re-scan on hosts exiting 0 (default false).")] bool triggerPostScan = false,
        CancellationToken ct = default)
    {
        if (GuardRemediationTool("stage_script_run", AuthConstants.RoleOperator, McpWriteGate.RemediationScripts) is { } denied) return denied;
        if (_remediationService is null)
        {
            return new { error = "Remediation service is not available." };
        }

        try
        {
            Guid? parsedCanary = null;
            if (!string.IsNullOrWhiteSpace(canaryHostId))
            {
                if (!Guid.TryParse(canaryHostId.Trim(), out var canary))
                {
                    return new { success = false, error = "canaryHostId must be a GUID." };
                }

                parsedCanary = canary;
            }

            var response = await _remediationService.StageRunAsync(new Features.Remediation.StageScriptRunRequest
            {
                Title = title,
                Description = description,
                OsType = osType,
                Shell = shell,
                ScriptBody = scriptBody,
                HostIds = ParseIdList(hostIds),
                FindingIds = ParseIdList(findingIds),
                CveIds = string.IsNullOrWhiteSpace(cveIds)
                    ? null
                    : cveIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
                RunElevated = runElevated,
                TimeoutSeconds = timeoutSeconds,
                MaxConcurrency = maxConcurrency,
                CanaryFirst = canaryFirst,
                CanaryHostId = parsedCanary,
                StopOnFailureThreshold = stopOnFailureThreshold,
                TriggerPostScan = triggerPostScan,
            }, McpToolAuthorizationFilter.McpAuditActor, ct);

            return new
            {
                success = true,
                stagedBy = McpToolAuthorizationFilter.McpAuditActor,
                runId = response.Run.Run.Id,
                status = response.Run.Run.Status,
                scriptSha256 = response.Run.Run.ScriptSha256,
                resolvedHosts = response.Run.Hosts.Select(h => new { h.HostId, h.HostnameSnapshot, h.IsCanary }),
                secretWarnings = response.SecretWarnings,
                approvalNotice = response.ApprovalNotice,
                serviceIdentityNotice = response.ServiceIdentityNotice,
            };
        }
        catch (ArgumentException ex)
        {
            return new { success = false, error = ex.Message };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { success = false, error = ex.Message };
        }
    }

    [McpServerTool(Name = "cancel_script_run")]
    [Description("Cancel a PendingApproval, Approved, or Running remediation script run: pending hosts are marked Cancelled and every running host receives a CANCEL_COMMAND that kills its FULL process tree on the node (systemctl stop / process-group kill on Unix, taskkill /T /F on Windows). Terminal runs cannot be cancelled. Gated by ControlPlane:Mcp:AllowRemediationScriptWrites (default-deny). Recorded as initiated by 'AI Agent via MCP'.")]
    public async Task<object> cancel_script_run(
        [Description("Unique GUID of the script run to cancel.")] Guid runId,
        [Description("Optional cancellation reason recorded on the run.")] string? reason = null,
        CancellationToken ct = default)
    {
        if (GuardRemediationTool("cancel_script_run", AuthConstants.RoleOperator, McpWriteGate.RemediationScripts) is { } denied) return denied;
        if (_remediationService is null)
        {
            return new { error = "Remediation service is not available." };
        }

        try
        {
            var run = await _remediationService.CancelRunAsync(runId, reason, McpToolAuthorizationFilter.McpAuditActor, ct);
            return new
            {
                success = true,
                cancelledBy = McpToolAuthorizationFilter.McpAuditActor,
                runId = run.Run.Id,
                status = run.Run.Status,
                cancelReason = run.Run.CancelReason,
            };
        }
        catch (Features.Remediation.RemediationConflictException ex)
        {
            return new { success = false, error = ex.Message };
        }
        catch (KeyNotFoundException)
        {
            return new { success = false, error = $"Script run '{runId}' not found." };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { success = false, error = ex.Message };
        }
    }

    [McpServerTool(Name = "retry_failed_script_hosts")]
    [Description("Stage a NEW PendingApproval child run (parentRunId linked) targeting only the failed/timed-out/offline/auth-failed hosts of an existing remediation run. The child preserves the approval gate: a human must approve it (with the same SHA-256 digest) before execution. Gated by ControlPlane:Mcp:AllowRemediationScriptWrites (default-deny).")]
    public async Task<object> retry_failed_script_hosts(
        [Description("Unique GUID of the source script run.")] Guid runId,
        [Description("Optional title for the child run (defaults to '<source title> (retry)').")] string? title = null,
        CancellationToken ct = default)
    {
        if (GuardRemediationTool("retry_failed_script_hosts", AuthConstants.RoleOperator, McpWriteGate.RemediationScripts) is { } denied) return denied;
        if (_remediationService is null)
        {
            return new { error = "Remediation service is not available." };
        }

        try
        {
            var response = await _remediationService.StageRetryFailedHostsAsync(runId, title, McpToolAuthorizationFilter.McpAuditActor, ct);
            return new
            {
                success = true,
                stagedBy = McpToolAuthorizationFilter.McpAuditActor,
                parentRunId = runId,
                runId = response.Run.Run.Id,
                status = response.Run.Run.Status,
                scriptSha256 = response.Run.Run.ScriptSha256,
                resolvedHosts = response.Run.Hosts.Select(h => new { h.HostId, h.HostnameSnapshot, h.IsCanary }),
                approvalNotice = response.ApprovalNotice,
            };
        }
        catch (Features.Remediation.RemediationConflictException ex)
        {
            return new { success = false, error = ex.Message };
        }
        catch (KeyNotFoundException)
        {
            return new { success = false, error = $"Script run '{runId}' not found." };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { success = false, error = ex.Message };
        }
    }
}
