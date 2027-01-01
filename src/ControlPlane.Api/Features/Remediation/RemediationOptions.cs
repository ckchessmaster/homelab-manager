namespace ControlPlane.Api.Features.Remediation;

/// <summary>
/// Configuration for remediation full-log archiving (bound to
/// ControlPlane:RemediationLogs). S3 credentials must come from a Kubernetes
/// Secret / environment variables — never committed, never logged, never
/// returned in API/MCP responses.
/// </summary>
public class RemediationOptions
{
    public const string SectionName = "ControlPlane:RemediationLogs";

    /// <summary>
    /// 'Auto' (default — S3 when S3Endpoint + S3Bucket are configured, else Local),
    /// 'S3' (SeaweedFS S3-compatible gateway), or 'Local' (disk PVC fallback).
    /// </summary>
    public string Provider { get; set; } = "Auto";

    /// <summary>SeaweedFS S3 gateway endpoint (e.g. https://seaweedfs.example.com:8333).</summary>
    public string? S3Endpoint { get; set; }

    public string S3Bucket { get; set; } = "controlplane-remediation-logs";

    public string S3Region { get; set; } = "us-east-1";

    /// <summary>AWS access key id (secret — env/secret only).</summary>
    public string? S3AccessKey { get; set; }

    /// <summary>AWS secret access key (secret — env/secret only).</summary>
    public string? S3SecretKey { get; set; }

    /// <summary>Path-style addressing (default true for SeaweedFS S3 gateways).</summary>
    public bool S3UsePathStyle { get; set; } = true;

    /// <summary>Local disk archive root (RWX PVC in cluster mode; temp fallback otherwise).</summary>
    public string LocalPath { get; set; } = "/app/script-logs";

    /// <summary>Maximum compressed log upload per stream (default 50 MiB).</summary>
    public int MaxLogUploadBytes { get; set; } = 52_428_800;

    /// <summary>Maximum UNCOMPRESSED log per stream — gzip-bomb cap (default 256 MiB).</summary>
    public int MaxLogUncompressedBytes { get; set; } = 268_435_456;

    /// <summary>UTF-8 safe preview head budget (default 16 KiB).</summary>
    public int PreviewHeadBytes { get; set; } = 16_384;

    /// <summary>UTF-8 safe preview tail budget (default 48 KiB).</summary>
    public int PreviewTailBytes { get; set; } = 49_152;
}