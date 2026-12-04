namespace ControlPlane.Api.Features.Notifications;

public static class PushNotificationExtensions
{
    public static IServiceCollection AddPushNotifications(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<PushNotificationOptions>(
            configuration.GetSection(PushNotificationOptions.SectionName));

        // Standard TLS verification ONLY for external Web Push services (Apple/Google/Mozilla).
        services.AddHttpClient(PushNotificationService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        });

        services.AddSingleton<IVapidKeyService, VapidKeyService>();
        services.AddSingleton<IPushNotificationService, PushNotificationService>();

        return services;
    }
}
