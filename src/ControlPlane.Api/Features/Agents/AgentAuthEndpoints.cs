using ControlPlane.Api.Features.Adoption;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Features.Agents;

/// <summary>
/// Fleet-wide and per-host agent auth health (WS vs. HTTP auth-mode telemetry)
/// and per-host scoped token lifecycle (rotate / revoke / re-adopt).
///
/// SECURITY CONTRACT: token HASHES and raw tokens are NEVER returned — only the
/// non-secret prefix hint ('cpat_xxxx'), issued/revoked timestamps, and the
/// last-upload diagnostics. The one exception is the rotate endpoint's one-time
/// response body (Admin-only, Cache-Control: no-store), which is the sole moment
/// the raw token exists outside the caller's screen.
/// </summary>
public static class AgentAuthEndpoints
{
    public static IEndpointRouteBuilder MapAgentAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var viewerGroup = app.MapGroup("/api/v1")
            .RequireAuthorization(AuthConstants.RequireViewer);

        // --- Viewer: fleet-wide auth health ---
        viewerGroup.MapGet("/agents/auth-health", async (ControlPlaneDbContext db, CancellationToken ct) =>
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
                    h.Agent.LastWsAuthMode,
                    h.Agent.LastHttpAuthMode,
                    h.Agent.AuthMismatchDetected,
                    h.Agent.AgentTokenPrefix,
                    h.Agent.AgentTokenIssuedAt,
                    h.Agent.AgentTokenRevokedAt,
                    h.Agent.LastHttpUploadStatus,
                    h.Agent.LastHttpUploadAt,
                    h.Agent.LastHttpUploadError,
                    h.Agent.DefenderTempExclusionStatus
                })
                .ToListAsync(ct);

            var dtos = hosts.Select(h => new HostAuthHealthDto(
                HostId: h.Id,
                Hostname: h.Hostname,
                FriendlyName: h.FriendlyName,
                WsAuthMode: h.LastWsAuthMode,
                HttpAuthMode: h.LastHttpAuthMode,
                AuthMismatchDetected: h.AuthMismatchDetected,
                TokenPrefix: h.AgentTokenPrefix,
                TokenIssuedAt: h.AgentTokenIssuedAt,
                TokenRevokedAt: h.AgentTokenRevokedAt,
                LastHttpUploadStatus: h.LastHttpUploadStatus,
                LastHttpUploadAt: h.LastHttpUploadAt,
                LastHttpUploadError: h.LastHttpUploadError,
                DefenderTempExclusionStatus: h.DefenderTempExclusionStatus,
                Remediation: BuildRemediation(h.LastWsAuthMode, h.LastHttpUploadStatus, h.AuthMismatchDetected)))
                .ToList();

            return Results.Ok(new HostAuthHealthListDto(dtos));
        });

        // --- Viewer: single-host auth health + remediation guidance ---
        viewerGroup.MapGet("/hosts/{hostId:guid}/auth-health", async (
            Guid hostId,
            ControlPlaneDbContext db,
            CancellationToken ct) =>
        {
            var host = await db.Hosts
                .AsNoTracking()
                .Where(h => h.Id == hostId)
                .Select(h => new
                {
                    h.Id,
                    h.Hostname,
                    h.FriendlyName,
                    h.Agent.LastWsAuthMode,
                    h.Agent.LastHttpAuthMode,
                    h.Agent.AuthMismatchDetected,
                    h.Agent.AgentTokenPrefix,
                    h.Agent.AgentTokenIssuedAt,
                    h.Agent.AgentTokenRevokedAt,
                    h.Agent.LastHttpUploadStatus,
                    h.Agent.LastHttpUploadAt,
                    h.Agent.LastHttpUploadError,
                    h.Agent.DefenderTempExclusionStatus
                })
                .FirstOrDefaultAsync(ct);

            if (host is null)
            {
                return Results.NotFound(new { message = $"Host '{hostId}' not found." });
            }

            return Results.Ok(new HostAuthHealthDto(
                HostId: host.Id,
                Hostname: host.Hostname,
                FriendlyName: host.FriendlyName,
                WsAuthMode: host.LastWsAuthMode,
                HttpAuthMode: host.LastHttpAuthMode,
                AuthMismatchDetected: host.AuthMismatchDetected,
                TokenPrefix: host.AgentTokenPrefix,
                TokenIssuedAt: host.AgentTokenIssuedAt,
                TokenRevokedAt: host.AgentTokenRevokedAt,
                LastHttpUploadStatus: host.LastHttpUploadStatus,
                LastHttpUploadAt: host.LastHttpUploadAt,
                LastHttpUploadError: host.LastHttpUploadError,
                DefenderTempExclusionStatus: host.DefenderTempExclusionStatus,
                Remediation: BuildRemediation(host.LastWsAuthMode, host.LastHttpUploadStatus, host.AuthMismatchDetected)));
        });

        var adminGroup = app.MapGroup("/api/v1/hosts")
            .RequireAuthorization(AuthConstants.RequireAdmin);

        // --- Admin: rotate (mint) a per-host scoped token. The RAW token is
        // returned ONCE in this response body only (no-store) and is never
        // logged, persisted, or readable afterwards. ---
        adminGroup.MapPost("/{hostId:guid}/auth-token/rotate", async (
            HttpContext http,
            Guid hostId,
            RotateHostAuthTokenRequest? request,
            AgentTokenService tokenService,
            ControlPlaneDbContext db,
            CancellationToken ct) =>
        {
            var host = await db.Hosts.AsNoTracking().FirstOrDefaultAsync(h => h.Id == hostId, ct);
            if (host is null)
            {
                return Results.NotFound(new { message = $"Host '{hostId}' not found." });
            }

            try
            {
                var issued = await tokenService.IssueHostTokenAsync(
                    hostId,
                    ResolveActor(http),
                    revokeExisting: request?.RevokeExisting ?? true,
                    ct);

                var hubUrl = BuildHubUrl(http);
                var windowsCommand = BuildWindowsReEnrollCommand(hubUrl, issued.Token, hostId);
                var linuxCommand = BuildLinuxReEnrollCommand(issued.Token);

                http.Response.Headers.CacheControl = "no-store";
                http.Response.Headers.Pragma = "no-cache";

                return Results.Json(new RotateHostAuthTokenResponse(
                    Token: issued.Token,
                    TokenPrefix: issued.TokenPrefix,
                    IssuedAt: issued.IssuedAt,
                    WindowsCommand: windowsCommand,
                    LinuxCommand: linuxCommand), statusCode: StatusCodes.Status201Created);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
        });

        // --- Admin: revoke the current per-host token ---
        adminGroup.MapPost("/{hostId:guid}/auth-token/revoke", async (
            HttpContext http,
            Guid hostId,
            AgentTokenService tokenService,
            CancellationToken ct) =>
        {
            // Record the REAL actor (OIDC claim / scheme marker) in the audit log,
            // not a hardcoded label.
            var revoked = await tokenService.RevokeHostTokenAsync(hostId, ResolveActor(http), ct);
            return revoked
                ? Results.Ok(new { revoked = true, message = "Per-host agent token revoked; the agent must be re-enrolled with a new token." })
                : Results.NotFound(new { message = $"Host '{hostId}' has no per-host token to revoke." });
        });

        // --- Admin: re-adopt a host over SSH/WinRM, injecting a freshly minted
        // per-host token into the remote service definition (NodeAdoptionService
        // issues the token itself as part of the adoption flow, AFTER the probe
        // and binary deployment succeed so a failed re-adoption never destroys a
        // healthy host's working token). ---
        adminGroup.MapPost("/{hostId:guid}/re-adopt", async (
            HttpContext http,
            Guid hostId,
            AdoptNodeRequest request,
            NodeAdoptionService adoptionService,
            ControlPlaneDbContext db,
            CancellationToken ct) =>
        {
            var host = await db.Hosts.AsNoTracking().FirstOrDefaultAsync(h => h.Id == hostId, ct);
            if (host is null)
            {
                return Results.NotFound(new { message = $"Host '{hostId}' not found." });
            }

            var targetHost = !string.IsNullOrWhiteSpace(request.TargetHost) ? request.TargetHost : host.IpAddress;
            if (string.IsNullOrWhiteSpace(targetHost))
            {
                return Results.BadRequest(new { message = "Re-adoption requires a reachable TargetHost (IP or hostname) and SSH/WinRM credentials." });
            }

            var reqWithId = request with { HostId = hostId, TargetHost = targetHost };
            // Propagate the authenticated Admin identity into the adoption audit
            // trail (token issuance actor) instead of losing it at the endpoint.
            var result = await adoptionService.AdoptNodeAsync(reqWithId, null, ct, ResolveActor(http));

            return Results.Ok(new ReAdoptHostResponse(
                HostId: result.HostId,
                ReAdopted: result.Success,
                Steps: result.Steps.Select(s => $"{s.StepTitle}: {s.Status}{(string.IsNullOrWhiteSpace(s.Message) ? string.Empty : $" — {s.Message}")}").ToList(),
                Message: result.Message));
        });

        return app;
    }

    /// <summary>
    /// Secret-free remediation guidance for the UI/MCP: explains WHY a host is
    /// flagged and what the operator should do (never contains tokens/hashes).
    /// </summary>
    internal static string? BuildRemediation(string? wsAuthMode, int? lastHttpUploadStatus, bool authMismatchDetected)
    {
        if (!authMismatchDetected && lastHttpUploadStatus is not 401)
        {
            return null;
        }

        if (lastHttpUploadStatus == 401)
        {
            return wsAuthMode == AgentAuthModes.HostGuidLegacy
                ? "This host connects to the WebSocket hub with its legacy host GUID but its HTTP uploads are rejected with 401. Rotate a per-host token (Admin → Auth → Rotate Token) and re-enroll the agent, or re-adopt the host over SSH/WinRM."
                : "The last agent HTTP upload was rejected with 401 (stale or invalid node token). Rotate the per-host token or re-run the agent installer with the current credential.";
        }

        return "WebSocket and HTTP upload credentials disagree for this host. Rotate the per-host token or re-adopt the host to converge both transports.";
    }

    /// <summary>
    /// Windows re-enrollment command: RECONFIGURES the ControlPlaneAgent service
    /// (sc.exe config binPath, mirroring NodeAdoptionService's quoting) and
    /// restarts it. Running the exe directly would leave a foreground process
    /// fighting the service and would not persist the new token. Exposed
    /// internally for unit tests (review #13).
    /// </summary>
    internal static string BuildWindowsReEnrollCommand(string hubUrl, string token, Guid hostId)
    {
        var binPath = $"\"\\\"C:\\Program Files\\ControlPlaneAgent\\controlplane-agent.exe\\\" --hub-url \\\"{hubUrl}\\\" --token \\\"{token}\\\" --node-id \\\"{hostId}\\\"\"";
        return $"powershell.exe -NoProfile -Command \"& sc.exe config ControlPlaneAgent binPath= '{binPath}'; Restart-Service ControlPlaneAgent\"";
    }

    /// <summary>
    /// Linux re-enrollment command: rewrites the token in the installed systemd
    /// unit, then daemon-reload + restart. No stray binary copy — the installed
    /// unit is authoritative (review #13).
    /// </summary>
    internal static string BuildLinuxReEnrollCommand(string token) =>
        $"sudo sed -i 's|--token [^ ]*|--token {token}|' /etc/systemd/system/controlplane-agent.service && " +
        $"sudo systemctl daemon-reload && sudo systemctl restart controlplane-agent";

    /// <summary>
    /// Best-effort actor identity for audit trails: OIDC claim when present,
    /// otherwise the API-key/PAT scheme marker.
    /// </summary>
    private static string ResolveActor(HttpContext http) =>
        http.User.Identity?.Name
        ?? http.User.FindFirst("preferred_username")?.Value
        ?? http.User.FindFirst("email")?.Value
        ?? "Admin UI";

    /// <summary>
    /// Builds the agent hub WebSocket URL (wss/ws) from the current request so the
    /// one-time rotation command is copy-paste ready behind the ingress.
    /// </summary>
    private static string BuildHubUrl(HttpContext http)
    {
        var forwardedProto = http.Request.Headers["X-Forwarded-Proto"].FirstOrDefault()
            ?? http.Request.Headers["X-Forwarded-Scheme"].FirstOrDefault();
        var scheme = forwardedProto ?? http.Request.Scheme;
        var wsScheme = string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws";
        return $"{wsScheme}://{http.Request.Host.Value}/agent-hub";
    }
}

public record HostAuthHealthDto(
    Guid HostId,
    string Hostname,
    string? FriendlyName,
    string? WsAuthMode,
    string? HttpAuthMode,
    bool AuthMismatchDetected,
    string? TokenPrefix,
    DateTimeOffset? TokenIssuedAt,
    DateTimeOffset? TokenRevokedAt,
    int? LastHttpUploadStatus,
    DateTimeOffset? LastHttpUploadAt,
    string? LastHttpUploadError,
    string? DefenderTempExclusionStatus,
    string? Remediation = null
);

public record HostAuthHealthListDto(IReadOnlyList<HostAuthHealthDto> Hosts);

public record RotateHostAuthTokenRequest(bool RevokeExisting = true);

/// <summary>
/// One-time rotation result. <see cref="Token"/> is the RAW per-host token — it
/// exists ONLY in this response body (Admin-only, Cache-Control: no-store) and is
/// never persisted, logged, or retrievable again.
/// </summary>
public record RotateHostAuthTokenResponse(
    string Token,
    string TokenPrefix,
    DateTimeOffset IssuedAt,
    string WindowsCommand,
    string LinuxCommand
);

public record ReAdoptHostResponse(
    Guid HostId,
    bool ReAdopted,
    IReadOnlyList<string> Steps,
    string Message
);