using System.Net;
using System.Security.Cryptography;
using System.Text;
using ControlPlane.Api.Features.Notifications;
using ControlPlane.Api.Features.Security;
using ControlPlane.Api.Storage;
using EFCore.NamingConventions;
using ControlPlane.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ControlPlane.Api.Tests.Notifications;

public class PushNotificationServiceTests : IDisposable
{
    private readonly SharedTestPostgres.TestPostgresDatabase _connection;
    private readonly ServiceProvider _provider;
    private readonly SecretEncryptionService _encryption;
    private readonly VapidKeyService _vapidService;

    public PushNotificationServiceTests()
    {
        _connection = SharedTestPostgres.CreateDatabase();
        _connection.Open();

        var services = new ServiceCollection();
        services.AddDbContext<ControlPlaneDbContext>(opts =>
            opts.UseNpgsql(_connection.ConnectionString).UseSnakeCaseNamingConvention());
        _provider = services.BuildServiceProvider();

        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        db.Database.EnsureCreated();

        _encryption = new SecretEncryptionService(new TestKeyProvider());
        _vapidService = new VapidKeyService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _encryption,
            new StaticOptionsMonitor<PushNotificationOptions>(new PushNotificationOptions()),
            NullLogger<VapidKeyService>.Instance);
    }

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
    }

    private sealed class TestKeyProvider : ISecurityKeyProvider
    {
        private readonly byte[] _key = Encoding.UTF8.GetBytes("12345678901234567890123456789012");
        public byte[] GetMasterKey() => (byte[])_key.Clone();
        public string KeySource => "Test";
        public string? KeyFilePath => null;
    }

    private sealed class StaticOptionsMonitor<T>(T currentValue) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; } = currentValue;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        public List<Uri> RequestedUris { get; } = new();
        public List<string?> AuthHeaders { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUris.Add(request.RequestUri!);
            AuthHeaders.Add(request.Headers.TryGetValues("Authorization", out var vals) ? vals.FirstOrDefault() : null);
            return Task.FromResult(handler(request));
        }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static (string P256dh, string Auth) CreateFakeBrowserKeys()
    {
        var (pub, _) = WebPushCrypto.GenerateVapidKeyPair();
        var auth = WebPushCrypto.ToBase64Url(RandomNumberGenerator.GetBytes(16));
        return (pub, auth);
    }

    [Theory]
    [InlineData("http://fcm.googleapis.com/send/abc", false)]
    [InlineData("https://localhost/push/123", false)]
    [InlineData("https://127.0.0.1/push/123", false)]
    [InlineData("https://10.0.0.5/push/123", false)]
    [InlineData("https://192.168.1.50/push/123", false)]
    [InlineData("https://169.254.169.254/latest/meta-data", false)]
    [InlineData("https://push.homelab.local/abc", false)]
    [InlineData("https://fcm.googleapis.com/fcm/send/valid-endpoint", true)]
    [InlineData("https://web.push.apple.com/QBSomeEndpoint", true)]
    public void TryValidatePushEndpoint_EnforcesHttpsAndBlocksSsrfTargets(string endpoint, bool expectedValid)
    {
        var valid = PushNotificationService.TryValidatePushEndpoint(endpoint, out _, out _);
        Assert.Equal(expectedValid, valid);
    }

    [Fact]
    public async Task UpsertUpdateDelete_EnforcesOwnershipAndEncryptsAuth()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Created));
        var service = new PushNotificationService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _vapidService,
            _encryption,
            new FakeHttpClientFactory(handler),
            new StaticOptionsMonitor<PushNotificationOptions>(new PushNotificationOptions()),
            NullLogger<PushNotificationService>.Instance);

        var (p256dh, auth) = CreateFakeBrowserKeys();
        var created = await service.UpsertAsync("user-1", "Alice", new UpsertPushSubscriptionRequest(
            Endpoint: "https://web.push.apple.com/test-sub-1",
            P256dh: p256dh,
            Auth: auth,
            DeviceLabel: "iPhone (Safari)",
            NotifyWorkflowApproval: true,
            NotifyWorkflowFailed: true,
            NotifyHostOffline: true,
            NotifyWorkflowCompleted: false,
            NotifySecurityAlerts: true));

        // Auth must be encrypted in DB
        using (var scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var entity = await db.PushSubscriptions.FirstAsync(s => s.Id == created.Id);
            Assert.StartsWith(SecretEncryptionService.EnvelopePrefix, entity.AuthEncrypted);
            Assert.Equal(auth, _encryption.Decrypt(entity.AuthEncrypted));
        }

        // Another non-admin user cannot mutate or delete
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.UpdatePreferencesAsync(created.Id, "user-2", isAdmin: false,
                new UpdatePushPreferencesRequest("Other", false, false, false, false, false)));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.DeleteAsync(created.Id, "user-2", isAdmin: false));

        // Owner can update preferences
        var updated = await service.UpdatePreferencesAsync(created.Id, "user-1", isAdmin: false,
            new UpdatePushPreferencesRequest("Alice iPhone", true, true, false, true, true));
        Assert.NotNull(updated);
        Assert.Equal("Alice iPhone", updated.DeviceLabel);
        Assert.False(updated.NotifyHostOffline);
        Assert.True(updated.NotifyWorkflowCompleted);

        Assert.True(await service.DeleteAsync(created.Id, "user-1", isAdmin: false));
        Assert.Empty(await service.ListForUserAsync("user-1", isAdmin: false));
    }

    [Fact]
    public async Task NotifyAsync_FiltersByCategory_AndPrunes410Gone()
    {
        var handler = new FakeHttpMessageHandler(req =>
            req.RequestUri!.AbsolutePath.Contains("expired", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.Gone)
                : new HttpResponseMessage(HttpStatusCode.Created));

        var service = new PushNotificationService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _vapidService,
            _encryption,
            new FakeHttpClientFactory(handler),
            new StaticOptionsMonitor<PushNotificationOptions>(new PushNotificationOptions()),
            NullLogger<PushNotificationService>.Instance);

        var (p1, a1) = CreateFakeBrowserKeys();
        var (p2, a2) = CreateFakeBrowserKeys();

        var active = await service.UpsertAsync("user-1", "Alice", new UpsertPushSubscriptionRequest(
            Endpoint: "https://fcm.googleapis.com/fcm/send/active-device",
            P256dh: p1,
            Auth: a1,
            DeviceLabel: "Pixel 7",
            NotifyWorkflowApproval: true,
            NotifyWorkflowFailed: true,
            NotifyHostOffline: true,
            NotifyWorkflowCompleted: false,
            NotifySecurityAlerts: true));

        var expired = await service.UpsertAsync("user-1", "Alice", new UpsertPushSubscriptionRequest(
            Endpoint: "https://fcm.googleapis.com/fcm/send/expired-device",
            P256dh: p2,
            Auth: a2,
            DeviceLabel: "Old Phone",
            NotifyWorkflowApproval: true,
            NotifyWorkflowFailed: false,
            NotifyHostOffline: false,
            NotifyWorkflowCompleted: false,
            NotifySecurityAlerts: true));

        // WorkflowCompleted is false on both -> 0 requests sent
        await service.NotifyAsync(PushNotificationCategory.WorkflowCompleted, new PushNotificationPayload(
            "Done", "Done", "/?tab=workflows", "done-1"));
        Assert.Empty(handler.RequestedUris);

        // WorkflowApprovalRequired is true on both -> 2 requests sent, expired gets pruned on 410 Gone
        await service.NotifyAsync(PushNotificationCategory.WorkflowApprovalRequired, new PushNotificationPayload(
            "Approval Needed", "Approve reboot", "/?tab=workflows&approvals=open", "approval-1"));

        Assert.Equal(2, handler.RequestedUris.Count);
        Assert.All(handler.AuthHeaders, h => Assert.StartsWith("vapid t=", h));

        var remaining = await service.ListForUserAsync("user-1", isAdmin: false);
        var survivor = Assert.Single(remaining);
        Assert.Equal(active.Id, survivor.Id);
        Assert.NotNull(survivor.LastUsedAt);
        Assert.NotEqual(expired.Id, survivor.Id);
    }

    [Fact]
    public async Task SendTestAsync_ReturnsDeliveredStatus()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Created));
        var service = new PushNotificationService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _vapidService,
            _encryption,
            new FakeHttpClientFactory(handler),
            new StaticOptionsMonitor<PushNotificationOptions>(new PushNotificationOptions()),
            NullLogger<PushNotificationService>.Instance);

        var (p256dh, auth) = CreateFakeBrowserKeys();
        var sub = await service.UpsertAsync("user-1", "Alice", new UpsertPushSubscriptionRequest(
            Endpoint: "https://fcm.googleapis.com/fcm/send/test-device",
            P256dh: p256dh,
            Auth: auth,
            DeviceLabel: "Pixel 7",
            NotifyWorkflowApproval: true,
            NotifyWorkflowFailed: true,
            NotifyHostOffline: true,
            NotifyWorkflowCompleted: false,
            NotifySecurityAlerts: true));

        var result = await service.SendTestAsync(sub.Id, "user-1", isAdmin: false);
        Assert.NotNull(result);
        Assert.True(result.Delivered);
        Assert.Equal(201, result.StatusCode);
    }
}
