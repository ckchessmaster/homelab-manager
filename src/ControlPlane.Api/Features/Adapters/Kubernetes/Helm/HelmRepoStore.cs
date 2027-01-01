using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using ControlPlane.Api.Features.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;

namespace ControlPlane.Api.Features.Adapters.Kubernetes.Helm;

public interface IHelmRepoStore
{
    Task SaveReleaseRepoAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        string repoUrl,
        CancellationToken ct = default);

    Task<string?> GetReleaseRepoAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        CancellationToken ct = default);

    Task RemoveReleaseRepoAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, string>> GetAllMappingsAsync(CancellationToken ct = default);

    /// <summary>
    /// Persists a per-release registry authentication binding. When the binding carries a plaintext
    /// <see cref="HelmReleaseAuthBinding.Password"/>, it is encrypted with AES-256-GCM before storage;
    /// plaintext is never written to the database. If encryption is unavailable, fails, or the binding
    /// is invalid/empty, the binding is NOT persisted (fail closed) and <c>false</c> is returned —
    /// callers MUST surface that failure instead of reporting success. A failed database commit also
    /// returns <c>false</c> after rolling the in-memory state back to the previously committed binding.
    /// </summary>
    /// <returns>true when the binding was committed to the database; false when refused or the commit failed (nothing changed).</returns>
    Task<bool> SaveReleaseAuthAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        HelmReleaseAuthBinding binding,
        CancellationToken ct = default);

    /// <summary>
    /// Returns the stored (encrypted) auth binding for a release, or null when no auth is configured.
    /// </summary>
    Task<HelmReleaseAuthBinding?> GetReleaseAuthAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        CancellationToken ct = default);

    /// <summary>
    /// Removes a release's auth binding from memory and the database atomically. Returns true when
    /// the removal is committed (or no binding existed); false when the DB commit failed and the
    /// binding was restored in memory — callers MUST surface that failure instead of reporting success.
    /// </summary>
    Task<bool> RemoveReleaseAuthAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        CancellationToken ct = default);

    /// <summary>
    /// Returns all stored auth bindings keyed by <see cref="HelmRepoStore.BuildReleaseKey"/>.
    /// </summary>
    Task<IReadOnlyDictionary<string, HelmReleaseAuthBinding>> GetAllAuthBindingsAsync(CancellationToken ct = default);

    /// <summary>
    /// Decrypts the stored password of an auth binding. Returns null when the binding has no password
    /// or decryption fails (e.g. the encryption key changed); callers surface a resolution error
    /// instead of crashing the release list.
    /// </summary>
    string? DecryptPassword(HelmReleaseAuthBinding? binding);
}

public class HelmRepoStore : IHelmRepoStore
{
    public const string SettingsKey = "Helm:ChartRepositories";
    public const string AuthSettingsKey = "Helm:ChartAuthBindings";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<HelmRepoStore> _logger;
    private readonly ISecretEncryptionService? _encryptionService;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _mappings = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, HelmReleaseAuthBinding> _authBindings = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _hydrated;

    public HelmRepoStore(
        IServiceScopeFactory scopeFactory,
        ILogger<HelmRepoStore> logger,
        ISecretEncryptionService? encryptionService = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _encryptionService = encryptionService;
    }

    public async Task SaveReleaseRepoAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        string repoUrl,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoUrl)) return;

        await EnsureHydratedAsync(ct);

        var cleanUrl = repoUrl.Trim();
        var relKey = BuildReleaseKey(clusterId, namespaceName, releaseName);
        _mappings[relKey] = cleanUrl;

        await PersistAsync(ct);
    }

    public async Task<string?> GetReleaseRepoAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        CancellationToken ct = default)
    {
        await EnsureHydratedAsync(ct);

        var relKey = BuildReleaseKey(clusterId, namespaceName, releaseName);
        if (_mappings.TryGetValue(relKey, out var relRepo) && !string.IsNullOrWhiteSpace(relRepo))
        {
            return relRepo;
        }

        return null;
    }

    public async Task RemoveReleaseRepoAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        CancellationToken ct = default)
    {
        await EnsureHydratedAsync(ct);

        var relKey = BuildReleaseKey(clusterId, namespaceName, releaseName);
        if (_mappings.TryRemove(relKey, out _))
        {
            await PersistAsync(ct);
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> GetAllMappingsAsync(CancellationToken ct = default)
    {
        await EnsureHydratedAsync(ct);
        return new Dictionary<string, string>(_mappings, StringComparer.OrdinalIgnoreCase);
    }

    public Task<bool> SaveReleaseAuthAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        HelmReleaseAuthBinding binding,
        CancellationToken ct = default)
    {
        if (binding == null || string.IsNullOrWhiteSpace(binding.AuthType)) return Task.FromResult(false);

        var authType = binding.AuthType.Trim().ToLowerInvariant();
        if (authType is not ("secret" or "credentials")) return Task.FromResult(false);

        return SaveReleaseAuthCoreAsync(clusterId, namespaceName, releaseName, binding, authType, ct);
    }

    private async Task<bool> SaveReleaseAuthCoreAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        HelmReleaseAuthBinding binding,
        string authType,
        CancellationToken ct)
    {
        await EnsureHydratedAsync(ct);

        var relKey = BuildReleaseKey(clusterId, namespaceName, releaseName);

        var stored = binding with
        {
            AuthType = authType,
            SecretName = string.IsNullOrWhiteSpace(binding.SecretName) ? null : binding.SecretName.Trim(),
            SecretNamespace = string.IsNullOrWhiteSpace(binding.SecretNamespace) ? null : binding.SecretNamespace.Trim(),
            Username = string.IsNullOrWhiteSpace(binding.Username) ? null : binding.Username.Trim(),
            Password = null, // never persist plaintext
            UpdatedAt = DateTimeOffset.UtcNow
        };

        if (authType == "credentials")
        {
            if (!string.IsNullOrWhiteSpace(binding.Password))
            {
                if (_encryptionService == null)
                {
                    _logger.LogError(
                        "Secret encryption service unavailable — refusing to persist registry credentials for {Namespace}/{Release}",
                        namespaceName, releaseName);
                    return false;
                }

                try
                {
                    stored = stored with { EncryptedPassword = _encryptionService.Encrypt(binding.Password) };
                }
                catch (Exception ex)
                {
                    // Fail closed: never store credentials unencrypted.
                    _logger.LogError(ex,
                        "Failed to encrypt registry credentials for {Namespace}/{Release} — auth binding NOT persisted",
                        namespaceName, releaseName);
                    return false;
                }
            }
            else if (string.IsNullOrWhiteSpace(binding.EncryptedPassword))
            {
                // Nothing to store for a credentials binding without a password.
                _logger.LogDebug(
                    "Registry credentials binding for {Namespace}/{Release} has no password — nothing to persist",
                    namespaceName, releaseName);
                return false;
            }
        }

        // Swap the in-memory binding and persist atomically under the write lock. If the DB commit
        // fails, restore the previous in-memory state so the store never reports (or re-reads) a
        // binding that was not committed to the database.
        await _writeLock.WaitAsync(ct);
        try
        {
            _authBindings.TryGetValue(relKey, out var previous);
            _authBindings[relKey] = stored;

            if (!await WriteAuthSnapshotAsync(ct))
            {
                if (previous != null)
                {
                    _authBindings[relKey] = previous;
                }
                else
                {
                    _authBindings.TryRemove(relKey, out _);
                }
                return false;
            }

            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<HelmReleaseAuthBinding?> GetReleaseAuthAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        CancellationToken ct = default)
    {
        await EnsureHydratedAsync(ct);

        var relKey = BuildReleaseKey(clusterId, namespaceName, releaseName);
        return _authBindings.TryGetValue(relKey, out var binding) ? binding : null;
    }

    public async Task<bool> RemoveReleaseAuthAsync(
        string clusterId,
        string namespaceName,
        string releaseName,
        CancellationToken ct = default)
    {
        await EnsureHydratedAsync(ct);

        var relKey = BuildReleaseKey(clusterId, namespaceName, releaseName);

        await _writeLock.WaitAsync(ct);
        try
        {
            if (!_authBindings.TryGetValue(relKey, out var previous))
            {
                // Nothing bound — the desired state already holds (idempotent success).
                return true;
            }

            _authBindings.TryRemove(relKey, out _);

            if (!await WriteAuthSnapshotAsync(ct))
            {
                // DB commit failed — restore the binding so in-memory state matches the database.
                _authBindings[relKey] = previous;
                return false;
            }

            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyDictionary<string, HelmReleaseAuthBinding>> GetAllAuthBindingsAsync(CancellationToken ct = default)
    {
        await EnsureHydratedAsync(ct);
        return new Dictionary<string, HelmReleaseAuthBinding>(_authBindings, StringComparer.OrdinalIgnoreCase);
    }

    public string? DecryptPassword(HelmReleaseAuthBinding? binding)
    {
        if (binding == null || string.IsNullOrWhiteSpace(binding.EncryptedPassword)) return null;

        if (_encryptionService == null)
        {
            _logger.LogError("Secret encryption service unavailable — cannot decrypt registry credentials");
            return null;
        }

        try
        {
            return _encryptionService.Decrypt(binding.EncryptedPassword);
        }
        catch (CryptographicException ex)
        {
            _logger.LogWarning(ex, "Failed to decrypt stored registry credentials (encryption key may have changed)");
            return null;
        }
    }

    /// <summary>
    /// Projects a stored auth binding onto the masked public DTO. Never decrypts and never exposes
    /// secrets, tokens, or dockerconfigjson payloads.
    /// </summary>
    public static HelmReleaseAuthDto? ToMaskedDto(HelmReleaseAuthBinding? binding)
    {
        if (binding == null) return null;

        var authType = (binding.AuthType ?? "").Trim().ToLowerInvariant();
        if (authType is "" or "none") return null;

        return new HelmReleaseAuthDto(
            AuthType: authType,
            RegistrySecretName: authType == "secret" ? binding.SecretName : null,
            RegistryUsername: authType == "credentials" ? binding.Username : null,
            // Strict: only a binding that is actually persisted (encrypted form present) reports
            // HasRegistryCredentials. A fresh plaintext-only binding was NOT saved, so it must not
            // claim credentials exist. The bool itself never exposes secret material.
            HasRegistryCredentials: authType == "credentials" && !string.IsNullOrWhiteSpace(binding.EncryptedPassword)
        );
    }

    public static string BuildReleaseKey(string clusterId, string namespaceName, string releaseName) =>
        $"rel:{(clusterId ?? "").Trim().ToLowerInvariant()}:{(namespaceName ?? "").Trim().ToLowerInvariant()}:{(releaseName ?? "").Trim().ToLowerInvariant()}";

    private async Task EnsureHydratedAsync(CancellationToken ct)
    {
        if (_hydrated) return;

        await _writeLock.WaitAsync(ct);
        try
        {
            if (_hydrated) return;

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetService<ControlPlaneDbContext>();
            if (db == null)
            {
                _hydrated = true;
                return;
            }

            var settings = await db.SystemSettings
                .AsNoTracking()
                .Where(s => s.Key == SettingsKey || s.Key == AuthSettingsKey)
                .ToListAsync(ct);

            foreach (var setting in settings)
            {
                if (string.IsNullOrWhiteSpace(setting.ValueJson)) continue;

                if (setting.Key == SettingsKey)
                {
                    var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(setting.ValueJson);
                    if (parsed != null)
                    {
                        foreach (var kv in parsed)
                        {
                            if (!string.IsNullOrWhiteSpace(kv.Key)
                                && kv.Key.StartsWith("rel:", StringComparison.OrdinalIgnoreCase)
                                && !string.IsNullOrWhiteSpace(kv.Value))
                            {
                                _mappings[kv.Key] = kv.Value;
                            }
                        }
                    }
                }
                else if (setting.Key == AuthSettingsKey)
                {
                    var parsedAuth = JsonSerializer.Deserialize<Dictionary<string, HelmReleaseAuthBinding>>(setting.ValueJson);
                    if (parsedAuth != null)
                    {
                        foreach (var kv in parsedAuth)
                        {
                            if (!string.IsNullOrWhiteSpace(kv.Key)
                                && kv.Key.StartsWith("rel:", StringComparison.OrdinalIgnoreCase)
                                && kv.Value != null
                                && !string.IsNullOrWhiteSpace(kv.Value.AuthType))
                            {
                                _authBindings[kv.Key] = kv.Value;
                            }
                        }
                    }
                }
            }

            _hydrated = true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not hydrate Helm repository mappings from SystemSettings");
            _hydrated = true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task PersistAsync(CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetService<ControlPlaneDbContext>();
            if (db == null) return;

            var snapshot = new Dictionary<string, string>(_mappings, StringComparer.OrdinalIgnoreCase);
            var json = JsonSerializer.Serialize(snapshot);

            var existing = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == SettingsKey, ct);
            if (existing == null)
            {
                db.SystemSettings.Add(new SystemSetting
                {
                    Key = SettingsKey,
                    ValueJson = json,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
            }
            else
            {
                existing.ValueJson = json;
                existing.UpdatedAt = DateTimeOffset.UtcNow;
            }

            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist Helm repository mappings to SystemSettings");
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Writes the current auth binding snapshot to SystemSettings. MUST be called while holding
    /// <see cref="_writeLock"/> (callers mutate + persist atomically and restore the previous
    /// in-memory state when this returns false). Returns true only when the DB commit succeeded;
    /// failures are logged AND surfaced so callers never report a phantom success for a binding
    /// that vanishes on restart.
    /// </summary>
    private async Task<bool> WriteAuthSnapshotAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetService<ControlPlaneDbContext>();
            if (db == null) return false;

            var snapshot = new Dictionary<string, HelmReleaseAuthBinding>(_authBindings, StringComparer.OrdinalIgnoreCase);
            var json = JsonSerializer.Serialize(snapshot);

            var existing = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == AuthSettingsKey, ct);
            if (existing == null)
            {
                db.SystemSettings.Add(new SystemSetting
                {
                    Key = AuthSettingsKey,
                    ValueJson = json,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
            }
            else
            {
                existing.ValueJson = json;
                existing.UpdatedAt = DateTimeOffset.UtcNow;
            }

            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist Helm registry auth bindings to SystemSettings");
            return false;
        }
    }
}