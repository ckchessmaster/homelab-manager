using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Jobs;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ControlPlane.Api.Features.Agents;

public class AgentHubMiddleware
{
    private readonly RequestDelegate _next;
    private readonly AgentConnectionManager _connectionManager;
    private readonly AgentHeartbeatHandler _heartbeatHandler;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptionsMonitor<ApiKeyAuthenticationOptions> _apiKeyOptions;
    private readonly ILogger<AgentHubMiddleware> _logger;
    private readonly IStepLogConsumer? _logConsumer;
    private readonly IAgentCommandExecutor? _commandExecutor;
    private readonly AgentAuthenticationService? _authService;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public AgentHubMiddleware(
        RequestDelegate next,
        AgentConnectionManager connectionManager,
        AgentHeartbeatHandler heartbeatHandler,
        IServiceScopeFactory scopeFactory,
        IOptionsMonitor<ApiKeyAuthenticationOptions> apiKeyOptions,
        ILogger<AgentHubMiddleware> logger,
        IStepLogConsumer? logConsumer = null,
        IAgentCommandExecutor? commandExecutor = null,
        AgentAuthenticationService? authService = null)
    {
        _next = next;
        _connectionManager = connectionManager;
        _heartbeatHandler = heartbeatHandler;
        _scopeFactory = scopeFactory;
        _apiKeyOptions = apiKeyOptions;
        _logger = logger;
        _logConsumer = logConsumer;
        _commandExecutor = commandExecutor;
        _authService = authService;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.Equals("/agent-hub", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("WebSocket connection expected at /agent-hub.");
            return;
        }

        var token = ExtractToken(context);
        var (host, wsAuthMode) = await AuthenticateAgentAsync(context, token);
        if (host == null)
        {
            _logger.LogWarning("Agent connection rejected: Node identifier '{NodeId}' or token did not match any registered host.", GetNodeId(context));
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Unauthorized: Invalid agent token or node identifier.");
            return;
        }

        using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
        var nodeId = GetNodeId(context) ?? host.Id.ToString();

        var forwardedHost = context.Request.Headers["X-Forwarded-Host"].FirstOrDefault();
        var inboundHost = !string.IsNullOrWhiteSpace(forwardedHost) ? forwardedHost : context.Request.Host.Value;

        var forwardedProto = context.Request.Headers["X-Forwarded-Proto"].FirstOrDefault()
            ?? context.Request.Headers["X-Forwarded-Scheme"].FirstOrDefault();
        var inboundScheme = !string.IsNullOrWhiteSpace(forwardedProto) ? forwardedProto : context.Request.Scheme;

        if (string.Equals(inboundScheme, "wss", StringComparison.OrdinalIgnoreCase))
        {
            inboundScheme = "https";
        }
        else if (string.Equals(inboundScheme, "ws", StringComparison.OrdinalIgnoreCase))
        {
            inboundScheme = "http";
        }

        _connectionManager.Register(host.Id, nodeId, webSocket, inboundHost, inboundScheme);
        _logger.LogInformation("Agent connected for host {Hostname} ({HostId}) via {Scheme}://{Host}", host.Hostname, host.Id, inboundScheme, inboundHost);

        try
        {
            var buffer = new byte[1024 * 32];
            var messageAccumulator = new StringBuilder();

            while (webSocket.State == WebSocketState.Open)
            {
                var result = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), context.RequestAborted);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    try
                    {
                        if (webSocket.State == WebSocketState.CloseReceived)
                        {
                            await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
                        }
                    }
                    catch
                    {
                    }
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    messageAccumulator.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                    if (result.EndOfMessage)
                    {
                        var rawJson = messageAccumulator.ToString();
                        messageAccumulator.Clear();
                        await ProcessIncomingMessageAsync(host.Id, rawJson, context.RequestAborted);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Request aborted or shutdown
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error handling agent WebSocket session for host {HostId}", host.Id);
        }
        finally
        {
            _connectionManager.Unregister(host.Id, webSocket);
            _logger.LogInformation("Agent disconnected for host {Hostname} ({HostId})", host.Hostname, host.Id);
        }
    }

    private string? ExtractToken(HttpContext context)
    {
        if (context.Request.Headers.TryGetValue("Authorization", out var authHeader))
        {
            var authStr = authHeader.ToString();
            if (authStr.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return authStr.Substring("Bearer ".Length).Trim();
            }
        }

        if (context.Request.Query.TryGetValue("token", out var queryToken))
        {
            return queryToken.ToString();
        }

        return null;
    }

    private bool IsValidToken(string? token)
    {
        var expectedApiKey = _apiKeyOptions.CurrentValue.ApiKey;
        return _apiKeyOptions.CurrentValue.BypassAuth ||
               (!string.IsNullOrEmpty(expectedApiKey) && token == expectedApiKey);
    }

    private async Task<(Storage.Entities.Host? Host, string? AuthMode)> AuthenticateAgentAsync(HttpContext context, string? token)
    {
        var nodeId = GetNodeId(context);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        // 0. Per-host scoped token ('cpat_...'): the Option A unified credential,
        //    valid on BOTH the WebSocket hub and the HTTP upload endpoints. Looked
        //    up by SHA-256 hash (the raw token is never stored) and verified with a
        //    constant-time compare; revoked tokens never authenticate.
        if (!string.IsNullOrWhiteSpace(token) &&
            token.StartsWith(AgentAuthenticationService.HostTokenPrefix, StringComparison.Ordinal))
        {
            var tokenHash = AgentAuthenticationService.HashToken(token);
            // Match EITHER the active hash or the retained previous hash (the
            // revokeExisting=false transition window); MatchesHostToken then
            // re-verifies with a constant-time compare and honors revocation.
            var tokenHost = await db.Hosts.FirstOrDefaultAsync(
                h => (h.Agent.AgentTokenHash == tokenHash || h.Agent.AgentTokenPreviousHash == tokenHash)
                     && h.Agent.AgentTokenRevokedAt == null);
            if (tokenHost != null && AgentAuthenticationService.MatchesHostToken(tokenHost, token))
            {
                await RecordWebSocketAuthModeAsync(db, tokenHost, AgentAuthModes.HostToken, mismatch: false);
                return (tokenHost, AgentAuthModes.HostToken);
            }
        }

        Storage.Entities.Host? matched = null;

        // 1. Check if token matches a Host ID directly
        if (Guid.TryParse(token, out var parsedHostId))
        {
            var matchedHost = await db.Hosts.FirstOrDefaultAsync(h => h.Id == parsedHostId);
            if (matchedHost != null)
            {
                matched = matchedHost;
            }
        }

        // 2. Check if nodeId matches a Host ID
        if (matched == null && Guid.TryParse(nodeId, out var parsedNodeHostId))
        {
            var matchedHost = await db.Hosts.FirstOrDefaultAsync(h => h.Id == parsedNodeHostId);
            if (matchedHost != null)
            {
                // Verify token if configured
                var expectedApiKey = _apiKeyOptions.CurrentValue.ApiKey;
                if (_apiKeyOptions.CurrentValue.BypassAuth || string.IsNullOrEmpty(expectedApiKey) || token == expectedApiKey || token == parsedNodeHostId.ToString())
                {
                    matched = matchedHost;
                }
            }
        }

        // 3. Check if X-ControlPlane-Hostname matches Hostname
        if (matched == null &&
            context.Request.Headers.TryGetValue("X-ControlPlane-Hostname", out var headerHostname) &&
            !string.IsNullOrWhiteSpace(headerHostname))
        {
            var hName = headerHostname.ToString().Trim().ToLowerInvariant();
            var matchedHost = await db.Hosts.FirstOrDefaultAsync(h => h.Hostname.ToLower() == hName);
            if (matchedHost != null && IsValidToken(token))
            {
                matched = matchedHost;
            }
        }

        // 4. Check if nodeId matches Hostname
        if (matched == null && !string.IsNullOrEmpty(nodeId))
        {
            var matchedHost = await db.Hosts.FirstOrDefaultAsync(h => h.Hostname.ToLower() == nodeId.ToLower());
            if (matchedHost != null)
            {
                var expectedApiKey = _apiKeyOptions.CurrentValue.ApiKey;
                if (_apiKeyOptions.CurrentValue.BypassAuth || string.IsNullOrEmpty(expectedApiKey) || token == expectedApiKey)
                {
                    matched = matchedHost;
                }
            }
        }

        // 4b. Check if nodeId matches Host IP address
        if (matched == null && !string.IsNullOrEmpty(nodeId))
        {
            var matchedHost = await db.Hosts.FirstOrDefaultAsync(h => h.IpAddress.ToLower() == nodeId.ToLower());
            if (matchedHost != null)
            {
                var expectedApiKey = _apiKeyOptions.CurrentValue.ApiKey;
                if (_apiKeyOptions.CurrentValue.BypassAuth || string.IsNullOrEmpty(expectedApiKey) || token == expectedApiKey)
                {
                    matched = matchedHost;
                }
            }
        }

        // 5. In dev bypass mode with an API key match, map by query hostId
        if (matched == null)
        {
            var configuredKey = _apiKeyOptions.CurrentValue.ApiKey;
            if (_apiKeyOptions.CurrentValue.BypassAuth || (!string.IsNullOrEmpty(configuredKey) && token == configuredKey))
            {
                if (context.Request.Query.TryGetValue("hostId", out var qHostId) && Guid.TryParse(qHostId, out var targetId))
                {
                    var targetHost = await db.Hosts.FirstOrDefaultAsync(h => h.Id == targetId);
                    if (targetHost != null) matched = targetHost;
                }
            }
        }

        if (matched == null)
        {
            _logger.LogWarning("Agent connection rejected: Node identifier '{NodeId}' or token did not match any registered host.", nodeId);
            return (null, null);
        }

        // Option A graceful mode: classify HOW this host authenticated and persist
        // the telemetry. Legacy GUID-only WebSocket sessions (branch 1/2/4/4b with
        // the host GUID or bare node-id) stay accepted so unmigrated agents like
        // WIN-TITA-SERVER remain visible, but are flagged HostGuidLegacy — and mark
        // an auth mismatch whenever a master ApiKey or per-host token IS configured,
        // because their HTTP uploads will 401 until the token is rotated/re-adopted.
        var mode = _authService?.ClassifyWebSocketAuthMode(matched, token)
                   ?? ClassifyLegacy(matched, token);

        // Keyless revocation lockout invariant (review fix): a host whose
        // per-host token was REVOKED must not ride the legacy GUID fallback —
        // HTTP uploads already 401 it (AuthenticateUploadAsync's keyless branch
        // requires AgentTokenRevokedAt is null), so accepting the WS session and
        // CLEARING AuthMismatchDetected would hide a real lockout. Reject revoked
        // hosts on the legacy path entirely (branch 0 already rejected revoked
        // cpat_ token STRINGS via its revokedAt==null query).
        if (mode == AgentAuthModes.HostGuidLegacy && matched.Agent.AgentTokenRevokedAt is not null)
        {
            _logger.LogWarning(
                "Agent WebSocket connection rejected for host {Hostname} ({HostId}): per-host token revoked; legacy GUID fallback is disabled while a revocation stamp is set.",
                matched.Hostname, matched.Id);
            return (null, null);
        }

        var apiKeyConfigured = !string.IsNullOrWhiteSpace(_apiKeyOptions.CurrentValue.ApiKey);
        await RecordWebSocketAuthModeAsync(
            db, matched, mode,
            mismatch: apiKeyConfigured && mode == AgentAuthModes.HostGuidLegacy);

        return (matched, mode);
    }

    /// <summary>
    /// Fallback classifier when AgentAuthenticationService is not registered
    /// (legacy construction paths / tests): preserves the pre-Option-A semantics.
    /// </summary>
    private string ClassifyLegacy(Storage.Entities.Host host, string? token)
    {
        if (_apiKeyOptions.CurrentValue.BypassAuth)
        {
            return AgentAuthModes.Bypass;
        }

        if (!string.IsNullOrWhiteSpace(token) &&
            !string.IsNullOrWhiteSpace(_apiKeyOptions.CurrentValue.ApiKey) &&
            token == _apiKeyOptions.CurrentValue.ApiKey)
        {
            return AgentAuthModes.ApiKey;
        }

        return AgentAuthModes.HostGuidLegacy;
    }

    private async Task RecordWebSocketAuthModeAsync(
        ControlPlaneDbContext db,
        Storage.Entities.Host host,
        string mode,
        bool mismatch)
    {
        try
        {
            host.Agent.LastWsAuthMode = mode;
            host.Agent.AuthMismatchDetected = mismatch;
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            // Diagnostics-only: a failed telemetry write must never reject a
            // legitimate agent connection.
            _logger.LogDebug(ex, "Could not persist WS auth mode '{Mode}' for host {HostId}.", mode, host.Id);
        }
    }

    private static string? GetNodeId(HttpContext context)
    {
        if (context.Request.Headers.TryGetValue("X-ControlPlane-Node-Id", out var headerNodeId))
        {
            return headerNodeId.ToString();
        }
        if (context.Request.Query.TryGetValue("nodeId", out var queryNodeId))
        {
            return queryNodeId.ToString();
        }
        return null;
    }

    private async Task ProcessIncomingMessageAsync(Guid hostId, string rawJson, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("type", out var typeProp))
            {
                return;
            }

            var type = typeProp.GetString();
            if (string.Equals(type, "HEARTBEAT", StringComparison.OrdinalIgnoreCase))
            {
                var heartbeat = JsonSerializer.Deserialize<AgentHeartbeatMessage>(rawJson, JsonOptions);
                if (heartbeat != null)
                {
                    await _heartbeatHandler.HandleHeartbeatAsync(hostId, heartbeat, ct);
                }
            }
            else if (string.Equals(type, "FRAME", StringComparison.OrdinalIgnoreCase) && _logConsumer != null)
            {
                var frameEnvelope = JsonSerializer.Deserialize<AgentFrameMessage>(rawJson, JsonOptions);
                if (frameEnvelope != null && frameEnvelope.Frame != null)
                {
                    await _logConsumer.ConsumeFrameAsync(hostId, frameEnvelope.Frame, ct);
                }
            }
            else if (string.Equals(type, "DETACHED_COMMAND_RESPONSE", StringComparison.OrdinalIgnoreCase) && _commandExecutor != null)
            {
                var response = JsonSerializer.Deserialize<AgentDetachedCommandResponse>(rawJson, JsonOptions);
                if (response != null)
                {
                    _commandExecutor.NotifyDetachedResponse(hostId, response);
                }
            }
            else if (string.Equals(type, "REBOOT_COMMENCING", StringComparison.OrdinalIgnoreCase))
            {
                string? jobId = null;
                if (doc.RootElement.TryGetProperty("jobId", out var jProp))
                {
                    jobId = jProp.GetString();
                }
                _connectionManager.NotifyRebootCommencing(hostId, jobId);
            }
            else if (string.Equals(type, "UPDATE_COMMENCING", StringComparison.OrdinalIgnoreCase))
            {
                var targetVersion = doc.RootElement.TryGetProperty("targetVersion", out var tvProp) ? tvProp.GetString() : "unknown";
                var jobId = doc.RootElement.TryGetProperty("jobId", out var jProp) ? jProp.GetString() : "unknown";
                _logger.LogInformation("Host {HostId} commencing agent self-update to version {TargetVersion} (Job {JobId})", hostId, targetVersion, jobId);
            }
            else if (string.Equals(type, "UPDATE_APPLIED", StringComparison.OrdinalIgnoreCase))
            {
                var success = doc.RootElement.TryGetProperty("success", out var sProp) && sProp.GetBoolean();
                var targetVersion = doc.RootElement.TryGetProperty("targetVersion", out var tvProp) ? tvProp.GetString() : "unknown";
                var jobId = doc.RootElement.TryGetProperty("jobId", out var jProp) ? jProp.GetString() : "unknown";
                var err = doc.RootElement.TryGetProperty("error", out var eProp) ? eProp.GetString() : null;

                if (success)
                {
                    _logger.LogInformation("Host {HostId} successfully applied agent update to version {TargetVersion} (Job {JobId})", hostId, targetVersion, jobId);
                }
                else
                {
                    _logger.LogError("Host {HostId} failed to apply agent update to version {TargetVersion} (Job {JobId}): {Error}", hostId, targetVersion, jobId, err);
                }
            }
            else if (string.Equals(type, "ENROLL_TOKEN_ACK", StringComparison.OrdinalIgnoreCase))
            {
                // Route ENROLL_TOKEN_ACK to the connection manager's waiter
                // Never log the raw message (it may contain token prefix info)
                var ack = JsonSerializer.Deserialize<AgentEnrollTokenAckMessage>(rawJson, JsonOptions);
                if (ack != null)
                {
                    _logger.LogDebug("Routing ENROLL_TOKEN_ACK for host {HostId} (requestId={RequestId}, status={Status})",
                        hostId, ack.RequestId, ack.Status);
                    _connectionManager.CompleteEnrollTokenAck(ack);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to deserialize agent message for host {HostId}: {RawJson}", hostId, rawJson);
        }
    }
}
