using System.Text;
using System.Text.Json;
using ControlPlane.Api.Features.Adapters.Kubernetes.Helm;
using ControlPlane.Api.Features.Security;
using ControlPlane.Api.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Persistence tests for the per-release Helm registry auth bindings stored under
/// SystemSettings key 'Helm:ChartAuthBindings'. Runs against SQLite to prove the contract is
/// provider-portable (dual-topology invariant) and to verify AES-256-GCM encryption at rest:
/// the raw database JSON must never contain plaintext passwords.
/// </summary>
public class HelmRepoStoreTests : IDisposable
{
    private readonly string _dbFile;
    private readonly DbContextOptions<ControlPlaneDbContext> _dbOptions;

    public HelmRepoStoreTests()
    {
        _dbFile = Path.Combine(Path.GetTempPath(), $"cp-helm-repo-store-{Guid.NewGuid():N}.db");
        _dbOptions = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseSqlite($"Data Source={_dbFile}")
            .Options;

        using var db = new ControlPlaneDbContext(_dbOptions);
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        if (File.Exists(_dbFile))
        {
            try { File.Delete(_dbFile); } catch { }
        }
    }

    private sealed class TestKeyProvider : ISecurityKeyProvider
    {
        private readonly byte[] _key;

        public TestKeyProvider(string seed)
        {
            _key = Encoding.UTF8.GetBytes(seed.PadRight(32, '0')[..32]);
        }

        public byte[] GetMasterKey() => (byte[])_key.Clone();
        public string KeySource => "Test";
        public string? KeyFilePath => null;
    }

    private static IServiceScopeFactory CreateScopeFactory(DbContextOptions<ControlPlaneDbContext> options)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<ControlPlaneDbContext>(_ => new ControlPlaneDbContext(options));
        var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IServiceScopeFactory>();
    }

    private HelmRepoStore CreateStore(ISecretEncryptionService? encryption = null) =>
        new(
            CreateScopeFactory(_dbOptions),
            NullLogger<HelmRepoStore>.Instance,
            encryption ?? new SecretEncryptionService(new TestKeyProvider("helm-store-test-key-0123456789abc")));

    private string ReadRawSettingJson(string key)
    {
        using var db = new ControlPlaneDbContext(_dbOptions);
        var setting = db.SystemSettings.AsNoTracking().FirstOrDefault(s => s.Key == key);
        return setting?.ValueJson ?? "";
    }

    [Fact]
    public void Constants_AreBackwardCompatible()
    {
        Assert.Equal("Helm:ChartRepositories", HelmRepoStore.SettingsKey);
        Assert.Equal("Helm:ChartAuthBindings", HelmRepoStore.AuthSettingsKey);
    }

    [Fact]
    public async Task SaveReleaseAuthAsync_CredentialsBinding_EncryptsAtRest_AndHydratesAcrossStoreInstances()
    {
        const string plainToken = "ghp_SuperSecretToken123";

        var storeA = CreateStore();
        await storeA.SaveReleaseAuthAsync("cluster-1", "apps", "resilience-reset", new HelmReleaseAuthBinding(
            AuthType: "credentials",
            Username: "ckchessmaster",
            Password: plainToken));

        // Raw database JSON must contain the encrypted envelope and NEVER the plaintext token.
        var rawJson = ReadRawSettingJson(HelmRepoStore.AuthSettingsKey);
        Assert.NotEmpty(rawJson);
        Assert.Contains("enc:v1:", rawJson);
        Assert.DoesNotContain(plainToken, rawJson);
        Assert.DoesNotContain("\"Password\"", rawJson.Replace("\"Password\":null", ""));

        // A brand-new store instance (simulating an API restart) hydrates from SystemSettings.
        var storeB = CreateStore();
        var hydrated = await storeB.GetReleaseAuthAsync("cluster-1", "apps", "resilience-reset");

        Assert.NotNull(hydrated);
        Assert.Equal("credentials", hydrated!.AuthType);
        Assert.Equal("ckchessmaster", hydrated.Username);
        Assert.Null(hydrated.Password);
        Assert.StartsWith("enc:v1:", hydrated.EncryptedPassword);

        // Decryption round-trips through the same key.
        Assert.Equal(plainToken, storeB.DecryptPassword(hydrated));
    }

    [Fact]
    public async Task SaveReleaseAuthAsync_SecretBinding_StoresReferenceOnly_NoSecretMaterial()
    {
        var store = CreateStore();
        await store.SaveReleaseAuthAsync("cluster-1", "apps", "resilience-reset", new HelmReleaseAuthBinding(
            AuthType: "secret",
            SecretName: "ghcr-pull-secret",
            SecretNamespace: "apps"));

        var rawJson = ReadRawSettingJson(HelmRepoStore.AuthSettingsKey);
        Assert.Contains("ghcr-pull-secret", rawJson);

        var hydrated = await store.GetReleaseAuthAsync("cluster-1", "apps", "resilience-reset");
        Assert.NotNull(hydrated);
        Assert.Equal("secret", hydrated!.AuthType);
        Assert.Equal("ghcr-pull-secret", hydrated.SecretName);
        Assert.Equal("apps", hydrated.SecretNamespace);
        Assert.Null(hydrated.EncryptedPassword);
        Assert.Null(store.DecryptPassword(hydrated));
    }

    [Fact]
    public async Task AuthBindings_CoexistWithRepositoryMappings_AndRemovalIsIndependent()
    {
        var store = CreateStore();
        await store.SaveReleaseRepoAsync("cluster-1", "apps", "resilience-reset", "oci://ghcr.io/ckchessmaster/charts/resilience-reset");
        await store.SaveReleaseAuthAsync("cluster-1", "apps", "resilience-reset", new HelmReleaseAuthBinding(
            AuthType: "secret",
            SecretName: "ghcr-pull-secret"));

        var repoMappings = await store.GetAllMappingsAsync();
        var authBindings = await store.GetAllAuthBindingsAsync();
        Assert.Single(repoMappings);
        Assert.Single(authBindings);

        // Removing auth must not touch the pinned repository URL.
        await store.RemoveReleaseAuthAsync("cluster-1", "apps", "resilience-reset");
        Assert.Empty(await store.GetAllAuthBindingsAsync());
        Assert.Single(await store.GetAllMappingsAsync());
        Assert.Equal("oci://ghcr.io/ckchessmaster/charts/resilience-reset",
            await store.GetReleaseRepoAsync("cluster-1", "apps", "resilience-reset"));
    }

    [Fact]
    public async Task DecryptPassword_WhenKeyChanged_ReturnsNullInsteadOfThrowing()
    {
        var storeA = CreateStore(new SecretEncryptionService(new TestKeyProvider("original-key-0000000000000000")));
        await storeA.SaveReleaseAuthAsync("cluster-1", "apps", "rel-a", new HelmReleaseAuthBinding(
            AuthType: "credentials",
            Username: "user",
            Password: "token-value"));

        // Simulate a rotated/changed master key: decryption must fail closed (null), not crash.
        var storeB = CreateStore(new SecretEncryptionService(new TestKeyProvider("rotated-key--000000000000000")));
        var binding = await storeB.GetReleaseAuthAsync("cluster-1", "apps", "rel-a");
        Assert.NotNull(binding);
        Assert.Null(storeB.DecryptPassword(binding));
    }

    [Fact]
    public async Task SaveReleaseAuthAsync_WithoutEncryptionService_FailsClosedForCredentials()
    {
        // Construct directly with a null encryption service (CreateStore's ?? fallback would mask it).
        var storeNoCrypto = new HelmRepoStore(
            CreateScopeFactory(_dbOptions),
            NullLogger<HelmRepoStore>.Instance,
            encryptionService: null);

        // Credentials binding is refused (fail closed) AND signals the failure to the caller ...
        var savedCredentials = await storeNoCrypto.SaveReleaseAuthAsync("cluster-1", "apps", "rel-b", new HelmReleaseAuthBinding(
            AuthType: "credentials",
            Username: "user",
            Password: "must-not-be-stored-plaintext"));
        Assert.False(savedCredentials);
        Assert.Null(await storeNoCrypto.GetReleaseAuthAsync("cluster-1", "apps", "rel-b"));
        Assert.DoesNotContain("must-not-be-stored-plaintext", ReadRawSettingJson(HelmRepoStore.AuthSettingsKey));

        // ... while a secret reference binding (no secret material) still persists and reports success.
        var savedSecret = await storeNoCrypto.SaveReleaseAuthAsync("cluster-1", "apps", "rel-c", new HelmReleaseAuthBinding(
            AuthType: "secret",
            SecretName: "some-secret"));
        Assert.True(savedSecret);
        Assert.NotNull(await storeNoCrypto.GetReleaseAuthAsync("cluster-1", "apps", "rel-c"));
    }

    private sealed class ThrowingEncryptionService : ISecretEncryptionService
    {
        public string Encrypt(string? plainText) => throw new System.Security.Cryptography.CryptographicException("simulated key failure");
        public string Decrypt(string? cipherTextOrPlain) => cipherTextOrPlain ?? string.Empty;
        public bool IsEncrypted(string? value) => false;
    }

    [Fact]
    public async Task SaveReleaseAuthAsync_WhenEncryptionThrows_ReturnsFalseAndKeepsPreviousBinding()
    {
        const string oldToken = "old-token-value";
        const string newToken = "new-token-value";

        // Seed an existing binding with a working encryption service.
        var storeWorking = CreateStore();
        var seeded = await storeWorking.SaveReleaseAuthAsync("cluster-1", "apps", "rel-x", new HelmReleaseAuthBinding(
            AuthType: "credentials",
            Username: "olduser",
            Password: oldToken));
        Assert.True(seeded);

        // A store whose encryption service throws must refuse the new credentials ...
        var storeBroken = CreateStore(new ThrowingEncryptionService());
        var saved = await storeBroken.SaveReleaseAuthAsync("cluster-1", "apps", "rel-x", new HelmReleaseAuthBinding(
            AuthType: "credentials",
            Username: "newuser",
            Password: newToken));
        Assert.False(saved);

        // ... and the previous binding must remain untouched (no partial/overwrite, no plaintext).
        var current = await storeBroken.GetReleaseAuthAsync("cluster-1", "apps", "rel-x");
        Assert.NotNull(current);
        Assert.Equal("olduser", current!.Username);
        // The old token is still recoverable with the original key.
        Assert.Equal(oldToken, storeWorking.DecryptPassword(current));
        Assert.DoesNotContain(newToken, ReadRawSettingJson(HelmRepoStore.AuthSettingsKey));
        Assert.DoesNotContain("newuser", ReadRawSettingJson(HelmRepoStore.AuthSettingsKey));
    }

    [Fact]
    public async Task SaveReleaseAuthAsync_InvalidInputs_ReturnFalseWithoutPersisting()
    {
        var store = CreateStore();

        Assert.False(await store.SaveReleaseAuthAsync("cluster-1", "apps", "rel-1", null!));
        Assert.False(await store.SaveReleaseAuthAsync("cluster-1", "apps", "rel-2",
            new HelmReleaseAuthBinding(AuthType: "bogus")));
        // Credentials binding without any password material is refused (nothing to persist).
        Assert.False(await store.SaveReleaseAuthAsync("cluster-1", "apps", "rel-3",
            new HelmReleaseAuthBinding(AuthType: "credentials", Username: "user")));

        Assert.Null(await store.GetReleaseAuthAsync("cluster-1", "apps", "rel-1"));
        Assert.Null(await store.GetReleaseAuthAsync("cluster-1", "apps", "rel-2"));
        Assert.Null(await store.GetReleaseAuthAsync("cluster-1", "apps", "rel-3"));
        Assert.Empty(ReadRawSettingJson(HelmRepoStore.AuthSettingsKey));
    }

    /// <summary>
    /// DbContext whose writes always fail — simulates a database commit failure so tests can verify
    /// the store never reports (or re-reads) a binding that was not committed to the database.
    /// </summary>
    private sealed class ThrowingSaveChangesDbContext : ControlPlaneDbContext
    {
        public ThrowingSaveChangesDbContext(DbContextOptions<ControlPlaneDbContext> options) : base(options)
        {
        }

        public override int SaveChanges() => throw new InvalidOperationException("simulated DB failure");
        public override int SaveChanges(bool acceptAllChangesOnSuccess) => throw new InvalidOperationException("simulated DB failure");
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("simulated DB failure");
        public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("simulated DB failure");
    }

    private HelmRepoStore CreateStoreWithFailingDb()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<ControlPlaneDbContext>(_ => new ThrowingSaveChangesDbContext(_dbOptions));
        var provider = services.BuildServiceProvider();

        return new HelmRepoStore(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<HelmRepoStore>.Instance,
            new SecretEncryptionService(new TestKeyProvider("helm-store-test-key-0123456789abc")));
    }

    [Fact]
    public async Task SaveReleaseAuthAsync_WhenDbCommitFails_ReturnsFalseAndRollsBackInMemoryState()
    {
        // Seed an existing binding through a working store.
        var storeOk = CreateStore();
        var seeded = await storeOk.SaveReleaseAuthAsync("cluster-1", "apps", "rel-db", new HelmReleaseAuthBinding(
            AuthType: "credentials",
            Username: "user",
            Password: "tok"));
        Assert.True(seeded);

        // A store whose DbContext fails on commit must refuse the change ...
        var storeBroken = CreateStoreWithFailingDb();
        var saved = await storeBroken.SaveReleaseAuthAsync("cluster-1", "apps", "rel-db", new HelmReleaseAuthBinding(
            AuthType: "credentials",
            Username: "user2",
            Password: "tok2"));
        Assert.False(saved);

        // ... and its in-memory state must roll back to the last committed binding (never a phantom
        // binding that vanishes on restart), while the database keeps the original.
        var current = await storeBroken.GetReleaseAuthAsync("cluster-1", "apps", "rel-db");
        Assert.NotNull(current);
        Assert.Equal("user", current!.Username);
        Assert.Equal("tok", storeOk.DecryptPassword(current));

        // A failed save for a NEW release must not leave an entry behind either.
        var savedNew = await storeBroken.SaveReleaseAuthAsync("cluster-1", "apps", "rel-new", new HelmReleaseAuthBinding(
            AuthType: "secret",
            SecretName: "ghcr-pull-secret"));
        Assert.False(savedNew);
        Assert.Null(await storeBroken.GetReleaseAuthAsync("cluster-1", "apps", "rel-new"));

        var rawJson = ReadRawSettingJson(HelmRepoStore.AuthSettingsKey);
        Assert.DoesNotContain("user2", rawJson);
        Assert.DoesNotContain("ghcr-pull-secret", rawJson);
    }

    [Fact]
    public async Task RemoveReleaseAuthAsync_WhenDbCommitFails_RestoresBindingAndReturnsFalse()
    {
        var storeOk = CreateStore();
        Assert.True(await storeOk.SaveReleaseAuthAsync("cluster-1", "apps", "rel-rm", new HelmReleaseAuthBinding(
            AuthType: "secret",
            SecretName: "ghcr-pull-secret")));

        // Removal whose commit fails must restore the binding and report the failure ...
        var storeBroken = CreateStoreWithFailingDb();
        var removed = await storeBroken.RemoveReleaseAuthAsync("cluster-1", "apps", "rel-rm");
        Assert.False(removed);
        Assert.NotNull(await storeBroken.GetReleaseAuthAsync("cluster-1", "apps", "rel-rm"));

        // ... while removing a non-existent binding is an idempotent success.
        Assert.True(await storeBroken.RemoveReleaseAuthAsync("cluster-1", "apps", "rel-missing"));

        // A working store still commits the removal.
        Assert.True(await storeOk.RemoveReleaseAuthAsync("cluster-1", "apps", "rel-rm"));
        Assert.Null(await storeOk.GetReleaseAuthAsync("cluster-1", "apps", "rel-rm"));
    }

    [Fact]
    public async Task ToMaskedDto_NeverExposesSecrets()
    {
        var store = CreateStore();
        await store.SaveReleaseAuthAsync("cluster-1", "apps", "rel-cred", new HelmReleaseAuthBinding(
            AuthType: "credentials",
            Username: "ckchessmaster",
            Password: "top-secret-token"));
        await store.SaveReleaseAuthAsync("cluster-1", "apps", "rel-secret", new HelmReleaseAuthBinding(
            AuthType: "secret",
            SecretName: "ghcr-pull-secret"));

        var credBinding = await store.GetReleaseAuthAsync("cluster-1", "apps", "rel-cred");
        var secretBinding = await store.GetReleaseAuthAsync("cluster-1", "apps", "rel-secret");

        var credDto = HelmRepoStore.ToMaskedDto(credBinding);
        Assert.NotNull(credDto);
        Assert.Equal("credentials", credDto!.AuthType);
        Assert.Equal("ckchessmaster", credDto.RegistryUsername);
        Assert.True(credDto.HasRegistryCredentials);
        Assert.Null(credDto.RegistrySecretName);

        var credJson = JsonSerializer.Serialize(credDto);
        Assert.DoesNotContain("top-secret-token", credJson);
        Assert.DoesNotContain("enc:v1:", credJson);

        var secretDto = HelmRepoStore.ToMaskedDto(secretBinding);
        Assert.NotNull(secretDto);
        Assert.Equal("secret", secretDto!.AuthType);
        Assert.Equal("ghcr-pull-secret", secretDto.RegistrySecretName);
        Assert.False(secretDto.HasRegistryCredentials);

        Assert.Null(HelmRepoStore.ToMaskedDto(null));
    }

    [Fact]
    public async Task ToMaskedDto_PlaintextOnlyBinding_ReportsNoSavedCredentials()
    {
        // Strict: a fresh binding that was NOT persisted (plaintext only, no encrypted form) must
        // never claim HasRegistryCredentials — only actually stored bindings report saved credentials.
        var dto = HelmRepoStore.ToMaskedDto(new HelmReleaseAuthBinding(
            AuthType: "credentials",
            Username: "user",
            Password: "plaintext"));
        Assert.NotNull(dto);
        Assert.False(dto!.HasRegistryCredentials);

        var noneDto = HelmRepoStore.ToMaskedDto(new HelmReleaseAuthBinding(AuthType: "none"));
        Assert.Null(noneDto);
    }
}