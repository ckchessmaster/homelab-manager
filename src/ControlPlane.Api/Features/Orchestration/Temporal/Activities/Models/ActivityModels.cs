using System;
using System.Collections.Generic;
using ControlPlane.Api.Features.Adapters.Kubernetes;

namespace ControlPlane.Api.Features.Orchestration.Temporal.Activities.Models;

// Preflight Models
public record PreflightHeartbeatInput(Guid JobId, Guid HostId, string Hostname, double MaxHeartbeatAgeSeconds = 15.0);
public record PreflightDiskHeadroomInput(Guid JobId, Guid HostId, string Hostname, double MinFreePct = 20.0, string? OsFamily = null);
public record PreflightPackageLockInput(Guid JobId, Guid HostId, string Hostname, string? OsFamily = null);
public record PreflightCheckResult(bool Success, string Message);

// Proxmox Models
public record ProxmoxSnapshotInput(Guid JobId, Guid HostId, string Hostname, string? TargetType, string? SnapshotName = null);
public record ProxmoxSnapshotResult(bool Success, bool Created, string? SnapshotName, string Message);
public record ProxmoxRollbackInput(Guid JobId, Guid HostId, string? SnapshotName, string? TargetType);
public record ProxmoxRollbackResult(bool Success, string Message);

// Kubernetes Models
public record KubernetesNodeInput(Guid JobId, Guid HostId, string? NodeName = null);
public record KubernetesCordonResult(bool Success, bool Cordoned, string? NodeName, string Message);
public record KubernetesDrainInput(Guid JobId, Guid HostId, string NodeName, int TimeoutSeconds = 180, bool IgnoreDaemonSets = true);
public record KubernetesDrainResult(bool Success, bool Drained, int EvictedPodCount, string Message, List<K8sCriticalWorkloadRef>? EvictedCriticalWorkloads = null);
public record KubernetesNodeReadyResult(bool Success, bool IsReady, string Message);
public record KubernetesUncordonResult(bool Success, string? NodeName, string Message);
public record KubernetesTopologyResult(bool Available, List<K8sNodeTopologyInfo> Nodes);
public record KubernetesCheckWorkloadsReadyInput(Guid JobId, string ExcludedNodeName, List<K8sCriticalWorkloadRef> Workloads);
public record KubernetesCheckWorkloadsReadyResult(bool AllReady, List<string> ReadyWorkloads, List<string> PendingWorkloads);

// Agent Models
public record AgentUpgradeInput(Guid JobId, Guid HostId, string Hostname, string? OsFamily = null);
public record AgentUpgradeResult(bool Success, int ExitCode, string Message);
public record AgentStartUpgradeResult(bool Success, bool DetachedSupported, bool AlreadyStarted, string State, int? ExitCode, string Message);
public record AgentPollUpgradeInput(Guid JobId, Guid HostId, string Hostname, long LogOffset = 0, int MaxBytes = 4096);
public record AgentPollUpgradeResult(string State, int? ExitCode, long NextLogOffset, bool AgentOffline, string? Message);
public record AgentRebootInput(Guid JobId, Guid HostId, string Hostname, bool AlwaysReboot = false, int HandshakeTimeoutSeconds = 5, string? OsFamily = null);
public record AgentRebootResult(
    bool Success,
    bool Skipped,
    string? PreRebootKernel,
    string Message,
    string? PreRebootBootId = null,
    string? PreRebootSessionId = null,
    DateTimeOffset? RebootDispatchedAt = null);
public record AgentReconnectInput(Guid JobId, Guid HostId, string Hostname, bool RebootSkipped = false, string? PreRebootKernel = null, int TimeoutSeconds = 300);
public record AgentReconnectResult(bool Success, string? KernelVersion, string Message);
public record AgentCheckReconnectedInput(
    Guid JobId,
    Guid HostId,
    string Hostname,
    string? PreRebootKernel = null,
    string? PreRebootBootId = null,
    string? PreRebootSessionId = null,
    DateTimeOffset? RebootDispatchedAt = null,
    bool DisconnectObserved = false);
public record AgentCheckReconnectedResult(
    bool Reconnected,
    bool DisconnectObserved,
    bool AgentOnline,
    string? KernelVersion,
    string? CurrentBootId,
    string? Message);

// Health Probe Models
public record HealthProbeInput(
    Guid JobId,
    Guid HostId,
    string Hostname,
    string? OsFamily = null,
    List<string>? ProbeUrls = null,
    bool FailOnFailedServices = true,
    int ProbeTimeoutSeconds = 15);
public record HealthProbeResult(bool Success, string Message, List<string> ProbeDetails);

// Job State Lifecycle Models
public record UpdateJobStatusInput(Guid JobId, string Status, string? ActiveStep, string? FailureReason = null, Guid? HostId = null);
public record RecordJobCompletionInput(Guid JobId, string Status, string? FailureReason = null);

// Windows License Rearm Models
public record WindowsLicensePreflightInput(Guid JobId, Guid HostId, string Hostname);
// RearmsRemaining is null when the rearm count could not be verified from Windows CIM.
public record WindowsLicensePreflightResult(bool Success, int? RearmsRemaining, string Edition, string Message);
public record WindowsLicenseRearmExecutionInput(Guid JobId, Guid HostId, string Hostname);
public record WindowsLicenseRearmExecutionResult(bool Success, string Message);
public record WindowsLicenseRefreshInput(Guid JobId, Guid HostId, string Hostname);
public record WindowsLicenseRefreshResult(bool Success, int? RearmsRemaining, int DaysRemaining, string Message);
