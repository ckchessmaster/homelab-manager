using System.IO.Compression;
using System.Security.Cryptography;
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
///  - PATCH /api/v1/hosts/{hostId}/sbom-settings (Admin) toggles per-host SBOM scanning.
/// </summary>
public static class HostSbomEndpoints
{
    public static IEndpointRouteBuilder MapHostSbomEndpoints(this IEndpointRouteBuilder app)
    {
        // --- Agent SBOM upload (node-token authenticated, outside the JWT group) ---
        app.MapPost("/api/v1/agents/{hostId:guid}/sbom", async (
            HttpContext http,
            Guid hostId,
            ControlPlaneDbContext db,
            IOptions<SecurityAuditOptions> options,
            IOptionsMonitor<ApiKeyAuthenticationOptions> apiKeyOptions,
            CancellationToken ct) =>
        {
            var host = await db.Hosts.FirstOrDefaultAsync(h => h.Id == hostId, ct);
            if (host is null)
            {
                return Results.NotFound(new { message = $"Host '{hostId}' not found." });
            }

            if (!await IsAgentAuthorizedAsync(http, host, apiKeyOptions, ct))
            {
                return Results.Unauthorized();
            }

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
                return Results.BadRequest(new { message = "SBOM payload is not gzip-compressed (expected Content-Encoding: gzip)." });
            }

            // Inflate with a hard cap (gzip-bomb guard) and validate CycloneDX JSON.
            byte[] uncompressed;
            int packageCount;
            try
            {
                (uncompressed, packageCount) = DecompressAndCountComponents(gzip, maxUncompressed);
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

            long? declaredUncompressed = null;
            var headerValue = http.Request.Headers["X-Uncompressed-Bytes"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(headerValue) && long.TryParse(headerValue, out var parsed))
            {
                declaredUncompressed = parsed;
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
            sbom.UncompressedBytes = uncompressed.LongLength;
            sbom.PackageCount = packageCount;
            sbom.Sha256 = sha256;
            sbom.UploadedAt = now;

            host.Agent.SyftVersion = syftVersion;
            host.Agent.LastSbomUploadedAt = now;

            await db.SaveChangesAsync(ct);

            return Results.Ok(new SbomUploadAcceptedResponse(
                Received: true,
                PackageCount: packageCount,
                CompressedBytes: gzip.Length,
                Sha256: sha256));
        });

        // --- Viewer: per-host SBOM status ---
        var viewerGroup = app.MapGroup("/api/v1/security")
            .RequireAuthorization(AuthConstants.RequireViewer);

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
                    h.Agent.SbomScanEnabled,
                    h.Agent.SyftVersion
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
                .Select(h => sbomByHost.TryGetValue(h.Id, out var sbom)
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
                        Sha256: sbom.Sha256)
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
                        Sha256: null))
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
            IAgentCommandExecutor commandExecutor,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("ControlPlane.SbomCollection");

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

            // Dispatch the agent-side syft collector; the gzipped upload lands on
            // POST /api/v1/agents/{hostId}/sbom and is scanned centrally on the next
            // host scan (or immediately via a follow-up 'sbom' scope run).
            var jobId = Guid.NewGuid();
            var hostname = host.Hostname;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(6));
                    var result = await commandExecutor.ExecuteCommandAsync(hostId, jobId, "collect_sbom", Array.Empty<string>(), timeoutCts.Token);
                    if (!result.Success)
                    {
                        // Typical cause: syft is not installed on the host.
                        logger.LogInformation("SBOM collection for {Hostname} did not complete: {Error}",
                            hostname, result.ErrorMessage ?? $"exit code {result.ExitCode}");
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "SBOM collection dispatch failed for {Hostname}.", hostname);
                }
            });

            return Results.Accepted("/api/v1/security/sboms", new CollectSbomResponse(
                Dispatched: true,
                Message: $"SBOM collection dispatched to '{host.Hostname}'; status refreshes when the agent uploads."));
        });

        // --- Admin: per-host SBOM toggle ---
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

            host.Agent.SbomScanEnabled = request.SbomScanEnabled;
            await db.SaveChangesAsync(ct);

            return Results.Ok(new { hostId, sbomScanEnabled = host.Agent.SbomScanEnabled });
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        return app;
    }

    /// <summary>
    /// Mirrors AgentHubMiddleware token semantics for HTTP uploads: the node token may
    /// be the host's own GUID (primary agent authentication path) or the configured
    /// shared API key; AUTH_BYPASS accepts any request in local development.
    /// </summary>
    internal static Task<bool> IsAgentAuthorizedAsync(
        HttpContext http,
        HostEntity host,
        IOptionsMonitor<ApiKeyAuthenticationOptions> apiKeyOptions,
        CancellationToken ct)
    {
        var opts = apiKeyOptions.CurrentValue;
        if (opts.BypassAuth) return Task.FromResult(true);

        var token = ExtractBearerToken(http)
                    ?? http.Request.Query["token"].ToString();

        if (!string.IsNullOrWhiteSpace(opts.ApiKey) &&
            string.Equals(token, opts.ApiKey, StringComparison.Ordinal))
        {
            return Task.FromResult(true);
        }

        return Task.FromResult(string.Equals(token, host.Id.ToString(), StringComparison.Ordinal));
    }

    private static string? ExtractBearerToken(HttpContext http)
    {
        if (http.Request.Headers.TryGetValue("Authorization", out var authHeader))
        {
            var authStr = authHeader.ToString();
            if (authStr.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return authStr["Bearer ".Length..].Trim();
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
    /// Decompresses the gzip payload under a hard inflated-size cap, validates it as
    /// CycloneDX JSON, and counts components. Throws InvalidDataException on bomb
    /// overflow or malformed JSON.
    /// </summary>
    internal static (byte[] Uncompressed, int PackageCount) DecompressAndCountComponents(byte[] gzip, long maxUncompressedBytes)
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

        int packageCount;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            packageCount = 0;
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("components", out var components) &&
                components.ValueKind == JsonValueKind.Array)
            {
                packageCount = components.GetArrayLength();
            }
        }
        catch (JsonException)
        {
            throw new InvalidDataException("SBOM payload is not valid CycloneDX JSON.");
        }

        return (bytes, packageCount);
    }
}