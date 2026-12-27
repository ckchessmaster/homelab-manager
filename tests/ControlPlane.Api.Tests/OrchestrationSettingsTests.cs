using System.Text.Json;
using ControlPlane.Api.Features.Orchestration;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Service-level tests for the global orchestration settings (SystemSettings key
/// 'orchestration_settings'). Runs against SQLite to prove the settings contract is
/// provider-portable (no PostgreSQL-specific SQL) and to keep it runnable without Docker.
/// </summary>
public class OrchestrationSettingsTests : IDisposable
{
    private readonly string _dbFile;
    private readonly DbContextOptions<ControlPlaneDbContext> _dbOptions;

    public OrchestrationSettingsTests()
    {
        _dbFile = Path.Combine(Path.GetTempPath(), $"cp-orchestration-settings-{Guid.NewGuid():N}.db");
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

    private ControlPlaneDbContext CreateDbContext() => new(_dbOptions);

    [Fact]
    public void Constants_MatchDocumentedContract()
    {
        Assert.Equal("orchestration_settings", OrchestrationSettings.SettingKey);
        Assert.Equal(90, OrchestrationSettings.DefaultUpgradeTimeoutMinutes);
        Assert.Equal(10, OrchestrationSettings.MinUpgradeTimeoutMinutes);
        Assert.Equal(360, OrchestrationSettings.MaxUpgradeTimeoutMinutes);
    }

    [Fact]
    public async Task GetSettings_WhenUnpersisted_ReturnsDefaults()
    {
        using var db = CreateDbContext();
        var service = new OrchestrationSettingsService(db);

        var settings = await service.GetSettingsAsync();

        Assert.Equal(90, settings.UpgradeTimeoutMinutes);
        Assert.Equal(10, settings.MinUpgradeTimeoutMinutes);
        Assert.Equal(360, settings.MaxUpgradeTimeoutMinutes);
    }

    [Fact]
    public async Task UpdateSettings_PersistsAndRoundTrips()
    {
        using (var db = CreateDbContext())
        {
            var service = new OrchestrationSettingsService(db);

            var updated = await service.UpdateSettingsAsync(new UpdateOrchestrationSettingsRequest(120));

            Assert.Equal(120, updated.UpgradeTimeoutMinutes);
            Assert.Equal(10, updated.MinUpgradeTimeoutMinutes);
            Assert.Equal(360, updated.MaxUpgradeTimeoutMinutes);
        }

        // A fresh context must observe the persisted SystemSettings row, not an in-memory default.
        using (var db = CreateDbContext())
        {
            var reloaded = await new OrchestrationSettingsService(db).GetSettingsAsync();
            Assert.Equal(120, reloaded.UpgradeTimeoutMinutes);
        }

        using (var db = CreateDbContext())
        {
            var row = await db.SystemSettings.AsNoTracking().SingleAsync(s => s.Key == OrchestrationSettings.SettingKey);
            Assert.Contains("120", row.ValueJson);
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(90)]
    [InlineData(360)]
    public async Task UpdateSettings_BoundaryValues_Accepted(int minutes)
    {
        using var db = CreateDbContext();
        var service = new OrchestrationSettingsService(db);

        var updated = await service.UpdateSettingsAsync(new UpdateOrchestrationSettingsRequest(minutes));

        Assert.Equal(minutes, updated.UpgradeTimeoutMinutes);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(361)]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task UpdateSettings_OutOfRange_ThrowsValidationAndPersistsNothing(int minutes)
    {
        using var db = CreateDbContext();
        var service = new OrchestrationSettingsService(db);

        await Assert.ThrowsAsync<OrchestrationSettingsValidationException>(
            () => service.UpdateSettingsAsync(new UpdateOrchestrationSettingsRequest(minutes)));

        Assert.Equal(0, await db.SystemSettings.CountAsync(s => s.Key == OrchestrationSettings.SettingKey));
    }

    [Fact]
    public async Task GetSettings_CorruptJson_FallsBackToDefault()
    {
        using (var db = CreateDbContext())
        {
            db.SystemSettings.Add(new SystemSetting
            {
                Key = OrchestrationSettings.SettingKey,
                ValueJson = "{not-valid-json",
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var readDb = CreateDbContext();
        var settings = await new OrchestrationSettingsService(readDb).GetSettingsAsync();

        Assert.Equal(90, settings.UpgradeTimeoutMinutes);
    }

    [Theory]
    [InlineData(5, 10)]
    [InlineData(999, 360)]
    [InlineData(120, 120)]
    public async Task GetSettings_ClampsOutOfRangePersistedValues(int persisted, int expected)
    {
        using (var db = CreateDbContext())
        {
            db.SystemSettings.Add(new SystemSetting
            {
                Key = OrchestrationSettings.SettingKey,
                ValueJson = JsonSerializer.Serialize(new { upgradeTimeoutMinutes = persisted }),
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var readDb = CreateDbContext();
        var settings = await new OrchestrationSettingsService(readDb).GetSettingsAsync();

        Assert.Equal(expected, settings.UpgradeTimeoutMinutes);
    }

    [Fact]
    public async Task UpdateSettings_AfterCorruptRow_OverwritesCleanly()
    {
        using (var db = CreateDbContext())
        {
            db.SystemSettings.Add(new SystemSetting
            {
                Key = OrchestrationSettings.SettingKey,
                ValueJson = "garbage",
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using (var db = CreateDbContext())
        {
            var service = new OrchestrationSettingsService(db);
            var updated = await service.UpdateSettingsAsync(new UpdateOrchestrationSettingsRequest(75));
            Assert.Equal(75, updated.UpgradeTimeoutMinutes);
        }

        using var readDb = CreateDbContext();
        var reloaded = await new OrchestrationSettingsService(readDb).GetSettingsAsync();
        Assert.Equal(75, reloaded.UpgradeTimeoutMinutes);
    }
}