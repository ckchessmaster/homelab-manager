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
        public List<(Guid HostId, string Command)> Calls { get; } = new();
        public TaskCompletionSource<AgentCommandResult>? Gate;
        public AgentCommandResult Result { get; set; } = new(true, 0, null);

        public Task<AgentCommandResult> ExecuteCommandAsync(
            Guid hostId, Guid jobId, string command, string[] args, CancellationToken cancellationToken = default)
        {
            lock (Calls) { Calls.Add((hostId, command)); }
            return Gate is null ? Task.FromResult(Result) : Gate.Task;
        }

        public void NotifyFrame(Guid hostId, AgentFrameData frame) { }
    }

    private sealed class DispatcherFixture : IDisposable
    {
        public string DbPath { get; }
        public ServiceProvider Provider { get; }
        public FakeCommandExecutor Executor { get; } = new();
        public ISbomCollectionDispatcher Dispatcher { get; }
        public Guid HostId { get; }

        public DispatcherFixture()
        {
            DbPath = Path.Combine(Path.GetTempPath(), $"cp-sbom-dispatch-{Guid.NewGuid():N}.db");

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

                var host = new HostEntity { Hostname = "sbom-host-01", IpAddress = "10.9.9.9", OsFamily = "linux_ubuntu" };
                host.Agent.Installed = true;
                db.Hosts.Add(host);
                db.SaveChanges();
                HostId = host.Id;
            }
        }

        public async Task<(string? Status, string? Error, DateTimeOffset? AttemptAt)> ReadStatusAsync()
        {
            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var host = await db.Hosts.AsNoTracking().FirstAsync(h => h.Id == HostId);
            return (host.Agent.LastSbomCollectStatus, host.Agent.LastSbomCollectError, host.Agent.LastSbomCollectAttemptAt);
        }

        /// <summary>Polls until the collection status reaches a terminal state (or times out).</summary>
        public async Task<(string? Status, string? Error, DateTimeOffset? AttemptAt)> WaitForTerminalStatusAsync(int timeoutMs = 10_000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            (string? Status, string? Error, DateTimeOffset? AttemptAt) state = (null, null, null);
            while (DateTime.UtcNow < deadline)
            {
                state = await ReadStatusAsync();
                if (state.Status is SbomCollectStatuses.Succeeded or SbomCollectStatuses.Failed)
                {
                    return state;
                }

                await Task.Delay(50);
            }

            return state;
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

        Assert.Contains(fixture.Executor.Calls, c => c.Command == "collect_sbom" && c.HostId == fixture.HostId);
    }

    [Fact]
    public async Task Dispatcher_FailurePath_PersistsFailedWithTruncatedError()
    {
        using var fixture = new DispatcherFixture();
        fixture.Executor.Result = new AgentCommandResult(false, 1, "syft is not installed or not on PATH");

        Assert.True(fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "scheduled_scan"));

        var (status, error, _) = await fixture.WaitForTerminalStatusAsync();
        Assert.Equal(SbomCollectStatuses.Failed, status);
        Assert.Equal("syft is not installed or not on PATH", error);
    }

    [Fact]
    public async Task Dispatcher_TruncatesOverlongErrors()
    {
        var longError = new string('x', 2000);
        Assert.Equal(512, SbomCollectionDispatcher.Truncate(longError)!.Length);
        Assert.Null(SbomCollectionDispatcher.Truncate(""));
        Assert.Equal("short", SbomCollectionDispatcher.Truncate("short"));

        using var fixture = new DispatcherFixture();
        fixture.Executor.Result = new AgentCommandResult(false, 1, longError);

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
        fixture.Executor.Gate = gate;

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
        fixture.Executor.Gate = gate2;
        Assert.True(fixture.Dispatcher.TryDispatch(fixture.HostId, "sbom-host-01", "on_demand"));

        var recordDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < recordDeadline &&
               fixture.Executor.Calls.Count(c => c.Command == "collect_sbom") < 2)
        {
            await Task.Delay(25);
        }

        gate2.SetResult(new AgentCommandResult(true, 0, null));
        var (finalStatus2, _, _) = await fixture.WaitForTerminalStatusAsync();
        Assert.Equal(SbomCollectStatuses.Succeeded, finalStatus2);
        Assert.Equal(2, fixture.Executor.Calls.Count(c => c.Command == "collect_sbom"));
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