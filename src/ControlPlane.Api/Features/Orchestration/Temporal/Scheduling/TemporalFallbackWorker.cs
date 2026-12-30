using ControlPlane.Api.Features.Adapters.Authentik;
using ControlPlane.Api.Features.Adapters.Cloudflare;
using ControlPlane.Api.Features.Adapters.Proxmox;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.SecurityAudit;
using ControlPlane.Api.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ControlPlane.Api.Features.Orchestration.Temporal.Scheduling;

/// <summary>
/// In-process fallback runner for the recurring ControlPlane jobs (Cloudflare sync,
/// security audit, snapshot retention, agent binary sync, Authentik sync). Registered
/// ONLY when <c>Temporal:Enabled=false</c> (standby runner, local dev, unit tests) via
/// <see cref="AddRecurringJobFallbacks"/>; when Temporal is enabled the schedules are
/// owned by Temporal Schedules reconciled in <see cref="TemporalScheduleReconciler"/>
/// and this service is never registered, so duplicate polling loops cannot occur.
/// </summary>
public class TemporalFallbackWorker : BackgroundService
{
    internal const string CloudflareSyncJob = "cloudflare-sync";
    internal const string SecurityAuditJob = "security-audit";
    internal const string SnapshotRetentionJob = "snapshot-retention";
    internal const string AgentBinarySyncJob = "agent-binary-sync";
    internal const string AuthentikSyncJob = "authentik-sync";

    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan CloudflareJobInterval = RecurringSyncCadence.DueCheckPollTick;
    internal static readonly TimeSpan SecurityAuditJobInterval = RecurringSyncCadence.DueCheckPollTick;
    internal static readonly TimeSpan AgentStartupDelay = TimeSpan.FromSeconds(5);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<SnapshotRetentionOptions> _snapshotOptions;
    private readonly IOptions<AgentBinarySyncOptions> _agentBinaryOptions;
    private readonly CloudflareSyncWorker _cloudflareWorker;
    private readonly SecurityAuditWorker _securityAuditWorker;
    private readonly ILogger<TemporalFallbackWorker> _logger;

    private readonly Dictionary<string, DateTimeOffset> _nextRunUtc = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TimeSpan> _lastInterval = new(StringComparer.Ordinal);

    public TemporalFallbackWorker(
        IServiceScopeFactory scopeFactory,
        IOptions<SnapshotRetentionOptions> snapshotOptions,
        IOptions<AgentBinarySyncOptions> agentBinaryOptions,
        CloudflareSyncWorker cloudflareWorker,
        SecurityAuditWorker securityAuditWorker,
        ILogger<TemporalFallbackWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _snapshotOptions = snapshotOptions;
        _agentBinaryOptions = agentBinaryOptions;
        _cloudflareWorker = cloudflareWorker;
        _securityAuditWorker = securityAuditWorker;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Temporal is disabled; recurring jobs (cloudflare-sync, security-audit, snapshot-retention, agent-binary-sync, authentik-sync) will run in-process.");

        var agent = _agentBinaryOptions.Value;
        if (agent.Enabled && agent.CheckOnStartup)
        {
            try
            {
                await Task.Delay(AgentStartupDelay, stoppingToken);
                _logger.LogInformation("Executing startup agent binary synchronization check (fallback runner)...");
                using var scope = _scopeFactory.CreateScope();
                var syncService = scope.ServiceProvider.GetRequiredService<IAgentBinarySyncService>();
                await syncService.SyncBinariesAsync(force: false, stoppingToken);

                // The startup check already performed the first agent sync; pace the
                // periodic job from now instead of running it again on the first tick.
                _nextRunUtc[AgentBinarySyncJob] = DateTimeOffset.UtcNow.Add(
                    TimeSpan.FromHours(Math.Max(1, agent.SyncIntervalHours)));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to complete initial agent binary startup check (fallback runner).");
            }
        }

        using var timer = new PeriodicTimer(TickInterval);
        do
        {
            try
            {
                await RunDueJobsAsync(DateTimeOffset.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error during in-process recurring job tick.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));

        _logger.LogInformation("In-process recurring job fallback runner stopped.");
    }

    /// <summary>
    /// Runs every job whose deadline has elapsed. Intervals are re-read from options and
    /// persisted Authentik configuration on each tick so config changes take effect
    /// without a restart. Internal for unit testing.
    /// </summary>
    internal async Task RunDueJobsAsync(DateTimeOffset now, CancellationToken ct)
    {
        // Cloudflare sync: fixed 15-minute tick; the worker internally honors the
        // configured per-zone sync interval, enabled zones, and the cluster lease.
        await RunIfDueAsync(CloudflareSyncJob, CloudflareJobInterval, now, ct, async () =>
        {
            await _cloudflareWorker.TryRunScheduledSyncAsync(ct);
        });

        // Security audit: fixed 15-minute tick; the worker internally honors the
        // Enabled/IntervalHours settings, running-scan guard, and cluster lease.
        await RunIfDueAsync(SecurityAuditJob, SecurityAuditJobInterval, now, ct, async () =>
        {
            await _securityAuditWorker.TryRunScheduledScanAsync(ct);
        });

        // Proxmox snapshot retention: interval and Enabled flag from SnapshotRetentionOptions.
        var snap = _snapshotOptions.Value;
        if (snap.Enabled)
        {
            await RunIfDueAsync(SnapshotRetentionJob, TimeSpan.FromMinutes(Math.Max(1, snap.ScanIntervalMinutes)), now, ct, async () =>
            {
                using var scope = _scopeFactory.CreateScope();
                var retentionService = scope.ServiceProvider.GetRequiredService<ISnapshotRetentionService>();
                var result = await retentionService.PruneExpiredSnapshotsAsync(hostId: null, dryRun: false, ct);
                if (result.PrunedCount > 0 || result.Errors.Count > 0)
                {
                    _logger.LogInformation(
                        "Snapshot retention sweep completed: {Pruned} pruned, {Skipped} skipped, {Errors} errors.",
                        result.PrunedCount, result.SkippedCount, result.Errors.Count);
                }
            });
        }

        // Agent binary sync: interval and Enabled flag from AgentBinarySyncOptions.
        var agent = _agentBinaryOptions.Value;
        if (agent.Enabled)
        {
            await RunIfDueAsync(AgentBinarySyncJob, TimeSpan.FromHours(Math.Max(1, agent.SyncIntervalHours)), now, ct, async () =>
            {
                using var scope = _scopeFactory.CreateScope();
                var syncService = scope.ServiceProvider.GetRequiredService<IAgentBinarySyncService>();
                await syncService.SyncBinariesAsync(force: false, ct);
            });
        }

        // Authentik sync: interval from the persisted config row; skipped entirely while
        // Authentik is unconfigured or has no read token.
        TimeSpan? authentikInterval = null;
        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var akConfig = await db.AuthentikConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Id == 1, ct);
            if (akConfig != null && !string.IsNullOrWhiteSpace(akConfig.ReadTokenEncrypted))
            {
                authentikInterval = TimeSpan.FromMinutes(Math.Clamp(akConfig.SyncIntervalMinutes, 15, 1440));
            }
        }

        if (authentikInterval is { } akInterval)
        {
            await RunIfDueAsync(AuthentikSyncJob, akInterval, now, ct, async () =>
            {
                using var scope = _scopeFactory.CreateScope();
                var syncService = scope.ServiceProvider.GetRequiredService<IAuthentikSyncService>();
                await syncService.SyncNowAsync(trigger: "scheduled", initiatedBy: "FallbackWorker", ct: ct);
            });
        }
    }

    private async Task RunIfDueAsync(string name, TimeSpan interval, DateTimeOffset now, CancellationToken ct, Func<Task> run)
    {
        if (!_nextRunUtc.TryGetValue(name, out var next))
        {
            // First observation: run immediately (mirrors legacy startup behavior), then pace.
            _nextRunUtc[name] = now.Add(interval);
            _lastInterval[name] = interval;
            next = now;
        }
        else if (_lastInterval.TryGetValue(name, out var last) && last != interval)
        {
            // Interval changed via configuration; reschedule relative to now.
            _lastInterval[name] = interval;
            next = _nextRunUtc[name] = now.Add(interval);
        }

        if (now < next)
        {
            return;
        }

        _nextRunUtc[name] = now.Add(interval);
        try
        {
            await run();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "In-process fallback job '{Job}' failed.", name);
        }
    }
}

/// <summary>
/// DI registration helpers for the Temporal-disabled in-process fallback runner.
/// </summary>
public static class TemporalFallbackRegistration
{
    /// <summary>
    /// Registers <see cref="TemporalFallbackWorker"/> only when Temporal orchestration is
    /// disabled. Mirrors the <see cref="TemporalOptions"/> binding defaults so a missing
    /// configuration section behaves identically to <c>AddTemporalOrchestration</c>.
    /// </summary>
    public static IServiceCollection AddRecurringJobFallbacks(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var options = configuration.GetSection(TemporalOptions.SectionName).Get<TemporalOptions>() ?? new TemporalOptions();
        if (options.Enabled)
        {
            return services;
        }

        services.AddHostedService<TemporalFallbackWorker>();
        return services;
    }
}