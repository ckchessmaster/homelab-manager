using System.Security.Claims;
using ControlPlane.Api.Security;

namespace ControlPlane.Api.Features.Adapters.Cloudflare;

public static class CloudflareEndpoints
{
    public static IEndpointRouteBuilder MapCloudflareEndpoints(this IEndpointRouteBuilder app)
    {
        var networkGroup = app.MapGroup("/api/v1/network")
            .WithTags("Network & Cloudflare")
            .RequireAuthorization(AuthConstants.RequireViewer);

        networkGroup.MapGet("/overview", async (ICloudflareDriftAuditService driftService, CancellationToken ct) =>
        {
            var overview = await driftService.GetNetworkOverviewAsync(ct);
            return Results.Ok(overview);
        });

        var cf = app.MapGroup("/api/v1/network/cloudflare")
            .WithTags("Cloudflare")
            .RequireAuthorization(AuthConstants.RequireViewer);

        // --- Config (Admin for mutations) ---
        cf.MapGet("/config", async (ICloudflareService service, CancellationToken ct) =>
            Results.Ok(await service.GetConfigAsync(ct)));

        cf.MapPost("/config/test", async (CloudflareTestTokenRequest request, ICloudflareService service, CancellationToken ct) =>
        {
            var result = await service.TestTokenAsync(request.ApiToken, ct);
            return Results.Ok(result);
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        cf.MapPost("/config", async (SaveCloudflareConfigRequest request, ICloudflareService service, CancellationToken ct) =>
        {
            try
            {
                var saved = await service.SaveConfigAsync(request, ct);
                return Results.Ok(saved);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        cf.MapDelete("/config", async (ICloudflareService service, CancellationToken ct) =>
        {
            var deleted = await service.DeleteConfigAsync(ct);
            return deleted ? Results.NoContent() : Results.NotFound(new { message = "Cloudflare config not found." });
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        // --- Zones ---
        cf.MapGet("/zones", async (ICloudflareService service, CancellationToken ct) =>
            Results.Ok(await service.ListZonesAsync(ct)));

        cf.MapPatch("/zones/{zoneId}", async (string zoneId, UpdateCloudflareZoneRequest request, ICloudflareService service, CancellationToken ct) =>
        {
            var updated = await service.UpdateZoneAsync(zoneId, request, ct);
            return updated != null ? Results.Ok(updated) : Results.NotFound(new { message = $"Zone '{zoneId}' not found." });
        }).RequireAuthorization(AuthConstants.RequireOperator);

        cf.MapGet("/zones/{zoneId}/status", async (string zoneId, ICloudflareService service, CancellationToken ct) =>
        {
            var status = await service.GetZoneStatusAsync(zoneId, ct);
            return status != null ? Results.Ok(status) : Results.NotFound(new { message = $"Zone '{zoneId}' not found." });
        });

        cf.MapPost("/zones/{zoneId}/sync", async (string zoneId, ClaimsPrincipal user, ICloudflareService service, CancellationToken ct) =>
        {
            try
            {
                var result = await service.SyncZoneAsync(zoneId, "manual", ResolveActor(user), ct);
                return Results.Ok(result);
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { message = $"Zone '{zoneId}' not found." });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization(AuthConstants.RequireOperator);

        // --- DNS Records ---
        cf.MapGet("/zones/{zoneId}/records", async (
            string zoneId,
            string? source,
            string? search,
            string? type,
            bool? proxied,
            ICloudflareService service,
            CancellationToken ct) =>
        {
            try
            {
                var records = await service.GetDnsRecordsAsync(zoneId, source ?? "cache", search, type, proxied, ct);
                return Results.Ok(records);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (HttpRequestException ex)
            {
                return Results.Problem(ex.Message, statusCode: (int?)ex.StatusCode ?? StatusCodes.Status502BadGateway);
            }
        });

        cf.MapPost("/zones/{zoneId}/records", async (
            string zoneId,
            UpsertCloudflareDnsRecordRequest request,
            ClaimsPrincipal user,
            ICloudflareService service,
            CancellationToken ct) =>
        {
            try
            {
                var created = await service.CreateDnsRecordAsync(zoneId, request, ResolveActor(user), ct);
                return Results.Created($"/api/v1/network/cloudflare/zones/{zoneId}/records/{created.Id}", created);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (HttpRequestException ex)
            {
                return Results.Problem(ex.Message, statusCode: (int?)ex.StatusCode ?? StatusCodes.Status502BadGateway);
            }
        }).RequireAuthorization(AuthConstants.RequireOperator);

        cf.MapPut("/zones/{zoneId}/records/{recordId}", async (
            string zoneId,
            string recordId,
            UpsertCloudflareDnsRecordRequest request,
            ClaimsPrincipal user,
            ICloudflareService service,
            CancellationToken ct) =>
        {
            try
            {
                var updated = await service.UpdateDnsRecordAsync(zoneId, recordId, request, ResolveActor(user), ct);
                return Results.Ok(updated);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (HttpRequestException ex)
            {
                return Results.Problem(ex.Message, statusCode: (int?)ex.StatusCode ?? StatusCodes.Status502BadGateway);
            }
        }).RequireAuthorization(AuthConstants.RequireOperator);

        cf.MapDelete("/zones/{zoneId}/records/{recordId}", async (
            string zoneId,
            string recordId,
            ClaimsPrincipal user,
            ICloudflareService service,
            CancellationToken ct) =>
        {
            try
            {
                var deleted = await service.DeleteDnsRecordAsync(zoneId, recordId, ResolveActor(user), ct);
                return deleted ? Results.NoContent() : Results.NotFound(new { message = $"DNS record '{recordId}' not found." });
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (HttpRequestException ex)
            {
                return Results.Problem(ex.Message, statusCode: (int?)ex.StatusCode ?? StatusCodes.Status502BadGateway);
            }
        }).RequireAuthorization(AuthConstants.RequireOperator);

        // --- Cache Purge ---
        cf.MapPost("/zones/{zoneId}/purge-cache", async (
            string zoneId,
            CloudflarePurgeCacheRequest request,
            ClaimsPrincipal user,
            ICloudflareService service,
            CancellationToken ct) =>
        {
            try
            {
                var result = await service.PurgeCacheAsync(zoneId, request, ResolveActor(user), ct);
                return result.Success ? Results.Ok(result) : Results.BadRequest(result);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (HttpRequestException ex)
            {
                return Results.Problem(ex.Message, statusCode: (int?)ex.StatusCode ?? StatusCodes.Status502BadGateway);
            }
        }).RequireAuthorization(AuthConstants.RequireOperator);

        // --- Snapshots, Diff & Restore ---
        cf.MapGet("/zones/{zoneId}/snapshots", async (string zoneId, ICloudflareService service, CancellationToken ct) =>
            Results.Ok(await service.ListSnapshotsAsync(zoneId, ct)));

        cf.MapGet("/zones/{zoneId}/snapshots/diff", async (
            string zoneId,
            Guid from,
            Guid? to,
            ICloudflareService service,
            CancellationToken ct) =>
        {
            try
            {
                var diff = await service.DiffSnapshotsAsync(zoneId, from, to, ct);
                return Results.Ok(diff);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (HttpRequestException ex)
            {
                return Results.Problem(ex.Message, statusCode: (int?)ex.StatusCode ?? StatusCodes.Status502BadGateway);
            }
        });

        cf.MapPost("/zones/{zoneId}/snapshots/{snapshotId:guid}/preview-restore", async (
            string zoneId,
            Guid snapshotId,
            ICloudflareService service,
            CancellationToken ct) =>
        {
            try
            {
                var preview = await service.PreviewRestoreAsync(zoneId, snapshotId, ct);
                return Results.Ok(preview);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (HttpRequestException ex)
            {
                return Results.Problem(ex.Message, statusCode: (int?)ex.StatusCode ?? StatusCodes.Status502BadGateway);
            }
        });

        cf.MapPost("/zones/{zoneId}/snapshots/{snapshotId:guid}/restore", async (
            string zoneId,
            Guid snapshotId,
            CloudflareRestoreRequest request,
            ClaimsPrincipal user,
            ICloudflareService service,
            CancellationToken ct) =>
        {
            try
            {
                var result = await service.RestoreSnapshotAsync(zoneId, snapshotId, request, ResolveActor(user), ct);
                return Results.Ok(result);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (HttpRequestException ex)
            {
                return Results.Problem(ex.Message, statusCode: (int?)ex.StatusCode ?? StatusCodes.Status502BadGateway);
            }
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        // --- Drift Audit ---
        cf.MapGet("/drift-audit", async (string? zoneId, ICloudflareDriftAuditService driftService, CancellationToken ct) =>
            Results.Ok(await driftService.RunDriftAuditAsync(zoneId, ct)));

        return app;
    }

    private static string ResolveActor(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > 0 } name ? name : "AuthenticatedUser";
}
