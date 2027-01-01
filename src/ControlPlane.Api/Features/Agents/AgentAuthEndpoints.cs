using ControlPlane.Api.Features.Adoption;
using ControlPlane.Api.Features.Agents.Models;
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
        viewerGroup.MapGet("/agents/auth-health", async (
            ControlPlaneDbContext db,
            AgentConnectionManager connectionManager,
            CancellationToken ct) =>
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
                    h.IpAddress,
                    h.OsFamily,
                    h.Agent.Version,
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

            var dtos = hosts.Select(h =>
            {
                // Live connection state (review #5): the frontend gates the
                // "Migrate via Agent" action on these fields. The reboot
                // snapshot also carries the live session identity used to
                // verify reconnection after a re-migration.
                var online = connectionManager.IsOnline(h.Id);
                var snapshot = connectionManager.GetRebootSnapshot(h.Id);
                return new HostAuthHealthDto(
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
                    Remediation: BuildRemediation(h.LastWsAuthMode, h.LastHttpUploadStatus, h.AuthMismatchDetected),
                    AgentOnline: online,
                    SupportsRemoteEnroll: online && connectionManager.HasCapability(h.Id, "enroll_token"),
                    IpAddress: h.IpAddress,
                    OsFamily: h.OsFamily,
                    AgentVersion: h.Version,
                    AgentConnectedAt: snapshot.ConnectedAt,
                    AgentSessionId: snapshot.SessionId);
            })
                .ToList();

            return Results.Ok(new HostAuthHealthListDto(dtos));
        });

        // --- Viewer: single-host auth health + remediation guidance ---
        viewerGroup.MapGet("/hosts/{hostId:guid}/auth-health", async (
            Guid hostId,
            ControlPlaneDbContext db,
            AgentConnectionManager connectionManager,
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
                    h.IpAddress,
                    h.OsFamily,
                    h.Agent.Version,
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

            var online = connectionManager.IsOnline(host.Id);
            var snapshot = connectionManager.GetRebootSnapshot(host.Id);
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
                Remediation: BuildRemediation(host.LastWsAuthMode, host.LastHttpUploadStatus, host.AuthMismatchDetected),
                AgentOnline: online,
                SupportsRemoteEnroll: online && connectionManager.HasCapability(host.Id, "enroll_token"),
                IpAddress: host.IpAddress,
                OsFamily: host.OsFamily,
                AgentVersion: host.Version,
                AgentConnectedAt: snapshot.ConnectedAt,
                AgentSessionId: snapshot.SessionId));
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

        // --- Admin: enroll a fresh per-host token remotely via the existing Agent WebSocket.
        // This is the "Migrate via Agent" action for hosts with the "enroll_token" capability.
        // The raw token is NEVER returned in the HTTP response (only in the ENROLL_TOKEN WS frame). ---
        adminGroup.MapPost("/{hostId:guid}/auth-token/enroll-via-agent", async (
            HttpContext http,
            Guid hostId,
            EnrollHostTokenViaAgentRequest? request,
            AgentTokenService tokenService,
            AgentConnectionManager connectionManager,
            ControlPlaneDbContext db,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var host = await db.Hosts.AsNoTracking().FirstOrDefaultAsync(h => h.Id == hostId, ct);
            if (host is null)
            {
                return Results.NotFound(new { message = $"Host '{hostId}' not found." });
            }

            // Precondition 1: Agent must be online
            if (!connectionManager.IsOnline(hostId))
            {
                return Results.Conflict(new { message = "Agent is not currently online. Use Upgrade Agent or wait for reconnection." });
            }

            // Precondition 2: Agent must advertise "enroll_token" capability
            if (!connectionManager.HasCapability(hostId, "enroll_token"))
            {
                return Results.Conflict(new
                {
                    message = "Agent does not support remote token enrollment (missing 'enroll_token' capability). " +
                              "Upgrade the agent binary, or use SSH Re-adopt / Rotate Token (manual command)."
                });
            }

            // Precondition 3: the ENROLL_TOKEN frame must be DELIVERABLE — either
            // over this replica's local socket, or via the encrypted inter-pod
            // relay to the replica holding the session (multi-replica deployment).
            // CanDeliverEnrollToken fails closed when neither path exists
            // (single-instance InMemory bus, or no AES-256-GCM encryption service
            // configured). Failing here — BEFORE any token is minted — avoids
            // issuing state that cannot be delivered and then rolled back.
            if (!connectionManager.CanDeliverEnrollToken(hostId))
            {
                return Results.Conflict(new
                {
                    message = "The agent's WebSocket session is hosted by a different API replica and cannot be reached via the encrypted inter-pod relay. " +
                              "Retry shortly (the load balancer may route to the replica holding the session), " +
                              "or use manual token rotation / SSH re-adoption."
                });
            }

            // Precondition 4: Legacy GUID hosts must explicitly acknowledge the trust tradeoff
            var isLegacyGuid = host.Agent.LastWsAuthMode == AgentAuthModes.HostGuidLegacy ||
                               (host.Agent.LastWsAuthMode is null && host.Agent.AgentTokenHash is null);
            if (isLegacyGuid && !(request?.AcknowledgeLegacyWsRisk ?? false))
            {
                return Results.BadRequest(new
                {
                    message = "This host currently uses legacy GUID auth over WebSocket. " +
                              "Remote token enrollment requires acknowledging that the raw token will be transmitted " +
                              "over a session authenticated only by the (non-secret) host GUID. " +
                              "Set acknowledgeLegacyWsRisk=true to proceed."
                });
            }

            try
            {
                // Snapshot current token state for rollback on failure
                var snapshot = await tokenService.SnapshotAgentTokenStateAsync(hostId, ct);

                // Mint the new token (actor preserved for audit trail)
                var issued = await tokenService.IssueHostTokenAsync(
                    hostId,
                    ResolveActor(http),
                    revokeExisting: request?.RevokeExisting ?? false,
                    ct);

                // Build the ENROLL_TOKEN envelope. HubUrl is intentionally NULL:
                // the agent preserves its existing working --hub-url rather than
                // overwriting it with the admin browser's request URL, whose
                // scheme can be downgraded (wss->ws) by intermediate proxies
                // (X-Forwarded-Proto). The rotate endpoint still embeds the
                // request-derived hub URL in its one-time manual commands.
                var requestId = Guid.NewGuid().ToString();
                var envelope = new AgentEnrollTokenEnvelope
                {
                    RequestId = requestId,
                    Token = issued.Token,
                    HubUrl = null,
                    NodeId = hostId.ToString()
                };

                // Send via WebSocket and wait for ACK (bounded timeout)
                var ack = await connectionManager.SendEnrollTokenAsync(
                    hostId,
                    envelope,
                    TimeSpan.FromSeconds(15),
                    ct);

                if (ack is null)
                {
                    // Timeout or send failure (e.g. the session moved to another
                    // replica between the precondition check and the send, or the
                    // HTTP client disconnected mid-wait) — restore the pre-rotation
                    // token state so the host is never left with an undeliverable
                    // credential window.
                    await RestoreTokenStateAfterFailureAsync(tokenService, hostId, snapshot);
                    return Results.Json(new
                    {
                        message = "Token staging could not be delivered to the agent (send timeout or connection lost). Token state restored — retry, or use manual rotation / SSH re-adoption."
                    }, statusCode: StatusCodes.Status502BadGateway);
                }

                if (ack.Status != "staged")
                {
                    // Staging failed — rollback
                    await RestoreTokenStateAfterFailureAsync(tokenService, hostId, snapshot);
                    return Results.Json(new
                    {
                        message = $"Agent staging failed: {ack.Error ?? "unknown error"}. Token state restored."
                    }, statusCode: StatusCodes.Status502BadGateway);
                }

                // Success: 202 Accepted with staged=true, NO raw token in response
                return Results.Json(new EnrollHostTokenViaAgentResponse(
                    Enrolled: true,
                    Staged: true,
                    TokenPrefix: issued.TokenPrefix,
                    IssuedAt: issued.IssuedAt,
                    PreviousTokenRetained: !(request?.RevokeExisting ?? false),
                    Message: "Token staged on agent. Waiting for agent restart & reconnect with new credential."
                ), statusCode: StatusCodes.Status202Accepted);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
            catch (Exception ex)
            {
                // Record the failure server-side (the request ct may already be
                // cancelled when this fires, so no ct-dependent logging) and
                // surface a generic, non-secret message instead of an empty 500.
                // (Static class — ILogger<T> cannot use it as a type argument,
                // hence the factory + string category.)
                loggerFactory
                    .CreateLogger("ControlPlane.Api.AgentAuth")
                    .LogError(ex, "ENROLL_TOKEN flow failed unexpectedly for host {HostId}", hostId);
                return Results.Json(
                    new { message = "Token enrollment failed unexpectedly. Check the API logs for details." },
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        // --- Admin: re-adopt a host over SSH (Linux or Windows with OpenSSH Server),
        // injecting a freshly minted per-host token into the remote service definition
        // (NodeAdoptionService issues the token itself as part of the adoption flow,
        // AFTER the probe and binary deployment succeed so a failed re-adoption never
        // destroys a healthy host's working token). ---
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
                return Results.BadRequest(new { message = "Re-adoption requires a reachable TargetHost (IP or hostname) and SSH credentials (Linux or Windows with OpenSSH Server)." });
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
                ? "This host connects to the WebSocket hub with its legacy host GUID but its HTTP uploads are rejected with 401. Rotate a per-host token (Hosts → select host → Agent Auth, or Security → Host SBOMs → Agent Auth Token) and re-enroll the agent, or re-adopt the host over SSH (Linux or Windows with OpenSSH Server)."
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
    /// Rolls the host's token state back after a failed ENROLL_TOKEN
    /// delivery/staging. Runs on a DEDICATED bounded token instead of the
    /// request <c>ct</c> (review #3): SendEnrollTokenAsync maps a cancelled
    /// wait to <c>null</c>, so by the time the rollback runs after a client
    /// disconnect the request token is already cancelled — restoring under it
    /// would throw OperationCanceledException and leave the freshly minted,
    /// undeliverable token persisted. The bounded CTS keeps the rollback from
    /// hanging forever if the database is unreachable.
    /// </summary>
    private static async Task RestoreTokenStateAfterFailureAsync(
        AgentTokenService tokenService,
        Guid hostId,
        AgentTokenService.AgentTokenSnapshot snapshot)
    {
        using var rollbackCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await tokenService.RestoreAgentTokenStateAsync(hostId, snapshot, rollbackCts.Token);
    }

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
    string? Remediation = null,
    // Live fields sourced from AgentConnectionManager / the Host entity at
    // request time (no DB migration — review #5). The frontend gates the
    // "Migrate via Agent" action on AgentOnline && SupportsRemoteEnroll.
    bool AgentOnline = false,
    bool SupportsRemoteEnroll = false,
    string? IpAddress = null,
    string? OsFamily = null,
    string? AgentVersion = null,
    // Live agent session identity (AgentConnectionManager.GetRebootSnapshot at
    // request time — no DB migration). The frontend uses agentSessionId /
    // agentConnectedAt advancing to verify reconnection for hosts that were
    // ALREADY on HostToken before a re-migration (wsAuthMode alone would be a
    // false-positive immediate success).
    DateTimeOffset? AgentConnectedAt = null,
    string? AgentSessionId = null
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