using System.Security.Cryptography;
using System.Text;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Features.Agents;

/// <summary>
/// Auth-mode labels persisted on Host.Agent (LastWsAuthMode / LastHttpAuthMode)
/// and returned by the auth-health endpoints and MCP tools. Never contains secrets.
/// </summary>
public static class AgentAuthModes
{
    /// <summary>Per-host scoped token ('cpat_...' prefix) matched against AgentTokenHash.</summary>
    public const string HostToken = "HostToken";

    /// <summary>Shared master API key (ControlPlane:ApiKey) matched constant-time.</summary>
    public const string ApiKey = "ApiKey";

    /// <summary>
    /// Legacy host-GUID credential. Accepted TEMPORARILY on the WebSocket hub
    /// (Option A graceful mode) so unmigrated agents stay visible; STRICTLY
    /// rejected (HTTP 401) on upload endpoints when an ApiKey or per-host token
    /// is configured, and flagged as an auth mismatch.
    /// </summary>
    public const string HostGuidLegacy = "HostGuidLegacy";

    /// <summary>AUTH_BYPASS=true (local development) — any credential accepted.</summary>
    public const string Bypass = "Bypass";

    /// <summary>HTTP upload credential rejected (recorded on 401 responses).</summary>
    public const string Rejected = "Rejected";
}

/// <summary>
/// Outcome of resolving one agent credential (WS or HTTP). AuthMode is always one
/// of the <see cref="AgentAuthModes"/> labels (or null when rejected without a
/// recorded mode); FailureReason is secret-free diagnostic text for logs/DTOs.
/// </summary>
public sealed record AgentAuthResult(bool Authorized, string? AuthMode, string? FailureReason = null);

/// <summary>
/// Single source of truth for agent-node authentication shared by the WebSocket
/// /agent-hub hub (AgentHubMiddleware) and every agent HTTP endpoint
/// (/sbom, /sbom/chunks, /inventory). Implements the Option A auth architecture:
///
///  1. Per-host scoped token ('cpat_' + 256-bit CSPRNG, SHA-256 hashed at rest,
///     constant-time compare, revocable) — valid for BOTH WS and HTTP.
///  2. Shared master ApiKey — valid for BOTH WS and HTTP (constant-time compare).
///  3. Legacy host GUID — accepted on WS only while no stronger credential is in
///     play (graceful migration), flagged HostGuidLegacy + AuthMismatchDetected
///     when an ApiKey is configured; strictly rejected (401) on HTTP uploads in
///     that case. In keyless deployments (no ApiKey AND no per-host token issued)
///     the host GUID remains the node credential for both transports.
///
/// SECURITY CONTRACT: the master ApiKey and raw per-host tokens are never logged,
/// never pushed over legacy GUID-only WebSocket sessions, and never returned in
/// plaintext by any endpoint or MCP tool (only the non-secret prefix hint).
/// </summary>
public class AgentAuthenticationService
{
    /// <summary>
    /// Display prefix of per-host scoped tokens. The raw token format is
    /// 'cpat_' + base64url(32 CSPRNG bytes) (~43 chars).
    /// </summary>
    public const string HostTokenPrefix = "cpat_";

    private readonly IOptionsMonitor<ApiKeyAuthenticationOptions> _apiKeyOptions;
    private readonly ILogger<AgentAuthenticationService> _logger;

    public AgentAuthenticationService(
        IOptionsMonitor<ApiKeyAuthenticationOptions> apiKeyOptions,
        ILogger<AgentAuthenticationService> logger)
    {
        _apiKeyOptions = apiKeyOptions;
        _logger = logger;
    }

    /// <summary>
    /// Lowercase hex SHA-256 of a raw credential. The hash (not the raw value)
    /// is what gets persisted on Host.Agent.AgentTokenHash.
    /// </summary>
    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    /// <summary>
    /// Constant-time credential comparison (never leaks via timing).
    /// </summary>
    public static bool FixedTimeEquals(string a, string b)
    {
        var left = Encoding.UTF8.GetBytes(a);
        var right = Encoding.UTF8.GetBytes(b);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    /// <summary>
    /// True when the supplied token is a valid, non-revoked per-host scoped token
    /// for this host (SHA-256 + constant-time compare against AgentTokenHash, or
    /// against the retained AgentTokenPreviousHash during a revokeExisting=false
    /// transition window). A revocation stamp invalidates BOTH slots.
    /// </summary>
    public static bool MatchesHostToken(HostEntity host, string? token)
    {
        if (string.IsNullOrWhiteSpace(token) ||
            !token.StartsWith(HostTokenPrefix, StringComparison.Ordinal) ||
            host.Agent.AgentTokenRevokedAt is not null ||
            (host.Agent.AgentTokenHash is null && host.Agent.AgentTokenPreviousHash is null))
        {
            return false;
        }

        var hash = HashToken(token);
        return (host.Agent.AgentTokenHash is not null && FixedTimeEquals(hash, host.Agent.AgentTokenHash))
               || (host.Agent.AgentTokenPreviousHash is not null && FixedTimeEquals(hash, host.Agent.AgentTokenPreviousHash));
    }

    /// <summary>
    /// True when the supplied token matches the configured shared master ApiKey
    /// (constant-time). False when no ApiKey is configured.
    /// </summary>
    public bool MatchesApiKey(string? token)
    {
        var configured = _apiKeyOptions.CurrentValue.ApiKey;
        return !string.IsNullOrWhiteSpace(token) &&
               !string.IsNullOrWhiteSpace(configured) &&
               FixedTimeEquals(token.Trim(), configured.Trim());
    }

    /// <summary>
    /// Extracts the agent credential from an HTTP request: 'Authorization:
    /// Bearer &lt;token&gt;' first, then the '?token=' query fallback (both trimmed
    /// so accidental whitespace never produces a spurious 401).
    /// </summary>
    public static string? ExtractBearerToken(HttpContext http)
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

        var queryToken = http.Request.Query["token"].ToString().Trim();
        return queryToken.Length > 0 ? queryToken : null;
    }

    /// <summary>
    /// Classifies a WebSocket /agent-hub credential for an ALREADY-resolved host
    /// (host resolution keeps its existing multi-branch grace semantics; this only
    /// labels HOW the host authenticated so the UI/MCP can surface mismatches).
    /// </summary>
    public string ClassifyWebSocketAuthMode(HostEntity host, string? token)
    {
        if (_apiKeyOptions.CurrentValue.BypassAuth)
        {
            return AgentAuthModes.Bypass;
        }

        if (MatchesHostToken(host, token))
        {
            return AgentAuthModes.HostToken;
        }

        if (MatchesApiKey(token))
        {
            return AgentAuthModes.ApiKey;
        }

        // Anything else that resolved the host (GUID token / node-id / hostname
        // branches) is the legacy credential path.
        return AgentAuthModes.HostGuidLegacy;
    }

    /// <summary>
    /// Authorizes one agent HTTP upload (/sbom, /sbom/chunks, /inventory) and
    /// persists the auth-mode telemetry (LastHttpAuthMode, LastHttpUploadStatus,
    /// LastHttpUploadAt, LastHttpUploadError, AuthMismatchDetected) on the host
    /// row. The caller still owns the DbContext transaction; this method only
    /// stages the diagnostic fields (it does NOT call SaveChangesAsync — the
    /// calling endpoint persists them: success paths save status=200 with the
    /// endpoint's own save; rejection paths MUST save before returning 401 so a
    /// rejected upload is always visible in the UI/auth-health endpoints).
    /// </summary>
    public async Task<AgentAuthResult> AuthenticateUploadAsync(
        ControlPlaneDbContext db,
        HttpContext http,
        HostEntity host,
        CancellationToken ct)
    {
        var opts = _apiKeyOptions.CurrentValue;
        var token = ExtractBearerToken(http);
        var now = DateTimeOffset.UtcNow;

        if (opts.BypassAuth)
        {
            host.Agent.LastHttpAuthMode = AgentAuthModes.Bypass;
            host.Agent.LastHttpUploadStatus = 200;
            host.Agent.LastHttpUploadAt = now;
            host.Agent.LastHttpUploadError = null;
            return new AgentAuthResult(true, AgentAuthModes.Bypass);
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return await RejectAsync(host, AgentAuthModes.Rejected, 401,
                "no bearer token or ?token= credential was supplied", now, ct);
        }

        // 1. Per-host scoped token (valid on BOTH transports).
        if (MatchesHostToken(host, token))
        {
            host.Agent.LastHttpAuthMode = AgentAuthModes.HostToken;
            host.Agent.LastHttpUploadStatus = 200;
            host.Agent.LastHttpUploadAt = now;
            host.Agent.LastHttpUploadError = null;
            host.Agent.AuthMismatchDetected = false;
            return new AgentAuthResult(true, AgentAuthModes.HostToken);
        }

        // 2. Shared master ApiKey (constant-time compare).
        if (MatchesApiKey(token))
        {
            host.Agent.LastHttpAuthMode = AgentAuthModes.ApiKey;
            host.Agent.LastHttpUploadStatus = 200;
            host.Agent.LastHttpUploadAt = now;
            host.Agent.LastHttpUploadError = null;
            host.Agent.AuthMismatchDetected = false;
            return new AgentAuthResult(true, AgentAuthModes.ApiKey);
        }

        // 3. Legacy host GUID: accepted ONLY in keyless mode (no ApiKey configured,
        //    no per-host token issued, AND no revocation stamp) — mirrors
        //    unattended-agent deployments. The AgentTokenRevokedAt check is a
        //    security invariant: revoking a per-host token in keyless mode must
        //    LOCK the host out (401) instead of silently downgrading HTTP auth to
        //    the bare, non-secret host GUID. A new issuance clears the stamp.
        var keyless = string.IsNullOrWhiteSpace(opts.ApiKey)
                      && host.Agent.AgentTokenHash is null
                      && host.Agent.AgentTokenRevokedAt is null;
        if (keyless && FixedTimeEquals(token, host.Id.ToString()))
        {
            host.Agent.LastHttpAuthMode = AgentAuthModes.HostGuidLegacy;
            host.Agent.LastHttpUploadStatus = 200;
            host.Agent.LastHttpUploadAt = now;
            host.Agent.LastHttpUploadError = null;
            return new AgentAuthResult(true, AgentAuthModes.HostGuidLegacy);
        }

        // Rejected: record the diagnostic (the WIN-TITA-SERVER failure mode: WS
        // accepts the legacy GUID while HTTP uploads 401) and flag the mismatch.
        var reason = string.IsNullOrWhiteSpace(opts.ApiKey)
            ? "the supplied token does not match the host's per-host token or the host GUID"
            : "the supplied token does not match the configured API key or this host's per-host token (stale node token — rotate the per-host token via POST /api/v1/hosts/{hostId}/auth-token/rotate or re-adopt the host)";

        return await RejectAsync(host, AgentAuthModes.HostGuidLegacy, 401, reason, now, ct);
    }

    private async Task<AgentAuthResult> RejectAsync(
        HostEntity host,
        string authMode,
        int statusCode,
        string reason,
        DateTimeOffset now,
        CancellationToken ct)
    {
        host.Agent.LastHttpAuthMode = authMode;
        host.Agent.LastHttpUploadStatus = statusCode;
        host.Agent.LastHttpUploadAt = now;
        host.Agent.LastHttpUploadError = reason.Length <= 512 ? reason : reason[..512];
        host.Agent.AuthMismatchDetected = true;

        _logger.LogWarning(
            "Rejected agent HTTP upload for host {Hostname} ({HostId}) with HTTP {StatusCode}: {Reason}",
            host.Hostname, host.Id, statusCode, reason);

        return new AgentAuthResult(false, authMode, reason);
    }
}

/// <summary>
/// One-time issuance result for a per-host scoped token. The raw <see cref="Token"/>
/// is returned to the caller IN MEMORY only (Admin UI modal / adoption flow) — it is
/// never persisted, logged, or readable afterwards (only Hash + Prefix live at rest).
/// </summary>
public sealed record IssuedHostToken(string Token, string TokenPrefix, DateTimeOffset IssuedAt);

/// <summary>
/// Mints, rotates, and revokes per-host scoped agent tokens ('cpat_' + 256-bit
/// CSPRNG). Stored exclusively as a SHA-256 hash + non-secret prefix hint +
/// issued/revoked timestamps. Rotation is applied to the node via (1) a one-time
/// copyable install/re-enroll command shown in the authenticated Admin UI, or
/// (2) server-side SSH/WinRM re-adoption. The new token is NEVER pushed over an
/// active legacy GUID-only WebSocket session.
/// </summary>
public class AgentTokenService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AgentTokenService> _logger;

    public AgentTokenService(IServiceScopeFactory scopeFactory, ILogger<AgentTokenService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <summary>
    /// Issues a fresh per-host token, persisting its hash/prefix/issuedAt and
    /// clearing any prior revocation.
    ///
    /// <paramref name="revokeExisting"/> semantics (zero-downtime rotation):
    ///  - true (default): the previous token stops authenticating immediately —
    ///    its hash is discarded (AgentTokenPreviousHash cleared).
    ///  - false: the previous token is RETAINED in AgentTokenPreviousHash and
    ///    keeps authenticating alongside the new one (transition window) until
    ///    the next rotate-with-revoke or revoke clears it.
    ///
    /// Returns the RAW token to the caller exactly once.
    /// </summary>
    public async Task<IssuedHostToken> IssueHostTokenAsync(
        Guid hostId,
        string actor,
        bool revokeExisting = true,
        CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var host = await db.Hosts.FirstOrDefaultAsync(h => h.Id == hostId, ct)
            ?? throw new KeyNotFoundException($"Host '{hostId}' not found.");

        var random = RandomNumberGenerator.GetBytes(32);
        var raw = AgentAuthenticationService.HostTokenPrefix +
                  Convert.ToBase64String(random)
                      .TrimEnd('=')
                      .Replace('+', '-')
                      .Replace('/', '_');

        var now = DateTimeOffset.UtcNow;

        // Retain the outgoing hash ONLY when the caller explicitly asked to keep
        // the previous token valid (revokeExisting=false). Default rotation
        // invalidates it immediately.
        host.Agent.AgentTokenPreviousHash = revokeExisting
            ? null
            : host.Agent.AgentTokenHash;

        host.Agent.AgentTokenHash = AgentAuthenticationService.HashToken(raw);
        host.Agent.AgentTokenPrefix = raw[..Math.Min(11, raw.Length)]; // 'cpat_' + 6 chars hint
        host.Agent.AgentTokenIssuedAt = now;
        // The freshly issued token is valid immediately; any prior revocation stamp
        // is superseded.
        host.Agent.AgentTokenRevokedAt = null;

        await db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Issued per-host agent token for {Hostname} ({HostId}) prefix {Prefix} by {Actor} (previous token {PreviousState}).",
            host.Hostname, host.Id, host.Agent.AgentTokenPrefix, actor,
            revokeExisting ? "revoked" : host.Agent.AgentTokenPreviousHash is null ? "none existed" : "retained alongside");

        return new IssuedHostToken(raw, host.Agent.AgentTokenPrefix, now);
    }

    /// <summary>
    /// Revokes the current per-host token (BOTH hash slots cleared, revokedAt
    /// stamped — which also locks out keyless GUID auth until a new issuance).
    /// Returns false when no token was issued.
    /// </summary>
    public async Task<bool> RevokeHostTokenAsync(Guid hostId, string actor, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var host = await db.Hosts.FirstOrDefaultAsync(h => h.Id == hostId, ct);
        if (host is null || (host.Agent.AgentTokenHash is null && host.Agent.AgentTokenPreviousHash is null))
        {
            return false;
        }

        host.Agent.AgentTokenHash = null;
        host.Agent.AgentTokenPreviousHash = null;
        host.Agent.AgentTokenRevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        _logger.LogInformation("Revoked per-host agent token for {Hostname} ({HostId}) by {Actor}.", host.Hostname, host.Id, actor);
        return true;
    }
}