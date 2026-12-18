namespace ControlPlane.Api.Storage.Entities;

/// <summary>
/// A single execution of the security audit engine across hosts, Kubernetes workloads,
/// and appliance adapters. Used for run history, multi-replica coordination, and UI status.
/// </summary>
public class SecurityScanRun
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>
    /// Run state: 'Running', 'Completed', or 'Failed'.
    /// </summary>
    public string Status { get; set; } = "Running";

    /// <summary>
    /// Trigger: 'Scheduled', 'Manual', or 'Demo'.
    /// </summary>
    public string TriggeredBy { get; set; } = "Scheduled";

    /// <summary>
    /// Scan scope: 'all', 'hosts', 'kubernetes', or 'appliances'.
    /// </summary>
    public string Scope { get; set; } = "all";

    public int HostsScanned { get; set; }

    public int WorkloadsScanned { get; set; }

    public int AppliancesScanned { get; set; }

    public int FindingsNew { get; set; }

    public int FindingsTotal { get; set; }

    public double? DurationSeconds { get; set; }

    public string? Error { get; set; }
}