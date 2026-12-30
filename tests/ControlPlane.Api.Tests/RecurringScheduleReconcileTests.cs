using ControlPlane.Api.Features.Adapters.Cloudflare;
using ControlPlane.Api.Features.Orchestration.Temporal.Scheduling;
using ControlPlane.Api.Features.Security;
using ControlPlane.Api.Features.SecurityAudit;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Regression coverage for PR #35 review (round 4):
///  - Cloudflare / Security Audit config & settings changes must reconcile their
///    Temporal schedules IMMEDIATELY (not only at API startup via
///    TemporalScheduleReconciler), so saving a token unpauses the schedule and
///    toggling Enabled pauses it without a restart;
///  - those two schedules fire on a FIXED 15-minute poll tick (RecurringSyncCadence
///    .DueCheckPollTick) instead of the exact configured interval, because their
///    workers apply internal cutoff/interval checks that would otherwise skip every
///    other trigger under timer jitter (~2x effective period).
/// SQLite-backed (dual-topology portable, no Docker required).
/// </summary>
public class RecurringScheduleReconcileTests
{
    private sealed class RecordingScheduleService : ITemporalScheduleService
    {
        public List<(string ScheduleId, string WorkflowType, TimeSpan Interval, bool Paused)> Ensured { get; } = [];

        public Task EnsureIntervalScheduleAsync(string scheduleId, string workflowType, object[] args, TimeSpan interval, bool paused, CancellationToken ct = default)
        {
            Ensured.Add((scheduleId, workflowType, interval, paused));
            return Task.CompletedTask;
        }

        public Task PauseScheduleAsync(string scheduleId, string? note = null, CancellationToken ct = default) => Task.CompletedTask;

        public Task DeleteScheduleAsync(string scheduleId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubEncryption : ISecretEncryptionService
    {
        public string Encrypt(string? plainText) => "enc:v1:" + plainText;
        public string Decrypt(string? cipherTextOrPlain) =>
            cipherTextOrPlain != null && cipherTextOrPlain.StartsWith("enc:v1:", StringComparison.Ordinal)
                ? cipherTextOrPlain["enc:v1:".Length..]
                : cipherTextOrPlain ?? string.Empty;
        public bool IsEncrypted(string? value) =>
            value != null && value.StartsWith("enc:v1:", StringComparison.Ordinal);
    }

    private sealed class StubCloudflareClient : ICloudflareClient
    {
        public Task<CloudflareTestTokenResultDto> VerifyTokenAndListZonesAsync(string apiToken, CancellationToken ct = default)
            => Task.FromResult(new CloudflareTestTokenResultDto(true, "active", 1, ["example.com"], ["dns:edit", "zone:read"], null));

        public Task<List<CloudflareRemoteZone>> ListZonesAsync(string apiToken, CancellationToken ct = default)
            => Task.FromResult<List<CloudflareRemoteZone>>([new CloudflareRemoteZone("z1", "example.com", "active", "Free")]);

        public Task<List<CloudflareDnsRecordDto>> ListDnsRecordsAsync(string apiToken, string zoneId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudflareDnsRecordDto> CreateDnsRecordAsync(string apiToken, string zoneId, UpsertCloudflareDnsRecordRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudflareDnsRecordDto> UpdateDnsRecordAsync(string apiToken, string zoneId, string recordId, UpsertCloudflareDnsRecordRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteDnsRecordAsync(string apiToken, string zoneId, string recordId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<string?> GetSslModeAsync(string apiToken, string zoneId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<DateTimeOffset?> GetEarliestCertExpiryAsync(string apiToken, string zoneId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudflareEdgeMetricsDto> GetEdgeMetrics24hAsync(string apiToken, string zoneId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudflarePurgeCacheResultDto> PurgeCacheAsync(string apiToken, string zoneId, CloudflarePurgeCacheRequest request, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private static (ControlPlaneDbContext db, string path) CreateSqliteDb(Action<ControlPlaneDbContext>? seed = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"cp-sched-reconcile-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseSqlite($"Data Source={path}")
            .Options;
        var db = new ControlPlaneDbContext(options);
        db.Database.EnsureCreated();
        seed?.Invoke(db);
        db.SaveChanges();
        db.ChangeTracker.Clear();
        return (db, path);
    }

    private static ServiceProvider BuildProvider(string path)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ControlPlaneDbContext>(o => o.UseSqlite($"Data Source={path}"));
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task CloudflareService_SaveConfig_ReconcilesScheduleToPollTickUnpausedImmediately()
    {
        var (db, path) = CreateSqliteDb();
        try
        {
            var schedules = new RecordingScheduleService();
            var service = new CloudflareService(
                db,
                new StubCloudflareClient(),
                new StubEncryption(),
                NullLogger<CloudflareService>.Instance,
                schedules);

            // SyncIntervalMinutes=90 must NOT become the schedule interval: the worker
            // applies a per-zone cutoff internally, so the schedule fires on the fixed
            // 15-minute poll tick and only the paused state tracks configuration.
            await service.SaveConfigAsync(new SaveCloudflareConfigRequest("cf-token", 90));

            var ensure = Assert.Single(schedules.Ensured);
            Assert.Equal(TemporalScheduleIds.CloudflareSync, ensure.ScheduleId);
            Assert.Equal(nameof(CloudflareSyncWorkflow), ensure.WorkflowType);
            Assert.Equal(RecurringSyncCadence.DueCheckPollTick, ensure.Interval);
            Assert.Equal(TimeSpan.FromMinutes(15), ensure.Interval);
            Assert.False(ensure.Paused);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task CloudflareService_DeleteConfig_PausesScheduleImmediately()
    {
        var (db, path) = CreateSqliteDb(d => d.CloudflareConfigs.Add(new CloudflareConfig
        {
            Id = 1,
            EncryptedApiToken = "enc:v1:cf-token",
            SyncIntervalMinutes = 60
        }));
        try
        {
            var schedules = new RecordingScheduleService();
            var service = new CloudflareService(
                db,
                new StubCloudflareClient(),
                new StubEncryption(),
                NullLogger<CloudflareService>.Instance,
                schedules);

            var removed = await service.DeleteConfigAsync();
            Assert.True(removed);

            var ensure = Assert.Single(schedules.Ensured);
            Assert.Equal(TemporalScheduleIds.CloudflareSync, ensure.ScheduleId);
            Assert.Equal(RecurringSyncCadence.DueCheckPollTick, ensure.Interval);
            Assert.True(ensure.Paused);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task SecurityAuditSettings_Update_ReconcilesScheduleWithoutPausing_ForReaperInvariant()
    {
        // Regression (PR #36 invariant): the security-audit schedule must NEVER be
        // paused by the Enabled toggle — TryRunScheduledScanAsync reaps stale ad-hoc
        // SBOM command jobs and stuck 'Collecting' host statuses on every tick BEFORE
        // the Enabled check (those rows suppress HostOffline alerts). The worker's
        // internal Enabled check gates the scan itself; pausing the schedule would
        // strand orphaned jobs/host statuses until the next API restart.
        var (db, path) = CreateSqliteDb();
        try
        {
            var provider = BuildProvider(path);
            var schedules = new RecordingScheduleService();
            var service = new SecurityAuditService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<SecurityAuditService>.Instance,
                options: null,
                scheduleService: schedules);

            // Disabling scheduled scans reconciles immediately but stays UNPAUSED.
            await service.UpdateSettingsAsync(new UpdateSecurityAuditSettingsRequest(Enabled: false));
            var disable = Assert.Single(schedules.Ensured);
            Assert.Equal(TemporalScheduleIds.SecurityAudit, disable.ScheduleId);
            Assert.Equal(nameof(SecurityAuditWorkflow), disable.WorkflowType);
            Assert.Equal(RecurringSyncCadence.DueCheckPollTick, disable.Interval);
            Assert.False(disable.Paused);

            // Re-enabling with a long interval keeps the same fixed poll tick
            // (IntervalHours=48 is enforced by the worker's internal due-check).
            await service.UpdateSettingsAsync(new UpdateSecurityAuditSettingsRequest(Enabled: true, IntervalHours: 48));
            Assert.Equal(2, schedules.Ensured.Count);
            var enable = schedules.Ensured[1];
            Assert.Equal(TemporalScheduleIds.SecurityAudit, enable.ScheduleId);
            Assert.Equal(RecurringSyncCadence.DueCheckPollTick, enable.Interval);
            Assert.False(enable.Paused);
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }

    [Fact]
    public async Task Reconciler_UsesPollTick_AndKeepsSecurityAuditUnpaused_EvenWhenScansDisabled()
    {
        // Startup reconciliation must match the live-reconcile cadence: fixed 15-minute
        // poll tick. Cloudflare's paused state tracks configuration (no token → paused),
        // but the security-audit schedule must stay UNPAUSED even when scans are
        // disabled — its per-tick reaper converges orphaned ad-hoc SBOM jobs and stuck
        // 'Collecting' host statuses (PR #36 invariant), and the worker gates scans
        // internally via its own Enabled check.
        var (db, path) = CreateSqliteDb(d =>
        {
            d.CloudflareConfigs.Add(new CloudflareConfig
            {
                Id = 1,
                EncryptedApiToken = "enc:v1:cf-token",
                SyncIntervalMinutes = 90
            });
            d.SystemSettings.Add(new SystemSetting
            {
                Key = SecurityAuditSettings.SettingKey,
                ValueJson = """{"Enabled":false}"""
            });
            d.SaveChanges();
        });
        try
        {
            var provider = BuildProvider(path);
            var schedules = new RecordingScheduleService();

            var reconciler = new TemporalScheduleReconciler(
                provider.GetRequiredService<IServiceScopeFactory>(),
                schedules,
                Microsoft.Extensions.Options.Options.Create(new Features.Adapters.Proxmox.SnapshotRetentionOptions()),
                Microsoft.Extensions.Options.Options.Create(new Features.Agents.Models.AgentBinarySyncOptions()),
                NullLogger<TemporalScheduleReconciler>.Instance);

            await reconciler.StartAsync(CancellationToken.None);

            var cloudflare = Assert.Single(schedules.Ensured, e => e.ScheduleId == TemporalScheduleIds.CloudflareSync);
            Assert.Equal(TimeSpan.FromMinutes(15), cloudflare.Interval);
            Assert.False(cloudflare.Paused); // token configured despite SyncIntervalMinutes=90

            var security = Assert.Single(schedules.Ensured, e => e.ScheduleId == TemporalScheduleIds.SecurityAudit);
            Assert.Equal(TimeSpan.FromMinutes(15), security.Interval);
            Assert.False(security.Paused); // Enabled=false, but the reaper must keep ticking
        }
        finally
        {
            await db.DisposeAsync();
            if (File.Exists(path)) { try { File.Delete(path); } catch { } }
        }
    }
}