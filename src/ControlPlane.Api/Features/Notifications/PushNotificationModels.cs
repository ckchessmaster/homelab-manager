namespace ControlPlane.Api.Features.Notifications;

public enum PushNotificationCategory
{
    WorkflowApprovalRequired,
    WorkflowFailed,
    HostOffline,
    WorkflowCompleted,
    Test
}

public record PushNotificationPayload(
    string Title,
    string Body,
    string Url,
    string Tag,
    Guid? JobId = null,
    Guid? HostId = null
);

public record VapidPublicKeyResponse(
    bool Enabled,
    string PublicKey
);

public record PushSubscriptionDto(
    Guid Id,
    string UserId,
    string UserName,
    string DeviceLabel,
    string Endpoint,
    bool NotifyWorkflowApproval,
    bool NotifyWorkflowFailed,
    bool NotifyHostOffline,
    bool NotifyWorkflowCompleted,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    int FailureCount
);

public record UpsertPushSubscriptionRequest(
    string Endpoint,
    string P256dh,
    string Auth,
    string? DeviceLabel,
    bool? NotifyWorkflowApproval,
    bool? NotifyWorkflowFailed,
    bool? NotifyHostOffline,
    bool? NotifyWorkflowCompleted
);

public record UpdatePushPreferencesRequest(
    string? DeviceLabel,
    bool NotifyWorkflowApproval,
    bool NotifyWorkflowFailed,
    bool NotifyHostOffline,
    bool NotifyWorkflowCompleted
);

public record SendTestPushResponse(
    bool Delivered,
    int StatusCode,
    string Message
);
