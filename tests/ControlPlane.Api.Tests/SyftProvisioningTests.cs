using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.SecurityAudit;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Managed syft provisioning (SyftBinaryService) + SBOM collection status
/// persistence (SbomCollectionDispatcher). Deliberately Docker-free: archive
/// handling is exercised with locally built tar.gz/zip fixtures and a fake
/// HTTP handler; dispatcher transitions run against SQLite (dual-topology
/// portability check — no PostgreSQL-specific SQL anywhere in the path).
/// </summary>
public class SyftProvisioningTests
{
    // ------------------------------------------------------------------
    // Architecture normalization & version validation
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("linux-amd64", "linux-amd64")]
    [InlineData("amd64", "linux-amd64")]
    [InlineData("x86_64", "linux-amd64")]
    [InlineData("linux-arm64", "linux-arm64")]
    [InlineData("arm64", "linux-arm64")]
    [InlineData("aarch64", "linux-arm64")]
    [InlineData("windows-amd64", "windows-amd64")]
    [InlineData("windows-x64", "windows-amd64")]
    [InlineData("win-x64", "windows-amd64")]
    [InlineData("windows", "windows-amd64")]
    [InlineData("LINUX-AMD64", "linux-amd64")]
    public void NormalizeArch_MapsSupportedArchitectures(string input, string expected)
    {
        Assert.Equal(expected, SyftBinaryService.NormalizeArch(input));
    }

    [Theory]
    [InlineData("linux-386")]
    [InlineData("darwin-arm64")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../../../etc/passwd")]
    [InlineData(null)]
    public void NormalizeArch_RejectsUnsupported(string? input)
    {
        Assert.Null(SyftBinaryService.NormalizeArch(input));
    }

    [Theory]
    [InlineData("1.58.0", true)]
    [InlineData("0.0.1", true)]
    [InlineData("10.20.30", true)]
    [InlineData("1.58", false)]
    [InlineData("v1.58.0", false)]
    [InlineData("1.58.0-alpha.1", false)]
    [InlineData("../../evil", false)]
    [InlineData("1.58.0/../../x", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidVersion_EnforcesStrictSemVer(string? input, bool expected)
    {
        Assert.Equal(expected, SyftBinaryService.IsValidVersion(input));
    }

    // ------------------------------------------------------------------
    // Checksums parsing
    // ------------------------------------------------------------------

    [Fact]
    public void TryParseChecksum_ExtractsExactArchiveMatch()
    {
        const string checksums = """
            a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1  syft_1.58.0_checksums.txt
            b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2  syft_1.58.0_linux_amd64.deb
            c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3  syft_1.58.0_linux_amd64.tar.gz
            """;

        Assert.True(SyftBinaryService.TryParseChecksum(checksums, "syft_1.58.0_linux_amd64.tar.gz", out var sha));
        Assert.Equal("c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3", sha);

        // Prefix/suffix lookalikes must not match.
        Assert.False(SyftBinaryService.TryParseChecksum(checksums, "syft_1.58.0_linux_amd64.tar.gz.sig", out _));
        Assert.False(SyftBinaryService.TryParseChecksum(checksums, "syft_1.57.0_linux_amd64.tar.gz", out _));
    }

    [Fact]
    public void TryParseChecksum_RejectsMalformedLines()
    {
        Assert.False(SyftBinaryService.TryParseChecksum("not-a-hash  syft_1.58.0_linux_amd64.tar.gz", "syft_1.58.0_linux_amd64.tar.gz", out _));
        Assert.False(SyftBinaryService.TryParseChecksum("", "syft_1.58.0_linux_amd64.tar.gz", out _));
        // 63-char hash (too short).
        Assert.False(SyftBinaryService.TryParseChecksum($"{new string('a', 63)}  syft_1.58.0_linux_amd64.tar.gz", "syft_1.58.0_linux_amd64.tar.gz", out _));
    }

    // ------------------------------------------------------------------
    // Archive extraction
    // ------------------------------------------------------------------

    private static byte[] BuildTarGz(params (string Name, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
        using (var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var temp = Path.GetTempFileName();
                try
                {
                    File.WriteAllBytes(temp, content);
                    tar.WriteEntry(temp, name);
                }
                finally
                {
                    File.Delete(temp);
                }
            }
        }

        return ms.ToArray();
    }

    private static byte[] BuildZip(params (string Name, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = zip.CreateEntry(name);
                using var entryStream = entry.Open();
                entryStream.Write(content);
            }
        }

        return ms.ToArray();
    }

    [Fact]
    public async Task ExtractFromTarGzAsync_ExtractsOnlyRequestedEntry()
    {
        var archive = BuildTarGz(
            ("README.txt", Encoding.UTF8.GetBytes("hello")),
            ("syft", Encoding.UTF8.GetBytes("#!/bin/sh\necho syft")));

        var archivePath = Path.Combine(Path.GetTempPath(), $"syft-test-{Guid.NewGuid():N}.tar.gz");
        var destPath = Path.Combine(Path.GetTempPath(), $"syft-test-{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            await SyftBinaryService.ExtractFromTarGzAsync(archivePath, "syft", destPath);
            Assert.Equal("#!/bin/sh\necho syft", await File.ReadAllTextAsync(destPath));
        }
        finally
        {
            File.Delete(archivePath);
            if (File.Exists(destPath)) File.Delete(destPath);
        }
    }

    [Fact]
    public async Task ExtractFromTarGzAsync_ThrowsWhenEntryMissing()
    {
        var archive = BuildTarGz(("README.txt", Encoding.UTF8.GetBytes("hello")));
        var archivePath = Path.Combine(Path.GetTempPath(), $"syft-test-{Guid.NewGuid():N}.tar.gz");
        await File.WriteAllBytesAsync(archivePath, archive);
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                SyftBinaryService.ExtractFromTarGzAsync(archivePath, "syft", Path.Combine(Path.GetTempPath(), "never.bin")));
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Fact]
    public void ExtractFromZip_ExtractsOnlyRequestedEntry()
    {
        var archive = BuildZip(
            ("LICENSE.txt", Encoding.UTF8.GetBytes("MIT")),
            ("syft.exe", Encoding.UTF8.GetBytes("MZ-pseudo-exe")));

        var archivePath = Path.Combine(Path.GetTempPath(), $"syft-test-{Guid.NewGuid():N}.zip");
        var destPath = Path.Combine(Path.GetTempPath(), $"syft-test-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(archivePath, archive);
        try
        {
            SyftBinaryService.ExtractFromZip(archivePath, "syft.exe", destPath);
            Assert.Equal("MZ-pseudo-exe", File.ReadAllText(destPath));
        }
        finally
        {
            File.Delete(archivePath);
            if (File.Exists(destPath)) File.Delete(destPath);
        }
    }

    // ------------------------------------------------------------------
    // GetOrDownloadAsync: cache hit/miss, coalescing, mismatch rejection
    // ------------------------------------------------------------------

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        public int ArchiveRequests;
        public int ChecksumRequests;
        public TimeSpan Delay = TimeSpan.Zero;
        public byte[]? ArchiveOverride;
        public string? CorruptChecksums;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay, cancellationToken);
            }

            var url = request.RequestUri!.AbsolutePath;
            if (url.EndsWith("_checksums.txt", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref ChecksumRequests);
                var body = CorruptChecksums ??
                           $"{Convert.ToHexString(SHA256.HashData(ArchiveBytes)).ToLowerInvariant()}  syft_1.58.0_linux_amd64.tar.gz";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body)
                };
            }

            Interlocked.Increment(ref ArchiveRequests);
            var bytes = ArchiveOverride ?? ArchiveBytes;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes)
            };
        }

        private static readonly byte[] ArchiveBytes = BuildTarGz(
            ("syft", Encoding.UTF8.GetBytes("#!/bin/sh\necho 'syft 1.58.0'")));
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static (SyftBinaryService Service, string CacheDir) CreateService(FakeHttpHandler handler, string? cacheDir = null)
    {
        var dir = cacheDir ?? Path.Combine(Path.GetTempPath(), $"syft-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var options = Options.Create(new SecurityAuditOptions
        {
            SyftVersion = "1.58.0",
            SyftCacheDir = dir,
            SyftReleaseBaseUrl = "https://syft.test/releases/download",
            SyftDownloadTimeoutSeconds = 30,
        });

        var service = new SyftBinaryService(
            new FakeHttpClientFactory(handler),
            options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SyftBinaryService>.Instance);

        return (service, dir);
    }

    [Fact]
    public async Task GetOrDownloadAsync_DownloadsVerifiesAndCaches()
    {
        using var handler = new FakeHttpHandler();
        var (service, cacheDir) = CreateService(handler);

        var info = await service.GetOrDownloadAsync("linux-amd64");

        Assert.Equal("1.58.0", info.Version);
        Assert.Equal("linux-amd64", info.Arch);
        Assert.Equal("syft-1.58.0-linux-amd64", info.FileName);
        Assert.Equal(64, info.Sha256.Length);
        Assert.True(File.Exists(info.FilePath));
        Assert.True(info.SizeBytes > 0);
        Assert.Equal(1, handler.ChecksumRequests);
        Assert.Equal(1, handler.ArchiveRequests);

        // Cached metadata is served without touching the network.
        var cached = service.TryGetCachedMetadata("linux-amd64");
        Assert.NotNull(cached);
        Assert.Equal(info.Sha256, cached!.Sha256);

        var again = await service.GetOrDownloadAsync("linux-amd64");
        Assert.Equal(info.FilePath, again.FilePath);
        Assert.Equal(1, handler.ArchiveRequests); // no second download
        Assert.Equal(1, handler.ChecksumRequests);

        // Manifest persisted for diagnostics.
        Assert.True(File.Exists(Path.Combine(cacheDir, "syft-manifest.json")));
    }

    [Fact]
    public async Task GetOrDownloadAsync_ConcurrentRequestsCoalesceToSingleDownload()
    {
        using var handler = new FakeHttpHandler { Delay = TimeSpan.FromMilliseconds(150) };
        var (service, _) = CreateService(handler);

        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => service.GetOrDownloadAsync("linux-amd64")));

        Assert.All(results, r => Assert.NotEmpty(r.Sha256));
        Assert.Equal(1, handler.ArchiveRequests);
        Assert.Equal(1, handler.ChecksumRequests);
        Assert.Single(results.Select(r => r.FilePath).Distinct());
    }

    [Fact]
    public async Task GetOrDownloadAsync_RejectsChecksumMismatch()
    {
        using var handler = new FakeHttpHandler
        {
            CorruptChecksums = $"{new string('d', 64)}  syft_1.58.0_linux_amd64.tar.gz"
        };
        var (service, cacheDir) = CreateService(handler);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.GetOrDownloadAsync("linux-amd64"));

        // Nothing cached after a failed verification.
        Assert.Null(service.TryGetCachedMetadata("linux-amd64"));
        Assert.Empty(Directory.GetFiles(cacheDir, "syft-*").Where(f => !f.EndsWith(".tmp", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task GetOrDownloadAsync_RejectsUnsupportedArchitectures()
    {
        using var handler = new FakeHttpHandler();
        var (service, _) = CreateService(handler);

        await Assert.ThrowsAsync<NotSupportedException>(() => service.GetOrDownloadAsync("linux-386"));
        await Assert.ThrowsAsync<NotSupportedException>(() => service.GetOrDownloadAsync("darwin-arm64"));
        Assert.Null(service.TryGetCachedMetadata("linux-386"));
    }

    [Fact]
    public async Task GetOrDownloadAsync_RejectsMalformedConfiguredVersion()
    {
        using var handler = new FakeHttpHandler();
        var dir = Path.Combine(Path.GetTempPath(), $"syft-cache-{Guid.NewGuid():N}");
        var options = Options.Create(new SecurityAuditOptions
        {
            SyftVersion = "1.58.0/../../evil",
            SyftCacheDir = dir,
        });
        var service = new SyftBinaryService(
            new FakeHttpClientFactory(handler),
            options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SyftBinaryService>.Instance);

        await Assert.ThrowsAsync<NotSupportedException>(() => service.GetOrDownloadAsync("linux-amd64"));
        Assert.Equal(0, handler.ChecksumRequests);
        Assert.Equal(0, handler.ArchiveRequests);
    }

    // ------------------------------------------------------------------
    // Gzip diagnostic message (misleading Content-Encoding claim fixed)
    // ------------------------------------------------------------------

    [Fact]
    public void SbomGzipDiagnostic_MentionsContentTypeNotContentEncoding()
    {
        Assert.Contains("Content-Type: application/gzip", HostSbomEndpoints.NotGzipMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("Content-Encoding", HostSbomEndpoints.NotGzipMessage, StringComparison.Ordinal);
        Assert.Contains("0x1f 0x8b", HostSbomEndpoints.NotGzipMessage, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------
    // HostSbomStatusDto backward compatibility
    // ------------------------------------------------------------------

    [Fact]
    public void HostSbomStatusDto_LegacyConstructorKeepsNewFieldsNull()
    {
        var dto = new HostSbomStatusDto(
            HostId: Guid.NewGuid(),
            Hostname: "host-a",
            FriendlyName: null,
            SbomScanEnabled: true,
            SyftVersion: null,
            HasSbom: false,
            PackageCount: 0,
            CompressedBytes: 0,
            UncompressedBytes: 0,
            UploadedAt: null,
            LastScannedAt: null,
            Sha256: null);

        Assert.Null(dto.LastCollectAttemptAt);
        Assert.Null(dto.LastCollectStatus);
        Assert.Null(dto.LastCollectError);
    }

    // ------------------------------------------------------------------
    // SbomCollectionDispatcher (SQLite — dual-topology portable)
    // ------------------------------------------------------------------

    private sealed class FakeCommandExecutor : IAgentCommandExecutor
    {
        public List<(Guid HostId, string Command, string[] Args)> Calls { get; } = new();
        public TaskCompletionSource<AgentCommandResult>? Gate;
        public AgentCommandResult Result { get; set; } = new(true, 0, null);

        public Task<AgentCommandResult> ExecuteCommandAsync(
            Guid hostId, Guid jobId, string command, string[] args, CancellationToken cancellationToken = default)
        {
            lock (Calls) { Calls.Add((hostId, command, args)); }
            return Gate is null ? Task.FromResult(Result) : Gate.Task;
        }

        public void NotifyFrame(Guid hostId, AgentFrameData frame) { }
    }

    private sealed class DispatcherFixture : IDisposable
    {
        public string DbPath { get; }
        public ServiceProvider Provider { get; }
        public IAgentCommandExecutor Executor { get; }
        public ISbomCollectionDispatcher Dispatcher { get; }
        public List<Guid> HostIds { get; } = new();
        public Guid HostId => HostIds[0];

        /// <summary>Typed view of the default executor (throws if a custom one was injected).</summary>
        public FakeCommandExecutor FakeExecutor => (FakeCommandExecutor)Executor;

        public DispatcherFixture(int hostCount = 1, IAgentCommandExecutor? executor = null)
        {
            DbPath = Path.Combine(Path.GetTempPath(), $"cp-sbom-dispatch-{Guid.NewGuid():N}.db");
            Executor = executor ?? new FakeCommandExecutor();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ControlPlaneDbContext>(opts => opts.UseSqlite($"Data Source={DbPath}"));
            services.AddSingleton<IAgentCommandExecutor>(Executor);
            services.AddSingleton<ISbomCollectionDispatcher, SbomCollectionDispatcher>();
            Provider = services.BuildServiceProvider();

            Dispatcher = Provider.GetRequiredService<ISbomCollectionDispatcher>();

            using (var scope = Provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
                db.Database.EnsureCreated();

                for (var i = 0; i < hostCount; i++)
                {
                    var host = new HostEntity
                    {
                        Hostname = $"sbom-host-{i + 1:00}",
                        IpAddress = $"10.9.9.{i + 1}",
                        OsFamily = "linux_ubuntu"
                    };
                    host.Agent.Installed = true;
                    db.Hosts.Add(host);
                    HostIds.Add(host.Id);
                }

                db.SaveChanges();
            }
        }

        public async Task<(string? Status, string? Error, DateTimeOffset? AttemptAt)> ReadStatusAsync()
        {
            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var host = await db.Hosts.AsNoTracking().FirstAsync(h => h.Id == HostId);
            return (host.Agent.LastSbomCollectStatus, host.Agent.LastSbomCollectError, host.Agent.LastSbomCollectAttemptAt);
        }

        /// <summary>Reads every seeded host's collection status (host id → status).</summary>
        public async Task<Dictionary<Guid, string?>> ReadAllStatusesAsync()
        {
            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            return await db.Hosts.AsNoTracking()
                .Select(h => new { h.Id, h.Agent.LastSbomCollectStatus })
                .ToDictionaryAsync(x => x.Id, x => x.LastSbomCollectStatus);
        }

        /// <summary>Polls until the collection status reaches a terminal state (or times out).</summary>
        public async Task<(string? Status, string? Error, DateTimeOffset? AttemptAt)> WaitForTerminalStatusAsync(int timeoutMs = 10_000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            (string? Status, string? Error, DateTimeOffset? AttemptAt) state = (null, null, null);
            while (DateTime.UtcNow < deadline)
            {
                state = await ReadStatusAsync();
                if (state.Status is SbomCollectStatuses.Succeeded or SbomCollectStatuses.Failed
                    or SbomCollectStatuses.Cancelled)
                {
                    return state;
                }

                await Task.Delay(50);
            }

            return state;
        }

        /// <summary>
        /// Polls until the host's collection status equals <paramref name="status"/>
        /// (or times out) and returns the observed status. Bounded polling per the
        /// repo convention (no fixed sleeps for state convergence).
        /// </summary>
        public async Task<string?> WaitForStatusAsync(string status, int timeoutMs = 5_000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            var current = (await ReadStatusAsync()).Status;
            while (DateTime.UtcNow < deadline && current != status)
            {
                await Task.Delay(50);
                current = (await ReadStatusAsync()).Status;
            }

            return current;
        }

        /// <summary>Reads one host's LastSbomCollectAttemptAt heartbeat stamp.</summary>
        public async Task<DateTimeOffset?> ReadAttemptAtForAsync(Guid hostId)
        {
            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            return await db.Hosts.AsNoTracking()
                .Where(h => h.Id == hostId)
                .Select(h => h.Agent.LastSbomCollectAttemptAt)
                .FirstOrDefaultAsync();
        }

        /// <summary>Reads one host's collection status (null when the host does not exist).</summary>
        public async Task<string?> ReadStatusForAsync(Guid hostId)
        {
            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            return await db.Hosts.AsNoTracking()
                .Where(h => h.Id == hostId)
                .Select(h => h.Agent.LastSbomCollectStatus)
                .FirstOrDefaultAsync();
        }

        /// <summary>Polls until every host's status satisfies the predicate (or times out).</summary>
        public async Task<Dictionary<Guid, string?>> WaitForStatusesAsync(
            Func<Dictionary<Guid, string?>, bool> predicate,
            int timeoutMs = 10_000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            var statuses = await ReadAllStatusesAsync();
            while (DateTime.UtcNow < deadline && !predicate(statuses))
            {
                await Task.Delay(50);
                statuses = await ReadAllStatusesAsync();
            }

            return statuses;
        }

        public void Dispose()
        {
            Provider.Dispose();
            if (File.Exists(DbPath))
            {
                try { File.Delete(DbPath); } catch { }
            }
        }
    }

    [Fact]
    public async Task Dispatcher_SuccessPath_PersistsCollectingThenSucceeded()
    {
        using var fixture = new DispatcherFixture();

        var dispatched = fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand");
        Assert.True(dispatched);

        var (status, error, attemptAt) = await fixture.WaitForTerminalStatusAsync();
        Assert.Equal(SbomCollectStatuses.Succeeded, status);
        Assert.Null(error);
        Assert.NotNull(attemptAt);

        Assert.Contains(fixture.FakeExecutor.Calls, c => c.Command == "collect_sbom" && c.HostId == fixture.HostId);
    }

    // ------------------------------------------------------------------
    // Dynamic scan-timeout budget (global SecurityAuditSettings value)
    // ------------------------------------------------------------------

    [Fact]
    public void BuildCommandBudget_UncappedTimeoutSemantics()
    {
        var (scan, dispatcher, args) = SbomCollectionDispatcher.BuildCommandBudget(
            SecurityAuditSettings.DefaultSbomScanTimeoutMinutes);
        Assert.Equal(TimeSpan.FromMinutes(15), scan);
        Assert.Equal(TimeSpan.FromMinutes(19), dispatcher); // +4m download/upload headroom
        Assert.Equal(new[] { "--timeout-seconds", "900" }, args);

        // 0 = UNLIMITED: no wall-clock deadline anywhere (null budgets) and the
        // agent receives --timeout-seconds 0. The PR #36 liveness heartbeat +
        // StaleRunTimeoutMinutes reaper remain the dead-pod detector.
        var (unlimitedScan, unlimitedDispatcher, unlimitedArgs) = SbomCollectionDispatcher.BuildCommandBudget(0);
        Assert.Null(unlimitedScan);
        Assert.Null(unlimitedDispatcher);
        Assert.Equal(new[] { "--timeout-seconds", "0" }, unlimitedArgs);

        // Large values are NOT clamped anymore (the old 120-minute cap is gone).
        var (maxScan, maxDispatcher, maxArgs) = SbomCollectionDispatcher.BuildCommandBudget(500);
        Assert.Equal(TimeSpan.FromMinutes(500), maxScan);
        Assert.Equal(TimeSpan.FromMinutes(504), maxDispatcher);
        Assert.Equal(new[] { "--timeout-seconds", "30000" }, maxArgs);

        // Negative values fall back to the default (15m) — invalid input never
        // produces a negative deadline.
        var (negScan, _, negArgs) = SbomCollectionDispatcher.BuildCommandBudget(-5);
        Assert.Equal(TimeSpan.FromMinutes(15), negScan);
        Assert.Equal(new[] { "--timeout-seconds", "900" }, negArgs);

        // Review #23: extreme values clamp at the TimeSpan-conversion ceiling so
        // TimeSpan.FromMinutes can never overflow/throw; the agent-side arg keeps
        // the RAW configured value (the agent applies its own deadline math).
        var (clampedScan, clampedDispatcher, clampedArgs) = SbomCollectionDispatcher.BuildCommandBudget(int.MaxValue);
        Assert.Equal(TimeSpan.FromMinutes(SbomCollectionDispatcher.MaxSafeScanTimeoutMinutes), clampedScan);
        Assert.Equal(
            TimeSpan.FromMinutes(SbomCollectionDispatcher.MaxSafeScanTimeoutMinutes) + SbomCollectionDispatcher.CollectionHeadroom,
            clampedDispatcher);
        Assert.Equal("--timeout-seconds", clampedArgs[0]);
        Assert.Equal(((long)int.MaxValue * 60).ToString(System.Globalization.CultureInfo.InvariantCulture), clampedArgs[1]);
    }

    [Fact]
    public void BuildCommandBudget_ChunkedOptionsAndRunIdArgs()
    {
        var runId = Guid.NewGuid();
        var options = new SbomCollectOptions
        {
            Roots = new[] { "C:\\Program Files", "/usr" },
            ChunkIds = new[] { "win-c-program-files" },
            ChunkConcurrency = 2,
            SplitUserDirs = true,
            IncludeTier1Inventory = true,
        };

        // Chunked runs (--run-id): the agent enforces --timeout-seconds PER
        // CHUNK, so the dispatcher must NOT impose a whole-run wall-clock
        // deadline (it would kill healthy multi-chunk hosts mid-run). The
        // ScanTimeout stays as the agent-side per-chunk budget.
        var (chunkedScan, chunkedDispatcher, args) = SbomCollectionDispatcher.BuildCommandBudget(15, null, options, runId);
        Assert.Equal(TimeSpan.FromMinutes(15), chunkedScan);
        Assert.Null(chunkedDispatcher);

        // Timeout first (backward-compatible wire), then excludes (none), then
        // run id, chunk concurrency, roots, chunk ids, and the bool flags.
        Assert.Equal("--timeout-seconds", args[0]);
        Assert.Equal("900", args[1]);
        Assert.Contains("--run-id", args);
        Assert.Equal(runId.ToString("D"), args[Array.IndexOf(args, "--run-id") + 1]);
        Assert.Contains("--chunk-concurrency", args);
        Assert.Equal("2", args[Array.IndexOf(args, "--chunk-concurrency") + 1]);
        Assert.Equal(2, args.Count(a => a == "--root"));
        Assert.Equal("C:\\Program Files", args[Array.IndexOf(args, "--root") + 1]);
        Assert.Equal(1, args.Count(a => a == "--chunk-id"));
        Assert.Contains("--split-user-dirs", args);
        Assert.Contains("--include-tier1", args);

        // Per-dispatch per-chunk timeout override: 0 => unlimited budgets even
        // when the global setting is positive.
        var (overrideScan, overrideDispatcher, overrideArgs) = SbomCollectionDispatcher.BuildCommandBudget(
            15, null, new SbomCollectOptions { PerChunkTimeoutMinutes = 0 });
        Assert.Null(overrideScan);
        Assert.Null(overrideDispatcher);
        Assert.Equal("0", overrideArgs[1]);

        // A positive override replaces the global budget for the agent arg.
        // Legacy (runId == null) keeps the scanTimeout + headroom whole-run
        // deadline — the chunked deadline drop applies ONLY to --run-id calls.
        var (override45Scan, override45Dispatcher, overrideArgs2) = SbomCollectionDispatcher.BuildCommandBudget(
            15, null, new SbomCollectOptions { PerChunkTimeoutMinutes = 45 });
        Assert.Equal("2700", overrideArgs2[1]);
        Assert.Equal(TimeSpan.FromMinutes(45), override45Scan);
        Assert.Equal(TimeSpan.FromMinutes(45) + SbomCollectionDispatcher.CollectionHeadroom, override45Dispatcher);

        // Blank roots/chunk-ids are skipped; concurrency < 1 is ignored.
        var (_, _, filteredArgs) = SbomCollectionDispatcher.BuildCommandBudget(
            15, null, new SbomCollectOptions { Roots = new[] { "  ", "/opt" }, ChunkConcurrency = 0 });
        Assert.Equal(1, filteredArgs.Count(a => a == "--root"));
        Assert.DoesNotContain("--chunk-concurrency", filteredArgs);
    }

    [Fact]
    public async Task Dispatcher_NoSettingsRow_PassesDefaultTimeoutArgs()
    {
        // With no persisted 'security_audit' row the dispatcher must fall back
        // to the default 15-minute budget and forward it to the agent.
        using var fixture = new DispatcherFixture();

        Assert.True(fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand"));
        var (status, _, _) = await fixture.WaitForTerminalStatusAsync();
        Assert.Equal(SbomCollectStatuses.Succeeded, status);

        var call = Assert.Single(fixture.FakeExecutor.Calls, c => c.Command == "collect_sbom");
        // Legacy wire shape preserved: timeout first, then the dispatcher-stamped
        // chunked-run id (--run-id) so per-chunk uploads correlate with the run,
        // then the GLOBAL chunking settings (review #24: SbomPerHostChunkConcurrency
        // and SbomSplitUserDirs are forwarded even for body-less dispatches;
        // defaults here are concurrency 1, split off). Older agents ignore the
        // extra args (backward-compatible wire).
        Assert.Equal("--timeout-seconds", call.Args[0]);
        Assert.Equal("900", call.Args[1]);
        Assert.Equal("--run-id", call.Args[2]);
        Assert.True(Guid.TryParse(call.Args[3], out _));
        Assert.Equal("--chunk-concurrency", call.Args[4]);
        Assert.Equal("1", call.Args[5]);
        Assert.DoesNotContain("--split-user-dirs", call.Args);
        Assert.Equal(6, call.Args.Length);
    }

    [Fact]
    public async Task Dispatcher_PassesConfiguredSbomTimeoutAsAgentArgs()
    {
        using var fixture = new DispatcherFixture();

        // Seed a non-default global timeout under the 'security_audit' key.
        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SecurityAuditSettings.SettingKey,
                ValueJson = """{"sbomScanTimeoutMinutes": 30}""",
            });
            await db.SaveChangesAsync();
        }

        Assert.True(fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand"));
        var (status, _, _) = await fixture.WaitForTerminalStatusAsync();
        Assert.Equal(SbomCollectStatuses.Succeeded, status);

        var call = Assert.Single(fixture.FakeExecutor.Calls, c => c.Command == "collect_sbom");
        Assert.Equal("--timeout-seconds", call.Args[0]);
        Assert.Equal("1800", call.Args[1]);
        Assert.Contains("--run-id", call.Args);
        Assert.Contains("--chunk-concurrency", call.Args);
    }

    // ------------------------------------------------------------------
    // Configurable SBOM exclude patterns (global + per-host --exclude args)
    // ------------------------------------------------------------------

    [Fact]
    public void BuildCommandBudget_AppendsMergedExcludeArgs()
    {
        // No excludes: args unchanged (backward-compatible wire for older agents).
        var (_, _, baseArgs) = SbomCollectionDispatcher.BuildCommandBudget(15);
        Assert.Equal(new[] { "--timeout-seconds", "900" }, baseArgs);

        // Excludes append as repeatable '--exclude <pattern>' pairs after the timeout.
        var (_, _, args) = SbomCollectionDispatcher.BuildCommandBudget(
            15,
            new[] { "./data/custom/**", "./var/lib/longhorn/**" });
        Assert.Equal(
            new[] { "--timeout-seconds", "900", "--exclude", "./data/custom/**", "--exclude", "./var/lib/longhorn/**" },
            args);

        // Blank patterns are skipped; valid ones still append.
        var (_, _, skippedArgs) = SbomCollectionDispatcher.BuildCommandBudget(15, new[] { "  ", "./ok/**" });
        Assert.Equal(new[] { "--timeout-seconds", "900", "--exclude", "./ok/**" }, skippedArgs);
    }

    [Fact]
    public async Task Dispatcher_MergesGlobalAndPerHostExcludePatternsIntoAgentArgs()
    {
        using var fixture = new DispatcherFixture();

        // Seed the global settings: non-default timeout + 2 extra excludes.
        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SecurityAuditSettings.SettingKey,
                ValueJson = """{"sbomScanTimeoutMinutes": 20, "sbomExtraExcludes": ["./data/custom/**", "./shared/**"]}""",
            });
            await db.SaveChangesAsync();
        }

        // Seed per-host patterns: one new + one duplicate of the global list.
        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var host = await db.Hosts.FirstAsync(h => h.Id == fixture.HostId);
            host.Agent.SbomExcludePatternsJson = """["./host-only/**", "./data/custom/**"]""";
            await db.SaveChangesAsync();
        }

        Assert.True(fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand"));
        var (status, _, _) = await fixture.WaitForTerminalStatusAsync();
        Assert.Equal(SbomCollectStatuses.Succeeded, status);

        var call = Assert.Single(fixture.FakeExecutor.Calls, c => c.Command == "collect_sbom");
        // Global excludes first, then host-only; the duplicate is dropped once.
        // The dispatcher-appended '--run-id <guid>' pair trails the excludes,
        // followed by the global chunking settings (review #24).
        Assert.Equal("--timeout-seconds", call.Args[0]);
        Assert.Equal("1200", call.Args[1]);
        Assert.Equal(
            new[]
            {
                "--exclude", "./data/custom/**",
                "--exclude", "./shared/**",
                "--exclude", "./host-only/**",
            },
            call.Args.Skip(2).Take(6).ToArray());
        Assert.Equal("--run-id", call.Args[8]);
        Assert.True(Guid.TryParse(call.Args[9], out _));
        Assert.Equal("--chunk-concurrency", call.Args[10]);
        Assert.Equal("1", call.Args[11]);
        Assert.Equal(12, call.Args.Length);
    }

    [Fact]
    public async Task Dispatcher_FailurePath_PersistsFailedWithTruncatedError()
    {
        using var fixture = new DispatcherFixture();
        fixture.FakeExecutor.Result = new AgentCommandResult(false, 1, "syft is not installed or not on PATH");

        Assert.True(fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "scheduled_scan"));

        var (status, error, _) = await fixture.WaitForTerminalStatusAsync();
        Assert.Equal(SbomCollectStatuses.Failed, status);
        Assert.Equal("syft is not installed or not on PATH", error);
    }

    [Fact]
    public async Task Dispatcher_LateAgentSuccess_NeverMasksPersistedFinalizeFailed()
    {
        // Review fix (convergence bug): the chunked finalize endpoint persists
        // the SERVER's run verdict ('Failed' + precise diagnostic) via
        // ApplyFinalizeOutcome WHILE the agent command is still finishing. If
        // the agent's command then completes "successfully" (e.g. an
        // intermediate agent that ignores the Failed rollup), the dispatcher's
        // terminal write must NOT downgrade the persisted 'Failed' to
        // 'Succeeded' and clear the diagnostic — that would mask the failure.
        using var fixture = new DispatcherFixture();
        var gate = new TaskCompletionSource<AgentCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.FakeExecutor.Gate = gate;

        Assert.True(fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand"));

        // Wait until the dispatcher has dispatched the command (status
        // 'Collecting'), then simulate the finalize endpoint's verdict write.
        var collecting = await fixture.WaitForStatusAsync(SbomCollectStatuses.Collecting);
        Assert.Equal(SbomCollectStatuses.Collecting, collecting);

        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var host = await db.Hosts.FirstAsync(h => h.Id == fixture.HostId);
            host.Agent.LastSbomCollectStatus = SbomCollectStatuses.Failed;
            host.Agent.LastSbomCollectError = "Merged SBOM exceeds the merged cap; stored SBOM left unchanged.";
            await db.SaveChangesAsync();
        }

        // The agent command completes with SUCCESS (the masking scenario).
        gate.TrySetResult(new AgentCommandResult(true, 0, null));

        // Give the dispatcher's terminal write time to land, then assert the
        // persisted verdict is STILL the server's Failed + diagnostic.
        await Task.Delay(300);
        var (status, error, _) = await fixture.ReadStatusAsync();
        Assert.Equal(SbomCollectStatuses.Failed, status);
        Assert.Equal("Merged SBOM exceeds the merged cap; stored SBOM left unchanged.", error);

        // The guard's core invariant is proven here: a late agent SUCCESS frame
        // never downgrades the persisted 'Failed' verdict (and its diagnostic).
        // (A retry-legitimacy assertion — Failed -> Collecting -> Succeeded on a
        // subsequent dispatch — is intentionally NOT exercised here: the first
        // RunAsync's terminal status write lands before its in-flight dedup entry
        // is removed, so any re-dispatch within this test races the old task's
        // shutdown. That transition is covered structurally: the guard only
        // blocks Failed -> Succeeded WITHOUT an intervening 'Collecting', and
        // every existing success-path test re-dispatches through 'Collecting'.)
    }

    [Fact]
    public async Task Dispatcher_PeerCancelled_LateAgentSuccess_NeverOverwritesCancelled()
    {
        // Cross-replica cancel race (review fix): a peer replica persists
        // 'Cancelled' (via CancelAsync -> agent message bus) while THIS replica
        // is still running the command. When the agent's late frame reports
        // success, the terminal write must NOT overwrite the persisted
        // 'Cancelled' verdict — the success path now passes skipIfCancelled.
        // Deterministic: the Cancelled write lands while the executor gate is
        // still closed, so the terminal write is guaranteed to observe it.
        using var fixture = new DispatcherFixture();
        var gate = new TaskCompletionSource<AgentCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.FakeExecutor.Gate = gate;

        Assert.True(fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand"));
        var collecting = await fixture.WaitForStatusAsync(SbomCollectStatuses.Collecting);
        Assert.Equal(SbomCollectStatuses.Collecting, collecting);

        // Simulate the peer replica's cancel persisting mid-run.
        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var host = await db.Hosts.FirstAsync(h => h.Id == fixture.HostId);
            host.Agent.LastSbomCollectStatus = SbomCollectStatuses.Cancelled;
            host.Agent.LastSbomCollectError = null;
            await db.SaveChangesAsync();
        }

        // The agent's late frame reports SUCCESS — must not overwrite Cancelled.
        gate.TrySetResult(new AgentCommandResult(true, 0, null));

        await Task.Delay(300);
        var (status, _, _) = await fixture.ReadStatusAsync();
        Assert.Equal(SbomCollectStatuses.Cancelled, status);
    }

    [Fact]
    public async Task Dispatcher_FailedOverFailed_KeepsExistingPreciseError()
    {
        // A Failed-over-Failed terminal write (agent exit error arriving after
        // the finalize endpoint already recorded a precise diagnostic) keeps
        // the more specific existing error instead of clobbering it.
        using var fixture = new DispatcherFixture();
        var gate = new TaskCompletionSource<AgentCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.FakeExecutor.Gate = gate;

        Assert.True(fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand"));
        var collecting = await fixture.WaitForStatusAsync(SbomCollectStatuses.Collecting);
        Assert.Equal(SbomCollectStatuses.Collecting, collecting);

        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var host = await db.Hosts.FirstAsync(h => h.Id == fixture.HostId);
            host.Agent.LastSbomCollectStatus = SbomCollectStatuses.Failed;
            host.Agent.LastSbomCollectError = "Server-side finalize diagnostic (precise).";
            await db.SaveChangesAsync();
        }

        gate.TrySetResult(new AgentCommandResult(false, 1, "generic agent-exit error"));

        await Task.Delay(300);
        var (status, error, _) = await fixture.ReadStatusAsync();
        Assert.Equal(SbomCollectStatuses.Failed, status);
        Assert.Equal("Server-side finalize diagnostic (precise).", error);
    }

    [Fact]
    public async Task Dispatcher_TruncatesOverlongErrors()
    {
        var longError = new string('x', 2000);
        Assert.Equal(512, SbomCollectionDispatcher.Truncate(longError)!.Length);
        Assert.Null(SbomCollectionDispatcher.Truncate(""));
        Assert.Equal("short", SbomCollectionDispatcher.Truncate("short"));

        using var fixture = new DispatcherFixture();
        fixture.FakeExecutor.Result = new AgentCommandResult(false, 1, longError);

        Assert.True(fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand"));
        var (status, error, _) = await fixture.WaitForTerminalStatusAsync();
        Assert.Equal(SbomCollectStatuses.Failed, status);
        Assert.Equal(512, error!.Length);
    }

    [Fact]
    public async Task Dispatcher_DeduplicatesConcurrentDispatchPerHost()
    {
        using var fixture = new DispatcherFixture();
        var gate = new TaskCompletionSource<AgentCommandResult>();
        fixture.FakeExecutor.Gate = gate;

        Assert.True(fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand"));

        // While the first collection is in flight, duplicates are rejected and a
        // 'Collecting' status is visible to the UI.
        Assert.False(fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand"));
        Assert.False(fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "scheduled_scan"));

        var collectingDeadline = DateTime.UtcNow.AddSeconds(5);
        string? observed = null;
        while (DateTime.UtcNow < collectingDeadline && observed != SbomCollectStatuses.Collecting)
        {
            var (status, _, _) = await fixture.ReadStatusAsync();
            observed = status;
            await Task.Delay(25);
        }

        Assert.Equal(SbomCollectStatuses.Collecting, observed);

        gate.SetResult(new AgentCommandResult(true, 0, null));
        var (finalStatus, _, _) = await fixture.WaitForTerminalStatusAsync();
        Assert.Equal(SbomCollectStatuses.Succeeded, finalStatus);

        // After completion a new dispatch is allowed again. Gate the second run so
        // the assertion on the call count cannot race the background task.
        var gate2 = new TaskCompletionSource<AgentCommandResult>();
        fixture.FakeExecutor.Gate = gate2;
        Assert.True(fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand"));

        var recordDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < recordDeadline &&
               fixture.FakeExecutor.Calls.Count(c => c.Command == "collect_sbom") < 2)
        {
            await Task.Delay(25);
        }

        gate2.SetResult(new AgentCommandResult(true, 0, null));
        var (finalStatus2, _, _) = await fixture.WaitForTerminalStatusAsync();
        Assert.Equal(SbomCollectStatuses.Succeeded, finalStatus2);
        Assert.Equal(2, fixture.FakeExecutor.Calls.Count(c => c.Command == "collect_sbom"));
    }

    // ------------------------------------------------------------------
    // Dispatch concurrency gate (upload-throttle collision guard)
    // ------------------------------------------------------------------

    /// <summary>
    /// Executor that tracks how many 'collect_sbom' commands run SIMULTANEOUSLY
    /// and holds every call on a releasable gate, so the dispatcher's concurrency
    /// bound can be asserted deterministically (the real agent streams its syft
    /// upload for the entire scan duration).
    /// </summary>
    private sealed class ConcurrencyTrackingCommandExecutor : IAgentCommandExecutor
    {
        private readonly TaskCompletionSource<AgentCommandResult> _gate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly object _lock = new();
        private readonly List<Guid> _startedHosts = new();
        private int _active;
        private int _peak;
        private int _completed;

        public int Active => Volatile.Read(ref _active);
        public int Peak => Volatile.Read(ref _peak);
        public int Completed => Volatile.Read(ref _completed);

        public IReadOnlyList<Guid> StartedHosts
        {
            get { lock (_lock) return _startedHosts.ToArray(); }
        }

        public Task<AgentCommandResult> ExecuteCommandAsync(
            Guid hostId, Guid jobId, string command, string[] args, CancellationToken cancellationToken = default)
        {
            lock (_lock) { _startedHosts.Add(hostId); }

            var current = Interlocked.Increment(ref _active);
            if (current > Volatile.Read(ref _peak))
            {
                Interlocked.Exchange(ref _peak, current);
            }

            return RunGatedAsync();
        }

        private async Task<AgentCommandResult> RunGatedAsync()
        {
            try
            {
                await _gate.Task;
                Interlocked.Increment(ref _completed);
                return new AgentCommandResult(true, 0, null);
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        /// <summary>Releases every gated command (running and subsequently queued ones).</summary>
        public void Release() => _gate.TrySetResult(new AgentCommandResult(true, 0, null));

        public void NotifyFrame(Guid hostId, AgentFrameData frame) { }
    }

    [Fact]
    public async Task Dispatcher_QueuesBeyondCapacity_NeverExceedsDispatchGateCapacity()
    {
        // The dispatch gate (scan concurrency) is DECOUPLED from the upload
        // throttle: the two-phase collector buffers to a temp file before
        // uploading, so scans no longer hold upload slots open. 4 concurrent
        // scans keep a stalled host from monopolizing half the fleet queue,
        // while upload decompression stays capped at 2 to protect the 1Gi API
        // pod memory limit.
        Assert.Equal(4, SbomCollectionDispatcher.MaxConcurrentCollections);
        Assert.Equal(2, HostSbomEndpoints.UploadThrottleConcurrency);
        Assert.NotEqual(
            HostSbomEndpoints.UploadThrottleConcurrency,
            SbomCollectionDispatcher.MaxConcurrentCollections);

        var executor = new ConcurrencyTrackingCommandExecutor();
        using var fixture = new DispatcherFixture(hostCount: 6, executor: executor);

        foreach (var hostId in fixture.HostIds)
        {
            Assert.True(fixture.Dispatcher.TryDispatch(hostId, $"sbom-host-{hostId:N}", "bulk_collect"));
        }

        // Per-host deduplication still applies to hosts that are queued (not yet
        // running) — a second dispatch for them must be rejected, not double-queued.
        Assert.False(fixture.Dispatcher.TryDispatch(fixture.HostIds[0], "sbom-host-01", "bulk_collect"));

        // Wait for the gate to saturate at capacity, then give any (incorrectly)
        // unbounded dispatches time to sneak extra concurrent calls in.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline &&
               executor.Active < SbomCollectionDispatcher.MaxConcurrentCollections)
        {
            await Task.Delay(25);
        }

        Assert.Equal(SbomCollectionDispatcher.MaxConcurrentCollections, executor.Peak);
        await Task.Delay(250);
        Assert.True(executor.Peak <= SbomCollectionDispatcher.MaxConcurrentCollections);
        Assert.Equal(SbomCollectionDispatcher.MaxConcurrentCollections, executor.StartedHosts.Count);
        Assert.Equal(0, executor.Completed);

        // Every dispatched host — running or queued — is visible to the UI as
        // 'Collecting' immediately (queued hosts included).
        var collectingDeadline = DateTime.UtcNow.AddSeconds(5);
        Dictionary<Guid, string?> statuses = new();
        while (DateTime.UtcNow < collectingDeadline &&
               statuses.Values.Count(s => s == SbomCollectStatuses.Collecting) < fixture.HostIds.Count)
        {
            statuses = await fixture.ReadAllStatusesAsync();
            await Task.Delay(25);
        }

        Assert.Equal(fixture.HostIds.Count, statuses.Values.Count(s => s == SbomCollectStatuses.Collecting));

        // Release the wave: the queued remainder must run and the fleet converge
        // to 'Succeeded' — never exceeding the concurrency cap at any point.
        executor.Release();

        deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && executor.Completed < fixture.HostIds.Count)
        {
            await Task.Delay(25);
        }

        Assert.Equal(fixture.HostIds.Count, executor.Completed);
        Assert.Equal(fixture.HostIds.Count, executor.StartedHosts.Distinct().Count());
        Assert.True(executor.Peak <= SbomCollectionDispatcher.MaxConcurrentCollections);

        // Poll until the fleet converges: the terminal status write happens after
        // the executor call returns, so a single read can race the last update.
        deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline &&
               statuses.Values.Count(s => s == SbomCollectStatuses.Succeeded) < fixture.HostIds.Count)
        {
            statuses = await fixture.ReadAllStatusesAsync();
            await Task.Delay(25);
        }

        Assert.All(fixture.HostIds, id => Assert.Equal(SbomCollectStatuses.Succeeded, statuses[id]));
    }

    // ------------------------------------------------------------------
    // Liveness heartbeat (age-based reaper protection for queued/running hosts)
    // ------------------------------------------------------------------

    /// <summary>
    /// Builds a dispatcher with a shortened heartbeat interval (the production
    /// 60s cadence is far too slow to observe in a unit test; the reaper's
    /// minimum cutoff is 5m, so any interval below that proves the loop).
    /// </summary>
    private static SbomCollectionDispatcher CreateHeartbeatDispatcher(
        DispatcherFixture fixture,
        IAgentCommandExecutor executor,
        TimeSpan? interval = null) =>
        new(
            fixture.Provider.GetRequiredService<IServiceScopeFactory>(),
            executor,
            NullLogger<SbomCollectionDispatcher>.Instance)
        {
            HeartbeatInterval = interval ?? TimeSpan.FromMilliseconds(25)
        };

    /// <summary>
    /// Polls (bounded window) until the host's LastSbomCollectAttemptAt stamp
    /// advances beyond <paramref name="baseline"/>; returns the first advanced
    /// stamp observed, or null when it never advanced within the timeout.
    ///
    /// Bounded polling instead of a fixed sleep: under full-suite CI load the
    /// thread pool and SQLite fsync latency can starve the fixture's 25ms
    /// heartbeat ticks for hundreds of milliseconds, which made fixed-window
    /// assertions flaky — while a host whose heartbeat NEVER advances still
    /// fails, preserving the PR #36 regression assertion.
    /// </summary>
    private static async Task<DateTimeOffset?> WaitForStampAdvanceAsync(
        DispatcherFixture fixture,
        Guid hostId,
        DateTimeOffset baseline,
        int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var stamp = await fixture.ReadAttemptAtForAsync(hostId);
            if (stamp is not null && stamp > baseline)
            {
                return stamp;
            }

            await Task.Delay(50);
        }

        return null;
    }

    [Fact]
    public async Task Dispatcher_RunningHost_HeartbeatsAttemptAt_WhileCommandRuns()
    {
        // The age-based reaper flips 'Collecting' hosts older than its cutoff to
        // 'Failed'. A RUNNING collection must keep LastSbomCollectAttemptAt fresh
        // (heartbeats) so a long scan that outlives the cutoff is never
        // prematurely reaped mid-flight.
        var executor = new ConcurrencyTrackingCommandExecutor();
        using var fixture = new DispatcherFixture(hostCount: 1, executor: executor);
        var dispatcher = CreateHeartbeatDispatcher(fixture, executor);

        Assert.True(dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand"));

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && executor.Active < 1)
        {
            await Task.Delay(25);
        }

        Assert.Equal(1, executor.Active);
        var first = await fixture.ReadAttemptAtForAsync(fixture.HostId);
        Assert.NotNull(first);
        Assert.Equal(SbomCollectStatuses.Collecting, await fixture.ReadStatusForAsync(fixture.HostId));

        // Heartbeat ticks keep advancing the stamp while the command is still
        // gated (bounded polling — see WaitForStampAdvanceAsync).
        var advanced = await WaitForStampAdvanceAsync(fixture, fixture.HostId, first.Value);
        Assert.NotNull(advanced);
        Assert.True(advanced > first,
            "Expected the heartbeat to advance LastSbomCollectAttemptAt while the command runs.");
        Assert.Equal(SbomCollectStatuses.Collecting, await fixture.ReadStatusForAsync(fixture.HostId));

        executor.Release();
        var terminal = await fixture.WaitForTerminalStatusAsync();
        Assert.Equal(SbomCollectStatuses.Succeeded, terminal.Status);
    }

    [Fact]
    public async Task Dispatcher_QueuedHosts_HeartbeatAttemptAt_SurviveReaperCutoffAndRunAfterRelease()
    {
        // Regression (PR #36 review): RunAsync stamped LastSbomCollectAttemptAt
        // BEFORE queueing on the dispatch gate and never refreshed it, so under
        // the default 30m cutoff a wave-2 host ACTIVELY RUNNING past the cutoff —
        // and wave-3+ hosts legitimately QUEUED behind stalled peers — were
        // flipped to 'Failed' by the age-based reaper; the queued hosts were then
        // silently skipped by the post-gate status guard. Heartbeats keep every
        // in-flight (queued OR running) host's stamp fresh until it converges.
        var executor = new ConcurrencyTrackingCommandExecutor();
        using var fixture = new DispatcherFixture(hostCount: 6, executor: executor);
        var dispatcher = CreateHeartbeatDispatcher(fixture, executor);

        foreach (var hostId in fixture.HostIds)
        {
            Assert.True(dispatcher.TryDispatch(hostId, $"sbom-host-{hostId:N}", "bulk_collect"));
        }

        // Wait for the gate to saturate at capacity with the wave stalled.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline &&
               executor.Active < SbomCollectionDispatcher.MaxConcurrentCollections)
        {
            await Task.Delay(25);
        }

        var statuses = await fixture.WaitForStatusesAsync(
            s => s.Values.Count(v => v == SbomCollectStatuses.Collecting) == fixture.HostIds.Count);
        Assert.Equal(fixture.HostIds.Count, statuses.Values.Count(v => v == SbomCollectStatuses.Collecting));

        // Identify the queued hosts empirically (Task.Run ordering is not
        // deterministic): the hosts the executor never started.
        var started = executor.StartedHosts.ToHashSet();
        var queued = fixture.HostIds.Where(id => !started.Contains(id)).ToList();
        Assert.Equal(fixture.HostIds.Count - SbomCollectionDispatcher.MaxConcurrentCollections, queued.Count);

        // Record the queued hosts' stamps, then (bounded) confirm every queued
        // host's stamp ADVANCES while it stays 'Collecting' — i.e. the reaper's
        // age check can never catch it. Bounded polling instead of a fixed sleep:
        // under full-suite CI load the 25ms ticks can be starved for hundreds of
        // ms, but a host whose heartbeat NEVER advances still fails.
        var before = new Dictionary<Guid, DateTimeOffset>();
        foreach (var id in queued)
        {
            var stamp = await fixture.ReadAttemptAtForAsync(id);
            Assert.NotNull(stamp);
            before[id] = stamp!.Value;
        }

        var advanced = new Dictionary<Guid, DateTimeOffset>();
        var heartbeatDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < heartbeatDeadline && advanced.Count < queued.Count)
        {
            foreach (var id in queued.Where(id => !advanced.ContainsKey(id)).ToList())
            {
                var stamp = await fixture.ReadAttemptAtForAsync(id);
                if (stamp is not null && stamp > before[id])
                {
                    advanced[id] = stamp.Value;
                }
            }

            if (advanced.Count < queued.Count)
            {
                await Task.Delay(50);
            }
        }

        foreach (var id in queued)
        {
            Assert.True(advanced.ContainsKey(id),
                $"Queued host {id} heartbeat did not advance LastSbomCollectAttemptAt within 5s.");
        }

        statuses = await fixture.ReadAllStatusesAsync();
        Assert.All(queued, id => Assert.Equal(SbomCollectStatuses.Collecting, statuses[id]));

        // Release the stalled wave: the queued hosts must acquire the gate, RUN,
        // and converge to 'Succeeded' — the post-gate guard sees 'Collecting'
        // (the heartbeat kept it that way), so nothing is silently skipped.
        executor.Release();

        deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && executor.Completed < fixture.HostIds.Count)
        {
            await Task.Delay(25);
        }

        Assert.Equal(fixture.HostIds.Count, executor.Completed);
        Assert.All(queued, id => Assert.Contains(id, executor.StartedHosts));

        statuses = await fixture.WaitForStatusesAsync(
            s => s.Values.Count(v => v == SbomCollectStatuses.Succeeded) == fixture.HostIds.Count);
        Assert.All(fixture.HostIds, id => Assert.Equal(SbomCollectStatuses.Succeeded, statuses[id]));
    }

    [Fact]
    public async Task Dispatcher_HeartbeatStopsAfterConvergence_SoOrphanStampStaysReapable()
    {
        // The heartbeat must STOP once the collection converges: the stamp then
        // freezes at the terminal write, and (critically) a pod crash ends the
        // heartbeat with the pod — which is what lets the age-based reaper
        // converge genuinely orphaned 'Collecting' rows after the cutoff.
        using var fixture = new DispatcherFixture(hostCount: 1);
        var dispatcher = CreateHeartbeatDispatcher(fixture, fixture.FakeExecutor);

        Assert.True(dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand"));
        var terminal = await fixture.WaitForTerminalStatusAsync();
        Assert.Equal(SbomCollectStatuses.Succeeded, terminal.Status);
        Assert.NotNull(terminal.AttemptAt);

        // Far beyond the heartbeat interval: a surviving loop would have ticked.
        await Task.Delay(400);
        var after = await fixture.ReadAttemptAtForAsync(fixture.HostId);
        Assert.Equal(terminal.AttemptAt, after);
    }

    // ------------------------------------------------------------------
    // Cancellation (single host + fleet-wide, queued + running)
    // ------------------------------------------------------------------

    /// <summary>
    /// Executor whose 'collect_sbom' commands observe the dispatcher's linked
    /// cancellation token (like the real agent command transport): cancelling the
    /// dispatcher entry aborts the running command with OperationCanceledException.
    /// </summary>
    private sealed class CancellableCommandExecutor : IAgentCommandExecutor
    {
        private readonly TaskCompletionSource<bool> _gate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly object _lock = new();
        private readonly List<(Guid HostId, string Command)> _calls = new();
        private readonly List<Guid> _cancelledHosts = new();

        public IReadOnlyList<(Guid HostId, string Command)> Calls
        {
            get { lock (_lock) return _calls.ToArray(); }
        }

        public IReadOnlyList<Guid> CancelledHosts
        {
            get { lock (_lock) return _cancelledHosts.ToArray(); }
        }

        public Task<AgentCommandResult> ExecuteCommandAsync(
            Guid hostId, Guid jobId, string command, string[] args, CancellationToken cancellationToken = default)
        {
            lock (_lock) { _calls.Add((hostId, command)); }

            var tcs = new TaskCompletionSource<AgentCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Keep the registration alive until the command task completes (the
            // dispatcher still holds the task long after this method returns).
            var registration = cancellationToken.Register(() =>
            {
                lock (_lock) { _cancelledHosts.Add(hostId); }
                tcs.TrySetCanceled(cancellationToken);
            });
            _ = tcs.Task.ContinueWith(
                _ => registration.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            _ = _gate.Task.ContinueWith(
                _ => tcs.TrySetResult(new AgentCommandResult(true, 0, null)),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return tcs.Task;
        }

        /// <summary>Releases every gated command (running and subsequently queued ones).</summary>
        public void Release() => _gate.TrySetResult(true);

        public void NotifyFrame(Guid hostId, AgentFrameData frame) { }
    }

    [Fact]
    public async Task Dispatcher_CancelAsync_CancelsQueuedHostWithoutDispatching()
    {
        var executor = new CancellableCommandExecutor();
        using var fixture = new DispatcherFixture(hostCount: 5, executor: executor);

        // Five hosts dispatch against the 4-slot gate: four run, one queues.
        // Task.Run scheduling order is not deterministic, so identify the queued
        // host empirically (the one the executor never started).
        foreach (var hostId in fixture.HostIds)
        {
            Assert.True(fixture.Dispatcher.TryDispatch(hostId, $"sbom-host-{hostId:N}", "bulk_collect"));
        }

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && executor.Calls.Count < SbomCollectionDispatcher.MaxConcurrentCollections)
        {
            await Task.Delay(25);
        }

        Assert.Equal(SbomCollectionDispatcher.MaxConcurrentCollections, executor.Calls.Count);
        var dispatchedIds = executor.Calls.Select(c => c.HostId).ToHashSet();
        var queued = fixture.HostIds.First(id => !dispatchedIds.Contains(id));

        // All five are visible as 'Collecting' (queued hosts included).
        var statuses = await fixture.WaitForStatusesAsync(
            s => s.Values.Count(v => v == SbomCollectStatuses.Collecting) == fixture.HostIds.Count);
        Assert.Equal(SbomCollectStatuses.Collecting, statuses[queued]);

        // Canceling the QUEUED host unblocks its gate wait immediately and must
        // never dispatch collect_sbom for it.
        Assert.True(await fixture.Dispatcher.CancelAsync(queued));

        statuses = await fixture.WaitForStatusesAsync(s => s[queued] == SbomCollectStatuses.Cancelled);
        Assert.Equal(SbomCollectStatuses.Cancelled, statuses[queued]);

        // Release the running wave and confirm the canceled host was never dispatched.
        executor.Release();
        await Task.Delay(500);
        Assert.DoesNotContain(executor.Calls, c => c.HostId == queued);
        Assert.Equal(SbomCollectionDispatcher.MaxConcurrentCollections, executor.Calls.Count);
    }

    [Fact]
    public async Task Dispatcher_CancelAsync_CancelsRunningHostAndPersistsCancelled()
    {
        var executor = new CancellableCommandExecutor();
        using var fixture = new DispatcherFixture(hostCount: 1, executor: executor);

        Assert.True(fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand"));

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && executor.Calls.Count < 1)
        {
            await Task.Delay(25);
        }

        Assert.Single(executor.Calls);
        Assert.Equal(SbomCollectStatuses.Collecting, await fixture.ReadStatusForAsync(fixture.HostId));

        Assert.True(await fixture.Dispatcher.CancelAsync(fixture.HostId));

        // The running command aborts and the host converges to 'Cancelled' with no error text.
        var (status, error, _) = await fixture.WaitForTerminalStatusAsync();
        Assert.Equal(SbomCollectStatuses.Cancelled, status);
        Assert.Null(error);
        Assert.Contains(fixture.HostId, executor.CancelledHosts);
    }

    [Fact]
    public async Task Dispatcher_CancelErrorFromAgent_ConvergesToCancelledNotFailed()
    {
        // The agent emits "Process error: SBOM collection cancelled by operator"
        // when it honors a CANCEL_COMMAND; the dispatcher must converge to
        // 'Cancelled' instead of persisting the sentinel as a failure.
        using var fixture = new DispatcherFixture();
        fixture.FakeExecutor.Result = new AgentCommandResult(
            false, 1, "Process error: SBOM collection cancelled by operator");

        Assert.True(fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand"));

        var (status, error, _) = await fixture.WaitForTerminalStatusAsync();
        Assert.Equal(SbomCollectStatuses.Cancelled, status);
        Assert.Null(error);
        Assert.True(SbomCollectionDispatcher.IsCancelError("Process error: SBOM collection cancelled by operator"));
        Assert.False(SbomCollectionDispatcher.IsCancelError("syft scan failed: exit status 1"));
        Assert.False(SbomCollectionDispatcher.IsCancelError(null));
    }

    /// <summary>
    /// Minimal duplex stream backing a fake in-memory WebSocket: everything the
    /// server-side socket WRITES lands in <see cref="Written"/> for assertions
    /// (mirrors AgentEnrollTokenTests' helper — CANCEL_COMMAND envelopes are
    /// observed here instead of touching a real socket).
    /// </summary>
    private sealed class FakeDuplexStream : Stream
    {
        public MemoryStream Written { get; } = new();
        private readonly MemoryStream _readBuffer = new();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _readBuffer.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Written.Write(buffer, offset, count);
    }

    /// <summary>
    /// Executor that mirrors the REAL AgentCommandExecutor's cancel handling:
    /// when the dispatcher's linked token fires (wall-clock deadline), it
    /// swallows the OperationCanceledException and returns
    /// AgentCommandResult(false, -1, "Command execution was canceled or timed
    // out.") instead of throwing — the exact behavior that hid the timeout
    /// duration from the dispatcher's catch (OperationCanceledException) block.
    /// </summary>
    private sealed class SwallowedCancelCommandExecutor : IAgentCommandExecutor
    {
        public Task<AgentCommandResult> ExecuteCommandAsync(
            Guid hostId, Guid jobId, string command, string[] args, CancellationToken cancellationToken = default)
        {
            var tcs = new TaskCompletionSource<AgentCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = cancellationToken.Register(() =>
                tcs.TrySetResult(new AgentCommandResult(false, -1, "Command execution was canceled or timed out.")));
            _ = tcs.Task.ContinueWith(
                _ => registration.Dispose(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return tcs.Task;
        }

        public void NotifyFrame(Guid hostId, AgentFrameData frame) { }
    }

    [Fact]
    public async Task Dispatcher_TimeoutCtsWithSwallowedCancelResult_SendsCancelCommandAndRecordsTimeout()
    {
        // Regression (chunked SBOM runs orphaned past the deadline): the real
        // AgentCommandExecutor swallows OperationCanceledException when the
        // dispatcher deadline fires and returns AgentCommandResult(false, -1,
        // "Command execution was canceled or timed out."), so the dispatcher's
        // catch (OperationCanceledException) never runs — the real timeout
        // duration is lost AND the agent keeps scanning/uploading orphaned.
        // The dispatcher must detect the fired timeout CTS itself: route a
        // best-effort CANCEL_COMMAND and persist the exact timeout diagnostic.
        var executor = new SwallowedCancelCommandExecutor();
        using var fixture = new DispatcherFixture(hostCount: 1, executor: executor);

        // Capture CANCEL_COMMAND delivery through a real connection manager
        // with a fake in-memory agent socket (writes land in Written).
        var connectionManager = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);
        var stream = new FakeDuplexStream();
        var socket = System.Net.WebSockets.WebSocket.CreateFromStream(
            stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromMinutes(1));
        connectionManager.Register(fixture.HostId, "node-timeout-test", socket);

        var dispatcher = new SbomCollectionDispatcher(
            fixture.Provider.GetRequiredService<IServiceScopeFactory>(),
            executor,
            NullLogger<SbomCollectionDispatcher>.Instance,
            connectionManager)
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(25),
            // Short wall-clock deadline so the timeout CTS fires inside the
            // test window (production budgets are minute-granular).
            DispatcherDeadlineOverride = TimeSpan.FromMilliseconds(250),
        };

        Assert.True(dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand"));

        // Bounded polling (no fixed sleeps): the run converges to 'Failed'
        // with the exact timeout diagnostic, not the generic executor message.
        var (status, error, _) = await fixture.WaitForTerminalStatusAsync(timeoutMs: 10_000);
        Assert.Equal(SbomCollectStatuses.Failed, status);
        Assert.NotNull(error);
        Assert.Contains("SBOM collection timed out after", error, StringComparison.Ordinal);
        Assert.EndsWith("minutes.", error, StringComparison.Ordinal);
        Assert.DoesNotContain("Command execution was canceled or timed out.", error, StringComparison.Ordinal);

        // The agent was told to stop: the CANCEL_COMMAND envelope reached the
        // fake socket (written after the deadline fired, before the terminal
        // status write — so it is already observable here).
        var written = System.Text.Encoding.UTF8.GetString(stream.Written.ToArray());
        Assert.Contains("CANCEL_COMMAND", written, StringComparison.Ordinal);
        Assert.Contains("collect_sbom", written, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dispatcher_QueuedHost_SkipsDispatchWhenDbStatusAlreadyCancelled()
    {
        // Cross-replica cancel: a peer pod flips the queued host to 'Cancelled'
        // while it waits on THIS pod's dispatch gate. When the gate opens, the
        // queued task must re-check the persisted status and skip dispatching.
        var executor = new CancellableCommandExecutor();
        using var fixture = new DispatcherFixture(hostCount: 5, executor: executor);

        foreach (var hostId in fixture.HostIds)
        {
            Assert.True(fixture.Dispatcher.TryDispatch(hostId, $"sbom-host-{hostId:N}", "bulk_collect"));
        }

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && executor.Calls.Count < SbomCollectionDispatcher.MaxConcurrentCollections)
        {
            await Task.Delay(25);
        }

        // Identify the queued host empirically (Task.Run scheduling order is not
        // deterministic — one of the five dispatches is the one that queues).
        var dispatchedIds = executor.Calls.Select(c => c.HostId).ToHashSet();
        var queued = fixture.HostIds.First(id => !dispatchedIds.Contains(id));
        var collecting = await fixture.WaitForStatusesAsync(
            s => s[queued] == SbomCollectStatuses.Collecting);
        Assert.Equal(SbomCollectStatuses.Collecting, collecting[queued]);

        // Simulate the peer pod's cancel: persist 'Cancelled' for the QUEUED host
        // without touching this pod's in-flight entry (no local CTS cancel).
        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var host = await db.Hosts.FirstAsync(h => h.Id == queued);
            host.Agent.LastSbomCollectStatus = SbomCollectStatuses.Cancelled;
            host.Agent.LastSbomCollectError = null;
            await db.SaveChangesAsync();
        }

        // Free the gate: the four running hosts complete, the queued host acquires
        // the gate and must skip dispatch because its status is no longer
        // 'Collecting'.
        executor.Release();

        await fixture.WaitForStatusesAsync(
            s => fixture.HostIds
                .Where(id => id != queued)
                .All(id => s[id] == SbomCollectStatuses.Succeeded),
            timeoutMs: 15_000);
        await Task.Delay(500);

        Assert.DoesNotContain(executor.Calls, c => c.HostId == queued);
        Assert.Equal(SbomCollectionDispatcher.MaxConcurrentCollections, executor.Calls.Count);
        Assert.Equal(SbomCollectStatuses.Cancelled, await fixture.ReadStatusForAsync(queued));
    }

    [Fact]
    public async Task Dispatcher_CancelAllAsync_CancelsRunningAndQueuedHosts()
    {
        var executor = new CancellableCommandExecutor();
        using var fixture = new DispatcherFixture(hostCount: 5, executor: executor);

        foreach (var hostId in fixture.HostIds)
        {
            Assert.True(fixture.Dispatcher.TryDispatch(hostId, $"sbom-host-{hostId:N}", "bulk_collect"));
        }

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && executor.Calls.Count < SbomCollectionDispatcher.MaxConcurrentCollections)
        {
            await Task.Delay(25);
        }

        // Fleet-wide cancel: running AND queued hosts all converge to 'Cancelled'.
        var cancelled = await fixture.Dispatcher.CancelAllAsync();
        Assert.Equal(fixture.HostIds.Count, cancelled);

        var statuses = await fixture.WaitForStatusesAsync(
            s => s.Values.All(v => v == SbomCollectStatuses.Cancelled), timeoutMs: 15_000);
        Assert.All(fixture.HostIds, id => Assert.Equal(SbomCollectStatuses.Cancelled, statuses[id]));

        // Only the gate-holders were ever dispatched; the queued host never started.
        Assert.Equal(SbomCollectionDispatcher.MaxConcurrentCollections, executor.Calls.Count);

        executor.Release();
        await Task.Delay(250);
        Assert.Equal(SbomCollectionDispatcher.MaxConcurrentCollections, executor.Calls.Count);
    }

    [Fact]
    public async Task Dispatcher_CancelAsync_NothingInProgress_ReturnsFalse()
    {
        using var fixture = new DispatcherFixture();

        // Idle host (no dispatch, status 'None'): cancel is a no-op, not a
        // fabricated cancellation.
        Assert.False(await fixture.Dispatcher.CancelAsync(fixture.HostId));

        // Unknown host: also false (endpoint maps this to "nothing to cancel").
        Assert.False(await fixture.Dispatcher.CancelAsync(Guid.NewGuid()));
    }

    // ------------------------------------------------------------------
    // Bulk (fleet-wide) collection eligibility planning
    // ------------------------------------------------------------------

    [Fact]
    public void PlanBulkCollect_ClassifiesOnlineEnabledHostsAndSkipsTheRest()
    {
        var online = Guid.NewGuid();
        var offline = Guid.NewGuid();
        var disabled = Guid.NewGuid();

        var hostOnline = new HostEntity { Hostname = "online-host", IpAddress = "10.1.0.1", OsFamily = "linux_ubuntu" };
        hostOnline.Id = online;
        hostOnline.Agent.Installed = true;
        hostOnline.Agent.SbomScanEnabled = true;

        var hostOffline = new HostEntity { Hostname = "offline-host", IpAddress = "10.1.0.2", OsFamily = "linux_ubuntu" };
        hostOffline.Id = offline;
        hostOffline.Agent.Installed = true;
        hostOffline.Agent.SbomScanEnabled = true;

        var hostDisabled = new HostEntity { Hostname = "disabled-host", IpAddress = "10.1.0.3", OsFamily = "linux_ubuntu" };
        hostDisabled.Id = disabled;
        hostDisabled.Agent.Installed = true;
        hostDisabled.Agent.SbomScanEnabled = false;

        var (candidates, skipped) = HostSbomEndpoints.PlanBulkCollect(
            new[] { hostOnline, hostOffline, hostDisabled },
            id => id == online || id == disabled);

        Assert.Single(candidates);
        Assert.Equal(online, candidates[0].Id);

        Assert.Equal(2, skipped.Count);
        Assert.Contains(skipped, s => s.HostId == offline && s.Reason == "agent offline");
        Assert.Contains(skipped, s => s.HostId == disabled && s.Reason.Contains("disabled", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildCollectAllMessage_ReportsActualSkipReasonsAndQueuing()
    {
        // Within dispatch capacity: plain summary, no queuing note.
        var message = HostSbomEndpoints.BuildCollectAllMessage(
            2, new List<CollectSbomSkipDto> { new(Guid.NewGuid(), "h3", "agent offline") });
        Assert.Contains("dispatched to 2 host(s)", message);
        Assert.Contains("1 skipped", message);
        Assert.DoesNotContain("queued", message, StringComparison.Ordinal);

        // Exactly at dispatch capacity (4): still no queuing note.
        message = HostSbomEndpoints.BuildCollectAllMessage(
            SbomCollectionDispatcher.MaxConcurrentCollections, new List<CollectSbomSkipDto>());
        Assert.Contains($"dispatched to {SbomCollectionDispatcher.MaxConcurrentCollections} host(s)", message);
        Assert.DoesNotContain("queued", message, StringComparison.Ordinal);

        // Beyond dispatch capacity: the message must tell the operator the
        // remainder are queued, citing the DISPATCH GATE capacity (decoupled
        // from the upload throttle).
        message = HostSbomEndpoints.BuildCollectAllMessage(
            SbomCollectionDispatcher.MaxConcurrentCollections + 1, new List<CollectSbomSkipDto>());
        Assert.Contains($"dispatched to {SbomCollectionDispatcher.MaxConcurrentCollections + 1} host(s)", message);
        Assert.Contains("queued", message, StringComparison.Ordinal);
        Assert.Contains(
            $"Collections run {SbomCollectionDispatcher.MaxConcurrentCollections} at a time",
            message, StringComparison.Ordinal);

        // Nothing dispatched with MIXED skip reasons: report the actual per-reason
        // counts instead of the old hardcoded 'offline or scanning disabled'.
        var skipped = new List<CollectSbomSkipDto>
        {
            new(Guid.NewGuid(), "a", "agent offline"),
            new(Guid.NewGuid(), "b", "agent offline"),
            new(Guid.NewGuid(), "c", "SBOM scanning disabled for this host"),
            new(Guid.NewGuid(), "d", "collection already in progress"),
        };
        message = HostSbomEndpoints.BuildCollectAllMessage(0, skipped);
        Assert.DoesNotContain("offline or scanning disabled", message, StringComparison.Ordinal);
        Assert.Contains("4 skipped", message);
        Assert.Contains("2 agent offline", message);
        Assert.Contains("1 SBOM scanning disabled for this host", message);
        Assert.Contains("1 collection already in progress", message);

        // Nothing dispatched, nothing skipped.
        Assert.Equal(
            "No agent-managed hosts found for SBOM collection.",
            HostSbomEndpoints.BuildCollectAllMessage(0, new List<CollectSbomSkipDto>()));
    }

    // ------------------------------------------------------------------
    // Dual-topology schema portability (SQLite model check)
    // ------------------------------------------------------------------

    [Fact]
    public async Task SbomCollectionStatusColumns_WorkOnSqliteProvider()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"cp-sbom-sqlite-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
                .UseSqlite($"Data Source={dbPath}")
                .Options;

            using (var db = new ControlPlaneDbContext(options))
            {
                db.Database.EnsureCreated();

                var host = new HostEntity { Hostname = "sqlite-host", IpAddress = "10.8.8.8", OsFamily = "linux_ubuntu" };
                host.Agent.Installed = true;
                host.Agent.LastSbomCollectAttemptAt = DateTimeOffset.UtcNow;
                host.Agent.LastSbomCollectStatus = SbomCollectStatuses.Failed;
                host.Agent.LastSbomCollectError = "syft is not installed or not on PATH";
                db.Hosts.Add(host);
                await db.SaveChangesAsync();
            }

            using (var db = new ControlPlaneDbContext(options))
            {
                var loaded = await db.Hosts.AsNoTracking().SingleAsync(h => h.Hostname == "sqlite-host");
                Assert.Equal(SbomCollectStatuses.Failed, loaded.Agent.LastSbomCollectStatus);
                Assert.NotNull(loaded.Agent.LastSbomCollectAttemptAt);
                Assert.Equal("syft is not installed or not on PATH", loaded.Agent.LastSbomCollectError);
            }
        }
        finally
        {
            if (File.Exists(dbPath))
            {
                try { File.Delete(dbPath); } catch { }
            }
        }
    }
}