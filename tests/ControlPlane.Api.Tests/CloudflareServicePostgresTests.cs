using ControlPlane.Api.Features.Adapters.Cloudflare;
using ControlPlane.Api.Features.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ControlPlane.Api.Tests;

[Collection(PostgresTestCollection.Name)]
public class CloudflareServicePostgresTests : IAsyncLifetime
{
    private readonly PostgresTestFixture _fixture;
    private string _connStr = string.Empty;

    public CloudflareServicePostgresTests(PostgresTestFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync() => _connStr = await _fixture.CreateIsolatedDatabaseAsync();
    public async Task DisposeAsync() => await _fixture.DropDatabaseAsync(_connStr);

    private sealed class FakeCloudflareClient : ICloudflareClient
    {
        public List<CloudflareRemoteZone> Zones { get; set; } =
        [
            new("z1", "example.com", "active", "Free Website")
        ];
        public List<CloudflareDnsRecordDto> Records { get; set; } =
        [
            new("r1", "app.example.com", "A", "203.0.113.10", 1, true, true, null, null, null)
        ];
        public string? SslMode { get; set; } = "strict";
        public int MutationOrPurgeCallCount { get; private set; }
        public int ListRecordsCallCount { get; private set; }

        public Task<CloudflareTestTokenResultDto> VerifyTokenAndListZonesAsync(string apiToken, CancellationToken ct = default) =>
            Task.FromResult(new CloudflareTestTokenResultDto(true, "active", Zones.Count, Zones.Select(z => z.Name).ToList(), ["dns:edit"], "ok"));
        public Task<List<CloudflareRemoteZone>> ListZonesAsync(string apiToken, CancellationToken ct = default) =>
            Task.FromResult(Zones);
        public Task<List<CloudflareDnsRecordDto>> ListDnsRecordsAsync(string apiToken, string zoneId, CancellationToken ct = default)
        {
            ListRecordsCallCount++;
            return Task.FromResult(new List<CloudflareDnsRecordDto>(Records));
        }
        public Task<CloudflareDnsRecordDto> CreateDnsRecordAsync(string apiToken, string zoneId, UpsertCloudflareDnsRecordRequest request, CancellationToken ct = default)
        {
            MutationOrPurgeCallCount++;
            var created = new CloudflareDnsRecordDto($"r-{Guid.NewGuid():N}", request.Name, request.Type, request.Content, request.Ttl, request.Proxied, true, request.Priority, request.Comment, DateTimeOffset.UtcNow);
            Records.Add(created);
            return Task.FromResult(created);
        }
        public Task<CloudflareDnsRecordDto> UpdateDnsRecordAsync(string apiToken, string zoneId, string recordId, UpsertCloudflareDnsRecordRequest request, CancellationToken ct = default)
        {
            MutationOrPurgeCallCount++;
            Records.RemoveAll(r => r.Id == recordId);
            var updated = new CloudflareDnsRecordDto(recordId, request.Name, request.Type, request.Content, request.Ttl, request.Proxied, true, request.Priority, request.Comment, DateTimeOffset.UtcNow);
            Records.Add(updated);
            return Task.FromResult(updated);
        }
        public Task<bool> DeleteDnsRecordAsync(string apiToken, string zoneId, string recordId, CancellationToken ct = default)
        {
            MutationOrPurgeCallCount++;
            return Task.FromResult(Records.RemoveAll(r => r.Id == recordId) > 0);
        }
        public Task<string?> GetSslModeAsync(string apiToken, string zoneId, CancellationToken ct = default) =>
            Task.FromResult(SslMode);
        public Task<DateTimeOffset?> GetEarliestCertExpiryAsync(string apiToken, string zoneId, CancellationToken ct = default) =>
            Task.FromResult<DateTimeOffset?>(DateTimeOffset.UtcNow.AddDays(60));
        public Task<CloudflareEdgeMetricsDto> GetEdgeMetrics24hAsync(string apiToken, string zoneId, CancellationToken ct = default) =>
            Task.FromResult(new CloudflareEdgeMetricsDto("ok", 100, 50, 50.0, 1024, 512, 0, 10, "24h"));
        public Task<CloudflarePurgeCacheResultDto> PurgeCacheAsync(string apiToken, string zoneId, CloudflarePurgeCacheRequest request, CancellationToken ct = default)
        {
            MutationOrPurgeCallCount++;
            return Task.FromResult(new CloudflarePurgeCacheResultDto(true, request.PurgeEverything ? "everything" : "files", 1, "ok"));
        }
    }

    private static SecretEncryptionService MakeEncryption()
    {
        var key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var opts = Options.Create(new SecurityOptions { MasterKey = key, AutoGenerateKeyIfMissing = false });
        return new SecretEncryptionService(new EnvironmentOrFileKeyProvider(opts, NullLogger<EnvironmentOrFileKeyProvider>.Instance));
    }

    [Fact]
    public async Task SaveConfig_EncryptsToken_MasksResponse_AndAutoDiscoversZones()
    {
        await using var db = PostgresTestFixture.CreateDbContext(_connStr);
        var enc = MakeEncryption();
        var client = new FakeCloudflareClient();
        var svc = new CloudflareService(db, client, enc, NullLogger<CloudflareService>.Instance);

        var saved = await svc.SaveConfigAsync(new SaveCloudflareConfigRequest("cf-secret-token-value", 60));

        Assert.True(saved.HasApiToken);
        Assert.Equal(CloudflareConstants.MaskedPlaceholder, saved.ApiTokenMasked);
        var raw = db.CloudflareConfigs.Single().EncryptedApiToken;
        Assert.NotEqual("cf-secret-token-value", raw);
        Assert.True(enc.IsEncrypted(raw));

        var zones = await svc.ListZonesAsync();
        Assert.Single(zones);
        Assert.Equal("example.com", zones[0].Name);
    }

    [Fact]
    public async Task SyncZone_DedupesUnchangedScheduledSnapshot_AndPrunesTo30()
    {
        await using var db = PostgresTestFixture.CreateDbContext(_connStr);
        var enc = MakeEncryption();
        var client = new FakeCloudflareClient();
        var svc = new CloudflareService(db, client, enc, NullLogger<CloudflareService>.Instance);
        await svc.SaveConfigAsync(new SaveCloudflareConfigRequest("cf-token", 60));

        var first = await svc.SyncZoneAsync("z1", "scheduled", "Scheduled");
        Assert.True(first.SnapshotCreated);
        var second = await svc.SyncZoneAsync("z1", "scheduled", "Scheduled");
        Assert.False(second.SnapshotCreated);
        Assert.True(second.Deduplicated);

        for (int i = 0; i < 35; i++)
        {
            client.Records[0] = client.Records[0] with { Content = $"203.0.113.{i + 1}" };
            await svc.SyncZoneAsync("z1", "manual", "tester");
        }

        var snaps = await svc.ListSnapshotsAsync("z1");
        Assert.Equal(30, snaps.Count);
    }

    [Fact]
    public async Task DnsMutationsAndPurge_UnknownZone_ThrowBeforeCallingCloudflare()
    {
        await using var db = PostgresTestFixture.CreateDbContext(_connStr);
        var enc = MakeEncryption();
        var client = new FakeCloudflareClient();
        var svc = new CloudflareService(db, client, enc, NullLogger<CloudflareService>.Instance);
        await svc.SaveConfigAsync(new SaveCloudflareConfigRequest("cf-token", 60));

        var req = new UpsertCloudflareDnsRecordRequest("app.example.com", "A", "203.0.113.10");

        await Assert.ThrowsAsync<KeyNotFoundException>(() => svc.CreateDnsRecordAsync("unknown-zone", req, "tester"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => svc.UpdateDnsRecordAsync("unknown-zone", "r1", req, "tester"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => svc.DeleteDnsRecordAsync("unknown-zone", "r1", "tester"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => svc.PurgeCacheAsync("unknown-zone", new CloudflarePurgeCacheRequest(true), "tester"));

        Assert.Equal(0, client.MutationOrPurgeCallCount);
        Assert.Equal(0, client.ListRecordsCallCount);
    }

    [Fact]
    public async Task SyncWorkerLease_AtomicAcquisition_PreventsDuplicateClaimsOnMissingAndExpiredLeases()
    {
        var now = DateTimeOffset.UtcNow;

        // 1. Concurrent claim on missing lease: exactly one replica wins
        await using (var dbA = PostgresTestFixture.CreateDbContext(_connStr))
        await using (var dbB = PostgresTestFixture.CreateDbContext(_connStr))
        {
            var results = await Task.WhenAll(
                CloudflareSyncWorker.TryAcquireLeaseAsync(dbA, "replica-a", now, CancellationToken.None),
                CloudflareSyncWorker.TryAcquireLeaseAsync(dbB, "replica-b", now, CancellationToken.None));
            Assert.Equal(1, results.Count(r => r));
        }

        // 2. Active lease blocks a different holder, but allows the owner to renew
        await using (var dbCheck = PostgresTestFixture.CreateDbContext(_connStr))
        {
            var current = dbCheck.ClusterLeases.Single(l => l.LeaseKey == CloudflareConstants.SyncLockLeaseKey);
            var other = current.HolderIdentifier == "replica-a" ? "replica-b" : "replica-a";
            Assert.False(await CloudflareSyncWorker.TryAcquireLeaseAsync(dbCheck, other, now.AddMinutes(1), CancellationToken.None));
            Assert.True(await CloudflareSyncWorker.TryAcquireLeaseAsync(dbCheck, current.HolderIdentifier, now.AddMinutes(1), CancellationToken.None));
        }

        // 3. Concurrent claim on expired lease: conditional UPDATE lets exactly one replica win
        var afterExpiry = now.AddMinutes(20);
        await using (var dbC = PostgresTestFixture.CreateDbContext(_connStr))
        await using (var dbD = PostgresTestFixture.CreateDbContext(_connStr))
        {
            var results = await Task.WhenAll(
                CloudflareSyncWorker.TryAcquireLeaseAsync(dbC, "replica-c", afterExpiry, CancellationToken.None),
                CloudflareSyncWorker.TryAcquireLeaseAsync(dbD, "replica-d", afterExpiry, CancellationToken.None));
            Assert.Equal(1, results.Count(r => r));

            await using var verifyDb = PostgresTestFixture.CreateDbContext(_connStr);
            var lease = verifyDb.ClusterLeases.Single(l => l.LeaseKey == CloudflareConstants.SyncLockLeaseKey);
            var expectedWinner = results[0] ? "replica-c" : "replica-d";
            Assert.Equal(expectedWinner, lease.HolderIdentifier);
        }
    }

    [Fact]
    public async Task UpdateZone_AcceptsExternalAndIgnoredExposureModes_AndFiltersUnknownModes()
    {
        await using var db = PostgresTestFixture.CreateDbContext(_connStr);
        var enc = MakeEncryption();
        var client = new FakeCloudflareClient();
        var svc = new CloudflareService(db, client, enc, NullLogger<CloudflareService>.Instance);
        await svc.SaveConfigAsync(new SaveCloudflareConfigRequest("cf-token", 60));

        var updated = await svc.UpdateZoneAsync("z1", new UpdateCloudflareZoneRequest(
            Enabled: null,
            ExpectedTargetIps: null,
            ExpectedExposureOverrides: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ha.example.com"] = "external",
                ["old.example.com"] = "ignored",
                ["junk.example.com"] = "not_a_mode"
            }));

        Assert.NotNull(updated);
        Assert.Equal("external", updated.ExpectedExposureOverrides["ha.example.com"]);
        Assert.Equal("ignored", updated.ExpectedExposureOverrides["old.example.com"]);
        Assert.False(updated.ExpectedExposureOverrides.ContainsKey("junk.example.com"));

        // Omitted fields must be preserved untouched (merge-safe triage payloads).
        Assert.True(updated.Enabled);
    }
}
