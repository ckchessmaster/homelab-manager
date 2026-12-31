using System.Text;
using ControlPlane.Api.Features.SecurityAudit;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

public class SbomScanReliabilityTests
{
    private static HostEntity MakeHost() => new()
    {
        Id = Guid.NewGuid(),
        Hostname = "kube-host-test",
        IpAddress = "192.168.50.99",
        OsFamily = "linux_ubuntu",
        TargetType = "proxmox_vm",
    };

    [Fact]
    public void BuildSbomScanArgs_IncludesOutputPathWhenProvided()
    {
        var args = HostVulnerabilityScanner.BuildSbomScanArgs("/tmp/in.json", skipDbUpdate: true, outputFile: "/tmp/out.json");
        Assert.Contains("--output", args);
        Assert.Contains("/tmp/out.json", args);
        Assert.Contains("--skip-db-update", args);
        Assert.Contains("--skip-java-db-update", args);
        Assert.Equal("/tmp/in.json", args[^1]);
    }

    [Fact]
    public async Task ParseTrivySbomStreamAsync_HandlesSmallChunksNestedCvssAndDedup()
    {
        const string report = """
        {
          "SchemaVersion": 2,
          "Results": [
            {
              "Target": "/tmp/sbom.json",
              "Class": "lang-pkgs",
              "Vulnerabilities": [
                {
                  "VulnerabilityID": "CVE-2026-1111",
                  "PkgName": "openssl",
                  "InstalledVersion": "3.0.1",
                  "FixedVersion": "3.0.2",
                  "Severity": "HIGH",
                  "Title": "OpenSSL issue",
                  "PkgPath": "usr/lib/libssl.so",
                  "DataSource": { "ID": "nvd", "Name": "Shadowed Name" },
                  "CVSS": {
                    "ghsa": { "V3Score": 6.5 },
                    "nvd": { "V3Score": 8.8, "V2Score": 7.5 }
                  }
                },
                {
                  "VulnerabilityID": "CVE-2026-2222",
                  "PkgName": "curl",
                  "InstalledVersion": "8.0.0",
                  "Severity": "LOW",
                  "Title": "Already tracked by OSV"
                }
              ]
            }
          ]
        }
        """;

        // Force streaming across tiny read boundaries via a custom Stream.
        await using var chunked = new SmallChunkStream(Encoding.UTF8.GetBytes(report), maxChunk: 17);
        var host = MakeHost();
        var skipPkg = new HashSet<string>(StringComparer.Ordinal) { HostVulnerabilityScanner.BuildPackageVersionKey("curl", "8.0.0") };
        var skipCve = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var findings = await HostVulnerabilityScanner.ParseTrivySbomStreamAsync(chunked, host, skipPkg, skipCve, CancellationToken.None);

        var single = Assert.Single(findings);
        Assert.Equal("CVE-2026-1111", single.CveId);
        Assert.Equal("openssl", single.PackageName);
        Assert.Equal("3.0.1", single.InstalledVersion);
        Assert.Equal("3.0.2", single.FixedVersion);
        Assert.Equal(8.8, single.CvssScore); // nvd V3 takes precedence over ghsa V3 and nvd V2
        Assert.Equal("High", single.Severity);
        Assert.True(single.FixAvailable);
        Assert.Equal("trivy_sbom", single.Source);
        Assert.Contains("usr/lib/libssl.so", single.MetadataJson);
    }

    [Fact]
    public async Task ReapStaleRunningScansAsync_OnStartup_ReapsSamePodSamePidDifferentInstanceId()
    {
        var services = new ServiceCollection();
        await using var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        services.AddDbContext<ControlPlaneDbContext>(o => o.UseSqlite(conn));
        var provider = services.BuildServiceProvider();

        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        await db.Database.EnsureCreatedAsync();

        var now = DateTimeOffset.UtcNow;
        var run = new SecurityScanRun
        {
            Id = Guid.NewGuid(),
            StartedAt = now.AddMinutes(-3), // NOT stale by time (cutoff is 30m)
            Status = "Running",
            TriggeredBy = "Manual",
            Scope = "all",
        };
        db.SecurityScanRuns.Add(run);
        // Simulate prior OOMKilled container in the exact same pod with PID 1.
        db.ClusterLeases.Add(new ClusterLease
        {
            LeaseKey = SecurityAuditService.ScanLockLeaseKey,
            HolderIdentifier = $"{Environment.MachineName}:{Environment.ProcessId}:oldcontainer",
            AcquiredAt = now.AddMinutes(-3),
            ExpiresAt = now.AddMinutes(27),
        });
        await db.SaveChangesAsync();

        var service = new SecurityAuditService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SecurityAuditService>.Instance,
            Options.Create(new SecurityAuditOptions { StaleRunTimeoutMinutes = 30 }));

        var reaped = await service.ReapStaleRunningScansAsync(db, now, recoverOrphanedOnStartup: true);

        Assert.Equal(1, reaped);
        var updated = await db.SecurityScanRuns.AsNoTracking().FirstAsync(r => r.Id == run.Id);
        Assert.Equal("Failed", updated.Status);
        Assert.Equal("Scan interrupted by process restart.", updated.Error);
        Assert.Empty(await db.ClusterLeases.ToListAsync());
    }

    private sealed class SmallChunkStream(byte[] data, int maxChunk) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(count, maxChunk), data.Length - _pos);
            if (n <= 0) return 0;
            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
