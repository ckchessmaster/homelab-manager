using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// Host SBOM ingestion & management endpoints:
///  - POST /api/v1/agents/{hostId}/sbom          (agent node token) receives the gzipped
///    CycloneDX SBOM produced by the agent's scoped syft collector.
///  - GET  /api/v1/security/sboms                (Viewer) per-host SBOM status.
///  - POST /api/v1/security/sboms/{hostId}/collect (Operator) triggers on-demand collection.
///  - POST /api/v1/security/sboms/collect-all    (Operator) fleet-wide on-demand collection.
///  - POST /api/v1/security/sboms/{hostId}/cancel   (Operator) cancels one in-progress/queued collection.
///  - POST /api/v1/security/sboms/cancel-all       (Operator) cancels every in-progress/queued collection.
///  - PATCH /api/v1/hosts/{hostId}/sbom-settings (Admin) toggles per-host SBOM scanning.
/// </summary>
public static class HostSbomEndpoints
{
    /// <summary>
    /// Maximum number of SBOM upload streams processed concurrently. Uploads now
    /// happen AFTER the agent's syft scan completes (the two-phase collector
    /// buffers to a temp file first), so this throttle guards concurrent
    /// decompression/validation memory rather than held-open scan streams.
    /// Deliberately DECOUPLED from <see cref="SbomCollectionDispatcher.MaxConcurrentCollections"/>:
    /// 4 concurrent scans may finish around the same time, but only 2 may be
    /// decompressed/validated at once, bounding peak memory on the 1Gi API pods
    /// (each upload can hold up to MaxSbomUploadBytes compressed +
    /// MaxSbomUncompressedBytes inflated transiently).
    /// </summary>
    internal const int UploadThrottleConcurrency = 2;

    /// <summary>
    /// Bounds concurrent upload processing (each can hold up to MaxSbomUploadBytes
    /// compressed + MaxSbomUncompressedBytes inflated transiently) so a burst of
    /// agent uploads cannot exhaust pod memory.
    /// </summary>
    private static readonly SemaphoreSlim UploadThrottle = new(UploadThrottleConcurrency, UploadThrottleConcurrency);

    private static readonly TimeSpan UploadThrottleWait = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Diagnostic returned when the uploaded payload lacks gzip framing. The agent
    /// sends Content-Type: application/gzip with gzip magic bytes (0x1f 0x8b); the
    /// message must not claim a Content-Encoding check (the endpoint validates magic
    /// bytes, not headers).
    /// </summary>
    internal const string NotGzipMessage =
        "SBOM payload is not gzip-compressed (expected Content-Type: application/gzip and gzip magic bytes 0x1f 0x8b).";

    public static IEndpointRouteBuilder MapHostSbomEndpoints(this IEndpointRouteBuilder app)
    {
        // --- Agent SBOM upload (node-token authenticated, outside the JWT group) ---
        app.MapPost("/api/v1/agents/{hostId:guid}/sbom", async (
            HttpContext http,
            Guid hostId,
            ControlPlaneDbContext db,
            IOptions<SecurityAuditOptions> options,
            IOptionsMonitor<ApiKeyAuthenticationOptions> apiKeyOptions,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var host = await db.Hosts.FirstOrDefaultAsync(h => h.Id == hostId, ct);
            if (host is null)
            {
                return Results.NotFound(new { message = $"Host '{hostId}' not found." });
            }

            if (!IsAgentAuthorized(http, host, apiKeyOptions))
            {
                // Structured diagnostic for stale node tokens (the WIN-TITA-SERVER
                // failure mode: a host adopted before ApiKey was configured dials the
                // WebSocket hub with its host GUID, appears online, accepts collect_sbom
                // commands, then fails here with 401). Never log token/key VALUES.
                var logger = loggerFactory.CreateLogger("ControlPlane.Api.Features.SecurityAudit.HostSbomEndpoints");
                logger.LogWarning(
                    "Rejected SBOM upload for host {Hostname} ({HostId}) with HTTP 401: {Reason}. If this host was adopted before ApiKey was configured, re-adopt it or re-run the agent installer with the current API key.",
                    host.Hostname, host.Id, GetAuthFailureReason(http, apiKeyOptions));
                return Results.Json(
                    new
                    {
                        message = "Unauthorized: stale or invalid node token. Re-adopt this host or re-run the agent installer with the current API key."
                    },
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            if (!await UploadThrottle.WaitAsync(UploadThrottleWait, ct))
            {
                return Results.Json(
                    new { message = "Too many concurrent SBOM uploads in progress; retry shortly." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            try
            {
                var maxCompressed = Math.Max(1024, options.Value.MaxSbomUploadBytes);
                var maxUncompressed = Math.Max(maxCompressed, options.Value.MaxSbomUncompressedBytes);

                byte[] gzip;
                try
                {
                    gzip = await ReadBodyWithCapAsync(http.Request.Body, maxCompressed, ct);
                }
                catch (InvalidDataException)
                {
                    return Results.Json(
                        new { message = $"SBOM upload exceeds the {maxCompressed} byte compressed cap." },
                        statusCode: StatusCodes.Status413PayloadTooLarge);
                }

                if (gzip.Length < 2 || gzip[0] != 0x1f || gzip[1] != 0x8b)
                {
                    return Results.BadRequest(new { message = NotGzipMessage });
                }

                // Inflate under a hard cap (gzip-bomb guard), then validate as CycloneDX
                // (bomFormat must be "CycloneDX") and count components with a streaming
                // Utf8JsonReader pass — no JsonDocument DOM is materialized.
                int packageCount;
                long uncompressedBytes;
                try
                {
                    (packageCount, uncompressedBytes) = DecompressValidateAndCount(gzip, maxUncompressed);
                }
                catch (InvalidDataException ex)
                {
                    return Results.BadRequest(new { message = ex.Message });
                }

                var sha256 = Convert.ToHexString(SHA256.HashData(gzip)).ToLowerInvariant();

                var syftVersion = http.Request.Headers["X-Syft-Version"].FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(syftVersion) && syftVersion.Length > 64)
                {
                    syftVersion = syftVersion[..64];
                }

                // Persist optional dynamic /proc/mounts excludes reported by Linux agents
                // (bounded + validated) so the UI can display effective excludes per host.
                if (http.Request.Headers.TryGetValue("X-Syft-Dynamic-Excludes", out var dynamicHeaderValues))
                {
                    var rawDynamic = dynamicHeaderValues.ToString();
                    if (!string.IsNullOrWhiteSpace(rawDynamic))
                    {
                        var candidates = rawDynamic
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        var (validDynamic, _) = SbomExcludePatternValidator.Validate(candidates);
                        var serializedDynamic = SbomExcludePatternValidator.SerializePatterns(validDynamic);
                        if (serializedDynamic is null || serializedDynamic.Length <= 4096)
                        {
                            host.Agent.LastSbomDynamicExcludesJson = serializedDynamic;
                        }
                        else
                        {
                            // Keep as many leading entries as fit inside the 4096-char column.
                            var trimmed = validDynamic.ToList();
                            while (trimmed.Count > 0)
                            {
                                trimmed.RemoveAt(trimmed.Count - 1);
                                serializedDynamic = SbomExcludePatternValidator.SerializePatterns(trimmed);
                                if (serializedDynamic is null || serializedDynamic.Length <= 4096)
                                {
                                    break;
                                }
                            }
                            host.Agent.LastSbomDynamicExcludesJson = serializedDynamic;
                        }
                    }
                }

                var now = DateTimeOffset.UtcNow;
                var sbom = await db.HostSboms.FirstOrDefaultAsync(s => s.HostId == hostId, ct);
                if (sbom is null)
                {
                    sbom = new HostSbom { HostId = hostId };
                    db.HostSboms.Add(sbom);
                }

                sbom.Format = "cyclonedx-json";
                sbom.Generator = syftVersion;
                sbom.ContentGzip = gzip;
                sbom.UncompressedBytes = uncompressedBytes;
                sbom.PackageCount = packageCount;
                sbom.Sha256 = sha256;
                sbom.UploadedAt = now;

                host.Agent.SyftVersion = syftVersion;
                host.Agent.LastSbomUploadedAt = now;

                // A successful upload resolves any in-flight/failed collection
                // attempt (the background dispatcher converges to the same state).
                host.Agent.LastSbomCollectStatus = SbomCollectStatuses.Succeeded;
                host.Agent.LastSbomCollectError = null;
                host.Agent.LastSbomCollectAttemptAt ??= now;

                await db.SaveChangesAsync(ct);

                return Results.Ok(new SbomUploadAcceptedResponse(
                    Received: true,
                    PackageCount: packageCount,
                    CompressedBytes: gzip.Length,
                    Sha256: sha256));
            }
            finally
            {
                UploadThrottle.Release();
            }
        });

        // --- Viewer: per-host SBOM status ---
        var viewerGroup = app.MapGroup("/api/v1/security")
            .RequireAuthorization(AuthConstants.RequireViewer);

        // --- Viewer: compiled-in default syft exclude lists ---
        viewerGroup.MapGet("/sboms/defaults", () => Results.Ok(SbomDefaultExcludes.ToDto()));

        viewerGroup.MapGet("/sboms", async (ControlPlaneDbContext db, CancellationToken ct) =>
        {
            var hosts = await db.Hosts
                .AsNoTracking()
                .Where(h => h.Agent.Installed)
                .OrderBy(h => h.Hostname)
                .Select(h => new
                {
                    h.Id,
                    h.Hostname,
                    h.FriendlyName,
                    h.OsFamily,
                    h.Agent.SbomScanEnabled,
                    h.Agent.SyftVersion,
                    h.Agent.LastSbomCollectAttemptAt,
                    h.Agent.LastSbomCollectStatus,
                    h.Agent.LastSbomCollectError,
                    h.Agent.SbomExcludePatternsJson,
                    h.Agent.LastSbomDynamicExcludesJson
                })
                .ToListAsync(ct);

            var hostIds = hosts.Select(h => h.Id).ToList();
            var sboms = await db.HostSboms
                .AsNoTracking()
                .Where(s => hostIds.Contains(s.HostId))
                .Select(s => new
                {
                    s.HostId,
                    s.PackageCount,
                    Compressed = s.ContentGzip.Length,
                    s.UncompressedBytes,
                    s.UploadedAt,
                    s.LastScannedAt,
                    s.Sha256
                })
                .ToListAsync(ct);

            var sbomByHost = sboms.ToDictionary(s => s.HostId);

            var dtos = hosts
                .Select(h =>
                {
                    var hasAuthError = IsAuthErrorStatus(h.LastSbomCollectStatus, h.LastSbomCollectError);
                    var defaultExcludes = SbomDefaultExcludes.ForOsFamily(h.OsFamily);
                    var dynamicExcludes = SbomExcludePatternValidator.DeserializePatterns(h.LastSbomDynamicExcludesJson);
                    var customExcludes = SbomExcludePatternValidator.DeserializePatterns(h.SbomExcludePatternsJson);

                    return sbomByHost.TryGetValue(h.Id, out var sbom)
                        ? new HostSbomStatusDto(
                            HostId: h.Id,
                            Hostname: h.Hostname,
                            FriendlyName: h.FriendlyName,
                            SbomScanEnabled: h.SbomScanEnabled,
                            SyftVersion: h.SyftVersion,
                            HasSbom: true,
                            PackageCount: sbom.PackageCount,
                            CompressedBytes: sbom.Compressed,
                            UncompressedBytes: sbom.UncompressedBytes,
                            UploadedAt: sbom.UploadedAt,
                            LastScannedAt: sbom.LastScannedAt,
                            Sha256: sbom.Sha256,
                            LastCollectAttemptAt: h.LastSbomCollectAttemptAt,
                            LastCollectStatus: h.LastSbomCollectStatus,
                            LastCollectError: h.LastSbomCollectError,
                            SbomExcludePatterns: customExcludes,
                            OsFamily: h.OsFamily,
                            DefaultExcludePatterns: defaultExcludes,
                            DynamicExcludePatterns: dynamicExcludes,
                            HasAuthError: hasAuthError)
                        : new HostSbomStatusDto(
                            HostId: h.Id,
                            Hostname: h.Hostname,
                            FriendlyName: h.FriendlyName,
                            SbomScanEnabled: h.SbomScanEnabled,
                            SyftVersion: h.SyftVersion,
                            HasSbom: false,
                            PackageCount: 0,
                            CompressedBytes: 0,
                            UncompressedBytes: 0,
                            UploadedAt: null,
                            LastScannedAt: null,
                            Sha256: null,
                            LastCollectAttemptAt: h.LastSbomCollectAttemptAt,
                            LastCollectStatus: h.LastSbomCollectStatus,
                            LastCollectError: h.LastSbomCollectError,
                            SbomExcludePatterns: customExcludes,
                            OsFamily: h.OsFamily,
                            DefaultExcludePatterns: defaultExcludes,
                            DynamicExcludePatterns: dynamicExcludes,
                            HasAuthError: hasAuthError);
                })
                .ToList();

            return Results.Ok(new HostSbomListDto(dtos));
        });

        // --- Operator: on-demand collection ---
        var operatorGroup = app.MapGroup("/api/v1/security")
            .RequireAuthorization(AuthConstants.RequireOperator);

        operatorGroup.MapPost("/sboms/{hostId:guid}/collect", async (
            Guid hostId,
            ControlPlaneDbContext db,
            AgentConnectionManager connectionManager,
            ISbomCollectionDispatcher sbomDispatcher,
            CancellationToken ct) =>
        {
            var host = await db.Hosts.FirstOrDefaultAsync(h => h.Id == hostId, ct);
            if (host is null)
            {
                return Results.NotFound(new { message = $"Host '{hostId}' not found." });
            }

            if (!connectionManager.IsOnline(hostId))
            {
                return Results.Conflict(new { message = $"Host '{host.Hostname}' agent is offline; SBOM collection requires a live WebSocket session." });
            }

            if (!host.Agent.SbomScanEnabled)
            {
                return Results.Conflict(new { message = $"SBOM scanning is disabled for '{host.Hostname}'. Re-enable it in Host SBOMs settings first." });
            }

            // Dispatch the agent-side syft collector via the shared dispatcher; it
            // records the attempt ('Collecting' -> 'Succeeded'/'Failed') so the Host
            // SBOMs panel surfaces progress and diagnostics instead of a silent
            // fire-and-forget. The gzipped upload lands on POST /api/v1/agents/{hostId}/sbom
            // and is scanned centrally on the next host scan (or a follow-up 'sbom' run).
            var dispatched = sbomDispatcher.TryDispatch(host.Id, host.Hostname, "on_demand");
            if (!dispatched)
            {
                return Results.Accepted("/api/v1/security/sboms", new CollectSbomResponse(
                    Dispatched: false,
                    Message: $"SBOM collection is already in progress for '{host.Hostname}'."));
            }

            return Results.Accepted("/api/v1/security/sboms", new CollectSbomResponse(
                Dispatched: true,
                Message: $"SBOM collection dispatched to '{host.Hostname}'; status refreshes when the agent uploads."));
        });

        // --- Operator: fleet-wide on-demand collection ---
        operatorGroup.MapPost("/sboms/collect-all", async (
            ControlPlaneDbContext db,
            AgentConnectionManager connectionManager,
            ISbomCollectionDispatcher sbomDispatcher,
            CancellationToken ct) =>
        {
            var hosts = await db.Hosts
                .AsNoTracking()
                .Where(h => h.Agent.Installed)
                .OrderBy(h => h.Hostname)
                .ToListAsync(ct);

            var (candidates, skipped) = PlanBulkCollect(hosts, connectionManager.IsOnline);
            var skipList = skipped.ToList();

            var dispatched = 0;
            foreach (var host in candidates)
            {
                // TryDispatch never rejects for concurrency reasons: collections
                // beyond the dispatch gate's capacity are QUEUED inside the
                // dispatcher (so at most SbomCollectionDispatcher.MaxConcurrentCollections
                // syft scans run concurrently and the upload throttle never 503s
                // beyond its bounded 60s slot wait). A false return means only
                // per-host deduplication.
                if (sbomDispatcher.TryDispatch(host.Id, host.Hostname, "bulk_collect"))
                {
                    dispatched++;
                }
                else
                {
                    // The shared dispatcher deduplicates per host: a collection for
                    // this host is already in flight or queued (e.g. scheduled scan
                    // or a concurrent bulk request).
                    skipList.Add(new CollectSbomSkipDto(host.Id, host.Hostname, "collection already in progress"));
                }
            }

            var message = BuildCollectAllMessage(dispatched, skipList);

            return Results.Accepted("/api/v1/security/sboms", new CollectSbomAllResponse(
                Dispatched: dispatched,
                Skipped: skipList.Count,
                SkippedHosts: skipList,
                Message: message));
        });

        // --- Operator: cancel one in-progress/queued collection ---
        operatorGroup.MapPost("/sboms/{hostId:guid}/cancel", async (
            Guid hostId,
            ControlPlaneDbContext db,
            ISbomCollectionDispatcher sbomDispatcher,
            CancellationToken ct) =>
        {
            var host = await db.Hosts.FirstOrDefaultAsync(h => h.Id == hostId, ct);
            if (host is null)
            {
                return Results.NotFound(new { message = $"Host '{hostId}' not found." });
            }

            // The dispatcher aborts the local task (if hosted here), persists
            // 'Cancelled', and best-effort routes CANCEL_COMMAND to the agent
            // (cross-replica safe via the agent message bus). Canceling is
            // non-destructive and immediately re-runnable.
            var cancelled = await sbomDispatcher.CancelAsync(hostId, ct);
            var message = cancelled
                ? $"SBOM collection cancelled for '{host.Hostname}'."
                : $"No SBOM collection is currently in progress for '{host.Hostname}'.";

            return Results.Ok(new CancelSbomResponse(cancelled, message));
        });

        // --- Operator: cancel every in-progress/queued collection ---
        operatorGroup.MapPost("/sboms/cancel-all", async (
            ISbomCollectionDispatcher sbomDispatcher,
            CancellationToken ct) =>
        {
            var cancelled = await sbomDispatcher.CancelAllAsync(ct);
            var message = cancelled > 0
                ? $"Cancelled {cancelled} in-progress SBOM collection(s)."
                : "No SBOM collections are currently in progress.";

            return Results.Ok(new CancelSbomAllResponse(cancelled, message));
        });

        // --- Admin: per-host SBOM settings (scan toggle + custom exclude patterns) ---
        app.MapPatch("/api/v1/hosts/{hostId:guid}/sbom-settings", async (
            Guid hostId,
            UpdateHostSbomSettingsRequest request,
            ControlPlaneDbContext db,
            CancellationToken ct) =>
        {
            var host = await db.Hosts.FirstOrDefaultAsync(h => h.Id == hostId, ct);
            if (host is null)
            {
                return Results.NotFound(new { message = $"Host '{hostId}' not found." });
            }

            // Partial-update semantics: omitting SbomScanEnabled leaves the toggle
            // untouched, omitting SbomExcludePatterns leaves the custom excludes
            // untouched, and an EMPTY exclude list explicitly clears them.
            if (request.SbomScanEnabled.HasValue)
            {
                host.Agent.SbomScanEnabled = request.SbomScanEnabled.Value;
            }

            if (request.SbomExcludePatterns is not null)
            {
                var (normalized, invalid) = SbomExcludePatternValidator.Validate(request.SbomExcludePatterns);
                if (invalid.Count > 0)
                {
                    return Results.BadRequest(new
                    {
                        message = $"Invalid SBOM exclude pattern(s) for this host: {string.Join(", ", invalid)}. " +
                            "Patterns must be scan-root relative globs starting with './', '*/', or '**/' (forward slashes; no drive letters).",
                        invalidPatterns = invalid,
                    });
                }
                if (normalized.Count > SbomExcludePatternValidator.MaxPatternsPerScope)
                {
                    return Results.BadRequest(new
                    {
                        message = $"Too many SBOM exclude patterns for this host: {normalized.Count} (max {SbomExcludePatternValidator.MaxPatternsPerScope}).",
                    });
                }
                host.Agent.SbomExcludePatternsJson = SbomExcludePatternValidator.SerializePatterns(normalized);
            }

            await db.SaveChangesAsync(ct);

            return Results.Ok(new
            {
                hostId,
                sbomScanEnabled = host.Agent.SbomScanEnabled,
                sbomExcludePatterns = SbomExcludePatternValidator.DeserializePatterns(host.Agent.SbomExcludePatternsJson),
            });
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        return app;
    }

    internal static bool IsAuthErrorStatus(string? status, string? error) =>
        string.Equals(status, SbomCollectStatuses.Failed, StringComparison.OrdinalIgnoreCase)
        && error?.Contains("HTTP 401", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Builds the collect-all summary message. When nothing was dispatched the
    /// message reports the ACTUAL per-reason skip counts (offline, scanning
    /// disabled, already in progress) instead of a hardcoded guess, and when more
    /// hosts were dispatched than the dispatch gate can run concurrently it notes
    /// that the remainder are queued rather than racing the upload throttle.
    /// Pure function exposed for unit tests.
    /// </summary>
    internal static string BuildCollectAllMessage(int dispatched, IReadOnlyList<CollectSbomSkipDto> skipped)
    {
        if (dispatched > 0)
        {
            var queuedNote = dispatched > SbomCollectionDispatcher.MaxConcurrentCollections
                ? $" Collections run {SbomCollectionDispatcher.MaxConcurrentCollections} at a time; the remainder are queued."
                : string.Empty;
            return $"SBOM collection dispatched to {dispatched} host(s); {skipped.Count} skipped.{queuedNote}";
        }

        if (skipped.Count == 0)
        {
            return "No agent-managed hosts found for SBOM collection.";
        }

        var summary = string.Join(", ", skipped
            .GroupBy(s => s.Reason, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Count()} {g.Key}"));

        return $"No hosts were dispatched ({skipped.Count} skipped: {summary}).";
    }

    /// <summary>
    /// Classifies agent-managed hosts for a bulk SBOM collection: online hosts with
    /// per-host scanning enabled become candidates; the rest are skipped with a
    /// reason for the UI summary. Pure function (no DB/DI) so the eligibility rules
    /// are unit-testable. In-flight deduplication happens later via
    /// <see cref="ISbomCollectionDispatcher.TryDispatch"/>.
    /// </summary>
    internal static (IReadOnlyList<HostEntity> Candidates, List<CollectSbomSkipDto> Skipped) PlanBulkCollect(
        IReadOnlyList<HostEntity> hosts,
        Func<Guid, bool> isOnline)
    {
        var candidates = new List<HostEntity>();
        var skipped = new List<CollectSbomSkipDto>();

        foreach (var host in hosts)
        {
            if (!isOnline(host.Id))
            {
                skipped.Add(new CollectSbomSkipDto(host.Id, host.Hostname, "agent offline"));
            }
            else if (!host.Agent.SbomScanEnabled)
            {
                skipped.Add(new CollectSbomSkipDto(host.Id, host.Hostname, "SBOM scanning disabled for this host"));
            }
            else
            {
                candidates.Add(host);
            }
        }

        return (candidates, skipped);
    }

    /// <summary>
    /// Agent upload authorization:
    ///  - AUTH_BYPASS (local development) accepts any request.
    ///  - When a shared API key IS configured it is REQUIRED (constant-time compare):
    ///    the host GUID is not a secret — any Viewer can read it from the inventory
    ///    API — so accepting it would let any caller overwrite a host's SBOM. Agents
    ///    are provisioned with the API key as their node token whenever one exists
    ///    (NodeAdoptionService: token = ApiKey ?? hostId).
    ///  - With no API key configured, the host GUID node token is the platform's node
    ///    credential (mirrors unattended-agent deployments and AgentHubMiddleware
    ///    semantics for keyless setups).
    /// </summary>
    internal static bool IsAgentAuthorized(
        HttpContext http,
        HostEntity host,
        IOptionsMonitor<ApiKeyAuthenticationOptions> apiKeyOptions)
    {
        var opts = apiKeyOptions.CurrentValue;
        if (opts.BypassAuth) return true;

        // Trim both credential sources so accidental whitespace in a query
        // string or config value never produces a spurious 401.
        var token = ExtractBearerToken(http)
                    ?? http.Request.Query["token"].ToString().Trim();

        if (string.IsNullOrWhiteSpace(token)) return false;

        if (!string.IsNullOrWhiteSpace(opts.ApiKey))
        {
            // Security contract: when an API key IS configured it is REQUIRED
            // (constant-time compare). The host GUID is never accepted.
            return FixedTimeEquals(token, opts.ApiKey.Trim());
        }

        return string.Equals(token, host.Id.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Human-readable (secret-free) reason an upload request was rejected with
    /// HTTP 401, for structured diagnostic logging. NEVER includes the supplied
    /// token or the configured API key — only the failure mode.
    /// </summary>
    internal static string GetAuthFailureReason(
        HttpContext http,
        IOptionsMonitor<ApiKeyAuthenticationOptions> apiKeyOptions)
    {
        var opts = apiKeyOptions.CurrentValue;
        var token = ExtractBearerToken(http)
                    ?? http.Request.Query["token"].ToString().Trim();

        if (string.IsNullOrWhiteSpace(token))
        {
            return "no bearer token or ?token= credential was supplied";
        }

        if (!string.IsNullOrWhiteSpace(opts.ApiKey))
        {
            return "the supplied token does not match the configured API key (stale node token — the host was likely adopted before ApiKey was configured; re-adopt it or re-run the agent installer with the current API key)";
        }

        return "the supplied token does not match the host GUID (no API key configured)";
    }

    /// <summary>
    /// Constant-time credential comparison (avoids leaking the API key via
    /// comparison timing).
    /// </summary>
    internal static bool FixedTimeEquals(string a, string b)
    {
        var left = Encoding.UTF8.GetBytes(a);
        var right = Encoding.UTF8.GetBytes(b);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    private static string? ExtractBearerToken(HttpContext http)
    {
        if (http.Request.Headers.TryGetValue("Authorization", out var authHeader))
        {
            var authStr = authHeader.ToString();
            if (authStr.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var token = authStr["Bearer ".Length..].Trim();
                // A whitespace-only 'Authorization: Bearer ' yields null (not "")
                // so the caller's ?? cleanly falls back to the ?token= credential.
                return token.Length > 0 ? token : null;
            }
        }

        return null;
    }

    internal static async Task<byte[]> ReadBodyWithCapAsync(Stream body, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int total;
        while ((total = await body.ReadAsync(buffer, ct)) > 0)
        {
            ms.Write(buffer, 0, total);
            if (ms.Length > maxBytes)
            {
                throw new InvalidDataException("upload cap exceeded");
            }
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Decompresses the gzip payload under a hard inflated-size cap (gzip-bomb guard),
    /// validates it as a CycloneDX document (root object with bomFormat == "CycloneDX"),
    /// and counts components — all with a streaming <see cref="Utf8JsonReader"/> pass
    /// so no JsonDocument DOM is materialized. Throws InvalidDataException on bomb
    /// overflow, malformed JSON, or a non-CycloneDX payload.
    /// </summary>
    internal static (int PackageCount, long UncompressedBytes) DecompressValidateAndCount(byte[] gzip, long maxUncompressedBytes)
    {
        using var input = new GZipStream(new MemoryStream(gzip, writable: false), CompressionMode.Decompress);
        using var output = new MemoryStream();

        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxUncompressedBytes)
            {
                throw new InvalidDataException($"SBOM inflates beyond {maxUncompressedBytes} bytes (gzip bomb protection).");
            }

            output.Write(buffer, 0, read);
        }

        var bytes = output.ToArray();

        try
        {
            var packageCount = ValidateCycloneDxAndCountComponents(bytes);
            return (packageCount, bytes.LongLength);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("SBOM payload is not valid JSON.");
        }
    }

    /// <summary>
    /// Streaming CycloneDX validation + component count over a contiguous JSON buffer.
    /// The root must be an object whose "bomFormat" is "CycloneDX"; component elements
    /// are counted at the direct-child depth of the root "components" array. Pure
    /// function exposed for unit tests.
    /// </summary>
    internal static int ValidateCycloneDxAndCountComponents(byte[] json)
    {
        var reader = new Utf8JsonReader(json);

        var sawRootObject = false;
        var sawBomFormat = false;
        var bomFormatValid = false;
        var componentsCount = 0;

        var expectBomFormatValue = false;
        var expectComponentsArray = false;
        var inComponentsArray = false;
        const int ComponentElementDepth = 2; // root object (0) -> components array (1) -> element (2)

        while (reader.Read())
        {
            var depth = reader.CurrentDepth;

            if (reader.TokenType == JsonTokenType.PropertyName)
            {
                if (depth == 1)
                {
                    var name = reader.GetString();
                    if (string.Equals(name, "bomFormat", StringComparison.Ordinal))
                    {
                        expectBomFormatValue = true;
                    }
                    else if (string.Equals(name, "components", StringComparison.Ordinal))
                    {
                        expectComponentsArray = true;
                    }
                }

                continue;
            }

            if (expectBomFormatValue)
            {
                expectBomFormatValue = false;
                sawBomFormat = true;
                bomFormatValid = reader.TokenType == JsonTokenType.String &&
                                 string.Equals(reader.GetString(), "CycloneDX", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (expectComponentsArray)
            {
                expectComponentsArray = false;
                if (reader.TokenType == JsonTokenType.StartArray && depth == 1)
                {
                    inComponentsArray = true;
                }

                continue;
            }

            if (inComponentsArray)
            {
                if (depth == 1 && reader.TokenType == JsonTokenType.EndArray)
                {
                    inComponentsArray = false;
                }
                else if (depth == ComponentElementDepth && reader.TokenType != JsonTokenType.EndObject)
                {
                    componentsCount++;
                }

                continue;
            }

            if (!sawRootObject && depth == 0 && reader.TokenType == JsonTokenType.StartObject)
            {
                sawRootObject = true;
            }
        }

        if (!sawRootObject || !sawBomFormat || !bomFormatValid)
        {
            throw new InvalidDataException("SBOM payload is not a valid CycloneDX document (bomFormat must be \"CycloneDX\").");
        }

        return componentsCount;
    }
}