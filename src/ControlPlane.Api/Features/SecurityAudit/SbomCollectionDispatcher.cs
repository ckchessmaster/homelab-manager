using System.Collections.Concurrent;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// Lifecycle states of an SBOM collection attempt, persisted on Host.Agent
/// (LastSbomCollectStatus) so the Host SBOMs UI and scheduled-scan diagnostics
/// can surface failures instead of silently showing 'None'.
/// </summary>
public static class SbomCollectStatuses
{
    public const string Collecting = "Collecting";
    public const string Succeeded = "Succeeded";
    public const string Failed = "Failed";
}

public interface ISbomCollectionDispatcher
{
    /// <summary>
    /// Dispatches the agent-side 'collect_sbom' command for a host, recording the
    /// attempt as 'Collecting' and later resolving it to 'Succeeded'/'Failed' with a
    /// truncated error message. Concurrent dispatches for the same host are
    /// deduplicated; returns false when one is already in flight.
    /// </summary>
    bool TryDispatch(Guid hostId, string hostname, string trigger);
}

/// <summary>
/// Shared fire-and-forget SBOM collection dispatcher used by both the on-demand
/// endpoint (POST /api/v1/security/sboms/{hostId}/collect) and the scheduled
/// HostVulnerabilityScanner refresh path. Replaces the previous duplicated
/// Task.Run blocks that only logged at Information level and left no trace of
/// failed attempts for the UI.
///
/// The background task creates a FRESH DI scope per database write (the request
/// scope's DbContext would be disposed by the time the agent responds) and bounds
/// the whole collection with an 8-minute timeout (headroom for a cold-cache syft
/// download + syft scan + gzipped upload).
/// </summary>
public class SbomCollectionDispatcher : ISbomCollectionDispatcher
{
    /// <summary>Headroom for cold-cache syft download + scan + upload.</summary>
    internal static readonly TimeSpan CollectionTimeout = TimeSpan.FromMinutes(8);

    private const int MaxErrorLength = 512;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IAgentCommandExecutor _commandExecutor;
    private readonly ILogger<SbomCollectionDispatcher> _logger;

    private readonly ConcurrentDictionary<Guid, byte> _inFlight = new();

    public SbomCollectionDispatcher(
        IServiceScopeFactory scopeFactory,
        IAgentCommandExecutor commandExecutor,
        ILogger<SbomCollectionDispatcher> logger)
    {
        _scopeFactory = scopeFactory;
        _commandExecutor = commandExecutor;
        _logger = logger;
    }

    public bool TryDispatch(Guid hostId, string hostname, string trigger)
    {
        if (!_inFlight.TryAdd(hostId, 0))
        {
            _logger.LogDebug("SBOM collection for {Hostname} ({Trigger}) already in flight; skipping duplicate dispatch.", hostname, trigger);
            return false;
        }

        _ = Task.Run(() => RunAsync(hostId, hostname, trigger));
        return true;
    }

    private async Task RunAsync(Guid hostId, string hostname, string trigger)
    {
        try
        {
            await UpdateStatusAsync(hostId, SbomCollectStatuses.Collecting, error: null);

            using var timeoutCts = new CancellationTokenSource(CollectionTimeout);
            var jobId = Guid.NewGuid();
            var result = await _commandExecutor.ExecuteCommandAsync(
                hostId, jobId, "collect_sbom", Array.Empty<string>(), timeoutCts.Token);

            if (result.Success)
            {
                // The agent's gzipped upload may land just before or just after the
                // completion frame; the upload endpoint also marks success, so this
                // is idempotent convergence rather than a race.
                await UpdateStatusAsync(hostId, SbomCollectStatuses.Succeeded, error: null);
                _logger.LogInformation("SBOM collection for {Hostname} ({Trigger}) completed.", hostname, trigger);
            }
            else
            {
                // Typical causes: syft not installed AND auto-install failed (no
                // egress to the API), scan timeout, or upload rejected.
                var error = result.ErrorMessage ?? $"exit code {result.ExitCode}";
                _logger.LogWarning("SBOM collection for {Hostname} ({Trigger}) did not complete: {Error}",
                    hostname, trigger, error);
                await UpdateStatusAsync(hostId, SbomCollectStatuses.Failed, error);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("SBOM collection for {Hostname} ({Trigger}) timed out after {Timeout}.",
                hostname, trigger, CollectionTimeout);
            await UpdateStatusAsync(hostId, SbomCollectStatuses.Failed,
                $"SBOM collection timed out after {CollectionTimeout.TotalMinutes:0} minutes.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SBOM collection dispatch failed for {Hostname} ({Trigger}).", hostname, trigger);
            await UpdateStatusAsync(hostId, SbomCollectStatuses.Failed, ex.Message);
        }
        finally
        {
            _inFlight.TryRemove(hostId, out _);
        }
    }

    /// <summary>
    /// Persists a collection status transition in a fresh DI scope (safe to call
    /// from the background task long after the originating request scope ended).
    /// </summary>
    private async Task UpdateStatusAsync(Guid hostId, string status, string? error)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

            var host = await db.Hosts.FirstOrDefaultAsync(h => h.Id == hostId);
            if (host is null) return;

            host.Agent.LastSbomCollectAttemptAt = DateTimeOffset.UtcNow;
            host.Agent.LastSbomCollectStatus = status;
            host.Agent.LastSbomCollectError = status == SbomCollectStatuses.Failed
                ? Truncate(error)
                : null;

            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            // Diagnostics-only path: never let a status-write failure mask the
            // underlying collection outcome.
            _logger.LogWarning(ex, "Could not persist SBOM collection status '{Status}' for host {HostId}.", status, hostId);
        }
    }

    internal static string? Truncate(string? value) =>
        string.IsNullOrEmpty(value) ? null : value.Length <= MaxErrorLength ? value : value[..MaxErrorLength];
}