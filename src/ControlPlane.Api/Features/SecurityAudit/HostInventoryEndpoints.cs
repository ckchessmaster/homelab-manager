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
/// Tier 1 fast native OS inventory endpoints:
///  - POST /api/v1/agents/{hostId:guid}/inventory        (unified agent auth) receives
///    the gzipped installed-software snapshot collected by the agent's native
///    package managers (Windows Registry + winget, Linux dpkg/rpm/apk) — decoupled
///    from both the 10s WS heartbeat and the deep chunked syft scan (Tier 2).
///  - GET  /api/v1/security/inventory                    (Viewer) fleet metadata.
///  - GET  /api/v1/security/inventory/{hostId:guid}      (Viewer) detail + paginated packages.
///  - POST /api/v1/security/inventory/{hostId:guid}/collect (Operator) on-demand refresh.
/// </summary>
public static class HostInventoryEndpoints
{
    /// <summary>Inventory older than this is flagged stale in the UI/MCP.</summary>
    internal static readonly TimeSpan StaleThreshold = TimeSpan.FromHours(24);

    internal static readonly JsonSerializerOptions MetadataJsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapHostInventoryEndpoints(this IEndpointRouteBuilder app)
    {
        // --- Agent Tier 1 inventory upload (unified agent auth, outside the JWT group) ---
        app.MapPost("/api/v1/agents/{hostId:guid}/inventory", async (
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
                await HostSbomEndpoints.PersistAuthDiagnosticAsync(db, ct);
                return Results.Json(
                    new { message = "Unauthorized: stale or invalid node token. Rotate the per-host token or re-adopt the host." },
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            var maxCompressed = Math.Max(1024, options.Value.MaxOsInventoryUploadBytes);
            var maxUncompressed = Math.Max(maxCompressed, options.Value.MaxOsInventoryUncompressedBytes);

            byte[] gzip;
            try
            {
                gzip = await HostSbomEndpoints.ReadBodyWithCapAsync(http.Request.Body, maxCompressed, ct);
            }
            catch (InvalidDataException)
            {
                return Results.Json(
                    new { message = $"OS inventory upload exceeds the {maxCompressed} byte compressed cap." },
                    statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            if (gzip.Length < 2 || gzip[0] != 0x1f || gzip[1] != 0x8b)
            {
                return Results.BadRequest(new
                {
                    message = "OS inventory payload is not gzip-compressed (expected Content-Type: application/gzip and gzip magic bytes 0x1f 0x8b)."
                });
            }

            InventoryMetadata metadata;
            try
            {
                metadata = DecompressParseInventory(gzip, maxUncompressed);
            }
            catch (InvalidDataException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { message = "OS inventory payload is not valid JSON." });
            }

            var sha256 = Convert.ToHexString(SHA256.HashData(gzip)).ToLowerInvariant();
            var now = DateTimeOffset.UtcNow;

            var inventory = await db.HostOsInventories.FirstOrDefaultAsync(i => i.HostId == hostId, ct);
            if (inventory is null)
            {
                inventory = new HostOsInventory { HostId = hostId };
                db.HostOsInventories.Add(inventory);
            }

            // Normalize the agent-supplied collection timestamp to UTC before
            // persisting (PostgreSQL 'timestamp with time zone' rejects non-zero
            // DateTimeOffset offsets; see HostSbomEndpoints.PersistChunkUploadLockedAsync).
            inventory.CollectedAt = NormalizeCollectedAt(metadata.CollectedAt, now);
            inventory.ReceivedAt = now;
            var sourcesForStorage = metadata.Sources.Count > 0 ? metadata.Sources : new List<string> { "unknown" };
            inventory.SourcesJson = JsonSerializer.Serialize(sourcesForStorage);
            inventory.PackageCount = metadata.PackageCount;
            inventory.OsDistro = Truncate(metadata.OsDistro, 64);
            inventory.OsVersion = Truncate(metadata.OsVersion, 64);
            inventory.OsCodename = Truncate(metadata.OsCodename, 64);
            inventory.PayloadGzip = gzip;
            inventory.Sha256 = sha256;
            inventory.WarningsJson = SerializeWarnings(metadata.Warnings);

            host.Agent.LastOsInventoryAt = now;
            host.Agent.LastOsInventorySource = Truncate(
                metadata.Sources.Count > 0 ? string.Join("+", metadata.Sources) : "unknown", 64);
            host.Agent.LastOsInventoryCount = metadata.PackageCount;
            host.Agent.LastHttpUploadStatus = 200;
            host.Agent.LastHttpUploadAt = now;
            host.Agent.LastHttpUploadError = null;

            await db.SaveChangesAsync(ct);

            return Results.Ok(new
            {
                received = true,
                packageCount = metadata.PackageCount,
                compressedBytes = gzip.Length,
                sha256,
            });
        });

        var viewerGroup = app.MapGroup("/api/v1/security")
            .RequireAuthorization(AuthConstants.RequireViewer);

        // --- Viewer: fleet-wide Tier 1 inventory metadata ---
        viewerGroup.MapGet("/inventory", async (ControlPlaneDbContext db, CancellationToken ct) =>
        {
            var hosts = await db.Hosts
                .AsNoTracking()
                .Where(h => h.Agent.Installed)
                .OrderBy(h => h.Hostname)
                .Select(h => new { h.Id, h.Hostname, h.FriendlyName })
                .ToListAsync(ct);

            var hostIds = hosts.Select(h => h.Id).ToList();
            var inventories = await db.HostOsInventories
                .AsNoTracking()
                .Where(i => hostIds.Contains(i.HostId))
                .Select(i => new
                {
                    i.HostId,
                    i.CollectedAt,
                    i.SourcesJson,
                    i.PackageCount,
                    i.OsDistro,
                    i.OsVersion,
                    i.WarningsJson,
                })
                .ToListAsync(ct);

            var inventoryByHost = inventories.ToDictionary(i => i.HostId);
            var now = DateTimeOffset.UtcNow;

            var dtos = hosts.Select(h =>
            {
                inventoryByHost.TryGetValue(h.Id, out var inv);
                var warnings = DeserializeWarnings(inv?.WarningsJson);
                return new HostOsInventorySummaryDto(
                    HostId: h.Id,
                    Hostname: h.Hostname,
                    FriendlyName: h.FriendlyName,
                    LastInventoryAt: inv?.CollectedAt,
                    Sources: inv is null ? Array.Empty<string>() : JsonSerializer.Deserialize<List<string>>(inv.SourcesJson) ?? new List<string>(),
                    PackageCount: inv?.PackageCount ?? 0,
                    OsDistro: inv?.OsDistro,
                    OsVersion: inv?.OsVersion,
                    IsStale: inv is null || inv.CollectedAt < now - StaleThreshold,
                    WarningCount: warnings?.Count ?? 0);
            }).ToList();

            return Results.Ok(new HostOsInventoryListDto(dtos));
        });

        // --- Viewer: single-host inventory detail + optional paginated packages ---
        viewerGroup.MapGet("/inventory/{hostId:guid}", async (
            Guid hostId,
            bool? includePackages,
            string? search,
            string? source,
            int? page,
            int? pageSize,
            ControlPlaneDbContext db,
            IOptions<SecurityAuditOptions> options,
            CancellationToken ct) =>
        {
            var host = await db.Hosts
                .AsNoTracking()
                .Where(h => h.Id == hostId)
                .Select(h => new { h.Id, h.Hostname })
                .FirstOrDefaultAsync(ct);

            if (host is null)
            {
                return Results.NotFound(new { message = $"Host '{hostId}' not found." });
            }

            var inventory = await db.HostOsInventories
                .AsNoTracking()
                .FirstOrDefaultAsync(i => i.HostId == hostId, ct);

            if (inventory is null)
            {
                return Results.Ok(new HostOsInventoryDto(
                    HostId: hostId,
                    Hostname: host.Hostname,
                    LastInventoryAt: null,
                    Sources: Array.Empty<string>(),
                    PackageCount: 0,
                    OsDistro: null,
                    OsVersion: null,
                    IsStale: true,
                    Warnings: null,
                    Items: null,
                    TotalCount: 0,
                    Page: 1,
                    PageSize: 50));
            }

            var now = DateTimeOffset.UtcNow;
            var sources = DeserializeJsonList(inventory.SourcesJson);
            var warnings = DeserializeWarnings(inventory.WarningsJson);

            List<OsInventoryPackageDto>? items = null;
            var totalCount = 0;
            var effectivePage = Math.Max(1, page ?? 1);
            var effectivePageSize = Math.Clamp(pageSize ?? 50, 1, 500);

            if (includePackages == true)
            {
                var packages = DecompressInventoryPackages(inventory.PayloadGzip, options.Value.MaxOsInventoryUncompressedBytes);

                // Apply filters FIRST, then paginate: totalCount must reflect the
                // FILTERED set so the drawer's page counts match the visible rows.
                var filtered = packages
                    .Where(p => string.IsNullOrWhiteSpace(search) ||
                                (p.Name?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))
                    .Where(p => string.IsNullOrWhiteSpace(source) ||
                                string.Equals(p.Source, source, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                totalCount = filtered.Count;

                items = filtered
                    .Skip((effectivePage - 1) * effectivePageSize)
                    .Take(effectivePageSize)
                    .ToList();
            }

            return Results.Ok(new HostOsInventoryDto(
                HostId: hostId,
                Hostname: host.Hostname,
                LastInventoryAt: inventory.CollectedAt,
                Sources: sources,
                PackageCount: inventory.PackageCount,
                OsDistro: inventory.OsDistro,
                OsVersion: inventory.OsVersion,
                IsStale: inventory.CollectedAt < now - StaleThreshold,
                Warnings: warnings,
                Items: items,
                TotalCount: totalCount,
                Page: effectivePage,
                PageSize: effectivePageSize));
        });

        // --- Operator: on-demand Tier 1 inventory refresh ---
        var operatorGroup = app.MapGroup("/api/v1/security")
            .RequireAuthorization(AuthConstants.RequireOperator);

        operatorGroup.MapPost("/inventory/{hostId:guid}/collect", async (
            Guid hostId,
            ControlPlaneDbContext db,
            AgentConnectionManager connectionManager,
            IAgentCommandExecutor commandExecutor,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var host = await db.Hosts.FirstOrDefaultAsync(h => h.Id == hostId, ct);
            if (host is null)
            {
                return Results.NotFound(new { message = $"Host '{hostId}' not found." });
            }

            if (!connectionManager.IsOnline(hostId))
            {
                return Results.Conflict(new { message = $"Host '{host.Hostname}' agent is offline; inventory collection requires a live WebSocket session." });
            }

            // Fire-and-forget dispatch: the agent runs its native package managers
            // (seconds, not minutes) and uploads the result to
            // POST /api/v1/agents/{hostId}/inventory, which restamps
            // LastOsInventoryAt. No dispatcher gate is needed — Tier 1 never runs
            // syft and stays decoupled from Tier 2 concurrency.
            var jobId = Guid.NewGuid();
            var logger = loggerFactory.CreateLogger("ControlPlane.Api.Features.SecurityAudit.HostInventoryEndpoints");
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await commandExecutor.ExecuteCommandAsync(
                        hostId, jobId, "collect_inventory", Array.Empty<string>(), CancellationToken.None);
                    if (!result.Success)
                    {
                        logger.LogWarning("collect_inventory command for {Hostname} ({HostId}) did not complete: {Error}",
                            host.Hostname, host.Id, result.ErrorMessage ?? $"exit code {result.ExitCode}");
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "collect_inventory dispatch failed for {Hostname} ({HostId}).", host.Hostname, host.Id);
                }
            });

            return Results.Accepted($"/api/v1/security/inventory/{hostId}", new CollectSbomResponse(
                Dispatched: true,
                Message: $"OS inventory collection dispatched to '{host.Hostname}'; refreshes when the agent uploads."));
        });

        return app;
    }

    /// <summary>
    /// Normalizes an agent-supplied collection timestamp to UTC before it is
    /// persisted: PostgreSQL 'timestamp with time zone' rejects non-zero
    /// DateTimeOffset offsets (Npgsql throws ArgumentException "only offset 0
    /// (UTC) is supported"), so every agent-supplied timestamp goes through
    /// ToUniversalTime() (portable on SQLite as well). Falls back to the
    /// server receive time when the agent omitted the stamp.
    /// </summary>
    internal static DateTimeOffset NormalizeCollectedAt(DateTimeOffset? collectedAt, DateTimeOffset fallback) =>
        (collectedAt ?? fallback).ToUniversalTime();

    /// <summary>
    /// Metadata extracted from an uploaded inventory snapshot with a streaming
    /// Utf8JsonReader pass (no full DOM is materialized for uploads).
    /// </summary>
    internal sealed record InventoryMetadata(
        DateTimeOffset? CollectedAt,
        List<string> Sources,
        int PackageCount,
        string? OsDistro,
        string? OsVersion,
        string? OsCodename,
        List<string> Warnings);

    /// <summary>
    /// Inflates the gzip payload under the hard cap, validates it as JSON, and
    /// extracts inventory metadata + the package count with a streaming reader.
    /// Accepts either the snapshot object ({ packages: [...] }) or a bare array.
    /// Throws InvalidDataException on bomb overflow / malformed structure.
    /// </summary>
    internal static InventoryMetadata DecompressParseInventory(byte[] gzip, long maxUncompressedBytes)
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
                throw new InvalidDataException($"OS inventory inflates beyond {maxUncompressedBytes} bytes (gzip bomb protection).");
            }

            output.Write(buffer, 0, read);
        }

        var json = output.ToArray();
        var reader = new Utf8JsonReader(json);

        var collectedAt = (DateTimeOffset?)null;
        var sources = new List<string>();
        var warnings = new List<string>();
        var osDistro = (string?)null;
        var osVersion = (string?)null;
        var osCodename = (string?)null;
        var packageCount = 0;
        var sawAnyStructure = false;

        // Root-level state: which array/property we are inside of.
        var rootIsArray = false;
        var insidePackages = false;
        var insideSources = false;
        var insideWarnings = false;
        var pendingProperty = (string?)null;

        while (reader.Read())
        {
            var depth = reader.CurrentDepth;

            if (depth == 0 && reader.TokenType == JsonTokenType.StartArray)
            {
                // Bare-array snapshot: count top-level elements as packages.
                rootIsArray = true;
                sawAnyStructure = true;
                continue;
            }

            if (depth == 0 && reader.TokenType == JsonTokenType.StartObject)
            {
                sawAnyStructure = true;
                continue;
            }

            // A root-level array closing ends its element-capture window: without
            // this reset, later root-level string arrays (e.g. "warnings" after
            // "sources") would be misfiled into the stale array bucket.
            if (reader.TokenType == JsonTokenType.EndArray && depth == 1)
            {
                insidePackages = false;
                insideSources = false;
                insideWarnings = false;
            }

            if (reader.TokenType != JsonTokenType.PropertyName || depth != 1)
            {
                if (insidePackages && depth == 2 && reader.TokenType == JsonTokenType.StartObject)
                {
                    packageCount++;
                }
                else if (rootIsArray && depth == 1 && reader.TokenType == JsonTokenType.StartObject)
                {
                    // Bare-array snapshot: top-level elements ARE the packages.
                    packageCount++;
                }

                if ((insideSources || insideWarnings) && depth == 2 && reader.TokenType == JsonTokenType.String)
                {
                    var value = reader.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        if (insideSources) sources.Add(value.Length <= 64 ? value : value[..64]);
                        else warnings.Add(value.Length <= 256 ? value : value[..256]);
                    }
                }

                continue;
            }

            var name = reader.GetString();
            pendingProperty = name;

            switch (name)
            {
                case "packages":
                    insidePackages = true;
                    break;
                case "sources":
                    insideSources = true;
                    break;
                case "warnings":
                    insideWarnings = true;
                    break;
                case "collectedAt":
                case "CollectedAt":
                case "collectedat":
                    pendingProperty = "collectedAt";
                    break;
                case "osDistro":
                    pendingProperty = "osDistro";
                    break;
                case "osVersion":
                    pendingProperty = "osVersion";
                    break;
                case "osCodename":
                    pendingProperty = "osCodename";
                    break;
            }

            // Consume the value token that follows the property name.
            if (!reader.Read())
            {
                break;
            }

            switch (pendingProperty)
            {
                case "collectedAt" when reader.TokenType == JsonTokenType.String &&
                                   DateTimeOffset.TryParse(reader.GetString(), out var parsed):
                    collectedAt = parsed;
                    break;
                case "osDistro" when reader.TokenType == JsonTokenType.String:
                    osDistro = Truncate(reader.GetString(), 64);
                    break;
                case "osVersion" when reader.TokenType == JsonTokenType.String:
                    osVersion = Truncate(reader.GetString(), 64);
                    break;
                case "osCodename" when reader.TokenType == JsonTokenType.String:
                    osCodename = Truncate(reader.GetString(), 64);
                    break;
            }
        }

        if (!sawAnyStructure && packageCount == 0)
        {
            throw new InvalidDataException("OS inventory payload is not a JSON object or array.");
        }

        return new InventoryMetadata(collectedAt, sources, packageCount, osDistro, osVersion, osCodename, warnings);
    }

    /// <summary>
    /// Decompresses and parses the stored inventory payload into package DTOs
    /// (on-demand, single-host path — bounded by the same inflated cap).
    /// </summary>
    internal static List<OsInventoryPackageDto> DecompressInventoryPackages(byte[] gzip, long maxUncompressedBytes)
    {
        var json = Inflate(gzip, maxUncompressedBytes);

        using var doc = JsonDocument.Parse(json);
        var packages = new List<OsInventoryPackageDto>();

        JsonElement arrayElement;
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            arrayElement = doc.RootElement;
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                 doc.RootElement.TryGetProperty("packages", out var pkgs) &&
                 pkgs.ValueKind == JsonValueKind.Array)
        {
            arrayElement = pkgs;
        }
        else
        {
            return packages;
        }

        foreach (var element in arrayElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            packages.Add(new OsInventoryPackageDto(
                Name: element.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty,
                Version: element.TryGetProperty("version", out var v) ? v.GetString() ?? string.Empty : string.Empty,
                Publisher: element.TryGetProperty("publisher", out var p) ? p.GetString() : null,
                Architecture: element.TryGetProperty("architecture", out var a) ? a.GetString() : null,
                Source: element.TryGetProperty("source", out var s) ? s.GetString() ?? "unknown" : "unknown",
                InstallDate: element.TryGetProperty("installDate", out var d) ? d.GetString() : null));
        }

        return packages;
    }

    private static byte[] Inflate(byte[] gzip, long maxUncompressedBytes)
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
                throw new InvalidDataException($"OS inventory inflates beyond {maxUncompressedBytes} bytes (gzip bomb protection).");
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static string? SerializeWarnings(List<string>? warnings)
    {
        if (warnings is null || warnings.Count == 0)
        {
            return null;
        }

        var bounded = warnings.Take(20).Select(w => w.Length <= 256 ? w : w[..256]).ToList();
        return JsonSerializer.Serialize(bounded);
    }

    internal static List<string>? DeserializeWarnings(string? json) =>
        string.IsNullOrWhiteSpace(json) ? null : DeserializeJsonList(json);

    internal static List<string> DeserializeJsonList(string? json, int maxLength = 256)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<string>();
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch (JsonException)
        {
            return new List<string>();
        }
    }

    private static string? Truncate(string? value, int maxLength) =>
        string.IsNullOrEmpty(value) || value.Length <= maxLength ? value : value[..maxLength];
}