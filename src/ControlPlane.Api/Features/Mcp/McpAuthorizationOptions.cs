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
    /// Optional explicit allowlist of MCP tool names. When null or empty, all tools
    /// allowed by role and write flags are permitted.
    /// </summary>
    public List<string>? AllowedTools { get; set; }

    /// <summary>
    /// Optional explicit denylist of MCP tool names checked before role evaluation.
    /// </summary>
    public List<string>? DeniedTools { get; set; }
}
