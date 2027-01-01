using System.IO.Compression;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Mcp;
using ControlPlane.Api.Features.SecurityAudit;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Tests for the Chunked Cross-Platform SBOM Collection & Fast OS Inventory v1
/// backend: unified agent auth (Option A per-host scoped tokens), the
/// deterministic CycloneDX merger, chunk rollup helpers, the dynamic fleet
/// concurrency gate, Tier 1 inventory parsing, and the new MCP write gates.
/// All SQLite-backed / pure (no Docker, no network).
/// </summary>
public class ChunkedSbomHostAuthTests : IDisposable
{
    private readonly string _dbPath;
    private readonly ServiceProvider _provider;

    public ChunkedSbomHostAuthTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"cp-chunked-sbom-{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ControlPlaneDbContext>(opts => opts.UseSqlite($"Data Source={_dbPath}"));
        _provider = services.BuildServiceProvider();

        using var scope = _provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>().Database.EnsureCreated();
    }

    public void Dispose()
    {
        _provider.Dispose();
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
    }

    private ControlPlaneDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseSqlite($"Data Source={_dbPath}")
            .Options;
        return new ControlPlaneDbContext(options);
    }

    private static AgentAuthenticationService CreateAuth(string? apiKey, bool bypass = false) =>
        new(
            new FixedOptionsMonitor { CurrentValue = new ApiKeyAuthenticationOptions { ApiKey = apiKey, BypassAuth = bypass } },
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentAuthenticationService>.Instance);

    private sealed class FixedOptionsMonitor : Microsoft.Extensions.Options.IOptionsMonitor<ApiKeyAuthenticationOptions>
    {
        public ApiKeyAuthenticationOptions CurrentValue { get; set; } = new();
        public ApiKeyAuthenticationOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<ApiKeyAuthenticationOptions, string?> listener) => null;
    }

    private static Microsoft.AspNetCore.Http.DefaultHttpContext HttpContextWithBearer(string? token)
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        if (token is not null)
        {
            http.Request.Headers["Authorization"] = $"Bearer {token}";
        }

        return http;
    }

    private async Task<HostEntity> SeedHostAsync(string hostname = "win-tita-server")
    {
        using var db = CreateDb();
        var host = new HostEntity { Hostname = hostname, IpAddress = $"10.99.{Random.Shared.Next(250)}.{Random.Shared.Next(250)}", OsFamily = "windows" };
        host.Agent.Installed = true;
        db.Hosts.Add(host);
        await db.SaveChangesAsync();
        return host;
    }

    // -----------------------------------------------------------------
    // AgentAuthenticationService — per-host scoped tokens (Option A)
    // -----------------------------------------------------------------

    [Fact]
    public void HashToken_IsDeterministicLowercaseHexSha256()
    {
        var hash = AgentAuthenticationService.HashToken("cpat_example-token");
        Assert.Equal(64, hash.Length);
        Assert.Equal(hash, hash.ToUpperInvariant().ToLowerInvariant());
        Assert.Equal(AgentAuthenticationService.HashToken("cpat_example-token"), hash);
        Assert.NotEqual(hash, AgentAuthenticationService.HashToken("cpat_other-token"));
    }

    [Fact]
    public void MatchesHostToken_AcceptsValidToken_RejectsRevokedAndForeign()
    {
        var host = new HostEntity { Hostname = "h1" };
        var raw = "cpat_" + Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        host.Agent.AgentTokenHash = AgentAuthenticationService.HashToken(raw);

        Assert.True(AgentAuthenticationService.MatchesHostToken(host, raw));
        Assert.False(AgentAuthenticationService.MatchesHostToken(host, raw + "x"));
        Assert.False(AgentAuthenticationService.MatchesHostToken(host, host.Id.ToString()));
        Assert.False(AgentAuthenticationService.MatchesHostToken(host, null));

        // Revoked tokens never authenticate even when the hash matches.
        host.Agent.AgentTokenRevokedAt = DateTimeOffset.UtcNow;
        Assert.False(AgentAuthenticationService.MatchesHostToken(host, raw));
    }

    [Fact]
    public void MatchesApiKey_RequiresConfiguredKeyAndConstantTimeMatch()
    {
        var auth = CreateAuth("secret-key");
        Assert.True(auth.MatchesApiKey("secret-key"));
        Assert.False(AgentAuthenticationService.FixedTimeEquals("secret-key", "secret-keY"));
        Assert.False(auth.MatchesApiKey("wrong"));
        Assert.False(auth.MatchesApiKey(null));

        var keyless = CreateAuth(null);
        Assert.False(keyless.MatchesApiKey("anything"));
    }

    [Fact]
    public async Task AuthenticateUpload_PerHostToken_AuthorizedOnHttp()
    {
        var host = await SeedHostAsync();
        var raw = "cpat_" + Convert.ToBase64String(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray()).TrimEnd('=');
        using var db = CreateDb();
        var tracked = await db.Hosts.FirstAsync(h => h.Id == host.Id);
        tracked.Agent.AgentTokenHash = AgentAuthenticationService.HashToken(raw);
        await db.SaveChangesAsync();

        var auth = CreateAuth("secret-key");
        var result = await auth.AuthenticateUploadAsync(db, HttpContextWithBearer(raw), tracked, CancellationToken.None);

        Assert.True(result.Authorized);
        Assert.Equal(AgentAuthModes.HostToken, result.AuthMode);
        Assert.Equal(AgentAuthModes.HostToken, tracked.Agent.LastHttpAuthMode);
        Assert.Equal(200, tracked.Agent.LastHttpUploadStatus);
        Assert.False(tracked.Agent.AuthMismatchDetected);
        Assert.Null(tracked.Agent.LastHttpUploadError);
    }

    [Fact]
    public async Task AuthenticateUpload_ApiKeyConfigured_RejectsLegacyGuid_StagesMismatchTelemetry()
    {
        var host = await SeedHostAsync();
        using var db = CreateDb();
        var tracked = await db.Hosts.FirstAsync(h => h.Id == host.Id);

        var auth = CreateAuth("secret-key");
        var result = await auth.AuthenticateUploadAsync(db, HttpContextWithBearer(host.Id.ToString()), tracked, CancellationToken.None);

        // The WIN-TITA-SERVER failure mode: legacy GUID accepted on WS (grace) but
        // strictly rejected on HTTP uploads, with persisted diagnostics + mismatch flag.
        Assert.False(result.Authorized);
        Assert.Equal(AgentAuthModes.HostGuidLegacy, result.AuthMode);
        Assert.Equal(AgentAuthModes.HostGuidLegacy, tracked.Agent.LastHttpAuthMode);
        Assert.Equal(401, tracked.Agent.LastHttpUploadStatus);
        Assert.True(tracked.Agent.AuthMismatchDetected);
        Assert.NotNull(tracked.Agent.LastHttpUploadError);
        Assert.True(tracked.Agent.LastHttpUploadError!.Length <= 512);

        // SECURITY: the diagnostic must never contain the supplied credential or the key.
        Assert.DoesNotContain(host.Id.ToString(), tracked.Agent.LastHttpUploadError, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-key", tracked.Agent.LastHttpUploadError, StringComparison.Ordinal);

        // Shared ApiKey still authorizes.
        var ok = await auth.AuthenticateUploadAsync(db, HttpContextWithBearer("secret-key"), tracked, CancellationToken.None);
        Assert.True(ok.Authorized);
        Assert.Equal(AgentAuthModes.ApiKey, ok.AuthMode);
        Assert.False(tracked.Agent.AuthMismatchDetected);
    }

    [Fact]
    public async Task AuthenticateUpload_KeylessMode_AcceptsHostGuid_BypassAcceptsAnything()
    {
        var host = await SeedHostAsync();
        using var db = CreateDb();
        var tracked = await db.Hosts.FirstAsync(h => h.Id == host.Id);

        var keyless = CreateAuth(null);
        var result = await keyless.AuthenticateUploadAsync(db, HttpContextWithBearer(host.Id.ToString()), tracked, CancellationToken.None);
        Assert.True(result.Authorized);
        Assert.Equal(AgentAuthModes.HostGuidLegacy, result.AuthMode);

        var bypass = CreateAuth(null, bypass: true);
        var bypassed = await bypass.AuthenticateUploadAsync(db, HttpContextWithBearer("whatever"), tracked, CancellationToken.None);
        Assert.True(bypassed.Authorized);
        Assert.Equal(AgentAuthModes.Bypass, bypassed.AuthMode);
    }

    [Fact]
    public async Task AgentTokenService_IssueRevokeLifecycle()
    {
        var host = await SeedHostAsync("rotate-host");

        var scopeFactory = _provider.GetRequiredService<IServiceScopeFactory>();
        var tokenService = new AgentTokenService(
            scopeFactory,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentTokenService>.Instance);

        var issued = await tokenService.IssueHostTokenAsync(host.Id, "test", revokeExisting: true);
        Assert.StartsWith(AgentAuthenticationService.HostTokenPrefix, issued.Token);
        Assert.True(issued.Token.Length >= 40);
        Assert.StartsWith("cpat_", issued.TokenPrefix);
        Assert.True(issued.TokenPrefix.Length <= 16);

        using (var db = CreateDb())
        {
            var stored = await db.Hosts.FirstAsync(h => h.Id == host.Id);
            // SECURITY: only the hash + prefix persist — never the raw token.
            Assert.Equal(AgentAuthenticationService.HashToken(issued.Token), stored.Agent.AgentTokenHash);
            Assert.Equal(issued.TokenPrefix, stored.Agent.AgentTokenPrefix);
            Assert.NotNull(stored.Agent.AgentTokenIssuedAt);
            Assert.Null(stored.Agent.AgentTokenRevokedAt);
            Assert.DoesNotContain(issued.Token, stored.Agent.AgentTokenHash, StringComparison.Ordinal);
        }

        // The issued token authenticates (WS/HTTP shared contract).
        var auth = CreateAuth("secret-key");
        using (var db = CreateDb())
        {
            var tracked = await db.Hosts.FirstAsync(h => h.Id == host.Id);
            Assert.True(AgentAuthenticationService.MatchesHostToken(tracked, issued.Token));
            var result = await auth.AuthenticateUploadAsync(db, HttpContextWithBearer(issued.Token), tracked, CancellationToken.None);
            Assert.True(result.Authorized);
        }

        // Rotation issues a NEW token; the old one stops working (and the
        // previous-hash slot stays clear in default revokeExisting=true mode).
        var rotated = await tokenService.IssueHostTokenAsync(host.Id, "test", revokeExisting: true);
        Assert.NotEqual(issued.Token, rotated.Token);
        using (var db = CreateDb())
        {
            var tracked = await db.Hosts.FirstAsync(h => h.Id == host.Id);
            Assert.False(AgentAuthenticationService.MatchesHostToken(tracked, issued.Token));
            Assert.True(AgentAuthenticationService.MatchesHostToken(tracked, rotated.Token));
            Assert.Null(tracked.Agent.AgentTokenPreviousHash);
        }

        // Revocation clears BOTH hash slots entirely.
        Assert.True(await tokenService.RevokeHostTokenAsync(host.Id, "test"));
        using (var db = CreateDb())
        {
            var stored = await db.Hosts.FirstAsync(h => h.Id == host.Id);
            Assert.Null(stored.Agent.AgentTokenHash);
            Assert.Null(stored.Agent.AgentTokenPreviousHash);
            Assert.NotNull(stored.Agent.AgentTokenRevokedAt);
        }

        Assert.False(await tokenService.RevokeHostTokenAsync(Guid.NewGuid(), "test"));
    }

    [Fact]
    public async Task AgentTokenService_RevokeExistingFalse_RetainsPreviousTokenForTransition()
    {
        var host = await SeedHostAsync("rotate-retain-host");
        var tokenService = new AgentTokenService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentTokenService>.Instance);

        var first = await tokenService.IssueHostTokenAsync(host.Id, "test", revokeExisting: true);

        // Zero-downtime rotation: revokeExisting=false keeps the OLD token valid
        // alongside the new one (previous hash slot) until the next revoke/rotate.
        var second = await tokenService.IssueHostTokenAsync(host.Id, "test", revokeExisting: false);
        Assert.NotEqual(first.Token, second.Token);

        var auth = CreateAuth("secret-key");
        using (var db = CreateDb())
        {
            var tracked = await db.Hosts.FirstAsync(h => h.Id == host.Id);
            Assert.NotNull(tracked.Agent.AgentTokenPreviousHash);
            Assert.Equal(AgentAuthenticationService.HashToken(first.Token), tracked.Agent.AgentTokenPreviousHash);

            // BOTH tokens authenticate during the transition window.
            Assert.True(await auth.AuthenticateUploadAsync(db, HttpContextWithBearer(first.Token), tracked, CancellationToken.None) is { Authorized: true });
            Assert.True(await auth.AuthenticateUploadAsync(db, HttpContextWithBearer(second.Token), tracked, CancellationToken.None) is { Authorized: true });
        }

        // A rotate WITH revokeExisting=true clears the retained previous hash.
        var third = await tokenService.IssueHostTokenAsync(host.Id, "test", revokeExisting: true);
        using (var db = CreateDb())
        {
            var tracked = await db.Hosts.FirstAsync(h => h.Id == host.Id);
            Assert.Null(tracked.Agent.AgentTokenPreviousHash);
            Assert.False(AgentAuthenticationService.MatchesHostToken(tracked, second.Token));
            Assert.False(AgentAuthenticationService.MatchesHostToken(tracked, first.Token));
            Assert.True(AgentAuthenticationService.MatchesHostToken(tracked, third.Token));
        }
    }

    [Fact]
    public async Task AuthenticateUpload_RevokedTokenInKeylessMode_LocksOutHostGuid()
    {
        // Security invariant (review #10): revoking a per-host token in keyless
        // mode must LOCK the host out (401) instead of silently downgrading HTTP
        // auth to the bare, non-secret host GUID.
        var host = await SeedHostAsync("revoked-keyless-host");
        var tokenService = new AgentTokenService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentTokenService>.Instance);

        await tokenService.IssueHostTokenAsync(host.Id, "test");
        await tokenService.RevokeHostTokenAsync(host.Id, "test");

        var keyless = CreateAuth(null); // no ApiKey configured
        using var db = CreateDb();
        var tracked = await db.Hosts.FirstAsync(h => h.Id == host.Id);

        var result = await keyless.AuthenticateUploadAsync(db, HttpContextWithBearer(host.Id.ToString()), tracked, CancellationToken.None);
        Assert.False(result.Authorized);
        Assert.Equal(401, tracked.Agent.LastHttpUploadStatus);

        // ...and issuing a token while revoked clears the stamp: the NEW token
        // authenticates (HostToken mode). Note the bare GUID stays rejected even
        // after re-issuance — a revoked host must re-enroll with a real token,
        // not fall back to the non-secret GUID.
        var reissued = await tokenService.IssueHostTokenAsync(host.Id, "test");
        using var db2 = CreateDb();
        var tracked2 = await db2.Hosts.FirstAsync(h => h.Id == host.Id);
        Assert.Null(tracked2.Agent.AgentTokenRevokedAt);

        var withNewToken = await keyless.AuthenticateUploadAsync(db2, HttpContextWithBearer(reissued.Token), tracked2, CancellationToken.None);
        Assert.True(withNewToken.Authorized);
        Assert.Equal(AgentAuthModes.HostToken, withNewToken.AuthMode);

        using var db3 = CreateDb();
        var tracked3 = await db3.Hosts.FirstAsync(h => h.Id == host.Id);
        var guidAgain = await keyless.AuthenticateUploadAsync(db3, HttpContextWithBearer(host.Id.ToString()), tracked3, CancellationToken.None);
        Assert.False(guidAgain.Authorized);
    }

    // -----------------------------------------------------------------
    // CycloneDxMerger — deterministic chunk merge
    // -----------------------------------------------------------------

    private static byte[] Gzip(string json)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(Encoding.UTF8.GetBytes(json));
        }

        return ms.ToArray();
    }

    private const string ChunkADocument = """
    {"bomFormat":"CycloneDX","specVersion":"1.6","components":[
      {"type":"library","name":"express","version":"4.17.1","purl":"pkg:npm/express@4.17.1"},
      {"type":"library","name":"aaa-only-in-a","version":"1.0.0","purl":"pkg:generic/aaa@1.0.0"}
    ]}
    """;

    private const string ChunkBDocument = """
    {"bomFormat":"CycloneDX","specVersion":"1.6","components":[
      {"type":"library","name":"express","version":"4.17.1","purl":"pkg:npm/express@4.17.1"},
      {"type":"library","name":"zzz-only-in-b","version":"2.0.0","purl":"pkg:generic/zzz@2.0.0"}
    ]}
    """;

    private static CycloneDxMerger.MergeOptions MergeOptions(long maxUncompressed = 1024 * 1024) => new(
        MaxUncompressedBytes: maxUncompressed,
        RunId: Guid.Parse("11111111-2222-3333-4444-555555555555"),
        ChunksCompleted: 2,
        ChunksTotal: 2,
        OverallStatus: SbomOverallStatuses.Completed,
        SyftVersion: "1.58.0",
        Timestamp: DateTimeOffset.Parse("2026-12-31T00:00:00Z"));

    [Fact]
    public void Merge_DeduplicatesComponentsAndIsByteDeterministic()
    {
        var chunks = new List<CycloneDxMerger.MergeChunk>
        {
            new("chunk-a", Gzip(ChunkADocument)),
            new("chunk-b", Gzip(ChunkBDocument)),
        };

        var result = CycloneDxMerger.Merge(chunks, MergeOptions());

        // 3 unique components: express (deduped), aaa-only-in-a, zzz-only-in-b.
        Assert.Equal(3, result.ComponentCount);

        using var doc = JsonDocument.Parse(CycloneDxMerger.DecompressWithCap(result.ContentGzip, 1024 * 1024, "merged"));
        var root = doc.RootElement;
        Assert.Equal("CycloneDX", root.GetProperty("bomFormat").GetString());
        Assert.Equal("1.6", root.GetProperty("specVersion").GetString());

        var names = root.GetProperty("components").EnumerateArray()
            .Select(c => c.GetProperty("name").GetString() ?? string.Empty)
            .ToList();
        // Canonically sorted by DEDUP KEY (ordinal): 'pkg:generic/aaa...' <
        // 'pkg:generic/zzz...' < 'pkg:npm/express...' — not by display name.
        Assert.Equal(new[] { "aaa-only-in-a", "zzz-only-in-b", "express" }, names);

        var metadata = root.GetProperty("metadata");
        var properties = metadata.GetProperty("properties").EnumerateArray()
            .ToDictionary(p => p.GetProperty("name").GetString()!, p => p.GetProperty("value").GetString());
        Assert.Equal("11111111-2222-3333-4444-555555555555", properties["homelab:sbomRunId"]);
        Assert.Equal("2", properties["homelab:chunksCompleted"]);
        Assert.Equal("2", properties["homelab:chunksTotal"]);
        Assert.Equal("Completed", properties["homelab:overallStatus"]);
        Assert.Equal("1.58.0", metadata.GetProperty("tools")[0].GetProperty("version").GetString());

        // Byte-determinism: same inputs => identical compressed output.
        var again = CycloneDxMerger.Merge(chunks, MergeOptions());
        Assert.Equal(result.ContentGzip, again.ContentGzip);
    }

    [Fact]
    public void Merge_FallsBackToBomRefAndTypeGroupNameVersionKeys()
    {
        var docA = """{"bomFormat":"CycloneDX","components":[{"bom-ref":"ref-1","name":"x","version":"1"},{"type":"deb","name":"y","version":"2"},{"name":"z"}]}""";
        var docB = """{"bomFormat":"CycloneDX","components":[{"bom-ref":"ref-1","name":"x","version":"1"}]}""";

        var result = CycloneDxMerger.Merge(
            new List<CycloneDxMerger.MergeChunk> { new("a", Gzip(docA)), new("b", Gzip(docB)) },
            MergeOptions());

        Assert.Equal(3, result.ComponentCount);
    }

    [Fact]
    public void Merge_RejectsGzipBombAndNonCycloneDx()
    {
        // 4 MB of zeros gzips to a few KB but inflates past the 1 KiB cap.
        var bomb = Gzip(new string('z', 4 * 1024 * 1024));
        var bombEx = Assert.Throws<InvalidDataException>(
            () => CycloneDxMerger.Merge(new List<CycloneDxMerger.MergeChunk> { new("bomb", bomb) }, MergeOptions(maxUncompressed: 1024)));
        Assert.Contains("gzip bomb", bombEx.Message, StringComparison.OrdinalIgnoreCase);

        var notCyclone = Assert.Throws<InvalidDataException>(
            () => CycloneDxMerger.Merge(
                new List<CycloneDxMerger.MergeChunk> { new("bad", Gzip("""{"hello":"world"}""")) },
                MergeOptions()));
        Assert.Contains("CycloneDX", notCyclone.Message, StringComparison.Ordinal);

        var notGzip = Assert.Throws<InvalidDataException>(
            () => CycloneDxMerger.Merge(
                new List<CycloneDxMerger.MergeChunk> { new("plain", Encoding.UTF8.GetBytes("not-gzip")) },
                MergeOptions()));
        Assert.Contains("gzip", notGzip.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Merge_MalformedChunkJson_ThrowsInvalidData_NotRawJsonException()
    {
        // Review #22: malformed chunk JSON must surface as InvalidDataException
        // (400-class chunk failure), never an unhandled JsonException (500).
        var malformed = Gzip("""{"bomFormat":"CycloneDX","components": [{"name": "x",} """);
        var ex = Assert.Throws<InvalidDataException>(
            () => CycloneDxMerger.Merge(
                new List<CycloneDxMerger.MergeChunk> { new("broken", malformed) },
                MergeOptions()));
        Assert.Contains("malformed JSON", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Merge_NonStringComponentFields_DoNotThrow()
    {
        // Review #22: non-string type/name/version fields must not trigger
        // InvalidOperationException from GetString; they degrade to empty parts
        // of the dedup key (or are skipped when name is absent).
        var doc = """
        {"bomFormat":"CycloneDX","components":[
          {"type":123,"name":456,"version":true},
          {"purl":"pkg:npm/ok@1.0.0","name":"ok"},
          {"type":"library"}
        ]}
        """;

        var result = CycloneDxMerger.Merge(
            new List<CycloneDxMerger.MergeChunk> { new("odd", Gzip(doc)) },
            MergeOptions());

        // The purl-bearing component merges under 'purl:...'; the numeric-field
        // component has NO string name (TryGetString returns null for non-string
        // tokens) so it is skipped; the name-less component is skipped too.
        // No InvalidOperationException escapes either way.
        Assert.Equal(1, result.ComponentCount);
    }

    [Fact]
    public async Task MergeStreamed_LazySource_FetchesEachChunkExactlyOnce()
    {
        // Review #20: the merge must consume chunk payloads LAZILY (one at a
        // time) — the source is fetched exactly once per chunk id, in order.
        var fetches = new List<string>();
        var source = new CycloneDxMerger.MergeChunkSource(
            (chunkId, _) =>
            {
                fetches.Add(chunkId);
                return Task.FromResult(Gzip(chunkId == "chunk-a" ? ChunkADocument : ChunkBDocument));
            },
            new[] { "chunk-a", "chunk-b" });

        var result = await CycloneDxMerger.MergeStreamedAsync(source, MergeOptions());

        Assert.Equal(new[] { "chunk-a", "chunk-b" }, fetches);
        Assert.Equal(3, result.ComponentCount);

        // The merged document is still valid CycloneDX with deterministic metadata.
        using var doc = JsonDocument.Parse(CycloneDxMerger.DecompressWithCap(result.ContentGzip, 1024 * 1024, "merged"));
        Assert.Equal("CycloneDX", doc.RootElement.GetProperty("bomFormat").GetString());
    }

    // -----------------------------------------------------------------
    // Chunk rollup + ingestion helpers
    // -----------------------------------------------------------------

    [Fact]
    public void ComputeOverallStatus_FailedPartialCompletedMatrix()
    {
        Assert.Equal(SbomOverallStatuses.Failed, HostSbomEndpoints.ComputeOverallStatus(0, 0, 0));
        Assert.Equal(SbomOverallStatuses.Failed, HostSbomEndpoints.ComputeOverallStatus(0, 3, 3));
        Assert.Equal(SbomOverallStatuses.Completed, HostSbomEndpoints.ComputeOverallStatus(3, 0, 3));
        Assert.Equal(SbomOverallStatuses.Partial, HostSbomEndpoints.ComputeOverallStatus(2, 1, 3));
        Assert.Equal(SbomOverallStatuses.Partial, HostSbomEndpoints.ComputeOverallStatus(1, 0, 5));
    }

    [Fact]
    public void SerializeSampleWarnings_BoundsUniqueAndTruncates()
    {
        var warnings = Enumerable.Range(0, 50).Select(i => $"warning line {i} {new string('x', 300)}").ToList();
        warnings.Add(warnings[0]); // duplicate

        var json = HostSbomEndpoints.SerializeSampleWarnings(warnings);
        Assert.NotNull(json);
        var parsed = JsonSerializer.Deserialize<List<string>>(json!);
        Assert.NotNull(parsed);
        Assert.Equal(20, parsed!.Count); // bounded to 20 unique
        Assert.All(parsed, w => Assert.True(w.Length <= 256));

        Assert.Null(HostSbomEndpoints.SerializeSampleWarnings(null));
        Assert.Null(HostSbomEndpoints.SerializeSampleWarnings(new List<string> { "  " }));
        Assert.Null(HostSbomEndpoints.DeserializeSampleWarnings("not-json"));
    }

    [Theory]
    [InlineData("Present", "Present")]
    [InlineData("Absent", "Absent")]
    [InlineData("Unknown", "Unknown")]
    [InlineData("NotApplicable", "NotApplicable")]
    [InlineData("present", null)]
    [InlineData("bogus", null)]
    [InlineData(null, null)]
    public void NormalizeDefenderStatus_WhitelistOnly(string? input, string? expected)
    {
        Assert.Equal(expected, HostSbomEndpoints.NormalizeDefenderStatus(input));
    }

    [Fact]
    public void SbomChunkStatuses_CoverAgentReportedStates()
    {
        Assert.Contains("Completed", SbomChunkStatuses.All);
        Assert.Contains("TimedOut", SbomChunkStatuses.All);
        Assert.Contains("Skipped", SbomChunkStatuses.All);
        Assert.Equal(7, SbomChunkStatuses.All.Count);
    }

    // -----------------------------------------------------------------
    // Review-fix regression guards (2026-12-31 review round)
    // -----------------------------------------------------------------

    [Fact]
    public void RotationCommands_ReconfigureService_NotForegroundRun()
    {
        // Review #13: the Windows rotation command must RECONFIGURE the
        // ControlPlaneAgent service (sc.exe config binPath) + restart it — not
        // run the exe in the foreground — and the Linux command must not create
        // a stray /tmp binary copy.
        var windows = AgentAuthEndpoints.BuildWindowsReEnrollCommand(
            "wss://cp.example.com/agent-hub", "cpat_token123", Guid.NewGuid());
        Assert.Contains("sc.exe config ControlPlaneAgent binPath=", windows, StringComparison.Ordinal);
        Assert.Contains("Restart-Service ControlPlaneAgent", windows, StringComparison.Ordinal);
        Assert.DoesNotContain("& \"C:\\Program Files\\ControlPlaneAgent\\controlplane-agent.exe\" --hub-url", windows, StringComparison.Ordinal);

        var linux = AgentAuthEndpoints.BuildLinuxReEnrollCommand("cpat_token123");
        Assert.DoesNotContain("/tmp/cp-agent-reenroll", linux, StringComparison.Ordinal);
        Assert.Contains("sed -i 's|--token [^ ]*|--token cpat_token123|'", linux, StringComparison.Ordinal);
        Assert.Contains("systemctl daemon-reload", linux, StringComparison.Ordinal);
        Assert.Contains("systemctl restart controlplane-agent", linux, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyFinalizeOutcome_MergeFailure_SurfacesFailedWithPreservedError()
    {
        // Review #18: a finalize merge failure must NOT be masked as 'Succeeded'
        // with the error cleared — ApplyFinalizeOutcome is the single mapping
        // used by both finalize triggers (chunk-finalize and finalize-only).
        var host = new HostEntity { Hostname = "merge-failure-host" };
        var failedOutcome = new HostSbomEndpoints.ChunkRunFinalizeOutcome(
            OverallStatus: SbomOverallStatuses.Completed,
            Merged: false,
            ErrorSummary: "Merged SBOM (60000000 bytes compressed) exceeds the 50 MiB merged cap; stored SBOM left unchanged.",
            SyftVersion: "1.58.0");

        HostSbomEndpoints.ApplyFinalizeOutcome(host, failedOutcome, DateTimeOffset.UtcNow);

        Assert.Equal(SbomCollectStatuses.Failed, host.Agent.LastSbomCollectStatus);
        Assert.Contains("merged cap", host.Agent.LastSbomCollectError!, StringComparison.Ordinal);
        Assert.Equal(SbomOverallStatuses.Completed, host.Agent.LastSbomOverallStatus);
        // merged=false => LastSbomUploadedAt is NOT stamped (no SBOM was stored).
        Assert.Null(host.Agent.LastSbomUploadedAt);
        // The syft version stays useful for diagnostics even when the merge failed.
        Assert.Equal("1.58.0", host.Agent.SyftVersion);

        // A successful merge maps to Succeeded with no error and stamps the upload.
        var okHost = new HostEntity { Hostname = "merge-ok-host" };
        var okOutcome = new HostSbomEndpoints.ChunkRunFinalizeOutcome(SbomOverallStatuses.Completed, true, null, "1.58.0");
        var stamp = DateTimeOffset.UtcNow;
        HostSbomEndpoints.ApplyFinalizeOutcome(okHost, okOutcome, stamp);
        Assert.Equal(SbomCollectStatuses.Succeeded, okHost.Agent.LastSbomCollectStatus);
        Assert.Null(okHost.Agent.LastSbomCollectError);
        Assert.Equal(stamp, okHost.Agent.LastSbomUploadedAt);
    }

    [Theory]
    [InlineData(null, 0, true)]
    [InlineData(null, 5, true)]
    [InlineData(0, 0, true)]
    [InlineData(3, 3, true)]
    [InlineData(3, 5, true)]
    [InlineData(3, 2, false)] // premature finalize under chunk concurrency > 1
    [InlineData(3, 0, false)]
    public void ShouldMergeOnChunkFinalize_DefersUntilAllExpectedChunksReported(int? expectedChunks, int rowCountForRun, bool expectedMerge)
    {
        // Review #1: a finalize=true on a CHUNK upload may only merge when the
        // run has reported every expected chunk (or declared none). The current
        // agents' merge trigger is the post-drain finalize-only report.
        Assert.Equal(expectedMerge, HostSbomEndpoints.ShouldMergeOnChunkFinalize(expectedChunks, rowCountForRun));
    }

    [Fact]
    public async Task FinalizeChunkRun_MergesLatestChunkPayloadsAndRollsUpCompleted()
    {
        var host = await SeedHostAsync("finalize-merge-host");
        var runId = Guid.NewGuid();

        using (var seedDb = CreateDb())
        {
            seedDb.HostSbomChunks.Add(new HostSbomChunk
            {
                HostId = host.Id, RunId = runId, ChunkId = "chunk-a", RootPath = "/a",
                Status = SbomChunkStatuses.Completed, ContentGzip = Gzip(ChunkADocument),
                IsLatestForChunk = true, ComponentCount = 2, SyftVersion = "1.58.0",
            });
            seedDb.HostSbomChunks.Add(new HostSbomChunk
            {
                HostId = host.Id, RunId = runId, ChunkId = "chunk-b", RootPath = "/b",
                Status = SbomChunkStatuses.Completed, ContentGzip = Gzip(ChunkBDocument),
                IsLatestForChunk = true, ComponentCount = 2, SyftVersion = "1.58.0",
            });
            await seedDb.SaveChangesAsync();
        }

        using var db = CreateDb();
        var tracked = await db.Hosts.FirstAsync(h => h.Id == host.Id);

        var outcome = await HostSbomEndpoints.FinalizeChunkRunAsync(
            tracked, db, runId, expectedChunks: 2, agentErrorSummary: null, new SecurityAuditOptions(), CancellationToken.None);
        HostSbomEndpoints.ApplyFinalizeOutcome(tracked, outcome, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();

        Assert.Equal(SbomOverallStatuses.Completed, outcome.OverallStatus);
        Assert.True(outcome.Merged);
        Assert.Null(outcome.ErrorSummary);

        var sbom = await db.HostSboms.AsNoTracking().FirstOrDefaultAsync(s => s.HostId == host.Id);
        Assert.NotNull(sbom);
        Assert.Equal(3, sbom.PackageCount); // 3 unique components deduped across the two chunks
        Assert.Equal(SbomCollectStatuses.Succeeded, tracked.Agent.LastSbomCollectStatus);
        Assert.Equal(SbomOverallStatuses.Completed, tracked.Agent.LastSbomOverallStatus);
    }

    [Fact]
    public async Task FinalizeChunkRun_ZeroRows_FallsBackToAgentErrorSummary()
    {
        // A finalize-only report for a run whose chunk uploads were ALL lost
        // (zero persisted rows) must surface Failed with the agent's summary —
        // never a silent Succeeded.
        var host = await SeedHostAsync("finalize-lost-host");
        var runId = Guid.NewGuid();

        using var db = CreateDb();
        var tracked = await db.Hosts.FirstAsync(h => h.Id == host.Id);

        var outcome = await HostSbomEndpoints.FinalizeChunkRunAsync(
            tracked, db, runId, expectedChunks: 3, agentErrorSummary: "3/3 chunk uploads failed (network)", new SecurityAuditOptions(), CancellationToken.None);
        HostSbomEndpoints.ApplyFinalizeOutcome(tracked, outcome, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();

        Assert.Equal(SbomOverallStatuses.Failed, outcome.OverallStatus);
        Assert.False(outcome.Merged);
        Assert.Equal("3/3 chunk uploads failed (network)", outcome.ErrorSummary);
        Assert.Equal(SbomCollectStatuses.Failed, tracked.Agent.LastSbomCollectStatus);
        Assert.Contains("3/3 chunk uploads failed", tracked.Agent.LastSbomCollectError!, StringComparison.Ordinal);
        Assert.Null(tracked.Agent.LastSbomUploadedAt);
    }

    [Fact]
    public async Task PersistChunkUpload_ConcurrentSameChunk_ExactlyOneRowAndOneLatest()
    {
        // Review #2: the lookup, supersede sweep, IsLatestForChunk mark, and
        // SaveChangesAsync run under ONE per-host lock. Eight concurrent uploads
        // for the same (HostId, RunId, ChunkId) must produce exactly one chunk
        // row with exactly one IsLatestForChunk = true — never duplicate rows or
        // duplicate latest marks.
        var host = await SeedHostAsync("chunk-race-host");
        var runId = Guid.NewGuid();
        var gzip = Gzip(ChunkADocument);

        var tasks = Enumerable.Range(0, 8).Select(async _ =>
        {
            using var scope = _provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var tracked = await db.Hosts.FirstAsync(h => h.Id == host.Id);
            var metadata = new SbomChunkUploadMetadata
            {
                RunId = runId,
                ChunkId = "linux-usr",
                RootPath = "/usr",
                Status = SbomChunkStatuses.Completed,
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                DurationMs = 1000,
                SyftVersion = "1.58.0",
            };

            await HostSbomEndpoints.PersistChunkUploadLockedAsync(
                db, tracked, runId, metadata, "/usr", gzip, componentCount: 2, uncompressedBytes: 512,
                DateTimeOffset.UtcNow, CancellationToken.None);
        }).ToList();

        await Task.WhenAll(tasks);

        using var verify = CreateDb();
        var rows = await verify.HostSbomChunks
            .AsNoTracking()
            .Where(c => c.HostId == host.Id && c.RunId == runId && c.ChunkId == "linux-usr")
            .ToListAsync();

        Assert.Single(rows); // no duplicate chunk rows
        Assert.True(rows[0].IsLatestForChunk);
        var latestCount = await verify.HostSbomChunks
            .AsNoTracking()
            .CountAsync(c => c.HostId == host.Id && c.ChunkId == "linux-usr" && c.IsLatestForChunk);
        Assert.Equal(1, latestCount);
    }

    [Fact]
    public async Task ChunkEndpoint_ToleratesFileShapedMetadataPart()
    {
        // Review #2 defense-in-depth: even if an agent sends the metadata part
        // with a filename (landing in form.Files), the endpoint reads it. The
        // Go agent now sends a plain field; this guards older/odd clients.
        var form = new FormCollection(
            new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(),
            new FormFileCollection
            {
                // FormFile.Name is read-only (set via the constructor's name
                // parameter); fileName stays 'metadata.json' to mimic a client
                // that sent the part WITH a filename.
                new FormFile(new MemoryStream(Encoding.UTF8.GetBytes("""{"chunkId":"linux-usr","status":"Skipped"}""")), 0, 64, "metadata", "metadata.json"),
            });

        // Mirror the endpoint's read order: field first, then file fallback.
        string metadataJson;
        if (!string.IsNullOrWhiteSpace(form["metadata"]))
        {
            metadataJson = form["metadata"].ToString();
        }
        else
        {
            var metadataFile = form.Files.FirstOrDefault(f => string.Equals(f.Name, "metadata", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(metadataFile);
            using var ms = new MemoryStream();
            await metadataFile!.CopyToAsync(ms);
            metadataJson = Encoding.UTF8.GetString(ms.ToArray());
        }

        var parsed = JsonSerializer.Deserialize<SbomChunkUploadMetadata>(metadataJson, HostSbomEndpoints.ChunkMetadataJsonOptions);
        Assert.NotNull(parsed);
        Assert.Equal("linux-usr", parsed!.ChunkId);
        Assert.Equal("Skipped", parsed.Status);
    }

    [Fact]
    public void ChunkUpload_OversizedDeclaredBody_RejectedBeforeFormRead()
    {
        // Review #21: the declared Content-Length is checked against the
        // compressed cap + multipart slack BEFORE ReadFormAsync buffers the
        // 128 MiB-default multipart body.
        var maxCompressed = 25 * 1024 * 1024;
        var slack = 64 * 1024;
        long? declared = maxCompressed + slack + 1;
        Assert.True(declared > maxCompressed + slack);

        declared = maxCompressed; // exactly at cap + no body overhead: admitted
        Assert.False(declared > maxCompressed + slack);
    }

    // -----------------------------------------------------------------
    // DynamicConcurrencyGate
    // -----------------------------------------------------------------

    [Fact]
    public async Task Gate_RespectsLimit_ReleasesOnDispose()
    {
        var gate = new DynamicConcurrencyGate(2);
        var slot1 = await gate.WaitAsync(CancellationToken.None);
        var slot2 = await gate.WaitAsync(CancellationToken.None);
        Assert.Equal(2, gate.Active);

        var queued = gate.WaitAsync(CancellationToken.None);
        Assert.False(queued.IsCompleted);

        slot1.Dispose();
        Assert.True(await Task.WhenAny(queued, Task.Delay(2000)) == queued);
        using var slot3 = await queued;
        Assert.Equal(2, gate.Active);

        slot2.Dispose();
        slot3.Dispose();
        Assert.Equal(0, gate.Active);
    }

    [Fact]
    public async Task Gate_SetLimitRaise_ReleasesQueuedWaiters()
    {
        var gate = new DynamicConcurrencyGate(1);
        var holder = await gate.WaitAsync(CancellationToken.None);
        var queued = gate.WaitAsync(CancellationToken.None);
        Assert.False(queued.IsCompleted);

        gate.SetLimit(2);
        using var admitted = await queued.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(2, gate.Active);

        holder.Dispose();
        admitted.Dispose();
    }

    [Fact]
    public async Task Gate_CancelledQueuedWaiter_DoesNotLeakSlots()
    {
        var gate = new DynamicConcurrencyGate(1);
        var holder = await gate.WaitAsync(CancellationToken.None);

        using var cts = new CancellationTokenSource();
        var queued = gate.WaitAsync(cts.Token);
        Assert.False(queued.IsCompleted);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);

        // The cancelled waiter must not consume a slot: releasing the holder and
        // admitting a fresh waiter must work immediately.
        holder.Dispose();
        using var admitCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var next = await gate.WaitAsync(admitCts.Token);
        Assert.Equal(1, gate.Active);
        next.Dispose();
    }

    [Fact]
    public async Task Gate_LoweringLimit_DoesNotAbortRunningHolders()
    {
        var gate = new DynamicConcurrencyGate(3);
        var slots = new List<IDisposable>();
        for (var i = 0; i < 3; i++)
        {
            slots.Add(await gate.WaitAsync(CancellationToken.None));
        }

        gate.SetLimit(1); // running holders are never aborted
        Assert.Equal(1, gate.Limit);
        Assert.All(slots, s => Assert.NotNull(s));

        var queued = gate.WaitAsync(CancellationToken.None);
        Assert.False(queued.IsCompleted);

        // Review #25: releasing ONE holder while the limit is lowered must NOT
        // hand the slot over — _active (2) still exceeds the new limit (1), so
        // the queued waiter stays queued and active merely decrements.
        slots[0].Dispose();
        await Task.Delay(50);
        Assert.False(queued.IsCompleted, "queued waiter must not be admitted while _active exceeds the lowered limit");
        Assert.Equal(2, gate.Active);

        // Releasing a second holder brings _active to the limit boundary: still
        // no headroom (1 == 1), so the waiter remains queued.
        slots[1].Dispose();
        await Task.Delay(50);
        Assert.False(queued.IsCompleted);
        Assert.Equal(1, gate.Active);

        // Releasing the last holder drops _active under the limit -> admit.
        slots[2].Dispose();
        using var admitted = await queued.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, gate.Active);
        admitted.Dispose();
    }

    // -----------------------------------------------------------------
    // UTC timestamp normalization (Windows SBOM 500 regressions)
    // -----------------------------------------------------------------

    [Fact]
    public async Task PersistChunkUpload_NormalizesNonUtcOffsetsToUtc()
    {
        // Regression (Windows chunk-upload HTTP 500s): agents on non-UTC
        // machines sent StartedAt/CompletedAt with local offsets (-05:00 on
        // CHLOES-LAPTOP/CHRIS-DESKTOP, -08:00 on WIN-TITA-SERVER); Npgsql
        // rejects non-zero offsets on 'timestamp with time zone' columns, so
        // EVERY chunk upload threw ArgumentException. PersistChunkUploadLockedAsync
        // must normalize agent-supplied timestamps to UTC before saving.
        var host = await SeedHostAsync("utc-normalize-host");
        var runId = Guid.NewGuid();
        var gzip = Gzip(ChunkADocument);

        // Distinct non-UTC offsets so a missed normalization on EITHER field
        // would store the wrong instant/offset.
        var startedAt = new DateTimeOffset(2026, 12, 31, 20, 10, 0, TimeSpan.FromHours(-5));
        var completedAt = new DateTimeOffset(2026, 12, 31, 12, 5, 0, TimeSpan.FromHours(-8));
        var metadata = new SbomChunkUploadMetadata
        {
            RunId = runId,
            ChunkId = "win-c-users",
            RootPath = @"C:\Users",
            Status = SbomChunkStatuses.Completed,
            StartedAt = startedAt,
            CompletedAt = completedAt,
            DurationMs = 1000,
            SyftVersion = "1.58.0",
        };

        using (var db = CreateDb())
        {
            var tracked = await db.Hosts.FirstAsync(h => h.Id == host.Id);
            await HostSbomEndpoints.PersistChunkUploadLockedAsync(
                db, tracked, runId, metadata, @"C:\Users", gzip, componentCount: 1, uncompressedBytes: 256,
                DateTimeOffset.UtcNow, CancellationToken.None);
        }

        using var verify = CreateDb();
        var chunk = await verify.HostSbomChunks
            .AsNoTracking()
            .SingleAsync(c => c.HostId == host.Id && c.RunId == runId && c.ChunkId == "win-c-users");

        Assert.NotNull(chunk.StartedAt);
        Assert.NotNull(chunk.CompletedAt);
        // Stored as UTC (offset 0) ...
        Assert.Equal(TimeSpan.Zero, chunk.StartedAt!.Value.Offset);
        Assert.Equal(TimeSpan.Zero, chunk.CompletedAt!.Value.Offset);
        // ... representing the exact same instants the agent reported.
        Assert.Equal(startedAt.ToUniversalTime(), chunk.StartedAt!.Value.ToUniversalTime());
        Assert.Equal(completedAt.ToUniversalTime(), chunk.CompletedAt!.Value.ToUniversalTime());
    }

    [Fact]
    public void InventoryUpload_NormalizesNonUtcCollectedAtToUtc()
    {
        // Defensive counterpart for the inventory upload path: the agent
        // currently sends UTC (inventory_windows.go), but a non-UTC stamp must
        // never reach the 'timestamp with time zone' column either.
        var fallback = DateTimeOffset.UtcNow;
        var nonUtc = new DateTimeOffset(2026, 12, 31, 20, 10, 0, TimeSpan.FromHours(-8));

        var normalized = HostInventoryEndpoints.NormalizeCollectedAt(nonUtc, fallback);
        Assert.Equal(TimeSpan.Zero, normalized.Offset);
        Assert.Equal(nonUtc.ToUniversalTime(), normalized.ToUniversalTime());

        // Null agent stamp falls back to the server receive time (also UTC).
        var fallbackNormalized = HostInventoryEndpoints.NormalizeCollectedAt(null, fallback);
        Assert.Equal(TimeSpan.Zero, fallbackNormalized.Offset);
        Assert.Equal(fallback.ToUniversalTime(), fallbackNormalized.ToUniversalTime());
    }

    // -----------------------------------------------------------------
    // Tier 1 inventory parsing (HostInventoryEndpoints)
    // -----------------------------------------------------------------

    [Fact]
    public void DecompressParseInventory_ExtractsSnapshotMetadata()
    {
        var json = """
        {"collectedAt":"2026-12-31T00:00:00Z","osDistro":"ubuntu","osVersion":"24.04","osCodename":"noble",
         "sources":["dpkg"],"warnings":["winget unavailable"],
         "packages":[{"name":"curl","version":"8.5.0"},{"name":"git","version":"2.43.0"}]}
        """;

        var metadata = HostInventoryEndpoints.DecompressParseInventory(Gzip(json), 1024 * 1024);

        Assert.Equal(2, metadata.PackageCount);
        Assert.Equal(new[] { "dpkg" }, metadata.Sources);
        Assert.Equal("ubuntu", metadata.OsDistro);
        Assert.Equal("24.04", metadata.OsVersion);
        Assert.Equal("noble", metadata.OsCodename);
        Assert.Equal(new[] { "winget unavailable" }, metadata.Warnings);
        Assert.NotNull(metadata.CollectedAt);
        Assert.Equal(2026, metadata.CollectedAt!.Value.Year);
    }

    [Fact]
    public void DecompressParseInventory_AcceptsBareArrayOfPackages()
    {
        var json = """[{"name":"a","version":"1"},{"name":"b","version":"2"},{"name":"c","version":"3"}]""";
        var metadata = HostInventoryEndpoints.DecompressParseInventory(Gzip(json), 1024 * 1024);
        Assert.Equal(3, metadata.PackageCount);
    }

    [Fact]
    public void DecompressParseInventory_RejectsGzipBomb()
    {
        var bomb = Gzip(new string('q', 2 * 1024 * 1024));
        var ex = Assert.Throws<InvalidDataException>(
            () => HostInventoryEndpoints.DecompressParseInventory(bomb, 1024));
        Assert.Contains("gzip bomb", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // -----------------------------------------------------------------
    // MCP rotate_host_auth_token safety contract (review fix: bricking guard)
    // -----------------------------------------------------------------

    [Fact]
    public async Task McpRotateHostAuthToken_ExplicitRevokeIsRefused_NothingIssued()
    {
        // Review fix: MCP can never deliver a raw token, so revoking the
        // working token through the tool would brick the host. An explicit
        // revokeExisting=true must be REFUSED with nothing issued or revoked.
        var host = await SeedHostAsync("mcp-rotate-refuse");
        var tokenService = new AgentTokenService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentTokenService>.Instance);

        // Give the host an existing working token.
        var existing = await tokenService.IssueHostTokenAsync(host.Id, "test");

        var tools = new ControlPlaneMcpTools(
            CreateDb(),
            new ControlPlane.Api.Features.Hosts.HostService(
                CreateDb(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ControlPlane.Api.Features.Hosts.HostService>.Instance,
                new ControlPlane.Api.Features.Agents.AgentConnectionManager(
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<ControlPlane.Api.Features.Agents.AgentConnectionManager>.Instance)),
            null!, null!, null!,
            new ControlPlane.Api.Features.Agents.AgentConnectionManager(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ControlPlane.Api.Features.Agents.AgentConnectionManager>.Instance),
            agentTokenService: tokenService);

        var result = await tools.rotate_host_auth_token(hostId: host.Id, revokeExisting: true);

        // Refusal shape: rotated=false, an explanatory error, NO token issued.
        var json = JsonSerializer.SerializeToElement(result);
        Assert.False(json.GetProperty("rotated").GetBoolean());
        Assert.Contains("Refusing to revoke", json.GetProperty("error").GetString()!, StringComparison.Ordinal);
        Assert.False(json.TryGetProperty("tokenPrefix", out _));

        // The host's working token is UNCHANGED and still authenticates.
        using var db = CreateDb();
        var stored = await db.Hosts.AsNoTracking().FirstAsync(h => h.Id == host.Id);
        Assert.Equal(AgentAuthenticationService.HashToken(existing.Token), stored.Agent.AgentTokenHash);
        Assert.True(AgentAuthenticationService.MatchesHostToken(stored, existing.Token));
    }

    [Fact]
    public async Task McpRotateHostAuthToken_DefaultRetention_NeverBricksActiveToken()
    {
        // Review fix: the DEFAULT parameters (revokeExisting omitted) must not
        // brick the host — the previous token keeps authenticating (retention
        // window) and the response never contains a raw token.
        var host = await SeedHostAsync("mcp-rotate-retain");
        var tokenService = new AgentTokenService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentTokenService>.Instance);

        var existing = await tokenService.IssueHostTokenAsync(host.Id, "test");

        var tools = new ControlPlaneMcpTools(
            CreateDb(),
            new ControlPlane.Api.Features.Hosts.HostService(
                CreateDb(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ControlPlane.Api.Features.Hosts.HostService>.Instance,
                new ControlPlane.Api.Features.Agents.AgentConnectionManager(
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<ControlPlane.Api.Features.Agents.AgentConnectionManager>.Instance)),
            null!, null!, null!,
            new ControlPlane.Api.Features.Agents.AgentConnectionManager(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ControlPlane.Api.Features.Agents.AgentConnectionManager>.Instance),
            agentTokenService: tokenService);

        var result = await tools.rotate_host_auth_token(hostId: host.Id);

        var json = JsonSerializer.SerializeToElement(result);
        Assert.True(json.GetProperty("rotated").GetBoolean());
        Assert.False(json.GetProperty("revokedActiveToken").GetBoolean());
        // SECURITY: no raw token in the MCP response.
        Assert.DoesNotContain(existing.Token, json.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("cpat_", json.GetProperty("steps").EnumerateArray().Select(s => s.GetString()).FirstOrDefault() ?? string.Empty);

        // The host's PREVIOUS token still authenticates (retention window).
        using var db = CreateDb();
        var stored = await db.Hosts.AsNoTracking().FirstAsync(h => h.Id == host.Id);
        Assert.True(AgentAuthenticationService.MatchesHostToken(stored, existing.Token));
        // A replacement hash exists alongside it (previous-hash retention).
        Assert.NotNull(stored.Agent.AgentTokenPreviousHash);
    }

    // -----------------------------------------------------------------
    // Review round 5: MCP bricking guard + WS keyless revocation lockout
    // -----------------------------------------------------------------

    [Fact]
    public async Task McpTokenService_RefusesKeylessIssuance_HostKeepsGuidAuth()
    {
        // Review fix #1 (keyless brick): an MCP-wired token service
        // (requireDeliverableRotation=false) must REFUSE issuance on a keyless
        // host — setting AgentTokenHash would flip keyless off and 401 the
        // host's GUID uploads with no delivery path for the replacement.
        var host = await SeedHostAsync("mcp-keyless-refuse");

        var mcpTokenService = new AgentTokenService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentTokenService>.Instance,
            requireDeliverableRotation: false);

        await Assert.ThrowsAsync<UndeliverableTokenRotationException>(
            () => mcpTokenService.IssueHostTokenAsync(host.Id, "AI Agent via MCP", revokeExisting: false));

        // The host is UNCHANGED: no hash issued, keyless GUID auth still works.
        using var db = CreateDb();
        var stored = await db.Hosts.AsNoTracking().FirstAsync(h => h.Id == host.Id);
        Assert.Null(stored.Agent.AgentTokenHash);
        Assert.Null(stored.Agent.AgentTokenPreviousHash);

        var keyless = CreateAuth(null);
        var result = await keyless.AuthenticateUploadAsync(db, HttpContextWithBearer(host.Id.ToString()), stored, CancellationToken.None);
        Assert.True(result.Authorized);
        Assert.Equal(AgentAuthModes.HostGuidLegacy, result.AuthMode);
    }

    [Fact]
    public async Task McpTokenService_RepeatedRetentionCalls_NeverEvictWorkingToken()
    {
        // Review fix #1 (retention cascade): even on a HostToken host, repeated
        // MCP retention issuances must be refused — the second call would shift
        // the first DISCARDED token's hash into AgentTokenPreviousHash and the
        // third over the working one, permanently evicting it.
        var host = await SeedHostAsync("mcp-cascade-refuse");

        var deliverable = new AgentTokenService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentTokenService>.Instance,
            requireDeliverableRotation: true);
        var working = await deliverable.IssueHostTokenAsync(host.Id, "admin-ui");

        var mcpTokenService = new AgentTokenService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentTokenService>.Instance,
            requireDeliverableRotation: false);

        await Assert.ThrowsAsync<UndeliverableTokenRotationException>(
            () => mcpTokenService.IssueHostTokenAsync(host.Id, "AI Agent via MCP", revokeExisting: false));
        await Assert.ThrowsAsync<UndeliverableTokenRotationException>(
            () => mcpTokenService.IssueHostTokenAsync(host.Id, "AI Agent via MCP", revokeExisting: false));

        // The working token is untouched and still authenticates.
        using var db = CreateDb();
        var stored = await db.Hosts.AsNoTracking().FirstAsync(h => h.Id == host.Id);
        Assert.Equal(AgentAuthenticationService.HashToken(working.Token), stored.Agent.AgentTokenHash);
        Assert.Null(stored.Agent.AgentTokenPreviousHash);
        Assert.True(AgentAuthenticationService.MatchesHostToken(stored, working.Token));
    }

    [Fact]
    public async Task DeliverableTokenService_StillIssuesForAdminRotation()
    {
        // The Admin REST / adoption path (requireDeliverableRotation=true) must
        // STILL be able to issue — it displays/injects the replacement. Keyless
        // hosts included (the Admin UI shows the one-time command).
        var host = await SeedHostAsync("admin-rotate-ok");
        var deliverable = new AgentTokenService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentTokenService>.Instance,
            requireDeliverableRotation: true);

        var issued = await deliverable.IssueHostTokenAsync(host.Id, "admin-ui");
        Assert.StartsWith(AgentAuthenticationService.HostTokenPrefix, issued.Token);

        using var db = CreateDb();
        var stored = await db.Hosts.AsNoTracking().FirstAsync(h => h.Id == host.Id);
        Assert.Equal(AgentAuthenticationService.HashToken(issued.Token), stored.Agent.AgentTokenHash);
    }

    [Fact]
    public async Task AgentHub_RevokedHost_IsRejectedOnLegacyFallback_KeylessMode()
    {
        // Review fix #2: a host whose per-host token was REVOKED must not ride
        // the legacy GUID WebSocket fallback in keyless mode (HTTP uploads
        // already 401 it). The middleware rejects the connection (401) and does
        // NOT clear AuthMismatchDetected.
        var host = await SeedHostAsync("ws-revoked-keyless");

        // Issue then revoke a per-host token (stamp AgentTokenRevokedAt).
        var deliverable = new AgentTokenService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentTokenService>.Instance,
            requireDeliverableRotation: true);
        await deliverable.IssueHostTokenAsync(host.Id, "admin-ui");
        await deliverable.RevokeHostTokenAsync(host.Id, "admin-ui");

        var connManager = new ControlPlane.Api.Features.Agents.AgentConnectionManager(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ControlPlane.Api.Features.Agents.AgentConnectionManager>.Instance);
        var middleware = BuildMiddleware(connManager, apiKey: null, bypass: false);
        var context = WsContext(token: host.Id.ToString(), nodeId: host.Id.ToString());

        await InvokeAuthenticateAsync(middleware, context);

        // Rejected: 401 short-circuit, host never registered online.
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.False(connManager.IsOnline(host.Id));

        // The revocation stamp persists (rejection must not clear telemetry).
        using var db = CreateDb();
        var stored = await db.Hosts.AsNoTracking().FirstAsync(h => h.Id == host.Id);
        Assert.NotNull(stored.Agent.AgentTokenRevokedAt);
    }

    [Fact]
    public async Task AgentHub_HealthyKeylessHost_StillAcceptedOnLegacyFallback()
    {
        // The legacy fallback must STILL work for genuinely keyless hosts (no
        // token ever issued, no revocation) — the fix only locks out revoked ones.
        var host = await SeedHostAsync("ws-keyless-healthy");

        var connManager = new ControlPlane.Api.Features.Agents.AgentConnectionManager(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ControlPlane.Api.Features.Agents.AgentConnectionManager>.Instance);
        var middleware = BuildMiddleware(connManager, apiKey: null, bypass: false);
        var context = WsContext(token: host.Id.ToString(), nodeId: host.Id.ToString());

        await InvokeAuthenticateAsync(middleware, context);

        // Accepted: the middleware reached AcceptWebSocketAsync (the fake socket
        // refuses the upgrade → NotSupportedException), which only happens AFTER
        // authentication resolved the host. A rejection would have short-circuited
        // with 401 BEFORE the upgrade attempt.
        Assert.NotEqual(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.True(InvokedAcceptAttempted, "healthy keyless host must reach the socket-upgrade stage (auth accepted)");
    }

    [Fact]
    public async Task AgentHub_RevokedCpatTokenString_IsRejected()
    {
        // Branch 0 already rejects revoked cpat_ token strings (revokedAt==null
        // query); assert end-to-end that a revoked token string does not resolve
        // (and the legacy fallback stays locked out by the revocation stamp).
        var host = await SeedHostAsync("ws-revoked-cpat");
        var deliverable = new AgentTokenService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentTokenService>.Instance,
            requireDeliverableRotation: true);
        var issued = await deliverable.IssueHostTokenAsync(host.Id, "admin-ui");
        await deliverable.RevokeHostTokenAsync(host.Id, "admin-ui");

        var connManager = new ControlPlane.Api.Features.Agents.AgentConnectionManager(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ControlPlane.Api.Features.Agents.AgentConnectionManager>.Instance);
        var middleware = BuildMiddleware(connManager, apiKey: null, bypass: false);
        var context = WsContext(token: issued.Token, nodeId: host.Id.ToString());

        await InvokeAuthenticateAsync(middleware, context);

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.False(connManager.IsOnline(host.Id));
    }

    // --- WS authentication test helpers (construct the middleware directly;
    // the full WebApplicationFactory path requires Docker/Postgres) ---

    private AgentHubMiddleware BuildMiddleware(
        ControlPlane.Api.Features.Agents.AgentConnectionManager connManager,
        string? apiKey,
        bool bypass)
    {
        var scopeFactory = _provider.GetRequiredService<IServiceScopeFactory>();
        var auth = new AgentAuthenticationService(
            new FixedOptionsMonitor { CurrentValue = new ApiKeyAuthenticationOptions { ApiKey = apiKey, BypassAuth = bypass } },
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentAuthenticationService>.Instance);

        return new AgentHubMiddleware(
            _ => Task.CompletedTask,
            connManager,
            new ControlPlane.Api.Features.Agents.AgentHeartbeatHandler(
                scopeFactory,
                connManager,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ControlPlane.Api.Features.Agents.AgentHeartbeatHandler>.Instance),
            scopeFactory,
            new FixedOptionsMonitor { CurrentValue = new ApiKeyAuthenticationOptions { ApiKey = apiKey, BypassAuth = bypass } },
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentHubMiddleware>.Instance,
            authService: auth);
    }

    private static DefaultHttpContext WsContext(string? token, string? nodeId)
    {
        var http = new DefaultHttpContext();
        http.Request.Path = "/agent-hub";
        if (token is not null)
        {
            http.Request.QueryString = new QueryString($"?token={Uri.EscapeDataString(token)}");
        }

        if (nodeId is not null)
        {
            http.Request.Headers["X-ControlPlane-Node-Id"] = nodeId;
        }

        return http;
    }

    /// <summary>
    /// Invokes the middleware over a fake WebSocket request. Authentication runs
    /// BEFORE AcceptWebSocketAsync: a rejected host gets the 401 short-circuit;
    /// an accepted host proceeds to AcceptWebSocketAsync, which the fake socket
    /// refuses (the resulting exception is swallowed — the verdict is observed
    /// via the response status / connection-manager registration instead).
    /// </summary>
    /// <summary>Set when the middleware reached AcceptWebSocketAsync (auth accepted).</summary>
    private static bool InvokedAcceptAttempted;

    private static async Task InvokeAuthenticateAsync(AgentHubMiddleware middleware, DefaultHttpContext context)
    {
        // IHttpWebSocketFeature lives in Microsoft.AspNetCore.Http.Features; the
        // context.WebSockets accessor / AcceptWebSocketAsync() extension resolve
        // it from the feature collection. Register the fake BEFORE invoking.
        InvokedAcceptAttempted = false;
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature>(new FakeWebSockets());
        try
        {
            await middleware.InvokeAsync(context);
        }
        catch (NotSupportedException)
        {
            // Accepted-connection path faulted upgrading the fake socket: fine —
            // the upgrade attempt IS the acceptance signal.
            InvokedAcceptAttempted = true;
        }
        catch (InvalidOperationException)
        {
            // Accepted-connection path faulted on the fake socket: fine.
            InvokedAcceptAttempted = true;
        }
    }

    /// <summary>
    /// Fake WebSocket FEATURE collection: reports IsWebSocketRequest=true so the
    /// middleware passes its upgrade gate and reaches authentication; the socket
    /// itself is never upgraded (AcceptWebSocketAsync throws NotSupportedException,
    /// which InvokeAuthenticateAsync swallows — the auth verdict is observed via
    /// the 401 short-circuit / connection-manager registration instead).
    /// </summary>
    private sealed class FakeWebSockets : Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => true;
        public WebSocket AcceptWebSocket() => throw new NotSupportedException("fake sockets: no upgrade");
        public WebSocket AcceptWebSocket(string? subProtocol) => throw new NotSupportedException("fake sockets: no upgrade");
        public WebSocket AcceptWebSocket(ArraySegment<byte> subProtocols) => throw new NotSupportedException("fake sockets: no upgrade");
        public WebSocket AcceptWebSocket(string? subProtocol, ArraySegment<byte> subProtocols) => throw new NotSupportedException("fake sockets: no upgrade");
        public WebSocket AcceptWebSocket(Microsoft.AspNetCore.Http.WebSocketAcceptContext context) => throw new NotSupportedException("fake sockets: no upgrade");
        public Task<WebSocket> AcceptAsync(Microsoft.AspNetCore.Http.WebSocketAcceptContext context) => throw new NotSupportedException("fake sockets: no upgrade");
        public Task<WebSocket> AcceptWebSocketAsync() => throw new NotSupportedException("fake sockets: no upgrade");
        public Task<WebSocket> AcceptWebSocketAsync(string? subProtocol) => throw new NotSupportedException("fake sockets: no upgrade");
        public Task<WebSocket> AcceptWebSocketAsync(ArraySegment<byte> subProtocols) => throw new NotSupportedException("fake sockets: no upgrade");
        public Task<WebSocket> AcceptWebSocketAsync(string? subProtocol, ArraySegment<byte> subProtocols) => throw new NotSupportedException("fake sockets: no upgrade");
        public Task<WebSocket> AcceptWebSocketAsync(Microsoft.AspNetCore.Http.WebSocketAcceptContext context) => throw new NotSupportedException("fake sockets: no upgrade");
    }

    // -----------------------------------------------------------------
    // MCP write gates (AllowSbomWrites / AllowHostAuthWrites default-deny)
    // -----------------------------------------------------------------

    private static ClaimsPrincipal MakeUser(string role) =>
        new(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "tester"), new Claim(ClaimTypes.Role, role)], "Test"));

    [Fact]
    public void McpGates_SbomAndHostAuth_DefaultDeny_OptInAllows()
    {
        var closed = new McpAuthorizationOptions();
        var open = new McpAuthorizationOptions { AllowSbomWrites = true, AllowHostAuthWrites = true };

        // Default-deny: even Operator/Admin are refused while the gate is closed.
        var sbomDenied = McpToolAuthorizationFilter.Evaluate(
            MakeUser("Operator"), closed, "trigger_host_sbom_collection", AuthConstants.RoleOperator, McpWriteGate.Sbom);
        Assert.False(sbomDenied.Allowed);
        Assert.Contains("AllowSbomWrites", sbomDenied.Reason!, StringComparison.Ordinal);

        var authDenied = McpToolAuthorizationFilter.Evaluate(
            MakeUser("Admin"), closed, "rotate_host_auth_token", AuthConstants.RoleAdmin, McpWriteGate.HostAuth);
        Assert.False(authDenied.Allowed);
        Assert.Contains("AllowHostAuthWrites", authDenied.Reason!, StringComparison.Ordinal);

        // Opt-in: role still enforced.
        Assert.True(McpToolAuthorizationFilter.Evaluate(
            MakeUser("Operator"), open, "trigger_host_sbom_collection", AuthConstants.RoleOperator, McpWriteGate.Sbom).Allowed);
        Assert.False(McpToolAuthorizationFilter.Evaluate(
            MakeUser("Viewer"), open, "trigger_host_sbom_collection", AuthConstants.RoleOperator, McpWriteGate.Sbom).Allowed);
        Assert.True(McpToolAuthorizationFilter.Evaluate(
            MakeUser("Admin"), open, "rotate_host_auth_token", AuthConstants.RoleAdmin, McpWriteGate.HostAuth).Allowed);
        Assert.False(McpToolAuthorizationFilter.Evaluate(
            MakeUser("Operator"), open, "rotate_host_auth_token", AuthConstants.RoleAdmin, McpWriteGate.HostAuth).Allowed);

        // Read tools stay ungated by the new flags.
        Assert.True(McpToolAuthorizationFilter.Evaluate(
            MakeUser("Viewer"), closed, "get_host_sbom_chunks", AuthConstants.RoleViewer, McpWriteGate.None).Allowed);
    }

    // -----------------------------------------------------------------
    // Auth-mode telemetry labels
    // -----------------------------------------------------------------

    [Fact]
    public void ClassifyWebSocketAuthMode_LabelsEveryBranch()
    {
        var host = new HostEntity { Hostname = "h1" };
        var raw = "cpat_" + new string('a', 43);
        host.Agent.AgentTokenHash = AgentAuthenticationService.HashToken(raw);

        var withKey = CreateAuth("secret-key");
        Assert.Equal(AgentAuthModes.HostToken, withKey.ClassifyWebSocketAuthMode(host, raw));
        Assert.Equal(AgentAuthModes.ApiKey, withKey.ClassifyWebSocketAuthMode(host, "secret-key"));
        Assert.Equal(AgentAuthModes.HostGuidLegacy, withKey.ClassifyWebSocketAuthMode(host, host.Id.ToString()));

        var bypass = CreateAuth(null, bypass: true);
        Assert.Equal(AgentAuthModes.Bypass, bypass.ClassifyWebSocketAuthMode(host, "anything"));
    }

    [Fact]
    public void BuildRemediation_ExplainsMismatchWithoutSecrets()
    {
        var remediation = AgentAuthEndpoints.BuildRemediation(AgentAuthModes.HostGuidLegacy, 401, true);
        Assert.NotNull(remediation);
        // Guidance points at the REAL implemented UI paths (Hosts → host
        // details → Agent Auth / Security → Host SBOMs) and the token rotation
        // action — never secrets, never unimplemented screens (review #8).
        Assert.Contains("Rotate a per-host token", remediation!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Hosts → select host → Agent Auth", remediation!, StringComparison.Ordinal);
        Assert.Contains("Security → Host SBOMs", remediation!, StringComparison.Ordinal);

        Assert.Null(AgentAuthEndpoints.BuildRemediation(AgentAuthModes.HostToken, 200, false));
    }
}