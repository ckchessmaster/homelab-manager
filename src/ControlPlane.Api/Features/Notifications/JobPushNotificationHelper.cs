namespace ControlPlane.Api.Features.Notifications;

public static class JobPushNotificationHelper
{
    public static void DispatchJobStatusNotification(
        IPushNotificationService? pushNotifications,
        Guid jobId,
        Guid? hostId,
        string? hostName,
        string? pipelineId,
        string? previousStatus,
        string status,
        string? activeStep,
        string? failureReason)
    {
        if (pushNotifications is null || string.Equals(previousStatus, status, StringComparison.Ordinal))
        {
            return;
        }

        var isAdhoc = string.Equals(pipelineId, "adhoc-command", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(pipelineId, "command", StringComparison.OrdinalIgnoreCase);
        var hostLabel = string.IsNullOrWhiteSpace(hostName) ? "managed host" : hostName;

        PushNotificationCategory? category = null;
        PushNotificationPayload? payload = null;

        if (string.Equals(status, "AwaitingApproval", StringComparison.OrdinalIgnoreCase))
        {
            category = PushNotificationCategory.WorkflowApprovalRequired;
            payload = new PushNotificationPayload(
                Title: $"Reboot Approval Required: {hostLabel}",
                Body: string.IsNullOrWhiteSpace(activeStep)
                    ? $"Workflow on {hostLabel} is waiting for operator reboot approval."
                    : $"{activeStep} on {hostLabel} requires operator approval.",
                Url: "/?tab=workflows&approvals=open",
                Tag: $"approval-{jobId}",
                JobId: jobId,
                HostId: hostId
            );
        }
        else if (!isAdhoc && (string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(status, "RolledBack", StringComparison.OrdinalIgnoreCase)))
        {
            category = PushNotificationCategory.WorkflowFailed;
            var verb = string.Equals(status, "RolledBack", StringComparison.OrdinalIgnoreCase) ? "Rolled Back" : "Failed";
            payload = new PushNotificationPayload(
                Title: $"Workflow {verb}: {hostLabel}",
                Body: string.IsNullOrWhiteSpace(failureReason)
                    ? $"Pipeline '{pipelineId ?? "upgrade"}' {verb.ToLowerInvariant()} on {hostLabel}."
                    : failureReason,
                Url: "/?tab=workflows",
                Tag: $"job-failed-{jobId}",
                JobId: jobId,
                HostId: hostId
            );
        }
        else if (!isAdhoc && string.Equals(status, "Completed", StringComparison.OrdinalIgnoreCase))
        {
            category = PushNotificationCategory.WorkflowCompleted;
            payload = new PushNotificationPayload(
                Title: $"Workflow Completed: {hostLabel}",
                Body: $"Pipeline '{pipelineId ?? "upgrade"}' completed cleanly on {hostLabel}.",
                Url: "/?tab=workflows",
                Tag: $"job-completed-{jobId}",
                JobId: jobId,
                HostId: hostId
            );
        }

        if (category.HasValue && payload is not null)
        {
            _ = pushNotifications.NotifyAsync(category.Value, payload, CancellationToken.None);
        }
    }
}
