using System.Text.Json;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Hosts;
using ControlPlane.Api.Features.Hosts.WindowsLicense;
using ControlPlane.Api.Features.Orchestration.Temporal;
using ControlPlane.Api.Features.Orchestration.Temporal.Activities;
using ControlPlane.Api.Features.Orchestration.Temporal.Activities.Models;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Windows evaluation-license rearm semantics for the nullable
/// <c>RearmsRemaining</c> wire contract: <c>null</c> means Windows CIM never
/// reported a count (unknown), while <c>0</c> means the evaluation rearm budget
/// is verified exhausted. Collapsing the two was the WIN-TITA-SERVER bug — a
/// failed CIM query silently reported 0 and hard-blocked a legitimate rearm.
/// <para>
/// Backed by in-memory SQLite instead of the Testcontainers PostgreSQL fixture
/// so these assertions run in every environment (including sandboxes and CI
/// jobs without Docker). The behaviour under test — JSON serialization plus
/// the rearm guards — is provider-agnostic.
/// </para>
/// </summary>
public class WindowsLicenseNullabilityTests : IDisposable
{
    private class FakeAgentCommandExecutor : IAgentCommandExecutor
    {
        public Task<AgentCommandResult> ExecuteCommandAsync(
            Guid hostId,
            Guid jobId,
            string command,
            string[] args,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new AgentCommandResult(true, 0, null, "Command completed successfully."));
        }

        public void NotifyFrame(Guid hostId, AgentFrameData frame) { }
    }

    private class FakeWorkflowLogEmitter : IWorkflowLogEmitter
    {
        public List<(Guid JobId, string StreamType, string LogLine)> Logs { get; } = new();

        public Task EmitLogAsync(Guid jobId, string streamType, string logLine, CancellationToken ct = default)
        {
            Logs.Add((jobId, streamType, logLine));
            return Task.CompletedTask;
        }

        public Task UpdateJobStatusAsync(Guid jobId, string status, string? activeStep, string? failureReason = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task UpdateJobStatusAsync(Guid jobId, string status, string? activeStep, string? failureReason, Guid? hostId, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task SetSnapshotIdentifierAsync(Guid jobId, string? snapshotIdentifier, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private readonly Microsoft.Data.Sqlite.SqliteConnection _connection;
    private int _ipCounter;
    private readonly ControlPlaneDbContext _db;
    private readonly AgentConnectionManager _connectionManager;
    private readonly FakeAgentCommandExecutor _commandExecutor;
    private readonly FakeWorkflowLogEmitter _logEmitter;
    private readonly IServiceScopeFactory _scopeFactory;

    public WindowsLicenseNullabilityTests()
    {
        // An open, shared in-memory connection: SQLite drops the database when
        // the connection closes, so it must outlive every DbContext scope.
        _connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        _connection.Open();

        var dbServices = new ServiceCollection();
        dbServices.AddDbContext<ControlPlaneDbContext>(o => o.UseSqlite(_connection));
        var dbProvider = dbServices.BuildServiceProvider();

        var scope = dbProvider.CreateScope();
        _db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        _db.Database.EnsureCreated();

        _connectionManager = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);
        _commandExecutor = new FakeAgentCommandExecutor();
        _logEmitter = new FakeWorkflowLogEmitter();

        var appServices = new ServiceCollection();
        appServices.AddSingleton(_db);
        appServices.AddSingleton(_connectionManager);
        appServices.AddSingleton<IAgentCommandExecutor>(_commandExecutor);
        appServices.AddSingleton<IWorkflowLogEmitter>(_logEmitter);
        _scopeFactory = appServices.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private WindowsLicenseService CreateService() => new(
        _db,
        _connectionManager,
        Options.Create(new TemporalOptions()),
        _scopeFactory,
        NullLogger<WindowsLicenseService>.Instance);

    private WindowsLicenseActivities CreateActivities() => new(
        _db,
        _connectionManager,
        _commandExecutor,
        _logEmitter,
        NullLogger<WindowsLicenseActivities>.Instance);

    /// <summary>
    /// <c>hosts.IpAddress</c> carries a UNIQUE constraint, so every fixture host
    /// needs its own address.
    /// </summary>
    private string NextIpAddress()
    {
        var n = Interlocked.Increment(ref _ipCounter);
        return $"10.0.{n / 256}.{n % 256 + 1}";
    }

    private async Task<Guid> AddWindowsHostAsync(int? rearmsRemaining, string hostname)
    {
        var hostId = Guid.NewGuid();
        _db.Hosts.Add(new Host
        {
            Id = hostId,
            Hostname = hostname,
            IpAddress = NextIpAddress(),
            OsFamily = "windows",
            TargetType = "proxmox_vm",
            WindowsLicenseJson = JsonSerializer.Serialize(new WindowsLicenseSummaryDto(
                IsEvaluation: true,
                Edition: "Windows Server 2022 Standard Evaluation",
                Description: "Windows Operating System, TIMEBASED_EVAL channel",
                LicenseStatus: "OOBGrace",
                GracePeriodMinutes: 146880,
                DaysRemaining: 102,
                HoursRemaining: 2448,
                ExpirationDate: DateTimeOffset.UtcNow.AddDays(102).ToString("o"),
                RearmsRemaining: rearmsRemaining,
                PartialProductKey: rearmsRemaining is null ? "UNKNW" : "KEY01",
                IsExpiringSoon: false,
                IsCritical: false,
                CollectedAt: DateTimeOffset.UtcNow.ToString("o")))
        });
        await _db.SaveChangesAsync();

        // The rearm guards require a live agent session.
        _connectionManager.RegisterSimulated(hostId, hostname);
        return hostId;
    }

    // -----------------------------------------------------------------
    // RearmWindowsLicenseAsync guard
    // -----------------------------------------------------------------

    [Fact]
    public async Task RearmWindowsLicenseAsync_Rejects_OnlyVerifiedZeroRearms()
    {
        var hostId = await AddWindowsHostAsync(0, "win-verified-zero");

        var response = await CreateService().RearmWindowsLicenseAsync(hostId);

        Assert.False(response.Success);
        Assert.Contains("0 rearms remaining", response.Message);
        // A rejected rearm must not create a workflow job.
        Assert.Equal(0, await _db.UpdateJobs.CountAsync(j => j.TargetHostId == hostId));
    }

    [Fact]
    public async Task RearmWindowsLicenseAsync_AllowsAttempt_WhenRearmCountUnknown()
    {
        var hostId = await AddWindowsHostAsync(null, "win-unknown-rearms");

        var response = await CreateService().RearmWindowsLicenseAsync(hostId);

        // Unknown != exhausted: the operator may still attempt the rearm and
        // Windows itself rejects it if the budget really is spent.
        Assert.True(response.Success);
        Assert.DoesNotContain("0 rearms remaining", response.Message);
        Assert.NotEqual(Guid.Empty, response.JobId);
    }

    // -----------------------------------------------------------------
    // PreflightCheck activity
    // -----------------------------------------------------------------

    [Fact]
    public async Task PreflightCheckAsync_RejectsVerifiedZeroRearms_ButAllowsUnknownCount()
    {
        var jobId = Guid.NewGuid();
        var activities = CreateActivities();

        var zeroHostId = await AddWindowsHostAsync(0, "win-preflight-zero");
        var zeroPreflight = await activities.PreflightCheckAsync(
            new WindowsLicensePreflightInput(jobId, zeroHostId, "win-preflight-zero"));

        Assert.False(zeroPreflight.Success);
        Assert.Equal(0, zeroPreflight.RearmsRemaining);

        var unknownHostId = await AddWindowsHostAsync(null, "win-preflight-unknown");
        var unknownPreflight = await activities.PreflightCheckAsync(
            new WindowsLicensePreflightInput(jobId, unknownHostId, "win-preflight-unknown"));

        Assert.True(unknownPreflight.Success);
        Assert.Null(unknownPreflight.RearmsRemaining);
        Assert.Contains(
            _logEmitter.Logs,
            l => l.LogLine.Contains("[PREFLIGHT] [WARN]") && l.LogLine.Contains("unknown"));
    }

    // -----------------------------------------------------------------
    // Heartbeat persistence: null and 0 must not collapse
    // -----------------------------------------------------------------

    [Fact]
    public async Task ProcessAgentWindowsLicenseHeartbeatAsync_PersistsNullDistinctlyFromZero()
    {
        var service = CreateService();
        var collectedAt = DateTimeOffset.UtcNow.ToString("o");

        AgentWindowsLicenseSummary Build(int? rearms, string key) => new()
        {
            IsEvaluation = true,
            Edition = "Windows Server 2022 Datacenter Evaluation",
            LicenseStatus = "OOBGrace",
            GracePeriodMinutes = 146880,
            DaysRemaining = 102,
            HoursRemaining = 2448,
            ExpirationDate = DateTimeOffset.UtcNow.AddDays(102).ToString("o"),
            RearmsRemaining = rearms,
            PartialProductKey = key,
            IsExpiringSoon = false,
            IsCritical = false,
            CollectedAt = collectedAt
        };

        var nullHostId = Guid.NewGuid();
        var zeroHostId = Guid.NewGuid();
        _db.Hosts.AddRange(
            new Host { Id = nullHostId, Hostname = "win-null-rearms", IpAddress = NextIpAddress(), OsFamily = "windows", TargetType = "proxmox_vm" },
            new Host { Id = zeroHostId, Hostname = "win-zero-rearms", IpAddress = NextIpAddress(), OsFamily = "windows", TargetType = "proxmox_vm" });
        await _db.SaveChangesAsync();

        await service.ProcessAgentWindowsLicenseHeartbeatAsync(nullHostId, Build(null, "NULLK"));
        await service.ProcessAgentWindowsLicenseHeartbeatAsync(zeroHostId, Build(0, "ZEROK"));

        var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        var nullHost = await _db.Hosts.AsNoTracking().FirstAsync(h => h.Id == nullHostId);
        var nullParsed = JsonSerializer.Deserialize<WindowsLicenseSummaryDto>(nullHost.WindowsLicenseJson!, jsonOptions);
        Assert.Null(nullParsed?.RearmsRemaining);
        // The wire form must carry an explicit null rather than omitting the field,
        // so an older reader can still tell "unknown" apart from "0".
        Assert.Contains("\"rearmsRemaining\":null", nullHost.WindowsLicenseJson);

        var zeroHost = await _db.Hosts.AsNoTracking().FirstAsync(h => h.Id == zeroHostId);
        var zeroParsed = JsonSerializer.Deserialize<WindowsLicenseSummaryDto>(zeroHost.WindowsLicenseJson!, jsonOptions);
        Assert.NotNull(zeroParsed?.RearmsRemaining);
        Assert.Equal(0, zeroParsed!.RearmsRemaining);

        Assert.NotEqual(zeroParsed?.RearmsRemaining, nullParsed?.RearmsRemaining);
    }
}