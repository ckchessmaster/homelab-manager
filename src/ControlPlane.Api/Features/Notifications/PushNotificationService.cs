using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using ControlPlane.Api.Features.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ControlPlane.Api.Features.Notifications;

public interface IPushNotificationService
{
    Task<IReadOnlyList<PushSubscriptionDto>> ListForUserAsync(string userId, bool isAdmin, CancellationToken ct = default);
    Task<PushSubscriptionDto> UpsertAsync(string userId, string userName, UpsertPushSubscriptionRequest request, CancellationToken ct = default);
    Task<PushSubscriptionDto?> UpdatePreferencesAsync(Guid id, string userId, bool isAdmin, UpdatePushPreferencesRequest request, CancellationToken ct = default);
    Task<bool> DeleteAsync(Guid id, string userId, bool isAdmin, CancellationToken ct = default);
    Task<SendTestPushResponse?> SendTestAsync(Guid id, string userId, bool isAdmin, CancellationToken ct = default);
    Task NotifyAsync(PushNotificationCategory category, PushNotificationPayload payload, CancellationToken ct = default);
}

public class PushNotificationService : IPushNotificationService
{
    public const string HttpClientName = "WebPush";
    private const int MaxConsecutiveFailures = 10;
    private const int MaxConcurrentDeliveries = 8;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IVapidKeyService _vapidKeyService;
    private readonly ISecretEncryptionService _encryption;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptionsMonitor<PushNotificationOptions> _options;
    private readonly ILogger<PushNotificationService> _logger;

    public PushNotificationService(
        IServiceScopeFactory scopeFactory,
        IVapidKeyService vapidKeyService,
        ISecretEncryptionService encryption,
        IHttpClientFactory httpClientFactory,
        IOptionsMonitor<PushNotificationOptions> options,
        ILogger<PushNotificationService> logger)
    {
        _scopeFactory = scopeFactory;
        _vapidKeyService = vapidKeyService;
        _encryption = encryption;
        _httpClientFactory = httpClientFactory;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<PushSubscriptionDto>> ListForUserAsync(string userId, bool isAdmin, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var items = await db.PushSubscriptions
            .AsNoTracking()
            .Where(s => s.UserId == userId)
            .ToListAsync(ct);

        return items
            .OrderByDescending(s => s.CreatedAt)
            .Select(ToDto)
            .ToList();
    }

    public async Task<PushSubscriptionDto> UpsertAsync(
        string userId,
        string userName,
        UpsertPushSubscriptionRequest request,
        CancellationToken ct = default)
    {
        ValidateSubscriptionRequest(request);

        var normalizedEndpoint = request.Endpoint.Trim();
        var normalizedP256dh = request.P256dh.Trim();
        var encryptedAuth = _encryption.Encrypt(request.Auth.Trim());
        var deviceLabel = string.IsNullOrWhiteSpace(request.DeviceLabel)
            ? "Mobile Device"
            : request.DeviceLabel.Trim()[..Math.Min(150, request.DeviceLabel.Trim().Length)];

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var existing = await db.PushSubscriptions
            .FirstOrDefaultAsync(s => s.Endpoint == normalizedEndpoint, ct);

        if (existing is not null)
        {
            existing.UserId = userId;
            existing.UserName = userName;
            existing.DeviceLabel = deviceLabel;
            existing.P256dh = normalizedP256dh;
            existing.AuthEncrypted = encryptedAuth;
            existing.FailureCount = 0;

            if (request.NotifyWorkflowApproval.HasValue)
                existing.NotifyWorkflowApproval = request.NotifyWorkflowApproval.Value;
            if (request.NotifyWorkflowFailed.HasValue)
                existing.NotifyWorkflowFailed = request.NotifyWorkflowFailed.Value;
            if (request.NotifyHostOffline.HasValue)
                existing.NotifyHostOffline = request.NotifyHostOffline.Value;
            if (request.NotifyWorkflowCompleted.HasValue)
                existing.NotifyWorkflowCompleted = request.NotifyWorkflowCompleted.Value;
            if (request.NotifySecurityAlerts.HasValue)
                existing.NotifySecurityAlerts = request.NotifySecurityAlerts.Value;

            await db.SaveChangesAsync(ct);
            return ToDto(existing);
        }

        var created = new PushSubscription
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            UserName = userName,
            DeviceLabel = deviceLabel,
            Endpoint = normalizedEndpoint,
            P256dh = normalizedP256dh,
            AuthEncrypted = encryptedAuth,
            NotifyWorkflowApproval = request.NotifyWorkflowApproval ?? true,
            NotifyWorkflowFailed = request.NotifyWorkflowFailed ?? true,
            NotifyHostOffline = request.NotifyHostOffline ?? true,
            NotifyWorkflowCompleted = request.NotifyWorkflowCompleted ?? false,
            NotifySecurityAlerts = request.NotifySecurityAlerts ?? true,
            CreatedAt = DateTimeOffset.UtcNow,
            FailureCount = 0
        };

        db.PushSubscriptions.Add(created);
        await db.SaveChangesAsync(ct);
        return ToDto(created);
    }

    public async Task<PushSubscriptionDto?> UpdatePreferencesAsync(
        Guid id,
        string userId,
        bool isAdmin,
        UpdatePushPreferencesRequest request,
        CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var sub = await db.PushSubscriptions.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (sub is null) return null;
        if (!isAdmin && !string.Equals(sub.UserId, userId, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("You do not own this push subscription.");
        }

        if (!string.IsNullOrWhiteSpace(request.DeviceLabel))
        {
            var trimmed = request.DeviceLabel.Trim();
            sub.DeviceLabel = trimmed[..Math.Min(150, trimmed.Length)];
        }

        sub.NotifyWorkflowApproval = request.NotifyWorkflowApproval;
        sub.NotifyWorkflowFailed = request.NotifyWorkflowFailed;
        sub.NotifyHostOffline = request.NotifyHostOffline;
        sub.NotifyWorkflowCompleted = request.NotifyWorkflowCompleted;
        sub.NotifySecurityAlerts = request.NotifySecurityAlerts;

        await db.SaveChangesAsync(ct);
        return ToDto(sub);
    }

    public async Task<bool> DeleteAsync(Guid id, string userId, bool isAdmin, CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var sub = await db.PushSubscriptions.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (sub is null) return false;
        if (!isAdmin && !string.Equals(sub.UserId, userId, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("You do not own this push subscription.");
        }

        db.PushSubscriptions.Remove(sub);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<SendTestPushResponse?> SendTestAsync(Guid id, string userId, bool isAdmin, CancellationToken ct = default)
    {
        if (!_options.CurrentValue.Enabled)
        {
            return new SendTestPushResponse(false, StatusCodes.Status503ServiceUnavailable, "Push notifications are disabled on this server.");
        }

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var sub = await db.PushSubscriptions.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (sub is null) return null;
        if (!isAdmin && !string.Equals(sub.UserId, userId, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("You do not own this push subscription.");
        }

        var vapid = await _vapidKeyService.GetOrCreateKeyPairAsync(ct);
        var payload = new PushNotificationPayload(
            Title: "ControlPlane Test Notification",
            Body: $"Push alerts are active for {sub.DeviceLabel}.",
            Url: "/?tab=settings&settingsTab=notifications",
            Tag: "controlplane-test"
        );

        var outcome = await SendToSubscriptionAsync(sub, PushNotificationCategory.Test, payload, vapid, ct);
        await ApplyOutcomesAsync(db, [outcome], ct);

        return new SendTestPushResponse(
            Delivered: outcome.Succeeded,
            StatusCode: outcome.StatusCode,
            Message: outcome.Succeeded
                ? "Test notification delivered to push service."
                : outcome.ShouldDelete
                    ? "Push subscription expired or was revoked by browser (removed)."
                    : $"Push service returned HTTP {outcome.StatusCode}."
        );
    }

    public async Task NotifyAsync(PushNotificationCategory category, PushNotificationPayload payload, CancellationToken ct = default)
    {
        if (!_options.CurrentValue.Enabled)
        {
            return;
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

            var query = db.PushSubscriptions.AsNoTracking();
            query = category switch
            {
                PushNotificationCategory.WorkflowApprovalRequired => query.Where(s => s.NotifyWorkflowApproval),
                PushNotificationCategory.WorkflowFailed => query.Where(s => s.NotifyWorkflowFailed),
                PushNotificationCategory.HostOffline => query.Where(s => s.NotifyHostOffline),
                PushNotificationCategory.WorkflowCompleted => query.Where(s => s.NotifyWorkflowCompleted),
                PushNotificationCategory.CriticalSecurityFinding => query.Where(s => s.NotifySecurityAlerts),
                _ => query
            };

            var targets = await query.ToListAsync(ct);
            if (targets.Count == 0)
            {
                return;
            }

            var vapid = await _vapidKeyService.GetOrCreateKeyPairAsync(ct);
            var outcomes = new ConcurrentBag<DeliveryOutcome>();
            using var gate = new SemaphoreSlim(MaxConcurrentDeliveries, MaxConcurrentDeliveries);

            var tasks = targets.Select(async sub =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var outcome = await SendToSubscriptionAsync(sub, category, payload, vapid, ct);
                    outcomes.Add(outcome);
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks);
            await ApplyOutcomesAsync(db, outcomes, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Unexpected error dispatching Web Push notifications for category {Category}", category);
        }
    }

    private async Task<DeliveryOutcome> SendToSubscriptionAsync(
        PushSubscription sub,
        PushNotificationCategory category,
        PushNotificationPayload payload,
        VapidKeyPair vapid,
        CancellationToken ct)
    {
        try
        {
            if (!TryValidatePushEndpoint(sub.Endpoint, out var endpointUri, out var reason))
            {
                _logger.LogWarning("Skipping push subscription {SubId} due to invalid endpoint: {Reason}", sub.Id, reason);
                return new DeliveryOutcome(sub.Id, Succeeded: false, ShouldDelete: true, StatusCode: 0);
            }

            var userPublicKey = WebPushCrypto.FromBase64Url(sub.P256dh);
            var userAuthSecret = WebPushCrypto.FromBase64Url(_encryption.Decrypt(sub.AuthEncrypted));

            var wirePayload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                title = payload.Title,
                body = payload.Body,
                url = payload.Url,
                tag = payload.Tag,
                category = category.ToString(),
                jobId = payload.JobId,
                hostId = payload.HostId
            });

            var encryptedBody = WebPushCrypto.EncryptPayload(wirePayload, userPublicKey, userAuthSecret);
            var vapidAuth = WebPushCrypto.CreateVapidAuthorizationHeader(
                endpointUri,
                vapid.Subject,
                vapid.PublicKey,
                vapid.PrivateKey);

            using var request = new HttpRequestMessage(HttpMethod.Post, endpointUri);
            request.Content = new ByteArrayContent(encryptedBody);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Content.Headers.ContentEncoding.Add("aes128gcm");
            request.Headers.TryAddWithoutValidation("Authorization", vapidAuth);
            request.Headers.TryAddWithoutValidation("TTL", "86400");
            request.Headers.TryAddWithoutValidation(
                "Urgency",
                category is PushNotificationCategory.WorkflowApprovalRequired or PushNotificationCategory.WorkflowFailed or PushNotificationCategory.HostOffline or PushNotificationCategory.CriticalSecurityFinding
                    ? "high"
                    : "normal");

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, ct);
            var statusCode = (int)response.StatusCode;

            if (response.IsSuccessStatusCode)
            {
                return new DeliveryOutcome(sub.Id, Succeeded: true, ShouldDelete: false, StatusCode: statusCode);
            }

            var isGone = response.StatusCode is HttpStatusCode.Gone or HttpStatusCode.NotFound;
            if (isGone)
            {
                _logger.LogInformation("Web Push subscription {SubId} returned {StatusCode}; removing expired subscription.", sub.Id, statusCode);
            }
            else
            {
                _logger.LogWarning("Web Push delivery for subscription {SubId} failed with HTTP {StatusCode}.", sub.Id, statusCode);
            }

            return new DeliveryOutcome(sub.Id, Succeeded: false, ShouldDelete: isGone, StatusCode: statusCode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Web Push delivery error for subscription {SubId}", sub.Id);
            return new DeliveryOutcome(sub.Id, Succeeded: false, ShouldDelete: false, StatusCode: 0);
        }
    }

    private async Task ApplyOutcomesAsync(
        ControlPlaneDbContext db,
        IEnumerable<DeliveryOutcome> outcomes,
        CancellationToken ct)
    {
        var list = outcomes.ToList();
        if (list.Count == 0) return;

        var ids = list.Select(o => o.SubscriptionId).Distinct().ToList();
        var tracked = await db.PushSubscriptions
            .Where(s => ids.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct);

        foreach (var outcome in list)
        {
            if (!tracked.TryGetValue(outcome.SubscriptionId, out var entity)) continue;

            if (outcome.ShouldDelete)
            {
                db.PushSubscriptions.Remove(entity);
            }
            else if (outcome.Succeeded)
            {
                entity.FailureCount = 0;
                entity.LastUsedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                entity.FailureCount += 1;
                if (entity.FailureCount >= MaxConsecutiveFailures)
                {
                    _logger.LogInformation("Removing push subscription {SubId} after {Count} consecutive failures.", entity.Id, entity.FailureCount);
                    db.PushSubscriptions.Remove(entity);
                }
            }
        }

        await db.SaveChangesAsync(ct);
    }

    public static void ValidateSubscriptionRequest(UpsertPushSubscriptionRequest request)
    {
        if (!TryValidatePushEndpoint(request.Endpoint, out _, out var reason))
        {
            throw new ArgumentException(reason, nameof(request));
        }

        byte[] p256dh;
        byte[] auth;
        try
        {
            p256dh = WebPushCrypto.FromBase64Url(request.P256dh);
        }
        catch (Exception ex)
        {
            throw new ArgumentException("Invalid p256dh key format.", nameof(request), ex);
        }

        if (p256dh.Length != 65 || p256dh[0] != 0x04)
        {
            throw new ArgumentException("p256dh must be a 65-byte uncompressed P-256 public key.", nameof(request));
        }

        try
        {
            auth = WebPushCrypto.FromBase64Url(request.Auth);
        }
        catch (Exception ex)
        {
            throw new ArgumentException("Invalid auth secret format.", nameof(request), ex);
        }

        if (auth.Length != 16)
        {
            throw new ArgumentException("auth secret must be 16 bytes.", nameof(request));
        }
    }

    public static bool TryValidatePushEndpoint(string? endpoint, out Uri uri, out string error)
    {
        uri = null!;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(endpoint) || endpoint.Trim().Length > 2048)
        {
            error = "Push subscription endpoint URL is required and must be <= 2048 characters.";
            return false;
        }

        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var parsed) ||
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "Push subscription endpoint must be a valid HTTPS URL.";
            return false;
        }

        var host = parsed.DnsSafeHost.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(host) ||
            host == "localhost" ||
            host.EndsWith(".localhost", StringComparison.Ordinal) ||
            host.EndsWith(".local", StringComparison.Ordinal) ||
            host.EndsWith(".internal", StringComparison.Ordinal))
        {
            error = "Push subscription endpoint host cannot target localhost or internal addresses.";
            return false;
        }

        if (IPAddress.TryParse(host, out var ip) && IsDisallowedIp(ip))
        {
            error = "Push subscription endpoint cannot target private, loopback, or link-local IP addresses.";
            return false;
        }

        uri = parsed;
        return true;
    }

    private static bool IsDisallowedIp(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            return bytes[0] == 10 ||
                   bytes[0] == 127 ||
                   bytes[0] == 0 ||
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168) ||
                   (bytes[0] == 169 && bytes[1] == 254);
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast)
            {
                return true;
            }

            var bytes = ip.GetAddressBytes();
            // Unique Local Address fc00::/7
            if ((bytes[0] & 0xfe) == 0xfc)
            {
                return true;
            }
        }

        return false;
    }

    private static PushSubscriptionDto ToDto(PushSubscription s) => new(
        Id: s.Id,
        UserId: s.UserId,
        UserName: s.UserName,
        DeviceLabel: s.DeviceLabel,
        Endpoint: s.Endpoint,
        NotifyWorkflowApproval: s.NotifyWorkflowApproval,
        NotifyWorkflowFailed: s.NotifyWorkflowFailed,
        NotifyHostOffline: s.NotifyHostOffline,
        NotifyWorkflowCompleted: s.NotifyWorkflowCompleted,
        NotifySecurityAlerts: s.NotifySecurityAlerts,
        CreatedAt: s.CreatedAt,
        LastUsedAt: s.LastUsedAt,
        FailureCount: s.FailureCount
    );

    private sealed record DeliveryOutcome(Guid SubscriptionId, bool Succeeded, bool ShouldDelete, int StatusCode);
}
