namespace ControlPlane.Api.Storage.Entities;

/// <summary>
/// Represents a registered browser/PWA Web Push subscription for an authenticated user device.
/// </summary>
public class PushSubscription
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string UserId { get; set; } = string.Empty;

    public string UserName { get; set; } = string.Empty;

    public string DeviceLabel { get; set; } = string.Empty;

    public string Endpoint { get; set; } = string.Empty;

    public string P256dh { get; set; } = string.Empty;

    /// <summary>
    /// AES-256-GCM encrypted Web Push auth secret (enc:v1:...).
    /// </summary>
    public string AuthEncrypted { get; set; } = string.Empty;

    public bool NotifyWorkflowApproval { get; set; } = true;

    public bool NotifyWorkflowFailed { get; set; } = true;

    public bool NotifyHostOffline { get; set; } = true;

    public bool NotifyWorkflowCompleted { get; set; }

    /// <summary>
    /// Opt-in for Web Push alerts when newly detected Critical/High security findings appear.
    /// </summary>
    public bool NotifySecurityAlerts { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? LastUsedAt { get; set; }

    public int FailureCount { get; set; }
}
