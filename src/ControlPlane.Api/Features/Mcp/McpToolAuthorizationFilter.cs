using System.Security.Claims;
using ControlPlane.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ControlPlane.Api.Features.Mcp;

public enum McpWriteGate
{
    None,
    Cloudflare,
    Authentik,

    /// <summary>
    /// Gated-write SBOM tools (trigger_host_sbom_collection). Default-deny via
    /// ControlPlane:Mcp:AllowSbomWrites=false.
    /// </summary>
    Sbom,

    /// <summary>
    /// Gated-write host auth tools (rotate_host_auth_token). Default-deny via
    /// ControlPlane:Mcp:AllowHostAuthWrites=false. MCP output NEVER contains the
    /// raw token — only the prefix hint and remediation guidance.
    /// </summary>
    HostAuth,

    /// <summary>
    /// Gated-write remediation script tools (stage_script_run, cancel_script_run,
    /// retry_failed_script_hosts). Default-deny via
    /// ControlPlane:Mcp:AllowRemediationScriptWrites=false. Staged runs still
    /// require human approval (SHA-256 verified) before any execution.
    /// </summary>
    RemediationScripts
}

public record McpAuthorizationDecision(bool Allowed, string? Reason = null);

/// <summary>
/// Enforces role-based authorization, optional allowlist/denylist rules, and the
/// Cloudflare write gate for MCP tool invocations, with structured audit logging.
/// </summary>
public class McpToolAuthorizationFilter
{
    public const string McpAuditActor = "AI Agent via MCP";

    private readonly IOptions<McpAuthorizationOptions> _options;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<McpToolAuthorizationFilter> _logger;

    public McpToolAuthorizationFilter(
        IOptions<McpAuthorizationOptions> options,
        IHttpContextAccessor httpContextAccessor,
        ILogger<McpToolAuthorizationFilter> logger)
    {
        _options = options;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public McpAuthorizationDecision CheckToolAccess(string toolName, string requiredRole, bool isCloudflareWrite = false) =>
        CheckToolAccess(toolName, requiredRole, isCloudflareWrite ? McpWriteGate.Cloudflare : McpWriteGate.None);

    public McpAuthorizationDecision CheckToolAccess(string toolName, string requiredRole, McpWriteGate writeGate)
    {
        var user = _httpContextAccessor.HttpContext?.User;
        var decision = Evaluate(user, _options.Value, toolName, requiredRole, writeGate);
        var caller = user?.Identity?.Name ?? "unknown";

        if (!decision.Allowed)
        {
            _logger.LogWarning("MCP tool '{Tool}' denied for caller '{Caller}': {Reason}", toolName, caller, decision.Reason);
        }
        else if (writeGate != McpWriteGate.None)
        {
            _logger.LogInformation("MCP write tool '{Tool}' authorized (Gate={Gate}, InitiatedBy={Actor}, Caller={Caller}).",
                toolName, writeGate, McpAuditActor, caller);
        }

        return decision;
    }

    public McpAuthorizationDecision CheckToolListPolicy(string toolName)
    {
        var decision = EvaluateListPolicy(_options.Value, toolName);
        if (!decision.Allowed)
        {
            var caller = _httpContextAccessor.HttpContext?.User?.Identity?.Name ?? "unknown";
            _logger.LogWarning("MCP tool '{Tool}' denied for caller '{Caller}': {Reason}", toolName, caller, decision.Reason);
        }

        return decision;
    }

    public static McpAuthorizationDecision EvaluateListPolicy(McpAuthorizationOptions opts, string toolName)
    {
        if (opts.DeniedTools is { Count: > 0 } &&
            opts.DeniedTools.Any(t => string.Equals(t?.Trim(), toolName, StringComparison.OrdinalIgnoreCase)))
        {
            return new McpAuthorizationDecision(false, $"Tool '{toolName}' is explicitly denied by MCP policy.");
        }

        if (opts.AllowedTools is { Count: > 0 } &&
            !opts.AllowedTools.Any(t => string.Equals(t?.Trim(), toolName, StringComparison.OrdinalIgnoreCase)))
        {
            return new McpAuthorizationDecision(false, $"Tool '{toolName}' is not present in ControlPlane:Mcp:AllowedTools.");
        }

        return new McpAuthorizationDecision(true);
    }

    public static McpAuthorizationDecision Evaluate(
        ClaimsPrincipal? user,
        McpAuthorizationOptions opts,
        string toolName,
        string requiredRole,
        bool isCloudflareWrite) =>
        Evaluate(user, opts, toolName, requiredRole, isCloudflareWrite ? McpWriteGate.Cloudflare : McpWriteGate.None);

    public static McpAuthorizationDecision Evaluate(
        ClaimsPrincipal? user,
        McpAuthorizationOptions opts,
        string toolName,
        string requiredRole,
        McpWriteGate writeGate)
    {
        var listDecision = EvaluateListPolicy(opts, toolName);
        if (!listDecision.Allowed)
        {
            return listDecision;
        }

        if (user?.Identity?.IsAuthenticated != true)
        {
            return new McpAuthorizationDecision(false, "Authentication required for MCP tool invocation.");
        }

        if (!HasSufficientRole(user, requiredRole))
        {
            return new McpAuthorizationDecision(false, $"Tool '{toolName}' requires role '{requiredRole}'.");
        }

        if (writeGate == McpWriteGate.Cloudflare && !opts.AllowCloudflareWrites)
        {
            return new McpAuthorizationDecision(false,
                "Cloudflare write MCP tools are disabled (set ControlPlane:Mcp:AllowCloudflareWrites=true to enable).");
        }

        if (writeGate == McpWriteGate.Authentik && !opts.AllowAuthentikWrites)
        {
            return new McpAuthorizationDecision(false,
                "Authentik write MCP tools are disabled (set ControlPlane:Mcp:AllowAuthentikWrites=true to enable).");
        }

        if (writeGate == McpWriteGate.Sbom && !opts.AllowSbomWrites)
        {
            return new McpAuthorizationDecision(false,
                "SBOM write MCP tools are disabled (set ControlPlane:Mcp:AllowSbomWrites=true to enable).");
        }

        if (writeGate == McpWriteGate.HostAuth && !opts.AllowHostAuthWrites)
        {
            return new McpAuthorizationDecision(false,
                "Host auth write MCP tools are disabled (set ControlPlane:Mcp:AllowHostAuthWrites=true to enable).");
        }

        if (writeGate == McpWriteGate.RemediationScripts && !opts.AllowRemediationScriptWrites)
        {
            return new McpAuthorizationDecision(false,
                "Remediation script write MCP tools are disabled (set ControlPlane:Mcp:AllowRemediationScriptWrites=true to enable).");
        }

        return new McpAuthorizationDecision(true);
    }

    private static bool HasSufficientRole(ClaimsPrincipal user, string requiredRole)
    {
        if (user.IsInRole(AuthConstants.RoleAdmin))
        {
            return true;
        }
        if (string.Equals(requiredRole, AuthConstants.RoleAdmin, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (user.IsInRole(AuthConstants.RoleOperator))
        {
            return true;
        }
        if (string.Equals(requiredRole, AuthConstants.RoleOperator, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return user.IsInRole(AuthConstants.RoleViewer);
    }
}
