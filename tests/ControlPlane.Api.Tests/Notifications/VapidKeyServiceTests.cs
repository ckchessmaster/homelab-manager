using System.Text;
using System.Text.Json;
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

public class VapidKeyServiceTests : IDisposable
{
    private readonly SharedTestPostgres.TestPostgresDatabase _connection;
    private readonly ServiceProvider _provider;

    public VapidKeyServiceTests()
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

    [Fact]
    public async Task GetOrCreateKeyPairAsync_AutoGeneratesAndEncryptsAtRest_AndReloads()
    {
        var encryption = new SecretEncryptionService(new TestKeyProvider());
        var options = new StaticOptionsMonitor<PushNotificationOptions>(new PushNotificationOptions());
        var scopeFactory = _provider.GetRequiredService<IServiceScopeFactory>();

        var svc1 = new VapidKeyService(scopeFactory, encryption, options, NullLogger<VapidKeyService>.Instance);
        var keys1 = await svc1.GetOrCreateKeyPairAsync();

        Assert.False(string.IsNullOrWhiteSpace(keys1.PublicKey));
        Assert.False(string.IsNullOrWhiteSpace(keys1.PrivateKey));
        Assert.Equal("mailto:admin@controlplane.local", keys1.Subject);

        // Verify persisted value is encrypted with enc:v1:
        using (var scope = _provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var row = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == VapidKeyService.SystemSettingKey);
            Assert.NotNull(row);
            using var doc = JsonDocument.Parse(row.ValueJson);
            var encPrivate = doc.RootElement.GetProperty("EncryptedPrivateKey").GetString();
            Assert.StartsWith(SecretEncryptionService.EnvelopePrefix, encPrivate);
        }

        // Fresh instance must load exact same keys from DB
        var svc2 = new VapidKeyService(scopeFactory, encryption, options, NullLogger<VapidKeyService>.Instance);
        var keys2 = await svc2.GetOrCreateKeyPairAsync();

        Assert.Equal(keys1.PublicKey, keys2.PublicKey);
        Assert.Equal(keys1.PrivateKey, keys2.PrivateKey);
    }

    [Fact]
    public async Task GetOrCreateKeyPairAsync_PrefersConfiguredOverrides()
    {
        var encryption = new SecretEncryptionService(new TestKeyProvider());
        var (pub, priv) = WebPushCrypto.GenerateVapidKeyPair();
        var options = new StaticOptionsMonitor<PushNotificationOptions>(new PushNotificationOptions
        {
            VapidPublicKey = pub,
            VapidPrivateKey = priv,
            VapidSubject = "mailto:ops@homelab.local"
        });

        var svc = new VapidKeyService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            encryption,
            options,
            NullLogger<VapidKeyService>.Instance);

        var resolved = await svc.GetOrCreateKeyPairAsync();

        Assert.Equal(pub, resolved.PublicKey);
        Assert.Equal(priv, resolved.PrivateKey);
        Assert.Equal("mailto:ops@homelab.local", resolved.Subject);

        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.False(await db.SystemSettings.AnyAsync(s => s.Key == VapidKeyService.SystemSettingKey));
    }
}
