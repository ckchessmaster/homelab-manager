namespace ControlPlane.Api.Storage.Entities;

/// <summary>
/// Singleton configuration row storing the AES-256-GCM encrypted Cloudflare API token
/// and global sync settings.
/// </summary>
public class CloudflareConfig
{
    public int Id { get; set; } = 1;

    public string EncryptedApiToken { get; set; } = string.Empty;

    public int SyncIntervalMinutes { get; set; } = 60;

    public DateTimeOffset? LastTokenCheckAt { get; set; }

    public string? TokenScopesJson { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
