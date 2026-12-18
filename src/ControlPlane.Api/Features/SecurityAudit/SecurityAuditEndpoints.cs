using ControlPlane.Api.Security;

namespace ControlPlane.Api.Features.SecurityAudit;

public static class SecurityAuditEndpoints
{
    public static IEndpointRouteBuilder MapSecurityAuditEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/security")
            .RequireAuthorization(AuthConstants.RequireViewer);

        group.MapGet("/summary", async (ISecurityAuditService service, CancellationToken ct) =>
        {
            var summary = await service.GetSummaryAsync(ct);
            return Results.Ok(summary);
        });

        group.MapGet("/findings", async (
            ISecurityAuditService service,
            string? assetType,
            string? severity,
            string? status,
            string? search,
            bool? fixAvailable,
            int? page,
            int? pageSize,
            CancellationToken ct) =>
        {
            var result = await service.QueryFindingsAsync(
                assetType: assetType,
                severity: severity,
                status: status,
                search: search,
                fixAvailable: fixAvailable,
                page: page ?? 1,
                pageSize: pageSize ?? 50,
                ct: ct);
            return Results.Ok(result);
        });

        group.MapGet("/asset-summaries", async (
            ISecurityAuditService service,
            string? assetType,
            CancellationToken ct) =>
        {
            var assets = await service.GetAssetSummariesAsync(assetType, ct);
            return Results.Ok(new SecurityAssetSummariesDto(assets));
        });

        group.MapGet("/scans", async (ISecurityAuditService service, int? take, CancellationToken ct) =>
        {
            var scans = await service.GetRecentScansAsync(take ?? 10, ct);
            return Results.Ok(scans);
        });

        group.MapGet("/scans/{id:guid}", async (Guid id, ISecurityAuditService service, CancellationToken ct) =>
        {
            var run = await service.GetRunAsync(id, ct);
            return run is null ? Results.NotFound(new { message = $"Scan run '{id}' not found." }) : Results.Ok(run);
        });

        var operatorGroup = app.MapGroup("/api/v1/security")
            .RequireAuthorization(AuthConstants.RequireOperator);

        operatorGroup.MapPost("/scan", async (
            StartSecurityScanRequest? request,
            ISecurityAuditService service,
            CancellationToken ct) =>
        {
            var response = await service.StartScanAsync(request?.Scope, triggeredBy: "Manual", ct: ct);
            return response is null
                ? Results.Conflict(new { message = "A security scan is already running. Wait for it to complete before starting another." })
                : Results.Accepted($"/api/v1/security/scans/{response.Run.Id}", response);
        });

        operatorGroup.MapPatch("/findings/{id:guid}", async (
            Guid id,
            UpdateSecurityFindingStatusRequest request,
            ISecurityAuditService service,
            CancellationToken ct) =>
        {
            try
            {
                var finding = await service.UpdateFindingStatusAsync(id, request.Status, ct);
                return finding is null
                    ? Results.NotFound(new { message = $"Finding '{id}' not found." })
                    : Results.Ok(finding);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        });

        group.MapGet("/settings", async (ISecurityAuditService service, CancellationToken ct) =>
        {
            var settings = await service.GetSettingsAsync(ct);
            return Results.Ok(settings);
        });

        app.MapPut("/api/v1/security/settings", async (
            UpdateSecurityAuditSettingsRequest request,
            ISecurityAuditService service,
            CancellationToken ct) =>
        {
            var settings = await service.UpdateSettingsAsync(request, ct);
            return Results.Ok(settings);
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        return app;
    }
}