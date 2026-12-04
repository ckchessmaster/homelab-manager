using System.Security.Claims;
using ControlPlane.Api.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace ControlPlane.Api.Features.Notifications;

public static class PushNotificationEndpoints
{
    public static IEndpointRouteBuilder MapPushNotificationEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/v1/push")
            .WithTags("Push Notifications")
            .RequireAuthorization(AuthConstants.RequireViewer);

        group.MapGet("/vapid-public-key", async (
            IVapidKeyService vapidKeyService,
            IOptionsMonitor<PushNotificationOptions> options,
            CancellationToken ct) =>
        {
            if (!options.CurrentValue.Enabled)
            {
                return Results.Ok(new VapidPublicKeyResponse(Enabled: false, PublicKey: string.Empty));
            }

            var keys = await vapidKeyService.GetOrCreateKeyPairAsync(ct);
            return Results.Ok(new VapidPublicKeyResponse(Enabled: true, PublicKey: keys.PublicKey));
        })
        .WithName("GetVapidPublicKey")
        .WithSummary("Get the server VAPID public key for Web Push subscription");

        group.MapGet("/subscriptions", async (
            ClaimsPrincipal user,
            IPushNotificationService pushService,
            CancellationToken ct) =>
        {
            var (userId, _, isAdmin) = ResolveUserIdentity(user);
            var subscriptions = await pushService.ListForUserAsync(userId, isAdmin, ct);
            return Results.Ok(subscriptions);
        })
        .WithName("ListPushSubscriptions")
        .WithSummary("List Web Push subscriptions for the current authenticated user");

        group.MapPost("/subscriptions", async (
            [FromBody] UpsertPushSubscriptionRequest request,
            ClaimsPrincipal user,
            IPushNotificationService pushService,
            CancellationToken ct) =>
        {
            try
            {
                var (userId, userName, _) = ResolveUserIdentity(user);
                var sub = await pushService.UpsertAsync(userId, userName, request, ct);
                return Results.Ok(sub);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        })
        .WithName("UpsertPushSubscription")
        .WithSummary("Register or update a Web Push subscription for the current device");

        group.MapPut("/subscriptions/{id:guid}/preferences", async (
            Guid id,
            [FromBody] UpdatePushPreferencesRequest request,
            ClaimsPrincipal user,
            IPushNotificationService pushService,
            CancellationToken ct) =>
        {
            try
            {
                var (userId, _, isAdmin) = ResolveUserIdentity(user);
                var updated = await pushService.UpdatePreferencesAsync(id, userId, isAdmin, request, ct);
                return updated is null ? Results.NotFound(new { message = "Push subscription not found." }) : Results.Ok(updated);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Forbid();
            }
        })
        .WithName("UpdatePushPreferences")
        .WithSummary("Update notification event preferences for a subscribed device");

        group.MapDelete("/subscriptions/{id:guid}", async (
            Guid id,
            ClaimsPrincipal user,
            IPushNotificationService pushService,
            CancellationToken ct) =>
        {
            try
            {
                var (userId, _, isAdmin) = ResolveUserIdentity(user);
                var deleted = await pushService.DeleteAsync(id, userId, isAdmin, ct);
                return deleted ? Results.NoContent() : Results.NotFound(new { message = "Push subscription not found." });
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Forbid();
            }
        })
        .WithName("DeletePushSubscription")
        .WithSummary("Remove a registered Web Push subscription");

        group.MapPost("/subscriptions/{id:guid}/test", async (
            Guid id,
            ClaimsPrincipal user,
            IPushNotificationService pushService,
            CancellationToken ct) =>
        {
            try
            {
                var (userId, _, isAdmin) = ResolveUserIdentity(user);
                var result = await pushService.SendTestAsync(id, userId, isAdmin, ct);
                return result is null ? Results.NotFound(new { message = "Push subscription not found." }) : Results.Ok(result);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Forbid();
            }
        })
        .WithName("SendTestPushNotification")
        .WithSummary("Send a live test push notification to the specified subscribed device");

        return routes;
    }

    internal static (string UserId, string UserName, bool IsAdmin) ResolveUserIdentity(ClaimsPrincipal user)
    {
        var userId =
            user.FindFirstValue("sub") ??
            user.FindFirstValue(ClaimTypes.NameIdentifier) ??
            user.FindFirstValue("preferred_username") ??
            user.Identity?.Name ??
            "api-key-admin";

        var userName =
            user.Identity?.Name ??
            user.FindFirstValue("preferred_username") ??
            user.FindFirstValue("name") ??
            user.FindFirstValue(ClaimTypes.Email) ??
            userId;

        var isAdmin = user.IsInRole(AuthConstants.RoleAdmin);
        return (userId, userName, isAdmin);
    }
}
