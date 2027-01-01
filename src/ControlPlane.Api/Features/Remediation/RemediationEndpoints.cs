using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Features.Remediation;

/// <summary>
/// Remediation script run endpoints:
///  - POST /api/v1/agents/{hostId}/script-runs/{runHostId}/logs
///      (agent node token, unified agent auth) receives the gzipped FULL
///      stdout.log/stderr.log artifacts and archives them (SeaweedFS S3 /
///      local disk PVC), backfilling the 64 KiB preview when missing.
///  - GET  /api/v1/security/remediations            (Viewer) paginated queue.
///  - GET  /api/v1/security/remediations/{runId}    (Viewer) full detail.
///  - GET  /api/v1/security/remediations/{runId}/hosts/{hostId}/logs/{stream}
///      (Viewer) full-log stream or .log.gz download.
///  - POST /api/v1/security/remediations            (Operator) stage a run.
///  - POST /api/v1/security/remediations/{runId}/approve
///      (Operator; Admin when runElevated) verify the SHA-256 digest + dispatch.
///  - POST /api/v1/security/remediations/{runId}/cancel   (Operator).
///  - POST /api/v1/security/remediations/{runId}/retry-failed (Operator).
/// </summary>
public static class RemediationEndpoints
{
    /// <summary>
    /// Bounds concurrent log-upload processing (each can hold up to
    /// MaxLogUploadBytes compressed + MaxLogUncompressedBytes inflated
    /// transiently) so a burst of agent uploads cannot exhaust pod memory —
    /// same pattern/concurrency as HostSbomEndpoints.UploadThrottle.
    /// </summary>
    internal const int UploadThrottleConcurrency = 2;

    private static readonly SemaphoreSlim UploadThrottle = new(UploadThrottleConcurrency, UploadThrottleConcurrency);
    private static readonly TimeSpan UploadThrottleWait = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Kestrel body-size ceiling for the multipart log upload (two streams at
    /// MaxLogUploadBytes each + multipart overhead). Applied per-endpoint via
    /// [RequestSizeLimit] so the global default (30 MB) never truncates a
    /// legitimate archive.
    /// </summary>
    internal const long LogUploadRequestSizeLimitBytes = 120L * 1024 * 1024;

    public static IEndpointRouteBuilder MapRemediationEndpoints(this IEndpointRouteBuilder app)
    {
        // --- Agent full-log upload (unified agent auth, outside the JWT group) ---
        app.MapPost("/api/v1/agents/{hostId:guid}/script-runs/{runHostId:guid}/logs", HandleAgentLogUpload);

        // --- Operator/Admin/Viewer REST endpoints (JWT + RBAC) ---
        var group = app.MapGroup("/api/v1/security/remediations")
            .RequireAuthorization(AuthConstants.RequireViewer);

        group.MapGet("", async (
            IRemediationScriptService service,
            string? status,
            string? osType,
            Guid? hostId,
            string? cveId,
            Guid? findingId,
            int? page,
            int? pageSize,
            CancellationToken ct) =>
        {
            var result = await service.ListRunsAsync(new ScriptRunListFilter
            {
                Status = status,
                OsType = osType,
                HostId = hostId,
                CveId = cveId,
                FindingId = findingId,
                Page = page ?? 1,
                PageSize = pageSize ?? 25,
            }, ct);
            return Results.Ok(result);
        });

        group.MapGet("/pending-count", async (IRemediationScriptService service, CancellationToken ct) =>
            Results.Ok(new { pendingApprovalCount = await service.GetPendingApprovalCountAsync(ct) }));

        group.MapGet("/{runId:guid}", async (Guid runId, IRemediationScriptService service, CancellationToken ct) =>
        {
            var run = await service.GetRunAsync(runId, ct);
            return run is null
                ? Results.NotFound(new { message = $"Script run '{runId}' not found." })
                : Results.Ok(run);
        });

        group.MapGet("/{runId:guid}/hosts/{hostId:guid}/logs/{stream}", async (
            Guid runId,
            Guid hostId,
            string stream,
            HttpContext http,
            ControlPlaneDbContext db,
            IScriptLogArchiveStore archiveStore,
            IOptions<RemediationOptions> options,
            CancellationToken ct) =>
        {
            if (stream is not ("stdout" or "stderr"))
            {
                return Results.BadRequest(new { message = "Stream must be 'stdout' or 'stderr'." });
            }

            var runHost = await db.ScriptRunHosts
                .AsNoTracking()
                .FirstOrDefaultAsync(h => h.ScriptRunId == runId && h.HostId == hostId, ct);
            if (runHost is null)
            {
                return Results.NotFound(new { message = $"Host '{hostId}' is not part of script run '{runId}'." });
            }

            // Per-stream resolution FIRST: a failed sibling stream must never
            // block a validly archived stream (a partial upload failure marks
            // the aggregate status Failed, but the archived stream stays
            // servable by its own key).
            var decision = ResolveLogDelivery(runHost, stream);
            if (decision.ConflictMessage is not null)
            {
                return Results.Conflict(new
                {
                    message = decision.ConflictMessage,
                    detail = runHost.LogArchiveError,
                });
            }

            if (decision.Key is null)
            {
                return Results.NotFound(new
                {
                    message = $"No archived {stream} log for this host (status: {runHost.LogArchiveStatus}).",
                });
            }

            Stream? archived;
            try
            {
                archived = await archiveStore.OpenAsync(decision.Key, ct);
            }
            catch
            {
                return Results.StatusCode(StatusCodes.Status502BadGateway);
            }

            if (archived is null)
            {
                return Results.NotFound(new { message = $"Archived {stream} log '{decision.Key}' was not found." });
            }

            var download = http.Request.Query["download"].ToString();
            var isDownload = !string.IsNullOrWhiteSpace(download) &&
                             !string.Equals(download, "false", StringComparison.OrdinalIgnoreCase);

            if (isDownload)
            {
                return Results.Stream(
                    archived,
                    "application/gzip",
                    fileDownloadName: $"{runHost.HostnameSnapshot}-{stream}.log.gz");
            }

            // Inline view: stream the DECOMPRESSED text with a gzip-bomb cap.
            var maxUncompressed = Math.Max(1024, options.Value.MaxLogUncompressedBytes);
            var decompressed = new CappedGzipReadStream(archived, maxUncompressed);
            return Results.Stream(
                decompressed,
                "text/plain; charset=utf-8",
                enableRangeProcessing: false);
        });

        var operatorGroup = app.MapGroup("/api/v1/security/remediations")
            .RequireAuthorization(AuthConstants.RequireOperator);

        operatorGroup.MapPost("", async (
            StageScriptRunRequest request,
            IRemediationScriptService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            try
            {
                var response = await service.StageRunAsync(request, ResolveActor(http), ct);
                return Results.Created($"/api/v1/security/remediations/{response.Run.Run.Id}", response);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        });

        operatorGroup.MapPost("/{runId:guid}/approve", async (
            Guid runId,
            ApproveScriptRunRequest request,
            IRemediationScriptService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            try
            {
                var callerIsAdmin = http.User.IsInRole(AuthConstants.RoleAdmin);
                var run = await service.ApproveRunAsync(
                    runId, request.ExpectedSha256, ResolveActor(http), callerIsAdmin, ct);
                return Results.Accepted($"/api/v1/security/remediations/{runId}", run);
            }
            catch (RemediationAuthorizationException ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (RemediationConflictException ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
        });

        operatorGroup.MapPost("/{runId:guid}/cancel", async (
            Guid runId,
            CancelScriptRunRequest? request,
            IRemediationScriptService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            try
            {
                var run = await service.CancelRunAsync(runId, request?.Reason, ResolveActor(http), ct);
                return Results.Ok(run);
            }
            catch (RemediationConflictException ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
        });

        operatorGroup.MapPost("/{runId:guid}/retry-failed", async (
            Guid runId,
            RetryScriptRunRequest? request,
            IRemediationScriptService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            try
            {
                var response = await service.StageRetryFailedHostsAsync(runId, request?.Title, ResolveActor(http), ct);
                return Results.Created($"/api/v1/security/remediations/{response.Run.Run.Id}", response);
            }
            catch (RemediationConflictException ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
        });

        return app;
    }

    // ------------------------------------------------------------------
    // Agent log upload
    // ------------------------------------------------------------------

    private static async Task<IResult> HandleAgentLogUpload(
        HttpContext http,
        Guid hostId,
        Guid runHostId,
        ControlPlaneDbContext db,
        AgentAuthenticationService agentAuth,
        IScriptLogArchiveStore archiveStore,
        IOptions<RemediationOptions> options,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        // Raise Kestrel's default 30 MB request-body ceiling for THIS endpoint
        // (two MaxLogUploadBytes streams + multipart overhead) before reading
        // the form. The per-request feature override is the minimal-API-safe
        // mechanism (RequestSizeLimitAttribute is MVC-only).
        var bodySizeFeature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature is { IsReadOnly: false })
        {
            bodySizeFeature.MaxRequestBodySize = LogUploadRequestSizeLimitBytes;
        }

        var host = await db.Hosts.FirstOrDefaultAsync(h => h.Id == hostId, ct);
        if (host is null)
        {
            return Results.NotFound(new { message = $"Host '{hostId}' not found." });
        }

        // Unified agent auth (per-host token / ApiKey / keyless legacy GUID),
        // with auth-mode telemetry persisted on rejection (same contract as the
        // SBOM/inventory uploads). Never log token/key VALUES.
        var auth = await agentAuth.AuthenticateUploadAsync(db, http, host, ct);
        if (!auth.Authorized)
        {
            await db.SaveChangesAsync(ct);
            return Results.Json(
                new
                {
                    message = "Unauthorized: stale or invalid node token. Rotate the per-host token (Admin → host → Auth → Rotate Token) or re-adopt the host.",
                },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var runHost = await db.ScriptRunHosts
            .FirstOrDefaultAsync(h => h.Id == runHostId && h.HostId == hostId, ct);
        if (runHost is null)
        {
            await db.SaveChangesAsync(ct);
            return Results.NotFound(new { message = $"Script run host row '{runHostId}' not found for host '{hostId}'." });
        }

        if (!await UploadThrottle.WaitAsync(UploadThrottleWait, ct))
        {
            return Results.Json(
                new { message = "Too many concurrent remediation log uploads in progress; retry shortly." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        try
        {
            var opts = options.Value;
            var maxCompressed = Math.Max(1024, opts.MaxLogUploadBytes);
            var maxUncompressed = Math.Max(maxCompressed, opts.MaxLogUncompressedBytes);

            IFormCollection form;
            try
            {
                form = await http.Request.ReadFormAsync(ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Remediation log upload from host {HostId}: malformed multipart body.", hostId);
                return Results.BadRequest(new { message = "Malformed multipart log upload." });
            }

            var results = new List<object>();
            var archivedCount = 0;
            var failureMessages = new List<string>();

            foreach (var stream in new[] { "stdout", "stderr" })
            {
                var file = form.Files[stream];
                if (file is null || file.Length == 0)
                {
                    continue;
                }

                if (file.Length > maxCompressed)
                {
                    var msg = $"Exceeds the {maxCompressed} byte compressed cap.";
                    results.Add(new { stream, accepted = false, error = msg });
                    failureMessages.Add($"{stream}: {msg}");
                    continue;
                }

                try
                {
                    // 1) Verify gzip framing on a fresh stream (magic bytes 0x1f 0x8b).
                    await using (var magicStream = file.OpenReadStream())
                    {
                        var magic = new byte[2];
                        var read = await FillAsync(magicStream, magic, ct);
                        if (read < 2 || magic[0] != 0x1f || magic[1] != 0x8b)
                        {
                            var msg = "Payload is not gzip-compressed (expected magic bytes 0x1f 0x8b).";
                            results.Add(new { stream, accepted = false, error = msg });
                            failureMessages.Add($"{stream}: {msg}");
                            continue;
                        }
                    }

                    // 2) Decompress under the bomb cap while hashing the
                    //    uncompressed content and building the bounded preview.
                    await using var verifyStream = file.OpenReadStream();
                    using var hasher = SHA256.Create();
                    var accumulator = new BoundedOutputAccumulator(
                        Math.Max(1024, opts.PreviewHeadBytes),
                        Math.Max(1024, opts.PreviewTailBytes));

                    long uncompressedBytes = 0;
                    await using (var gzipStream = new GZipStream(verifyStream, CompressionMode.Decompress))
                    {
                        var buffer = new byte[128 * 1024];
                        int n;
                        while ((n = await gzipStream.ReadAsync(buffer, ct)) > 0)
                        {
                            uncompressedBytes += n;
                            if (uncompressedBytes > maxUncompressed)
                            {
                                throw new InvalidDataException($"Decompressed log exceeds the {maxUncompressed} byte cap (gzip bomb guard).");
                            }

                            hasher.TransformBlock(buffer, 0, n, null, 0);
                            accumulator.Append(buffer.AsSpan(0, n));
                        }
                    }

                    hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    var uncompressedSha = Convert.ToHexString(hasher.Hash!).ToLowerInvariant();

                    // Cross-check the agent-reported digest when present.
                    var reportedSha = http.Request.Headers[$"X-{Char.ToUpperInvariant(stream[0])}{stream[1..]}-Sha256"].FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(reportedSha) &&
                        !string.Equals(reportedSha.Trim(), uncompressedSha, StringComparison.OrdinalIgnoreCase))
                    {
                        var msg = "SHA-256 of the decompressed log does not match the agent-reported digest.";
                        results.Add(new { stream, accepted = false, error = msg });
                        failureMessages.Add($"{stream}: {msg}");
                        continue;
                    }

                    // 3) Archive the gzipped artifact (streamed, bounded RAM).
                    await using var archiveStream = file.OpenReadStream();
                    var key = ScriptLogArchiveKeys.Build(runHost.ScriptRunId, runHost.HostId, stream);
                    var artifact = await archiveStore.PutAsync(key, archiveStream, file.Length, uncompressedSha, ct);

                    // 4) Persist per-stream archive metadata + backfill the preview when missing.
                    if (stream == "stdout")
                    {
                        runHost.LogArchiveProvider = archiveStore.ProviderName;
                        runHost.StdoutArchiveKey = artifact.Key;
                        runHost.StdoutArchiveSha256 = artifact.Sha256;
                        runHost.StdoutArchiveBytes = artifact.Bytes;
                        if (string.IsNullOrEmpty(runHost.Stdout))
                        {
                            var preview = accumulator.BuildPreview();
                            runHost.Stdout = preview.Preview;
                            runHost.StdoutTruncated = preview.Truncated;
                            runHost.StdoutTotalBytes = Math.Max(runHost.StdoutTotalBytes, preview.TotalBytes);
                        }

                        runHost.StdoutTotalBytes = Math.Max(runHost.StdoutTotalBytes, uncompressedBytes);
                    }
                    else
                    {
                        runHost.LogArchiveProvider ??= archiveStore.ProviderName;
                        runHost.StderrArchiveKey = artifact.Key;
                        runHost.StderrArchiveSha256 = artifact.Sha256;
                        runHost.StderrArchiveBytes = artifact.Bytes;
                        if (string.IsNullOrEmpty(runHost.Stderr))
                        {
                            var preview = accumulator.BuildPreview();
                            runHost.Stderr = preview.Preview;
                            runHost.StderrTruncated = preview.Truncated;
                            runHost.StderrTotalBytes = Math.Max(runHost.StderrTotalBytes, preview.TotalBytes);
                        }

                        runHost.StderrTotalBytes = Math.Max(runHost.StderrTotalBytes, uncompressedBytes);
                    }

                    archivedCount++;

                    results.Add(new
                    {
                        stream,
                        accepted = true,
                        compressedBytes = artifact.Bytes,
                        uncompressedBytes,
                        sha256 = artifact.Sha256,
                        archiveKey = artifact.Key,
                    });
                }
                catch (InvalidDataException ex)
                {
                    results.Add(new { stream, accepted = false, error = ex.Message });
                    failureMessages.Add($"{stream}: {ex.Message}");
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Remediation log upload failed for stream {Stream} (host {HostId}).", stream, hostId);
                    results.Add(new { stream, accepted = false, error = "Archiving failed; the raw logs remain on the agent for retry." });
                    failureMessages.Add($"{stream}: {ex.Message}");
                }
            }

            // Aggregate outcome (review blocker #2): the overall status reflects
            // whether ANY stream archived — a failed sibling stream must never
            // mask a valid archive. The GET endpoint serves per-stream by the
            // requested stream's OWN key regardless of this aggregate, so a
            // failed stderr no longer blocks a validly archived stdout. The
            // per-stream diagnostics (stream-prefixed) live in LogArchiveError
            // for the UI/MCP to surface.
            if (archivedCount > 0)
            {
                runHost.LogArchiveStatus = string.Equals(archiveStore.ProviderName, "S3", StringComparison.Ordinal)
                    ? ScriptLogArchiveStatuses.Uploaded
                    : ScriptLogArchiveStatuses.LocalOnly;
            }
            else if (failureMessages.Count > 0)
            {
                runHost.LogArchiveStatus = ScriptLogArchiveStatuses.Failed;
            }

            runHost.LogArchiveError = failureMessages.Count > 0
                ? Truncate(string.Join("; ", failureMessages), 512)
                : null;

            if (form.Files.Count == 0)
            {
                return Results.BadRequest(new { message = "No 'stdout'/'stderr' log parts were provided." });
            }

            await db.SaveChangesAsync(ct);

            return archivedCount > 0
                ? Results.Ok(new { received = true, streams = results })
                : Results.Json(new { received = false, streams = results }, statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        finally
        {
            UploadThrottle.Release();
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// Per-stream full-log delivery decision (review blocker: a failed sibling
    /// stream must never block a validly archived stream). The REQUESTED
    /// stream's own archive key is the source of truth:
    ///  - key present  -> Serve (even when the aggregate status is 'Failed',
    ///    e.g. stdout archived while stderr's upload failed);
    ///  - key absent + aggregate status 'Failed' -> Conflict (this stream's
    ///    archiving genuinely failed; LogArchiveError carries the diagnostic);
    ///  - otherwise -> NotFound (nothing archived for this stream).
    /// </summary>
    internal static LogDeliveryDecision ResolveLogDelivery(ScriptRunHost runHost, string stream)
    {
        ArgumentNullException.ThrowIfNull(runHost);

        var key = stream == "stdout" ? runHost.StdoutArchiveKey : runHost.StderrArchiveKey;
        if (!string.IsNullOrWhiteSpace(key))
        {
            return new LogDeliveryDecision(Key: key, ConflictMessage: null);
        }

        if (string.Equals(runHost.LogArchiveStatus, ScriptLogArchiveStatuses.Failed, StringComparison.Ordinal))
        {
            return new LogDeliveryDecision(
                Key: null,
                ConflictMessage: $"Full-log archiving failed for this host's {stream} stream.");
        }

        return new LogDeliveryDecision(Key: null, ConflictMessage: null);
    }

    internal readonly record struct LogDeliveryDecision(string? Key, string? ConflictMessage);

    /// <summary>
    /// Best-effort actor identity for audit trails: OIDC claim when present,
    /// otherwise the API-key/PAT scheme marker.
    /// </summary>
    private static string ResolveActor(HttpContext http)
    {
        var name = http.User.Identity?.Name
                   ?? http.User.FindFirst("preferred_username")?.Value
                   ?? http.User.FindFirst("email")?.Value;

        return string.IsNullOrWhiteSpace(name) ? "Authenticated User" : name;
    }

    private static async Task<int> FillAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    /// <summary>
    /// Wraps a gzipped archive stream, decompresses on the fly, and hard-stops
    /// at <paramref name="maxBytes"/> (gzip-bomb guard for inline log viewing).
    /// </summary>
    private sealed class CappedGzipReadStream : Stream
    {
        private readonly Stream _source;
        private readonly Stream _gzip;
        private readonly long _maxBytes;
        private long _produced;

        public CappedGzipReadStream(Stream source, long maxBytes)
        {
            _source = source;
            _maxBytes = maxBytes;
            _gzip = new GZipStream(source, CompressionMode.Decompress);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await _gzip.ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
            if (read > 0)
            {
                _produced += read;
                if (_produced > _maxBytes)
                {
                    throw new InvalidDataException($"Decompressed log exceeds the {_maxBytes} byte cap.");
                }
            }

            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _gzip.Dispose();
                _source.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private static string? Truncate(string? value, int max) =>
        string.IsNullOrEmpty(value) ? value : value.Length <= max ? value : value[..max];
}