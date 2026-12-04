using System.Text.Json;
using ControlPlane.Api.Features.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ControlPlane.Api.Features.Notifications;

public record VapidKeyPair(string PublicKey, string PrivateKey, string Subject);

public interface IVapidKeyService
{
    Task<VapidKeyPair> GetOrCreateKeyPairAsync(CancellationToken ct = default);
}

public class VapidKeyService : IVapidKeyService
{
    internal const string SystemSettingKey = "push.vapid_keys";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISecretEncryptionService _encryption;
    private readonly IOptionsMonitor<PushNotificationOptions> _options;
    private readonly ILogger<VapidKeyService> _logger;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private VapidKeyPair? _cached;

    public VapidKeyService(
        IServiceScopeFactory scopeFactory,
        ISecretEncryptionService encryption,
        IOptionsMonitor<PushNotificationOptions> options,
        ILogger<VapidKeyService> logger)
    {
        _scopeFactory = scopeFactory;
        _encryption = encryption;
        _options = options;
        _logger = logger;
    }

    public async Task<VapidKeyPair> GetOrCreateKeyPairAsync(CancellationToken ct = default)
    {
        var opts = _options.CurrentValue;
        var subject = string.IsNullOrWhiteSpace(opts.VapidSubject)
            ? "mailto:admin@controlplane.local"
            : opts.VapidSubject.Trim();

        if (!string.IsNullOrWhiteSpace(opts.VapidPublicKey) &&
            !string.IsNullOrWhiteSpace(opts.VapidPrivateKey))
        {
            return new VapidKeyPair(opts.VapidPublicKey.Trim(), opts.VapidPrivateKey.Trim(), subject);
        }

        if (_cached is not null)
        {
            return _cached with { Subject = subject };
        }

        await _initLock.WaitAsync(ct);
        try
        {
            if (_cached is not null)
            {
                return _cached with { Subject = subject };
            }

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

            var existing = await db.SystemSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Key == SystemSettingKey, ct);

            if (existing is not null)
            {
                var loaded = Deserialize(existing.ValueJson, subject);
                if (loaded is not null)
                {
                    _cached = loaded;
                    return loaded;
                }
            }

            var (pub, priv) = WebPushCrypto.GenerateVapidKeyPair();
            var stored = new StoredVapidKeys(pub, _encryption.Encrypt(priv));
            var setting = new SystemSetting
            {
                Key = SystemSettingKey,
                ValueJson = JsonSerializer.Serialize(stored),
                UpdatedAt = DateTimeOffset.UtcNow
            };

            db.SystemSettings.Add(setting);
            try
            {
                await db.SaveChangesAsync(ct);
                _logger.LogInformation("Generated and encrypted new VAPID keypair for Web Push notifications.");
                _cached = new VapidKeyPair(pub, priv, subject);
                return _cached;
            }
            catch (DbUpdateException)
            {
                // Multi-replica startup race: another pod created the key first; re-read it.
                db.ChangeTracker.Clear();
                var winner = await db.SystemSettings
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Key == SystemSettingKey, ct);

                if (winner is not null)
                {
                    var loaded = Deserialize(winner.ValueJson, subject);
                    if (loaded is not null)
                    {
                        _cached = loaded;
                        return loaded;
                    }
                }

                throw;
            }
        }
        finally
        {
            _initLock.Release();
        }
    }

    private VapidKeyPair? Deserialize(string valueJson, string subject)
    {
        try
        {
            var stored = JsonSerializer.Deserialize<StoredVapidKeys>(valueJson);
            if (stored is null || string.IsNullOrWhiteSpace(stored.PublicKey) || string.IsNullOrWhiteSpace(stored.EncryptedPrivateKey))
            {
                return null;
            }

            var privateKey = _encryption.Decrypt(stored.EncryptedPrivateKey);
            return new VapidKeyPair(stored.PublicKey, privateKey, subject);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to deserialize stored VAPID keypair; a new keypair will be generated.");
            return null;
        }
    }

    private sealed record StoredVapidKeys(string PublicKey, string EncryptedPrivateKey);
}
