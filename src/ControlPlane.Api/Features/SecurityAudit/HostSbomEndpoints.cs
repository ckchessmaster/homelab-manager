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
    /// camelCase (web) JSON options for the chunk-upload 'metadata' part: unknown
    /// agent fields are ignored so older/newer agents stay wire-compatible.
    /// </summary>
    internal static readonly JsonSerializerOptions ChunkMetadataJsonOptions = new(JsonSerializerDefaults.Web);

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
        // --- Agent SBOM upload (unified agent auth, outside the JWT group) ---
        app.MapPost("/api/v1/agents/{hostId:guid}/sbom", async (
            HttpContext http,
            Guid hostId,
            ControlPlaneDbContext db,
            IOptions<SecurityAuditOptions> options,
            AgentAuthenticationService agentAuth,
            CancellationToken ct) =>
        {
            var host = await db.Hosts.FirstOrDefaultAsync(h => h.Id == hostId, ct);
            if (host is null)
            {
                return Results.NotFound(new { message = $"Host '{hostId}' not found." });
            }

            // Unified agent auth (Option A): per-host scoped token OR shared ApiKey
            // (constant-time); legacy host-GUID credentials accepted ONLY in keyless
            // mode. Rejections persist the auth-mode telemetry (LastHttpAuthMode,
            // LastHttpUploadStatus=401, AuthMismatchDetected) so the WIN-TITA-SERVER
            // failure mode (WS accepts the GUID, HTTP 401s) is visible in the UI and
            // MCP health alerts. Never log token/key VALUES.
            var auth = await agentAuth.AuthenticateUploadAsync(db, http, host, ct);
            if (!auth.Authorized)
            {
                await PersistAuthDiagnosticAsync(db, ct);
                return Results.Json(
                    new
                    {
                        message = "Unauthorized: stale or invalid node token. Rotate the per-host token (Admin → host → Auth → Rotate Token) or re-adopt the host."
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

        // --- Agent per-chunk SBOM upload (unified agent auth, UploadThrottle-guarded) ---
        // Multipart/form-data: 'metadata' JSON part + optional gzipped 'sbom' part
        // (required when status == Completed). Each chunk persists IMMEDIATELY as it
        // finishes, so a crash/timeout in chunk N never discards chunks 1..N-1. When
        // the agent marks the run finalized, the deterministic CycloneDX merger
        // combines the latest successful chunk payloads into HostSbom.
        app.MapPost("/api/v1/agents/{hostId:guid}/sbom/chunks", async (
            HttpContext http,
            Guid hostId,
            ControlPlaneDbContext db,
            IOptions<SecurityAuditOptions> options,
            AgentAuthenticationService agentAuth,
            CancellationToken ct) =>
        {
            var host = await db.Hosts.FirstOrDefaultAsync(h => h.Id == hostId, ct);
            if (host is null)
            {
                return Results.NotFound(new { message = $"Host '{hostId}' not found." });
            }

            var auth = await agentAuth.AuthenticateUploadAsync(db, http, host, ct);
            if (!auth.Authorized)
            {
                await PersistAuthDiagnosticAsync(db, ct);
                return Results.Json(
                    new { message = "Unauthorized: stale or invalid node token. Rotate the per-host token or re-adopt the host." },
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            if (!await UploadThrottle.WaitAsync(UploadThrottleWait, ct))
            {
                return Results.Json(
                    new { message = "Too many concurrent SBOM chunk uploads in progress; retry shortly." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            try
            {
                var maxCompressed = Math.Max(1024, options.Value.MaxSbomUploadBytes);
                var maxUncompressed = Math.Max(maxCompressed, options.Value.MaxSbomUncompressedBytes);

                // Guard the body size BEFORE ASP.NET Core buffers the multipart
                // form (whose default MultipartBodyLengthLimit is 128 MiB): a
                // chunk upload can never legitimately exceed MaxSbomUploadBytes
                // compressed + a small multipart-overhead slack, so reject
                // oversized requests up front instead of materializing them.
                var maxCompressedForGuard = Math.Max(1024, options.Value.MaxSbomUploadBytes);
                var multipartSlack = 64 * 1024; // metadata part + boundaries + headers
                if (http.Request.ContentLength is { } declaredLength &&
                    declaredLength > maxCompressedForGuard + multipartSlack)
                {
                    return Results.Json(
                        new { message = $"SBOM chunk upload exceeds the {maxCompressedForGuard} byte compressed cap." },
                        statusCode: StatusCodes.Status413PayloadTooLarge);
                }

                IFormCollection form;
                try
                {
                    form = await http.Request.ReadFormAsync(ct);
                }
                catch (InvalidDataException)
                {
                    return Results.Json(
                        new { message = $"SBOM chunk upload exceeds the server request-size limit." },
                        statusCode: StatusCodes.Status413PayloadTooLarge);
                }

                // The metadata part arrives as a plain form field; tolerate a
                // file-shaped 'metadata' part as well (some HTTP clients / older
                // agents send it with a filename, which lands in form.Files).
                string metadataJson;
                if (!string.IsNullOrWhiteSpace(form["metadata"]))
                {
                    metadataJson = form["metadata"].ToString();
                }
                else
                {
                    var metadataFile = form.Files
                        .FirstOrDefault(f => string.Equals(f.Name, "metadata", StringComparison.OrdinalIgnoreCase));
                    metadataJson = metadataFile is null ? string.Empty : await ReadFormFileTextAsync(metadataFile, ct);
                }
                if (string.IsNullOrWhiteSpace(metadataJson) || metadataJson.Length > 64 * 1024)
                {
                    return Results.BadRequest(new { message = "Missing or oversized 'metadata' JSON part." });
                }

                SbomChunkUploadMetadata? metadata;
                try
                {
                    metadata = JsonSerializer.Deserialize<SbomChunkUploadMetadata>(metadataJson, ChunkMetadataJsonOptions);
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { message = "'metadata' part is not valid JSON." });
                }

                // Finalize-only reports (the chunked runner's post-drain run-complete
                // signal) carry NO chunkId and NO status — they are a pure
                // merge/rollup trigger for the run. Chunk uploads require both.
                var isFinalizeOnly = metadata is not null &&
                                     metadata.Finalize == true &&
                                     string.IsNullOrWhiteSpace(metadata.ChunkId);

                if (metadata is null ||
                    (!isFinalizeOnly && (string.IsNullOrWhiteSpace(metadata.ChunkId) || metadata.ChunkId.Length > 128)) ||
                    (!isFinalizeOnly && (metadata.Status is null || !SbomChunkStatuses.All.Contains(metadata.Status, StringComparer.Ordinal))))
                {
                    return Results.BadRequest(new { message = "'metadata' part is missing required fields or carries an unknown status." });
                }

                var runId = metadata.RunId ?? host.Agent.LastSbomRunId ?? Guid.Empty;
                if (runId == Guid.Empty)
                {
                    runId = Guid.NewGuid();
                }

                var now = DateTimeOffset.UtcNow;
                var rootPath = (metadata.RootPath ?? string.Empty).Length > 512
                    ? (metadata.RootPath ?? string.Empty)[..512]
                    : metadata.RootPath ?? string.Empty;

                // --- Optional gzipped CycloneDX payload (required when Completed) ---
                byte[]? gzip = null;
                int componentCount = 0;
                long uncompressedBytes = 0;
                var sbomPart = form.Files.FirstOrDefault(f => string.Equals(f.Name, "sbom", StringComparison.OrdinalIgnoreCase));
                if (sbomPart is not null && sbomPart.Length > 0)
                {
                    if (sbomPart.Length > maxCompressed)
                    {
                        return Results.Json(
                            new { message = $"SBOM chunk payload exceeds the {maxCompressed} byte compressed cap." },
                            statusCode: StatusCodes.Status413PayloadTooLarge);
                    }

                    using var ms = new MemoryStream((int)sbomPart.Length);
                    await sbomPart.CopyToAsync(ms, ct);
                    gzip = ms.ToArray();

                    if (gzip.Length < 2 || gzip[0] != 0x1f || gzip[1] != 0x8b)
                    {
                        return Results.BadRequest(new { message = NotGzipMessage });
                    }

                    try
                    {
                        (componentCount, uncompressedBytes) = DecompressValidateAndCount(gzip, maxUncompressed);
                    }
                    catch (InvalidDataException ex)
                    {
                        return Results.BadRequest(new { message = ex.Message });
                    }
                }
                else if (string.Equals(metadata.Status, SbomChunkStatuses.Completed, StringComparison.Ordinal))
                {
                    return Results.BadRequest(new
                    {
                        message = "Chunk status 'Completed' requires the gzipped 'sbom' part."
                    });
                }

                if (isFinalizeOnly)
                {
                    // --- Finalize-only report (post-drain run-complete signal) ---
                    // No chunk row to upsert: refresh the liveness telemetry (keeps
                    // the PR #36 reaper happy), then deterministically merge the
                    // run's latest successful chunk payloads and roll up the
                    // overall status. The chunked agent sends this EXACTLY ONCE per
                    // run, after every chunk upload has been attempted — so the
                    // merge can never run before all chunk payloads are persisted
                    // (the premature-finalize review issue). Duplicate reports
                    // (retry after a lost response) re-merge idempotently.
                    host.Agent.LastSbomCollectAttemptAt = now;
                    host.Agent.LastSbomRunId = runId;
                    host.Agent.LastHttpUploadStatus = 200;
                    host.Agent.LastHttpUploadAt = now;
                    host.Agent.LastHttpUploadError = null;
                    await db.SaveChangesAsync(ct);

                    var finalizeOutcome = await FinalizeChunkRunAsync(
                        host, db, runId, metadata.ExpectedChunks, metadata.ErrorSummary, options.Value, ct);
                    ApplyFinalizeOutcome(host, finalizeOutcome, now);
                    await db.SaveChangesAsync(ct);

                    return Results.Ok(new SbomChunkUploadAcceptedResponse(
                        Received: true,
                        ChunkId: string.Empty,
                        RunId: runId,
                        OverallStatus: finalizeOutcome.OverallStatus,
                        Merged: finalizeOutcome.Merged,
                        PackageCount: null));
                }

                // --- Chunk upload: persist under the per-host lock ---
                // The row lookup, supersede sweep, IsLatestForChunk mark, host
                // telemetry staging, AND SaveChangesAsync all run under the same
                // per-host lock (review #2): releasing it before the save let two
                // concurrent uploads for one (HostId, ChunkId) read the same old
                // latest row and persist duplicate IsLatestForChunk = true rows.
                // The finalize/merge pass below re-acquires the lock AFTER this
                // release (sequential, never nested — no self-deadlock).
                await PersistChunkUploadLockedAsync(db, host, runId, metadata, rootPath, gzip, componentCount, uncompressedBytes, now, ct);

                // --- Finalize trigger (legacy/intermediate-agent safety net) ---
                // Current agents never tag chunk uploads with finalize=true; the
                // post-drain finalize-only report above is the merge trigger. If a
                // finalize=true DOES arrive on a chunk upload, merge only when the
                // run has reported every expected chunk (or none were declared) —
                // an early finalize under chunk concurrency > 1 must never merge
                // before the slow chunks' payloads land (review #1).
                string? overallStatus = null;
                var merged = false;
                if (metadata.Finalize == true)
                {
                    var rowCountForRun = await db.HostSbomChunks
                        .AsNoTracking()
                        .CountAsync(c => c.HostId == hostId && c.RunId == runId, ct);

                    if (ShouldMergeOnChunkFinalize(metadata.ExpectedChunks, rowCountForRun))
                    {
                        var finalizeOutcome = await FinalizeChunkRunAsync(host, db, runId, metadata.ExpectedChunks, null, options.Value, ct);
                        ApplyFinalizeOutcome(host, finalizeOutcome, now);
                        overallStatus = finalizeOutcome.OverallStatus;
                        merged = finalizeOutcome.Merged;
                        await db.SaveChangesAsync(ct);
                    }
                }

                return Results.Ok(new SbomChunkUploadAcceptedResponse(
                    Received: true,
                    ChunkId: metadata.ChunkId!,
                    RunId: runId,
                    OverallStatus: overallStatus,
                    Merged: merged,
                    PackageCount: gzip is not null ? componentCount : null));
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

        // --- Viewer: per-chunk telemetry for one host's latest (or requested) run ---
        viewerGroup.MapGet("/sboms/{hostId:guid}/chunks", async (
            Guid hostId,
            Guid? runId,
            ControlPlaneDbContext db,
            CancellationToken ct) =>
        {
            var host = await db.Hosts
                .AsNoTracking()
                .Where(h => h.Id == hostId)
                .Select(h => new { h.Id, h.Hostname, h.Agent.LastSbomRunId, h.Agent.LastSbomOverallStatus, h.Agent.DefenderTempExclusionStatus })
                .FirstOrDefaultAsync(ct);

            if (host is null)
            {
                return Results.NotFound(new { message = $"Host '{hostId}' not found." });
            }

            // Resolve the target run: explicit ?runId= wins, then the stamped
            // LastSbomRunId, then the most recent run present in the chunk table.
            Guid? targetRunId = runId;
            if (targetRunId is null)
            {
                targetRunId = host.LastSbomRunId;
            }

            if (targetRunId is null)
            {
                targetRunId = await db.HostSbomChunks
                    .AsNoTracking()
                    .Where(c => c.HostId == hostId)
                    .OrderByDescending(c => c.CompletedAt ?? c.StartedAt ?? DateTimeOffset.MinValue)
                    .Select(c => (Guid?)c.RunId)
                    .FirstOrDefaultAsync(ct);
            }

            var query = db.HostSbomChunks.AsNoTracking().Where(c => c.HostId == hostId);
            if (targetRunId is not null)
            {
                var filteredRun = targetRunId.Value;
                query = query.Where(c => c.RunId == filteredRun);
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
                    c.IsLatestForChunk,
                    c.DefenderExclusionStatus
                })
                .ToListAsync(ct);

            var completed = chunks.Count(c => string.Equals(c.Status, SbomChunkStatuses.Completed, StringComparison.Ordinal));
            var failed = chunks.Count(c =>
                string.Equals(c.Status, SbomChunkStatuses.Failed, StringComparison.Ordinal) ||
                string.Equals(c.Status, SbomChunkStatuses.TimedOut, StringComparison.Ordinal));

            var dtos = chunks.Select(c => new HostSbomChunkDto(
                Id: c.Id,
                ChunkId: c.ChunkId,
                RootPath: c.RootPath,
                Status: c.Status,
                StartedAt: c.StartedAt,
                CompletedAt: c.CompletedAt,
                DurationMs: c.DurationMs,
                CompressedBytes: c.CompressedBytes,
                UncompressedBytes: c.UncompressedBytes,
                ComponentCount: c.ComponentCount,
                SkippedPathsCount: c.SkippedPathsCount,
                WarningCount: c.WarningCount,
                SampleWarnings: DeserializeSampleWarnings(c.SampleWarningsJson),
                ErrorSummary: c.ErrorSummary,
                SyftVersion: c.SyftVersion,
                IsLatestForChunk: c.IsLatestForChunk,
                DefenderExclusionStatus: c.DefenderExclusionStatus,
                RunId: c.RunId)).ToList();

            return Results.Ok(new HostSbomChunksDto(
                HostId: host.Id,
                Hostname: host.Hostname,
                RunId: targetRunId,
                OverallStatus: host.LastSbomOverallStatus ?? ComputeOverallStatus(completed, failed, chunks.Count),
                ChunksCompleted: completed,
                ChunksFailed: failed,
                ChunksTotal: chunks.Count,
                DefenderTempExclusionStatus: host.DefenderTempExclusionStatus,
                Chunks: dtos));
        });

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
                    h.Agent.LastSbomDynamicExcludesJson,
                    h.Agent.LastSbomRunId,
                    h.Agent.LastSbomOverallStatus,
                    h.Agent.LastWsAuthMode,
                    h.Agent.LastHttpAuthMode,
                    h.Agent.AuthMismatchDetected,
                    h.Agent.LastHttpUploadStatus,
                    h.Agent.DefenderTempExclusionStatus,
                    h.Agent.LastOsInventoryAt,
                    h.Agent.LastOsInventoryCount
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

            // Chunk rollups for each host's CURRENT run (metadata only — never
            // select ContentGzip blobs into the list projection).
            var chunkRollups = await db.HostSbomChunks
                .AsNoTracking()
                .Where(c => hostIds.Contains(c.HostId))
                .Select(c => new
                {
                    c.HostId,
                    c.RunId,
                    c.Status,
                    c.SkippedPathsCount,
                    c.WarningCount
                })
                .ToListAsync(ct);

            var inventories = await db.HostOsInventories
                .AsNoTracking()
                .Where(i => hostIds.Contains(i.HostId))
                .Select(i => new { i.HostId, i.CollectedAt, i.PackageCount })
                .ToListAsync(ct);

            var sbomByHost = sboms.ToDictionary(s => s.HostId);
            var inventoryByHost = inventories.ToDictionary(i => i.HostId);

            var dtos = hosts
                .Select(h =>
                {
                    var hasAuthError = IsAuthErrorStatus(h.LastSbomCollectStatus, h.LastSbomCollectError);
                    var defaultExcludes = SbomDefaultExcludes.ForOsFamily(h.OsFamily);
                    var dynamicExcludes = SbomExcludePatternValidator.DeserializePatterns(h.LastSbomDynamicExcludesJson);
                    var customExcludes = SbomExcludePatternValidator.DeserializePatterns(h.SbomExcludePatternsJson);

                    var runChunks = chunkRollups
                        .Where(c => c.HostId == h.Id && (h.LastSbomRunId == null || c.RunId == h.LastSbomRunId))
                        .ToList();
                    var chunksCompleted = runChunks.Count(c => string.Equals(c.Status, SbomChunkStatuses.Completed, StringComparison.Ordinal));
                    var chunksFailed = runChunks.Count(c =>
                        string.Equals(c.Status, SbomChunkStatuses.Failed, StringComparison.Ordinal) ||
                        string.Equals(c.Status, SbomChunkStatuses.TimedOut, StringComparison.Ordinal));

                    inventoryByHost.TryGetValue(h.Id, out var inventory);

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
                            HasAuthError: hasAuthError,
                            OverallStatus: h.LastSbomOverallStatus,
                            ChunksCompleted: chunksCompleted,
                            ChunksFailed: chunksFailed,
                            ChunksTotal: runChunks.Count,
                            SkippedPathsTotal: runChunks.Sum(c => c.SkippedPathsCount),
                            WarningsTotal: runChunks.Sum(c => c.WarningCount),
                            WsAuthMode: h.LastWsAuthMode,
                            HttpAuthMode: h.LastHttpAuthMode,
                            AuthMismatchDetected: h.AuthMismatchDetected,
                            LastHttpUploadStatus: h.LastHttpUploadStatus,
                            DefenderTempExclusionStatus: h.DefenderTempExclusionStatus,
                            LastOsInventoryAt: inventory?.CollectedAt,
                            OsInventoryPackageCount: inventory?.PackageCount ?? h.LastOsInventoryCount)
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
                            HasAuthError: hasAuthError,
                            OverallStatus: h.LastSbomOverallStatus,
                            ChunksCompleted: chunksCompleted,
                            ChunksFailed: chunksFailed,
                            ChunksTotal: runChunks.Count,
                            SkippedPathsTotal: runChunks.Sum(c => c.SkippedPathsCount),
                            WarningsTotal: runChunks.Sum(c => c.WarningCount),
                            WsAuthMode: h.LastWsAuthMode,
                            HttpAuthMode: h.LastHttpAuthMode,
                            AuthMismatchDetected: h.AuthMismatchDetected,
                            LastHttpUploadStatus: h.LastHttpUploadStatus,
                            DefenderTempExclusionStatus: h.DefenderTempExclusionStatus,
                            LastOsInventoryAt: inventory?.CollectedAt,
                            OsInventoryPackageCount: inventory?.PackageCount ?? h.LastOsInventoryCount);
                })
                .ToList();

            return Results.Ok(new HostSbomListDto(dtos));
        });

        // --- Operator: on-demand collection ---
        var operatorGroup = app.MapGroup("/api/v1/security")
            .RequireAuthorization(AuthConstants.RequireOperator);

        operatorGroup.MapPost("/sboms/{hostId:guid}/collect", async (
            Guid hostId,
            CollectSbomRequest? request,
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

            if (request?.PerChunkTimeoutMinutes is { } timeoutOverride && timeoutOverride < 0)
            {
                return Results.BadRequest(new { message = "perChunkTimeoutMinutes must be 0 (unlimited) or a positive integer." });
            }

            // Optional per-dispatch overrides: targeted chunk retries
            // ({ chunkIds, roots }), timeout/concurrency tweaks, user-dir split,
            // and the Tier 1 inventory toggle. Omitted body = legacy full collect.
            SbomCollectOptions? collectOptions = request is null
                ? null
                : new SbomCollectOptions
                {
                    Roots = request.Roots,
                    ChunkIds = request.ChunkIds,
                    PerChunkTimeoutMinutes = request.PerChunkTimeoutMinutes,
                    ChunkConcurrency = request.ChunkConcurrency is int cc && cc >= 1 ? cc : null,
                    SplitUserDirs = request.SplitUserDirs,
                    IncludeTier1Inventory = request.IncludeTier1Inventory,
                };

            // Dispatch the agent-side syft collector via the shared dispatcher; it
            // records the attempt ('Collecting' -> 'Succeeded'/'Failed') so the Host
            // SBOMs panel surfaces progress and diagnostics instead of a silent
            // fire-and-forget. Chunked uploads land on POST /api/v1/agents/{hostId}/sbom/chunks
            // (legacy monolithic uploads still use POST /api/v1/agents/{hostId}/sbom)
            // and are scanned centrally on the next host scan (or a follow-up 'sbom' run).
            var dispatched = sbomDispatcher.TryDispatch(host.Id, host.Hostname, "on_demand", collectOptions);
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

    // ------------------------------------------------------------------
    // Chunked SBOM ingestion helpers (POST /api/v1/agents/{hostId}/sbom/chunks)
    // ------------------------------------------------------------------

    /// <summary>
    /// Per-host merge serialization: CycloneDxMerger runs are sequential per
    /// hostId (plan invariant) so two concurrent finalize uploads can never
    /// interleave writes to HostSbom.ContentGzip. Bounded set of locks (one per
    /// host that ever finalized a run); released semaphores are never removed to
    /// avoid lock-identity races.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> MergeLocks = new();

    /// <summary>Persist the staged auth-mode telemetry after a rejected upload (best effort).</summary>
    internal static async Task PersistAuthDiagnosticAsync(ControlPlaneDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (Exception)
        {
            // Diagnostics-only: a failed diagnostic write must never mask the 401.
        }
    }

    /// <summary>
    /// Finalizes a chunked run: merges every latest successful chunk payload for
    /// the host (across runs, so a chunk that failed in THIS run can still be
    /// filled from an earlier successful one — no re-scan needed) into
    /// HostSbom.ContentGzip, then computes the overall rollup.
    /// </summary>
    /// <summary>
    /// Persists one chunk-upload's database work — row lookup, field staging, the
    /// IsLatestForChunk supersede sweep, host telemetry staging, and
    /// SaveChangesAsync — ENTIRELY under the per-host lock (review #2). Releasing
    /// the lock before the save allowed two concurrent uploads for one
    /// (HostId, ChunkId) to read the same old latest row and persist duplicate
    /// IsLatestForChunk = true rows. The finalize/merge pass re-acquires the same
    /// lock AFTER this method returns (sequential, never nested).
    /// </summary>
    internal static async Task PersistChunkUploadLockedAsync(
        ControlPlaneDbContext db,
        HostEntity host,
        Guid runId,
        SbomChunkUploadMetadata metadata,
        string rootPath,
        byte[]? gzip,
        int componentCount,
        long uncompressedBytes,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var hostId = host.Id;
        var chunkId = metadata.ChunkId!;

        var persistLock = MergeLocks.GetOrAdd(hostId, _ => new SemaphoreSlim(1, 1));
        await persistLock.WaitAsync(ct);
        try
        {
            // --- Upsert the chunk row for (HostId, RunId, ChunkId) ---
            var chunk = await db.HostSbomChunks.FirstOrDefaultAsync(
                c => c.HostId == hostId && c.RunId == runId && c.ChunkId == chunkId, ct);
            var isNewChunk = chunk is null;
            chunk ??= new HostSbomChunk { HostId = hostId, RunId = runId, ChunkId = chunkId };

            chunk.RootPath = rootPath;
            chunk.Status = metadata.Status!;
            // Normalize agent-supplied timestamps to UTC before persisting:
            // PostgreSQL 'timestamp with time zone' rejects non-zero
            // DateTimeOffset offsets (Npgsql throws ArgumentException "only
            // offset 0 (UTC) is supported"), which 500'd every chunk upload
            // from agents whose host clock ran on a local zone (e.g. -05:00 /
            // -08:00 Windows machines). ToUniversalTime() is portable on
            // SQLite as well, so both providers store the same UTC instant.
            chunk.StartedAt = metadata.StartedAt?.ToUniversalTime();
            chunk.CompletedAt = metadata.CompletedAt?.ToUniversalTime();
            chunk.DurationMs = Math.Max(0, metadata.DurationMs);
            chunk.CompressedBytes = gzip?.Length ?? Math.Max(0, metadata.CompressedBytes);
            chunk.UncompressedBytes = gzip is not null ? uncompressedBytes : Math.Max(0, metadata.UncompressedBytes);
            chunk.ComponentCount = Math.Max(0, metadata.ComponentCount is > 0 ? metadata.ComponentCount.Value : componentCount);
            chunk.SkippedPathsCount = Math.Max(0, metadata.SkippedPathsCount);
            chunk.WarningCount = Math.Max(0, metadata.WarningCount);
            chunk.SampleWarningsJson = SerializeSampleWarnings(metadata.SampleWarnings);
            chunk.ErrorSummary = TruncateText(metadata.ErrorSummary, 512);
            chunk.SyftVersion = TruncateText(metadata.SyftVersion, 64);
            chunk.DynamicExcludesJson = NormalizeDynamicExcludes(metadata.DynamicExcludes);
            chunk.DefenderExclusionStatus = NormalizeDefenderStatus(metadata.DefenderExclusionStatus);

            if (gzip is not null)
            {
                chunk.ContentGzip = gzip;
                chunk.Sha256 = Convert.ToHexString(SHA256.HashData(gzip)).ToLowerInvariant();
            }

            var markLatest = string.Equals(metadata.Status, SbomChunkStatuses.Completed, StringComparison.Ordinal) && gzip is not null;
            if (markLatest)
            {
                // Exactly one completed row per (HostId, ChunkId) participates in
                // merges. The sweep runs INSIDE this lock AND the save below is
                // inside the same lock, so the mark is atomic with respect to
                // every other writer for this host.
                var superseded = await db.HostSbomChunks
                    .Where(c => c.HostId == hostId && c.ChunkId == chunkId && c.Id != chunk.Id && c.IsLatestForChunk)
                    .ToListAsync(ct);
                foreach (var old in superseded)
                {
                    old.IsLatestForChunk = false;
                }

                chunk.IsLatestForChunk = true;
            }

            if (isNewChunk)
            {
                db.HostSbomChunks.Add(chunk);
            }

            // --- Host-level telemetry (keeps the PR #36 reaper happy during
            // long multi-chunk runs: every chunk upload refreshes the liveness stamp) ---
            host.Agent.LastSbomCollectAttemptAt = now;
            host.Agent.LastSbomRunId = runId;
            host.Agent.LastHttpUploadStatus = 200;
            host.Agent.LastHttpUploadAt = now;
            host.Agent.LastHttpUploadError = null;
            if (!string.IsNullOrWhiteSpace(chunk.DefenderExclusionStatus))
            {
                host.Agent.DefenderTempExclusionStatus = chunk.DefenderExclusionStatus;
            }

            if (metadata.DynamicExcludes is { Count: > 0 } &&
                SbomExcludePatternValidator.SerializePatterns(
                    SbomExcludePatternValidator.Validate(metadata.DynamicExcludes).Normalized) is { } serializedDynamic &&
                serializedDynamic.Length <= 4096)
            {
                host.Agent.LastSbomDynamicExcludesJson = serializedDynamic;
            }

            await db.SaveChangesAsync(ct);
        }
        finally
        {
            persistLock.Release();
        }
    }

    /// <summary>
    /// Deferred-finalize safety net (review #1): a finalize=true arriving on a
    /// CHUNK upload may only merge when the run has reported every expected chunk
    /// (or declared none). Under per-host chunk concurrency > 1 the last-planned
    /// chunk can finish before earlier slow chunks, so an unconditional merge on
    /// the chunk's finalize flag would persist a premature Partial rollup and
    /// leave the slow chunks' payloads unmerged. Current agents never tag chunk
    /// uploads — the post-drain finalize-only report is the merge trigger.
    /// </summary>
    internal static bool ShouldMergeOnChunkFinalize(int? expectedChunks, int rowCountForRun) =>
        expectedChunks is null or <= 0 || rowCountForRun >= expectedChunks.Value;

    /// <summary>Outcome of a run-finalize pass (merge + rollup + error mapping).</summary>
    internal sealed record ChunkRunFinalizeOutcome(
        string OverallStatus,
        bool Merged,
        string? ErrorSummary,
        string? SyftVersion);

    /// <summary>
    /// Finalizes one chunked run: merges the latest successful chunk payloads into
    /// HostSbom and maps the rollup + errors. <paramref name="agentErrorSummary"/>
    /// is the finalize-only report's optional agent-side summary — used when the
    /// merge produced no error of its own (e.g. every chunk upload was lost and
    /// zero payloads exist).
    /// </summary>
    internal static async Task<ChunkRunFinalizeOutcome> FinalizeChunkRunAsync(
        HostEntity host,
        ControlPlaneDbContext db,
        Guid runId,
        int? expectedChunks,
        string? agentErrorSummary,
        SecurityAuditOptions options,
        CancellationToken ct)
    {
        var mergeOutcome = await MergeRunChunksAsync(host, db, runId, expectedChunks, options, ct);

        var error = mergeOutcome.ErrorSummary;
        if (!mergeOutcome.Merged && string.IsNullOrWhiteSpace(error) && !string.IsNullOrWhiteSpace(agentErrorSummary))
        {
            error = agentErrorSummary;
        }

        return new ChunkRunFinalizeOutcome(mergeOutcome.OverallStatus, mergeOutcome.Merged, error, mergeOutcome.SyftVersion);
    }

    /// <summary>
    /// Maps a finalize outcome onto Host.Agent status fields. A finalize MERGE
    /// failure (merged payload over the cap, corrupt chunk JSON, lost uploads)
    /// surfaces as a FAILED collection with the error preserved — never silently
    /// as 'Succeeded' with the error cleared. LastSbomUploadedAt tracks the
    /// STORED SBOM: stamped only when the merge actually replaced
    /// HostSbom.ContentGzip.
    /// </summary>
    internal static void ApplyFinalizeOutcome(HostEntity host, ChunkRunFinalizeOutcome outcome, DateTimeOffset now)
    {
        host.Agent.LastSbomOverallStatus = outcome.OverallStatus;

        var finalizeFailed = outcome.OverallStatus == SbomOverallStatuses.Failed || !string.IsNullOrWhiteSpace(outcome.ErrorSummary);
        host.Agent.LastSbomCollectStatus = finalizeFailed
            ? SbomCollectStatuses.Failed
            : SbomCollectStatuses.Succeeded;
        host.Agent.LastSbomCollectError = finalizeFailed
            ? TruncateText(outcome.ErrorSummary ?? $"SBOM collection rollup marked '{outcome.OverallStatus}'.", 512)
            : null;

        if (outcome.Merged)
        {
            host.Agent.LastSbomUploadedAt = now;
        }

        if (outcome.SyftVersion is not null)
        {
            host.Agent.SyftVersion = outcome.SyftVersion;
        }
    }

    internal static async Task<ChunkMergeOutcome> MergeRunChunksAsync(
        HostEntity host,
        ControlPlaneDbContext db,
        Guid runId,
        int? expectedChunks,
        SecurityAuditOptions options,
        CancellationToken ct)
    {
        var mergeLock = MergeLocks.GetOrAdd(host.Id, _ => new SemaphoreSlim(1, 1));
        await mergeLock.WaitAsync(ct);
        try
        {
            // Current-run rollup (metadata only — no blobs).
            var runRows = await db.HostSbomChunks
                .AsNoTracking()
                .Where(c => c.HostId == host.Id && c.RunId == runId)
                .Select(c => new { c.ChunkId, c.Status, c.SyftVersion })
                .ToListAsync(ct);

            var completed = runRows.Count(r => string.Equals(r.Status, SbomChunkStatuses.Completed, StringComparison.Ordinal));
            var failed = runRows.Count(r =>
                string.Equals(r.Status, SbomChunkStatuses.Failed, StringComparison.Ordinal) ||
                string.Equals(r.Status, SbomChunkStatuses.TimedOut, StringComparison.Ordinal));
            var total = Math.Max(expectedChunks ?? 0, runRows.Count);
            var overallStatus = ComputeOverallStatus(completed, failed, total);

            var syftVersion = runRows.Select(r => r.SyftVersion).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

            // Latest successful payload per chunk (IsLatestForChunk marks exactly
            // one completed row per (HostId, ChunkId)); sorted by ChunkId for a
            // deterministic merge. ONLY the bounded chunk IDs + syft version are
            // loaded here — each gzip blob is fetched one-at-a-time during the
            // merge pass so peak memory stays ~1 chunk payload + the deduped
            // component set instead of N x MaxSbomUploadBytes on a 2Gi pod.
            var latestChunkIds = await db.HostSbomChunks
                .AsNoTracking()
                .Where(c => c.HostId == host.Id &&
                            c.IsLatestForChunk &&
                            c.Status == SbomChunkStatuses.Completed &&
                            c.ContentGzip != null)
                .OrderBy(c => c.ChunkId)
                .Select(c => new { c.Id, c.ChunkId, c.SyftVersion })
                .ToListAsync(ct);

            var merged = false;
            string? errorSummary = null;

            if (latestChunkIds.Count > 0 && overallStatus != SbomOverallStatuses.Failed)
            {
                try
                {
                    var maxMergedUncompressed = Math.Max(1024, options.MaxMergedSbomUncompressedBytes);
                    var result = await CycloneDxMerger.MergeStreamedAsync(
                        new CycloneDxMerger.MergeChunkSource(
                            async (chunkId, fetchCt) =>
                            {
                                var entry = latestChunkIds.First(c => c.ChunkId == chunkId);
                                var blob = await db.HostSbomChunks
                                    .AsNoTracking()
                                    .Where(c => c.Id == entry.Id)
                                    .Select(c => c.ContentGzip)
                                    .FirstOrDefaultAsync(fetchCt);
                                return blob ?? Array.Empty<byte>();
                            },
                            latestChunkIds.Select(c => c.ChunkId).ToList()),
                        new CycloneDxMerger.MergeOptions(
                            MaxUncompressedBytes: maxMergedUncompressed,
                            RunId: runId,
                            ChunksCompleted: completed,
                            ChunksTotal: total,
                            OverallStatus: overallStatus,
                            SyftVersion: syftVersion ?? latestChunkIds.Select(c => c.SyftVersion).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)),
                            Timestamp: DateTimeOffset.UtcNow));

                    if (result.ContentGzip.Length > Math.Max(1024, options.MaxMergedSbomUploadBytes))
                    {
                        errorSummary = $"Merged SBOM ({result.ContentGzip.Length} bytes compressed) exceeds the {options.MaxMergedSbomUploadBytes} byte merged cap; stored SBOM left unchanged.";
                    }
                    else
                    {
                        var sbom = await db.HostSboms.FirstOrDefaultAsync(s => s.HostId == host.Id, ct);
                        if (sbom is null)
                        {
                            sbom = new HostSbom { HostId = host.Id };
                            db.HostSboms.Add(sbom);
                        }

                        sbom.Format = "cyclonedx-json";
                        sbom.Generator = syftVersion;
                        sbom.ContentGzip = result.ContentGzip;
                        sbom.UncompressedBytes = result.UncompressedBytes;
                        sbom.PackageCount = result.ComponentCount;
                        sbom.Sha256 = Convert.ToHexString(SHA256.HashData(result.ContentGzip)).ToLowerInvariant();
                        sbom.UploadedAt = DateTimeOffset.UtcNow;
                        merged = true;
                    }
                }
                catch (InvalidDataException ex)
                {
                    // A corrupt/oversized chunk payload never corrupts the stored
                    // SBOM: the merge is skipped and the per-chunk rows stay for retry.
                    errorSummary = TruncateText(ex.Message, 512);
                }
            }

            return new ChunkMergeOutcome(overallStatus, merged, errorSummary, syftVersion);
        }
        finally
        {
            mergeLock.Release();
        }
    }

    /// <summary>
    /// Overall rollup: Failed when no chunk completed, Completed when every
    /// expected chunk completed, Partial otherwise (>= 1 completed, >= 1 not).
    /// Pure function exposed for unit tests.
    /// </summary>
    internal static string ComputeOverallStatus(int completed, int failed, int total)
    {
        if (completed <= 0)
        {
            return SbomOverallStatuses.Failed;
        }

        return total > 0 && completed >= total && failed == 0
            ? SbomOverallStatuses.Completed
            : SbomOverallStatuses.Partial;
    }

    internal static string? TruncateText(string? value, int maxLength) =>
        string.IsNullOrEmpty(value) || value.Length <= maxLength ? value : value[..maxLength];

    /// <summary>
    /// Reads a (small, bounded) multipart file part into a string — used for the
    /// file-shaped 'metadata' fallback. Capped at 64 KiB to match the field path.
    /// </summary>
    private static async Task<string> ReadFormFileTextAsync(IFormFile file, CancellationToken ct)
    {
        const int cap = 64 * 1024;
        if (file.Length > cap)
        {
            return string.Empty;
        }

        using var ms = new MemoryStream((int)file.Length);
        await file.CopyToAsync(ms, ct);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>
    /// Bounds the warning sample to 20 unique truncated strings (plan invariant:
    /// 'Access is denied' / broken-symlink / OneDrive samples are persisted but
    /// capped) and serializes to the bounded JSON column.
    /// </summary>
    internal static string? SerializeSampleWarnings(IReadOnlyList<string>? warnings)
    {
        if (warnings is null || warnings.Count == 0)
        {
            return null;
        }

        var bounded = warnings
            .Where(w => !string.IsNullOrWhiteSpace(w))
            .Select(w => w.Length <= 256 ? w : w[..256])
            .Distinct(StringComparer.Ordinal)
            .Take(20)
            .ToList();

        return bounded.Count == 0 ? null : JsonSerializer.Serialize(bounded);
    }

    internal static IReadOnlyList<string>? DeserializeSampleWarnings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Re-validates agent-reported dynamic excludes through the shared validator
    /// (hand-edited/buggy agents must never persist invalid patterns) and bounds
    /// them to the 4096-char column.
    /// </summary>
    internal static string? NormalizeDynamicExcludes(IReadOnlyList<string>? dynamicExcludes)
    {
        if (dynamicExcludes is null || dynamicExcludes.Count == 0)
        {
            return null;
        }

        var (normalized, _) = SbomExcludePatternValidator.Validate(dynamicExcludes);
        var serialized = SbomExcludePatternValidator.SerializePatterns(normalized);
        if (serialized is null || serialized.Length <= 4096)
        {
            return serialized;
        }

        var trimmed = normalized.ToList();
        while (trimmed.Count > 0)
        {
            trimmed.RemoveAt(trimmed.Count - 1);
            serialized = SbomExcludePatternValidator.SerializePatterns(trimmed);
            if (serialized is null || serialized.Length <= 4096)
            {
                break;
            }
        }

        return serialized;
    }

    internal static string? NormalizeDefenderStatus(string? status) =>
        status switch
        {
            "Present" or "Absent" or "Unknown" or "NotApplicable" => status,
            _ => null,
        };
}

/// <summary>
/// Chunk lifecycle states reported by the agent on per-chunk uploads.
/// </summary>
public static class SbomChunkStatuses
{
    public const string Pending = "Pending";
    public const string Running = "Running";
    public const string Completed = "Completed";
    public const string Partial = "Partial";
    public const string TimedOut = "TimedOut";
    public const string Failed = "Failed";
    public const string Skipped = "Skipped";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Pending, Running, Completed, Partial, TimedOut, Failed, Skipped,
    };
}

/// <summary>
/// The 'metadata' multipart part of POST /api/v1/agents/{hostId}/sbom/chunks
/// (camelCase JSON from the Go agent; unknown fields ignored).
///
/// Two shapes:
///  - CHUNK UPLOAD: ChunkId + Status required (plus the optional gzipped 'sbom'
///    part when Status == Completed). finalize is always false on chunk uploads
///    from current agents.
///  - FINALIZE-ONLY REPORT (post-drain run-complete signal): ChunkId and Status
///    absent/empty with finalize=true — a pure merge/rollup trigger carrying
///    runId, expectedChunks, and an optional agent-side errorSummary.
/// </summary>
public sealed record SbomChunkUploadMetadata
{
    public Guid? RunId { get; init; }
    public string? ChunkId { get; init; }
    public string? RootPath { get; init; }
    public string? Status { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public long DurationMs { get; init; }
    public long CompressedBytes { get; init; }
    public long UncompressedBytes { get; init; }
    public int? ComponentCount { get; init; }
    public int SkippedPathsCount { get; init; }
    public int WarningCount { get; init; }
    public List<string>? SampleWarnings { get; init; }
    public string? ErrorSummary { get; init; }
    public string? SyftVersion { get; init; }
    public List<string>? DynamicExcludes { get; init; }
    public string? DefenderExclusionStatus { get; init; }
    public bool? Finalize { get; init; }
    public int? ExpectedChunks { get; init; }
}

/// <summary>Outcome of a chunk-run finalize/merge pass.</summary>
internal sealed record ChunkMergeOutcome(string OverallStatus, bool Merged, string? ErrorSummary, string? SyftVersion);