namespace ControlPlane.Api.Features.Notifications;

public class PushNotificationOptions
{
    public const string SectionName = "Push";

    public bool Enabled { get; set; } = true;

    public string? VapidPublicKey { get; set; }

    public string? VapidPrivateKey { get; set; }

    public string VapidSubject { get; set; } = "mailto:admin@controlplane.local";
}
