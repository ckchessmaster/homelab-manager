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

    [Theory]
    [InlineData("""{"VulnerabilityID":"CVE-1","PkgName":"a","CVSS":{"ghsa":{"V3Score":9.1},"nvd":{"V40Score":7.4,"V3Score":6.8}}}""", 7.4)]
    [InlineData("""{"VulnerabilityID":"CVE-2","PkgName":"b","CVSS":{"ghsa":{"V3Score":6.2},"redhat":{"V40Score":8.5}}}""", 8.5)]
    [InlineData("""{"VulnerabilityID":"CVE-3","PkgName":"c","CVSS":{"nvd":{"V2Score":7.5}}}""", null)]
    [InlineData("""{"VulnerabilityID":"CVE-4","PkgName":"d","CVSS":{"microsoft":{"score":5.9}}}""", 5.9)]
    [InlineData("""{"VulnerabilityID":"CVE-5","PkgName":"e","score":4.3}""", 4.3)]
    public async Task ParseTrivySbomStreamAsync_MatchesTrivyJsonExtractCvssScore(string vulnJson, double? expected)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(vulnJson);
        Assert.Equal(expected, TrivyJson.ExtractCvssScore(doc.RootElement));

        var report = $$"""{"Results":[{"Vulnerabilities":[{{vulnJson}}]}]}""";
        await using var stream = new SmallChunkStream(Encoding.UTF8.GetBytes(report), maxChunk: 11);
        var findings = await HostVulnerabilityScanner.ParseTrivySbomStreamAsync(
            stream,
            MakeHost(),
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            CancellationToken.None);

        var single = Assert.Single(findings);
        Assert.Equal(expected, single.CvssScore);
    }

    [Fact]
    public async Task RunToFileAsync_ReturnsErrorAndDeletesPartialOutput_OnNonZeroExit()
    {
        if (OperatingSystem.IsWindows()) return;

        var outFile = Path.GetTempFileName();
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "/bin/sh",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"printf '{{\"Results\":[' > '{outFile}'; echo 'fatal db error' >&2; exit 2");

        var error = await TrivyProcessHelper.RunToFileAsync(psi, outFile, 10, "trivy sbom test", CancellationToken.None);

        Assert.NotNull(error);
        Assert.Contains("fatal db error", error, StringComparison.Ordinal);
        Assert.False(File.Exists(outFile));
    }

    // -----------------------------------------------------------------
    // Scan-scoped trivy scratch directories (TMPDIR)
    // -----------------------------------------------------------------

    [Fact]
    public void ScopeProcessTempDir_CreatesIsolatedDirUnderRunWorkRoot_AndDeletesOnDispose()
    {
        var runId = Guid.NewGuid();
        var psi = new System.Diagnostics.ProcessStartInfo { FileName = "trivy" };

        string createdPath;
        using (var scope = TrivyProcessHelper.ScopeProcessTempDir(psi, runId))
        {
            createdPath = psi.Environment["TMPDIR"]!;
            Assert.False(string.IsNullOrWhiteSpace(createdPath));
            Assert.True(Directory.Exists(createdPath));
            Assert.StartsWith(TrivyProcessHelper.GetRunWorkDir(runId), createdPath, StringComparison.Ordinal);
            // TEMP/TMP are set alongside TMPDIR for cross-platform consistency.
            Assert.Equal(createdPath, psi.Environment["TEMP"]);
            Assert.Equal(createdPath, psi.Environment["TMP"]);
        }

        Assert.False(Directory.Exists(createdPath));
    }

    [Fact]
    public void ScopeProcessTempDir_ProducesADistinctDirPerInvocation()
    {
        var runId = Guid.NewGuid();
        var first = new System.Diagnostics.ProcessStartInfo { FileName = "trivy" };
        var second = new System.Diagnostics.ProcessStartInfo { FileName = "trivy" };

        using (TrivyProcessHelper.ScopeProcessTempDir(first, runId))
        using (TrivyProcessHelper.ScopeProcessTempDir(second, runId))
        {
            Assert.NotEqual(first.Environment["TMPDIR"], second.Environment["TMPDIR"]);
            Assert.True(Directory.Exists(first.Environment["TMPDIR"]));
            Assert.True(Directory.Exists(second.Environment["TMPDIR"]));
        }
    }

    [Fact]
    public void SweepStaleWorkDirs_RemovesLeftoversButKeepsLiveScratchDirs()
    {
        var root = TrivyProcessHelper.TrivyWorkRootPath;
        Directory.CreateDirectory(root);

        // Leftover from a previous container: no `finally` block ever ran, so it
        // must be reclaimed regardless of how recently it was created.
        var orphan = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(orphan, "nested"));
        File.WriteAllText(Path.Combine(orphan, "nested", "layer.tar"), "x");

        // A run this process already started: its scratch dir is live and must survive.
        var liveRunId = Guid.NewGuid();
        var psi = new System.Diagnostics.ProcessStartInfo { FileName = "trivy" };
        var liveScope = TrivyProcessHelper.ScopeProcessTempDir(psi, liveRunId);
        var liveInvocationDir = psi.Environment["TMPDIR"]!;
        var liveRunDir = Path.GetDirectoryName(liveInvocationDir)!;

        try
        {
            var removed = TrivyProcessHelper.SweepStaleWorkDirs();

            Assert.True(removed >= 1);
            Assert.False(Directory.Exists(orphan));
            Assert.True(Directory.Exists(liveRunDir));
            Assert.True(Directory.Exists(liveInvocationDir));
        }
        finally
        {
            liveScope.Dispose();
            TrivyProcessHelper.TryDeleteDirectory(orphan);
            TrivyProcessHelper.TryDeleteDirectory(liveRunDir);
        }

        // Disposing the scope unregisters it, so a later sweep can reclaim it too.
        TrivyProcessHelper.SweepStaleWorkDirs();
        Assert.False(Directory.Exists(liveRunDir));
    }

    [Fact]
    public void CleanupRunWorkDir_RemovesTheWholeRunDirectory()
    {
        var runId = Guid.NewGuid();
        var runDir = TrivyProcessHelper.GetRunWorkDir(runId);
        Directory.CreateDirectory(Path.Combine(runDir, Guid.NewGuid().ToString("N")));

        TrivyProcessHelper.CleanupRunWorkDir(runId);

        Assert.False(Directory.Exists(runDir));
    }

    [Fact]
    public void TryDeleteDirectory_IsBestEffortAndNeverThrows()
    {
        // Missing path, empty path, and a file-as-directory path must all be no-ops
        // (never throw, and never delete something that is not a directory).
        TrivyProcessHelper.TryDeleteDirectory(Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid().ToString("N")));
        TrivyProcessHelper.TryDeleteDirectory(string.Empty);

        var filePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        File.WriteAllText(filePath, "x");
        try
        {
            TrivyProcessHelper.TryDeleteDirectory(filePath);
            Assert.True(File.Exists(filePath)); // a stray file is left alone
        }
        finally
        {
            if (File.Exists(filePath)) File.Delete(filePath);
        }

        // A real directory (including nested scratch content) is removed recursively.
        var dirPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dirPath, "nested"));
        File.WriteAllText(Path.Combine(dirPath, "nested", "layer.tar"), "x");

        TrivyProcessHelper.TryDeleteDirectory(dirPath);
        Assert.False(Directory.Exists(dirPath));
    }

    // -----------------------------------------------------------------
    // SECURITY_AUDIT_SCAN_LOCK lease: short-TTL dead-pod recovery
    // -----------------------------------------------------------------

    [Fact]
    public async Task ReapStaleRunningScansAsync_WithoutStartupRecovery_DoesNotReapALiveLeaseHeldByAnotherPod()
    {
        var (db, service) = await CreateLeaseHarnessAsync();

        var now = DateTimeOffset.UtcNow;
        var run = new SecurityScanRun
        {
            Id = Guid.NewGuid(),
            StartedAt = now.AddMinutes(-3), // NOT stale by time (cutoff is 30m)
            Status = "Running",
            TriggeredBy = "Scheduled",
            Scope = "all",
        };
        db.SecurityScanRuns.Add(run);
        // A healthy sibling replica is actively scanning and heartbeating.
        db.ClusterLeases.Add(new ClusterLease
        {
            LeaseKey = SecurityAuditService.ScanLockLeaseKey,
            HolderIdentifier = "other-pod-7f9c:31:abc123def456",
            AcquiredAt = now.AddMinutes(-1),
            ExpiresAt = now.AddMinutes(4), // fresh 5m lease
        });
        await db.SaveChangesAsync();

        var reaped = await service.ReapStaleRunningScansAsync(db, now, recoverOrphanedOnStartup: false);

        Assert.Equal(0, reaped);
        var updated = await db.SecurityScanRuns.AsNoTracking().FirstAsync(r => r.Id == run.Id);
        Assert.Equal("Running", updated.Status);
    }

    [Fact]
    public async Task ReapStaleRunningScansAsync_WithoutStartupRecovery_ReapsRunWhoseLeaseExpired()
    {
        var (db, service) = await CreateLeaseHarnessAsync();

        var now = DateTimeOffset.UtcNow;
        var run = new SecurityScanRun
        {
            Id = Guid.NewGuid(),
            StartedAt = now.AddMinutes(-3), // NOT stale by the 30m wall-clock ceiling
            Status = "Running",
            TriggeredBy = "Scheduled",
            Scope = "all",
        };
        db.SecurityScanRuns.Add(run);
        // The pod that owned this scan was evicted: heartbeating stopped, lease lapsed.
        db.ClusterLeases.Add(new ClusterLease
        {
            LeaseKey = SecurityAuditService.ScanLockLeaseKey,
            HolderIdentifier = "evicted-pod-2ab4:31:deadbeefcafe",
            AcquiredAt = now.AddMinutes(-10),
            ExpiresAt = now.AddMinutes(-5),
        });
        await db.SaveChangesAsync();

        var reaped = await service.ReapStaleRunningScansAsync(db, now, recoverOrphanedOnStartup: false);

        Assert.Equal(1, reaped);
        var updated = await db.SecurityScanRuns.AsNoTracking().FirstAsync(r => r.Id == run.Id);
        Assert.Equal("Failed", updated.Status);
        Assert.Equal("Scan lease expired (pod evicted or stopped heartbeating).", updated.Error);
        // The dead holder's lease row is dropped so the next tick can claim it.
        Assert.Empty(await db.ClusterLeases.ToListAsync());
    }

    // CI regression guard (PR #41): a 'Running' row with NO lease row is not proof the
    // owner is dead. StartScanAsync calls this reaper before its alreadyRunning check,
    // so reaping lease-less runs lets a second concurrent scan silently begin while the
    // first is still in flight.
    [Fact]
    public async Task ReapStaleRunningScansAsync_DoesNotReapAFreshLeaselessRun()
    {
        var (db, service) = await CreateLeaseHarnessAsync();

        var now = DateTimeOffset.UtcNow;
        var run = new SecurityScanRun
        {
            Id = Guid.NewGuid(),
            StartedAt = now.AddMinutes(-1), // fresh: well inside the wall-clock ceiling
            Status = "Running",
            TriggeredBy = "Scheduled",
            Scope = "all",
        };
        db.SecurityScanRuns.Add(run);
        await db.SaveChangesAsync(); // deliberately NO ClusterLeases row

        var reaped = await service.ReapStaleRunningScansAsync(db, now, recoverOrphanedOnStartup: false);

        Assert.Equal(0, reaped);
        var updated = await db.SecurityScanRuns.AsNoTracking().FirstAsync(r => r.Id == run.Id);
        Assert.Equal("Running", updated.Status);
    }

    // Startup orphan recovery keeps its historical wording: an operator reading
    // 'process restart' knows what happened, and the lease-expiry message stays
    // reserved for the every-tick dead-pod path where it is the sharper diagnosis.
    [Fact]
    public async Task ReapStaleRunningScansAsync_StartupRecovery_KeepsProcessRestartMessage()
    {
        var (db, service) = await CreateLeaseHarnessAsync();

        var now = DateTimeOffset.UtcNow;
        var run = new SecurityScanRun
        {
            Id = Guid.NewGuid(),
            StartedAt = now.AddMinutes(-2),
            Status = "Running",
            TriggeredBy = "Scheduled",
            Scope = "all",
        };
        db.SecurityScanRuns.Add(run);
        await db.SaveChangesAsync(); // no lease row: the prior process on this pod died

        var reaped = await service.ReapStaleRunningScansAsync(db, now, recoverOrphanedOnStartup: true);

        Assert.Equal(1, reaped);
        var updated = await db.SecurityScanRuns.AsNoTracking().FirstAsync(r => r.Id == run.Id);
        Assert.Equal("Failed", updated.Status);
        Assert.Contains("restart", updated.Error, StringComparison.OrdinalIgnoreCase);
    }

    // Startup recovery outranks the lease-expiry diagnosis: when both apply, the run
    // really was orphaned by a process restart, so the historical message wins.
    [Fact]
    public async Task ReapStaleRunningScansAsync_StartupRecovery_OuteranksLeaseExpiryMessage()
    {
        var (db, service) = await CreateLeaseHarnessAsync();

        var now = DateTimeOffset.UtcNow;
        var run = new SecurityScanRun
        {
            Id = Guid.NewGuid(),
            StartedAt = now.AddMinutes(-2),
            Status = "Running",
            TriggeredBy = "Scheduled",
            Scope = "all",
        };
        db.SecurityScanRuns.Add(run);
        db.ClusterLeases.Add(new ClusterLease
        {
            LeaseKey = SecurityAuditService.ScanLockLeaseKey,
            HolderIdentifier = "dead-pod-1a2b:31:cafe",
            AcquiredAt = now.AddMinutes(-20),
            ExpiresAt = now.AddMinutes(-15), // lapsed well before this startup pass
        });
        await db.SaveChangesAsync();

        var reaped = await service.ReapStaleRunningScansAsync(db, now, recoverOrphanedOnStartup: true);

        Assert.Equal(1, reaped);
        var updated = await db.SecurityScanRuns.AsNoTracking().FirstAsync(r => r.Id == run.Id);
        Assert.Contains("restart", updated.Error, StringComparison.OrdinalIgnoreCase);
    }

    // CI review fix (PR #41): a failed lease write must NOT wipe the CALLER's change
    // tracker. StartScanAsync shares its DbContext with a freshly added SecurityScanRun,
    // so ChangeTracker.Clear() would silently detach that run — the response would then
    // carry a run id that was never persisted and abort inside RunScanCoreAsync.
    [Fact]
    public async Task TryAcquireOrRenewScanLeaseAsync_FailedLeaseWrite_KeepsCallerPendingEntitiesTracked()
    {
        var (db, _) = await CreateLeaseHarnessAsync();
        var now = DateTimeOffset.UtcNow;

        // The caller's unsaved work, staged exactly the way StartScanAsync stages it.
        var run = new SecurityScanRun
        {
            StartedAt = now,
            Status = "Running",
            TriggeredBy = "Manual",
            Scope = "all",
        };
        db.SecurityScanRuns.Add(run);

        // Fail only the lease WRITE, the way a lost insert race against another replica
        // does. Reads must keep working so acquisition still reaches SaveChangesAsync,
        // hence an always-failing CHECK constraint rather than a dropped table.
        await db.Database.ExecuteSqlRawAsync("""
            DROP TABLE cluster_leases;
            CREATE TABLE cluster_leases (
                LeaseKey TEXT NOT NULL CONSTRAINT PK_cluster_leases PRIMARY KEY,
                HolderIdentifier TEXT NOT NULL,
                AcquiredAt TEXT NOT NULL,
                ExpiresAt TEXT NOT NULL,
                CONSTRAINT ck_lease_write_blocked CHECK (0)
            );
            """);

        var acquired = await SecurityAuditService.TryAcquireOrRenewScanLeaseAsync(
            db, "this-replica", now, TimeSpan.FromMinutes(5), default);

        Assert.False(acquired);

        // The caller's run must still be tracked rather than silently detached...
        Assert.Equal(EntityState.Added, db.Entry(run).State);

        // ...and the caller's own subsequent save must still land in the database.
        await db.SaveChangesAsync();
        Assert.Equal(1, await db.SecurityScanRuns.CountAsync());
    }

    // CI review fix (PR #41): the scheduled worker claims the scan lease before it knows
    // whether it will start, and must hand the lease back when another replica is already
    // scanning. Handing it back is only safe if release is holder-guarded — an unguarded
    // release would let one replica drop a healthy scan's live lock.
    [Fact]
    public async Task ReleaseScanLeaseAsync_OnlyDropsALeaseOwnedByTheGivenHolder()
    {
        var (db, _) = await CreateLeaseHarnessAsync();
        var now = DateTimeOffset.UtcNow;
        var ttl = TimeSpan.FromMinutes(5);

        // No lease row: a no-op that never throws.
        await SecurityAuditService.ReleaseScanLeaseAsync(db, "pod-a", default);
        Assert.Empty(await db.ClusterLeases.ToListAsync());

        await SecurityAuditService.TryAcquireOrRenewScanLeaseAsync(db, "pod-a", now, ttl, default);

        // A different holder must NOT be able to drop our lease.
        await SecurityAuditService.ReleaseScanLeaseAsync(db, "pod-b", default);
        Assert.Single(await db.ClusterLeases.ToListAsync());

        // The owner can.
        await SecurityAuditService.ReleaseScanLeaseAsync(db, "pod-a", default);
        Assert.Empty(await db.ClusterLeases.ToListAsync());
    }

    [Fact]
    public async Task TryAcquireOrRenewScanLeaseAsync_OnSqlite_ClaimsExpiredLeaseAndRefusesALiveOne()
    {
        var (db, _) = await CreateLeaseHarnessAsync();
        var now = DateTimeOffset.UtcNow;
        var ttl = TimeSpan.FromMinutes(5);

        // No row yet: first claim inserts.
        Assert.True(await SecurityAuditService.TryAcquireOrRenewScanLeaseAsync(db, "pod-a:1:aaa", now, ttl, default));
        var lease = await db.ClusterLeases.AsNoTracking().SingleAsync();
        Assert.Equal("pod-a:1:aaa", lease.HolderIdentifier);
        Assert.Equal(now.Add(ttl), lease.ExpiresAt);

        // A different holder cannot take a live lease.
        Assert.False(await SecurityAuditService.TryAcquireOrRenewScanLeaseAsync(db, "pod-b:1:bbb", now.AddSeconds(1), ttl, default));

        // The same holder renews instead of failing.
        Assert.True(await SecurityAuditService.TryAcquireOrRenewScanLeaseAsync(db, "pod-a:1:aaa", now.AddSeconds(2), ttl, default));
        Assert.Equal(now.AddSeconds(2).Add(ttl), (await db.ClusterLeases.AsNoTracking().SingleAsync()).ExpiresAt);

        // Once expired, any holder may claim it.
        var later = now.AddMinutes(10);
        Assert.True(await SecurityAuditService.TryAcquireOrRenewScanLeaseAsync(db, "pod-b:1:bbb", later, ttl, default));
        Assert.Equal("pod-b:1:bbb", (await db.ClusterLeases.AsNoTracking().SingleAsync()).HolderIdentifier);
    }

    [Fact]
    public async Task RenewScanLeaseAsync_OnlyExtendsTheOwningHolder()
    {
        var (db, _) = await CreateLeaseHarnessAsync();
        var now = DateTimeOffset.UtcNow;
        var ttl = TimeSpan.FromMinutes(5);

        await SecurityAuditService.TryAcquireOrRenewScanLeaseAsync(db, "pod-a:1:aaa", now, ttl, default);

        Assert.False(await SecurityAuditService.RenewScanLeaseAsync(db, "pod-b:1:bbb", now.AddSeconds(30), ttl, default));
        Assert.Equal(now.Add(ttl), (await db.ClusterLeases.AsNoTracking().SingleAsync()).ExpiresAt);

        Assert.True(await SecurityAuditService.RenewScanLeaseAsync(db, "pod-a:1:aaa", now.AddSeconds(30), ttl, default));
        Assert.Equal(now.AddSeconds(30).Add(ttl), (await db.ClusterLeases.AsNoTracking().SingleAsync()).ExpiresAt);
    }

    [Fact]
    public async Task ScanLeaseOptions_AreClampedToSafeFloors()
    {
        // A zero/negative TTL must not produce an instantly-expiring lock.
        var (_, zero) = await CreateLeaseHarnessAsync(
            new SecurityAuditOptions { ScanLeaseTtlMinutes = 0, ScanLeaseHeartbeatSeconds = 0 });
        Assert.Equal(TimeSpan.FromMinutes(2), zero.GetScanLeaseTtl());
        // Heartbeat is clamped to >= 15s and < half the 2m TTL.
        Assert.True(zero.GetScanLeaseHeartbeatInterval() < zero.GetScanLeaseTtl() / 2);
        Assert.True(zero.GetScanLeaseHeartbeatInterval() >= TimeSpan.FromSeconds(15));

        // Defaults: 5m TTL renewed every 60s.
        var (_, defaults) = await CreateLeaseHarnessAsync();
        Assert.Equal(TimeSpan.FromMinutes(5), defaults.GetScanLeaseTtl());
        Assert.Equal(TimeSpan.FromSeconds(60), defaults.GetScanLeaseHeartbeatInterval());
    }

    /// <summary>
    /// Builds an isolated in-memory SQLite topology (standby-runner mode) plus the
    /// service under test wired to that same provider, so lease/reaper tests never
    /// touch the Testcontainers PostgreSQL fixture.
    /// </summary>
    private static async Task<(ControlPlaneDbContext Db, SecurityAuditService Service)> CreateLeaseHarnessAsync(
        SecurityAuditOptions? options = null)
    {
        var services = new ServiceCollection();
        var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        services.AddDbContext<ControlPlaneDbContext>(o => o.UseSqlite(conn));
        var provider = services.BuildServiceProvider();

        var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        await db.Database.EnsureCreatedAsync();

        var service = new SecurityAuditService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SecurityAuditService>.Instance,
            Options.Create(options ?? new SecurityAuditOptions { StaleRunTimeoutMinutes = 30 }));

        return (db, service);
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
