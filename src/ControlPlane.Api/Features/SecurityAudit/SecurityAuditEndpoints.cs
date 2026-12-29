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
            string? findingType,
            bool? isKev,
            bool? isInternetFacing,
            bool? includeSuppressed,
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
                findingType: findingType,
                isKev: isKev,
                isInternetFacing: isInternetFacing,
                includeSuppressed: includeSuppressed ?? false,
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

        group.MapGet("/suppression-rules", async (
            ISecurityAuditService service,
            bool? includeInactive,
            CancellationToken ct) =>
        {
            var rules = await service.GetSuppressionRulesAsync(includeInactive ?? false, ct);
            return Results.Ok(rules);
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
                var finding = await service.UpdateFindingStatusAsync(id, request.Status, request.Reason, ct);
                return finding is null
                    ? Results.NotFound(new { message = $"Finding '{id}' not found." })
                    : Results.Ok(finding);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        });

        operatorGroup.MapPost("/suppression-rules", async (
            CreateSuppressionRuleRequest request,
            ISecurityAuditService service,
            HttpContext http,
            CancellationToken ct) =>
        {
            try
            {
                var createdBy = ResolveActor(http);
                var result = await service.CreateSuppressionRuleAsync(request, createdBy, ct);
                return Results.Created($"/api/v1/security/suppression-rules/{result.Rule.Id}", result);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        });

        operatorGroup.MapPatch("/suppression-rules/{id:guid}", async (
            Guid id,
            UpdateSuppressionRuleRequest request,
            ISecurityAuditService service,
            CancellationToken ct) =>
        {
            try
            {
                var rule = await service.UpdateSuppressionRuleAsync(id, request, ct);
                return Results.Ok(rule);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        });

        operatorGroup.MapDelete("/suppression-rules/{id:guid}", async (
            Guid id,
            ISecurityAuditService service,
            CancellationToken ct) =>
        {
            try
            {
                var reopened = await service.DeleteSuppressionRuleAsync(id, ct);
                return Results.Ok(new { id, deleted = true, reopenedFindings = reopened });
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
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
            try
            {
                var settings = await service.UpdateSettingsAsync(request, ct);
                return Results.Ok(settings);
            }
            catch (ArgumentException ex)
            {
                // Validation failures (e.g. invalid SBOM exclude patterns) surface
                // as 400 with the offending patterns instead of a 500.
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        return app;
    }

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
}