namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// Canonical API-side mirror of the compiled-in syft --exclude baselines in
/// <c>src/agent/internal/sbom/collector.go</c> (<c>unixExcludes</c> and
/// <c>windowsExcludes</c>). Exposed via <c>GET /api/v1/security/sboms/defaults</c>
/// and on each <see cref="HostSbomStatusDto"/> so operators can inspect the exact
/// defaults in the UI. A parity unit test asserts exact equality with the Go
/// source so the two lists cannot drift silently.
/// </summary>
public static class SbomDefaultExcludes
{
    public const string DynamicMountsNote =
        "Linux hosts also dynamically exclude virtual, network, overlay, ZFS pool, and Kubernetes/Longhorn storage mounts read from /proc/mounts at scan time.";

    public static readonly IReadOnlyList<string> UnixExcludes =
    [
        "./proc/**",
        "./sys/**",
        "./dev/**",
        "./run/**",
        "./tmp/**",
        "./var/lib/containerd/**",
        "./var/lib/docker/**",
        "./var/lib/kubelet/**",
        "./var/lib/containers/**",
        "./data/kubelet/**",
        "./data/containerd/**",
        "./data/docker/**",
        "./data/longhorn/**",
        "./data/replicas/**",
        "./var/lib/longhorn/**",
        "**/kubelet/pods/**",
        "**/kubelet/plugins/**",
        "./var/lib/lxcfs/**",
        "./var/lib/vz/**",
        "./var/lib/lxc/**",
        "./mnt/**",
        "./media/**",
        "**/.cache/**",
        "**/__pycache__/**",
        "**/node_modules/.cache/**",
    ];

    public static readonly IReadOnlyList<string> WindowsExcludes =
    [
        "./Windows/**",
        "./$Recycle.Bin/**",
        "./$WinREAgent/**",
        "./System Volume Information/**",
        "./Recovery/**",
        "./Config.Msi/**",
        "./PerfLogs/**",
        "./Documents and Settings/**",
        "./Users/All Users/**",
        "./Users/Default User/**",
        "./Program Files/WindowsApps/**",
        "./AgentMesh/**",
        "./GitLab-Runner/**",
        "./OneDriveTemp/**",
        "**/OneDrive/**",
        "./$Windows.~WS/**",
        "./SQL2022/**",
        "./XboxGames/**",
        "./SWSetup/**",
        "./ProgramData/Docker/**",
        "./ProgramData/containerd/**",
        "**/AppData/Local/Temp/**",
        "**/AppData/Local/Microsoft/**",
        "**/AppData/Local/Packages/**",
        "**/.cache/**",
        "**/__pycache__/**",
        "**/node_modules/**",
        "**/.nuget/**",
        "**/.cargo/**",
        "**/.m2/**",
        "**/.gradle/**",
        "**/.git/**",
        "**/SteamLibrary/**",
        "**/Program Files (x86)/Steam/**",
        "**/*.vhdx",
        "**/*.vmdk",
        "**/*.iso",
        "**/AppData/Roaming/**",
        "**/Users/*/Downloads/**",
        "**/Users/*/Documents/**",
        "**/Users/*/Videos/**",
        "**/Users/*/Pictures/**",
    ];

    public static IReadOnlyList<string> ForOsFamily(string? osFamily) =>
        osFamily?.Contains("windows", StringComparison.OrdinalIgnoreCase) == true
            ? WindowsExcludes
            : UnixExcludes;

    public static SbomDefaultExcludesDto ToDto() =>
        new(UnixExcludes, WindowsExcludes, DynamicMountsNote);
}

public record SbomDefaultExcludesDto(
    IReadOnlyList<string> Linux,
    IReadOnlyList<string> Windows,
    string DynamicMountsNote
);
