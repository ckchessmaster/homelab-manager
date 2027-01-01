namespace ControlPlane.Api.Features.Mcp;

public class McpAuthorizationOptions
{
    public const string SectionName = "ControlPlane:Mcp";

    /// <summary>
    /// Controls whether the 6 gated-write Cloudflare MCP tools may execute mutations.
    /// Defaults to false so read/audit tools can be exposed safely without write access.
    /// </summary>
    public bool AllowCloudflareWrites { get; set; } = false;

    /// <summary>
    /// Controls whether the 2 gated-write Authentik MCP tools may execute mutations.
    /// Kept separate from AllowCloudflareWrites; defaults to false.
    /// </summary>
    public bool AllowAuthentikWrites { get; set; } = false;

    /// <summary>
    /// Controls whether gated-write SBOM MCP tools (trigger_host_sbom_collection)
    /// may dispatch collections. Defaults to false (default-deny).
    /// </summary>
    public bool AllowSbomWrites { get; set; } = false;

    /// <summary>
    /// Controls whether gated-write host auth MCP tools (rotate_host_auth_token)
    /// may mint/rotate per-host tokens. Defaults to false (default-deny). MCP
    /// output NEVER contains the raw token in either state.
    /// </summary>
    public bool AllowHostAuthWrites { get; set; } = false;

    /// <summary>
    /// Controls whether gated-write remediation script MCP tools (stage_script_run,
    /// cancel_script_run, retry_failed_script_hosts) may mutate remediation runs.
    /// Defaults to false (default-deny). Staged runs still require human approval
    /// (PendingApproval + SHA-256 verification) before any execution.
    /// </summary>
    public bool AllowRemediationScriptWrites { get; set; } = false;

    /// <summary>
    /// Optional explicit allowlist of MCP tool names. When null or empty, all tools
    /// allowed by role and write flags are permitted.
    /// </summary>
    public List<string>? AllowedTools { get; set; }

    /// <summary>
    /// Optional explicit denylist of MCP tool names checked before role evaluation.
    /// </summary>
    public List<string>? DeniedTools { get; set; }
}
