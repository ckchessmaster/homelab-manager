using System.Net;
using System.Security.Cryptography;
using System.Text;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Mcp;
using ControlPlane.Api.Features.Remediation;
using ControlPlane.Api.Features.SecurityAudit;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Multi-host remediation script execution v1: script normalization/digest
/// determinism, staging validation, RBAC + SHA-256 approval gates, cancellation
/// with CANCEL_COMMAND routing, retry-failed child runs, MCP default-deny write
/// gate, UTF-8 rune-safe preview truncation, archive key validation, the local
/// disk + SeaweedFS S3 (SigV4) archive stores, the CVE→affected-hosts
/// projection, and the execution dispatcher's lease/orphan/canary/AuthFailed
/// behavior. All tests are Docker-free (SQLite-backed ControlPlaneDbContext +
/// stubs); bounded-deadline polling is used instead of fixed sleeps.
/// </summary>
public class RemediationScriptExecutionTests
{
    // -----------------------------------------------------------------
    // Test doubles
    // -----------------------------------------------------------------

    private sealed class StubCommandExecutor : IAgentCommandExecutor
    {
        public List<(Guid HostId, Guid JobId, string Command)> CancelledCommands { get; } = new();
        public List<AgentDetachedCommandResponse> StartResponses { get; } = new();

        public Func<Guid, AgentDetachedCommandResponse>? StartResponder { get; set; }
        public Func<Guid, int, AgentDetachedCommandResponse>? PollResponder { get; set; }

        /// <summary>
        /// Async poll responder (checked first): lets a test BLOCK the dispatcher's
        /// poll loop on a TaskCompletionSource so a run holds its host lease while
        /// a second run contends for the same host.
        /// </summary>
        public Func<Guid, int, Task<AgentDetachedCommandResponse>>? PollAsyncResponder { get; set; }

        public Task<AgentCommandResult> ExecuteCommandAsync(
            Guid hostId, Guid jobId, string command, string[] args, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public void NotifyFrame(Guid hostId, AgentFrameData frame) { }

        public Task<AgentDetachedCommandResponse> StartDetachedScriptAsync(
            Guid hostId,
            Guid jobId,
            Guid runHostId,
            string scriptContent,
            string scriptSha256,
            string osType,
            string shell,
            int timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            var response = StartResponder?.Invoke(hostId) ?? new AgentDetachedCommandResponse
            {
                Accepted = true,
                State = "running",
                JobId = jobId,
            };
            StartResponses.Add(response);
            return Task.FromResult(response);
        }

        public Task<AgentDetachedCommandResponse> PollDetachedScriptAsync(
            Guid hostId,
            Guid jobId,
            long stdoutOffset,
            long stderrOffset,
            int maxBytes = 4096,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            var pollCount = PollCounts.TryGetValue(jobId, out var c) ? c + 1 : 1;
            PollCounts[jobId] = pollCount;

            if (PollAsyncResponder is not null)
            {
                return PollAsyncResponder(hostId, pollCount);
            }

            var response = PollResponder?.Invoke(hostId, pollCount) ?? new AgentDetachedCommandResponse
            {
                Accepted = true,
                State = "completed",
                ExitCode = 0,
                StdoutLines = stdoutOffset == 0 ? new List<string> { "remediation output line" } : new List<string>(),
                NextStdoutOffset = stdoutOffset == 0 ? 30 : stdoutOffset,
                StdoutBytes = 30,
            };

            return Task.FromResult(response);
        }

        public Dictionary<Guid, int> PollCounts { get; } = new();

        public Task<bool> CancelCommandAsync(Guid hostId, Guid jobId, string command, CancellationToken cancellationToken = default)
        {
            CancelledCommands.Add((hostId, jobId, command));
            return Task.FromResult(true);
        }
    }

    private sealed class RecordingDispatcher : IRemediationExecutionDispatcher
    {
        public List<Guid> Enqueued { get; } = new();
        public List<Guid> CancelRequested { get; } = new();

        public void Enqueue(Guid runId) => Enqueued.Add(runId);
        public void RequestCancel(Guid runId) => CancelRequested.Add(runId);
    }

    /// <summary>
    /// SQLite-backed fixture wiring IRemediationScriptService + dispatcher
    /// internals without PostgreSQL (dual-topology portable).
    /// </summary>
    private sealed class RemediationFixture : IDisposable
    {
        public string DbPath { get; }
        public ServiceProvider Provider { get; }
        public StubCommandExecutor CommandExecutor { get; } = new();
        public RecordingDispatcher Dispatcher { get; } = new();

        private int _ipCounter; // hosts.IpAddress is unique-indexed

        public RemediationFixture()
        {
            DbPath = Path.Combine(Path.GetTempPath(), $"cp-remediation-{Guid.NewGuid():N}.db");
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ControlPlaneDbContext>(opts => opts.UseSqlite($"Data Source={DbPath}"));
            services.AddScoped<IRemediationScriptService, RemediationScriptService>();
            services.AddSingleton<IAgentCommandExecutor>(CommandExecutor);
            services.AddSingleton<IRemediationExecutionDispatcher>(Dispatcher);
            Provider = services.BuildServiceProvider();

            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Database.EnsureCreated();
        }

        public ControlPlaneDbContext CreateDb()
        {
            var scope = Provider.CreateScope();
            return scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        }

        public HostEntity AddHost(string hostname, string osFamily, bool authUnhealthy = false)
        {
            using var db = CreateDb();
            var host = new HostEntity
            {
                Hostname = hostname,
                IpAddress = $"10.0.{(_ipCounter / 250) % 250}.{_ipCounter++ % 250 + 1}",
                OsFamily = osFamily,
                TargetType = "baremetal",
            };

            if (authUnhealthy)
            {
                host.Agent.AuthMismatchDetected = true;
            }

            db.Hosts.Add(host);
            db.SaveChanges();
            return host;
        }

        public void Dispose()
        {
            Provider.Dispose();
            try
            {
                if (File.Exists(DbPath)) File.Delete(DbPath);
            }
            catch
            {
                // Best effort cleanup.
            }
        }
    }

    private static StageScriptRunRequest LinuxRequest(params Guid[] hostIds) => new()
    {
        Title = "Patch openssl",
        OsType = "linux",
        Shell = "sh",
        ScriptBody = "echo remediation-start\napt-get update -y\napt-get install -y openssl\n",
        HostIds = hostIds.Length > 0 ? hostIds : null,
    };

    // -----------------------------------------------------------------
    // Normalization / digest determinism
    // -----------------------------------------------------------------

    [Fact]
    public void Normalizer_ProducesIdenticalDigestsForLfAndCrlfInputs()
    {
        var lf = "echo one\necho two\n";
        var crlf = "echo one\r\necho two\r\n";

        var (_, lfSha) = RemediationScriptNormalizer.NormalizeAndHash(lf, "linux");
        var (_, crlfSha) = RemediationScriptNormalizer.NormalizeAndHash(crlf, "linux");

        Assert.Equal(lfSha, crlfSha);
        Assert.Equal(64, lfSha.Length);
        Assert.Equal(lfSha, lfSha.ToLowerInvariant());
    }

    [Fact]
    public void Normalizer_WindowsTargetsUseCrlf_AndLinuxTargetsUseLf()
    {
        var (windowsNormalized, _) = RemediationScriptNormalizer.NormalizeAndHash("line1\nline2\n", "windows");
        Assert.Equal("line1\r\nline2\r\n", windowsNormalized);

        var (linuxNormalized, _) = RemediationScriptNormalizer.NormalizeAndHash("line1\r\nline2\r\n", "linux");
        Assert.Equal("line1\nline2\n", linuxNormalized);
    }

    // -----------------------------------------------------------------
    // Staging validation
    // -----------------------------------------------------------------

    [Fact]
    public async Task StageRun_RejectsInvalidOsTypeShellAndBody()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();
        var service = new RemediationScriptService(
            db, fixture.CommandExecutor, fixture.Dispatcher);

        var host = fixture.AddHost("linux-01", "linux_debian");

        // Invalid osType.
        await Assert.ThrowsAsync<ArgumentException>(() => service.StageRunAsync(new StageScriptRunRequest
        {
            Title = "t", OsType = "macos", Shell = "sh", ScriptBody = "echo hi", HostIds = [host.Id],
        }, "test"));

        // Shell not valid for the OS.
        await Assert.ThrowsAsync<ArgumentException>(() => service.StageRunAsync(new StageScriptRunRequest
        {
            Title = "t", OsType = "linux", Shell = "powershell", ScriptBody = "echo hi", HostIds = [host.Id],
        }, "test"));

        // Empty script body.
        await Assert.ThrowsAsync<ArgumentException>(() => service.StageRunAsync(new StageScriptRunRequest
        {
            Title = "t", OsType = "linux", Shell = "sh", ScriptBody = "   ", HostIds = [host.Id],
        }, "test"));

        // Out-of-range timeout / concurrency / threshold.
        await Assert.ThrowsAsync<ArgumentException>(() => service.StageRunAsync(new StageScriptRunRequest
        {
            Title = "t", OsType = "linux", Shell = "sh", ScriptBody = "echo hi", HostIds = [host.Id], TimeoutSeconds = 5,
        }, "test"));
        await Assert.ThrowsAsync<ArgumentException>(() => service.StageRunAsync(new StageScriptRunRequest
        {
            Title = "t", OsType = "linux", Shell = "sh", ScriptBody = "echo hi", HostIds = [host.Id], MaxConcurrency = 11,
        }, "test"));
        await Assert.ThrowsAsync<ArgumentException>(() => service.StageRunAsync(new StageScriptRunRequest
        {
            Title = "t", OsType = "linux", Shell = "sh", ScriptBody = "echo hi", HostIds = [host.Id], StopOnFailureThreshold = 0,
        }, "test"));
    }

    [Fact]
    public async Task StageRun_RejectsUnknownHostsAndMixedOsTargets()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();
        var service = new RemediationScriptService(db, fixture.CommandExecutor, fixture.Dispatcher);

        var linuxHost = fixture.AddHost("linux-01", "linux_debian");
        var windowsHost = fixture.AddHost("win-01", "windows");

        // Unknown host id.
        await Assert.ThrowsAsync<ArgumentException>(() => service.StageRunAsync(new StageScriptRunRequest
        {
            Title = "t", OsType = "linux", Shell = "sh", ScriptBody = "echo hi",
            HostIds = [linuxHost.Id, Guid.NewGuid()],
        }, "test"));

        // Mixed-OS target set (windows host in a linux run).
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => service.StageRunAsync(new StageScriptRunRequest
        {
            Title = "t", OsType = "linux", Shell = "sh", ScriptBody = "echo hi",
            HostIds = [linuxHost.Id, windowsHost.Id],
        }, "test"));
        Assert.Contains("windows", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StageRun_PersistsPendingApprovalRunWithDigestSnapshotAndCanaryOrder()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();
        var service = new RemediationScriptService(db, fixture.CommandExecutor, fixture.Dispatcher);

        var hostB = fixture.AddHost("b-host", "linux_debian");
        var hostA = fixture.AddHost("a-host", "linux_ubuntu");

        var response = await service.StageRunAsync(LinuxRequest(hostA.Id, hostB.Id), "operator@test");

        Assert.Equal(ScriptRunStatuses.PendingApproval, response.Run.Run.Status);
        Assert.Equal("operator@test", response.Run.Run.CreatedBy);
        Assert.Equal(2, response.Run.Hosts.Count);

        // Deterministic hostname ordering: a-host first (canary), b-host second.
        Assert.Equal("a-host", response.Run.Hosts[0].HostnameSnapshot);
        Assert.True(response.Run.Hosts[0].IsCanary);
        Assert.Equal(0, response.Run.Hosts[0].ExecutionOrder);
        Assert.Equal("b-host", response.Run.Hosts[1].HostnameSnapshot);
        Assert.False(response.Run.Hosts[1].IsCanary);

        // Digest matches the normalized body.
        var (normalized, sha) = RemediationScriptNormalizer.NormalizeAndHash(LinuxRequest().ScriptBody, "linux");
        Assert.Equal(sha, response.Run.Run.ScriptSha256);
        Assert.Equal(normalized, response.Run.ScriptBody);

        // Nothing was dispatched at staging time.
        Assert.Empty(fixture.Dispatcher.Enqueued);
        Assert.Empty(fixture.CommandExecutor.StartResponses);

        // Persisted rows are queryable.
        using var verifyDb = fixture.CreateDb();
        var persisted = await verifyDb.ScriptRuns.Include(r => r.Hosts).SingleAsync();
        Assert.Equal(ScriptRunStatuses.PendingApproval, persisted.Status);
        Assert.Equal(2, persisted.Hosts.Count);
    }

    [Fact]
    public async Task StageRun_ResolvesTargetsFromFindingsAndCveIds()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();
        var service = new RemediationScriptService(db, fixture.CommandExecutor, fixture.Dispatcher);

        var host = fixture.AddHost("linux-01", "linux_debian");

        var finding = new SecurityFinding
        {
            AssetType = "host",
            AssetId = host.Id.ToString(),
            AssetName = host.Hostname,
            CveId = "CVE-2026-0001",
            Title = "openssl vuln",
            PackageName = "openssl",
            Severity = "High",
            Status = "Open",
            Source = "agent_native",
            Fingerprint = "host|linux-01|CVE-2026-0001|openssl",
        };
        db.SecurityFindings.Add(finding);
        await db.SaveChangesAsync();

        // Target via finding id.
        var byFinding = await service.StageRunAsync(new StageScriptRunRequest
        {
            Title = "via-finding", OsType = "linux", Shell = "sh", ScriptBody = "echo hi",
            FindingIds = [finding.Id],
        }, "agent");
        Assert.Single(byFinding.Run.Hosts);
        Assert.Equal(host.Id, byFinding.Run.Hosts[0].HostId);
        Assert.Equal([finding.Id], byFinding.Run.Run.LinkedFindingIds);

        // Target via CVE id (case-insensitive).
        var byCve = await service.StageRunAsync(new StageScriptRunRequest
        {
            Title = "via-cve", OsType = "linux", Shell = "sh", ScriptBody = "echo hi",
            CveIds = ["cve-2026-0001"],
        }, "agent");
        Assert.Single(byCve.Run.Hosts);
        Assert.Equal(["cve-2026-0001"], byCve.Run.Run.LinkedCveIds);

        // Unknown CVE → rejected (nothing to remediate).
        await Assert.ThrowsAsync<ArgumentException>(() => service.StageRunAsync(new StageScriptRunRequest
        {
            Title = "bad-cve", OsType = "linux", Shell = "sh", ScriptBody = "echo hi",
            CveIds = ["CVE-9999-9999"],
        }, "test"));
    }

    [Fact]
    public async Task StageRun_CanaryHostIdMustBeInsideTargetSet()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();
        var service = new RemediationScriptService(db, fixture.CommandExecutor, fixture.Dispatcher);

        var hostA = fixture.AddHost("a-host", "linux_debian");
        var outsider = fixture.AddHost("outsider", "linux_debian");

        await Assert.ThrowsAsync<ArgumentException>(() => service.StageRunAsync(new StageScriptRunRequest
        {
            Title = "t", OsType = "linux", Shell = "sh", ScriptBody = "echo hi",
            HostIds = [hostA.Id], CanaryHostId = outsider.Id,
        }, "test"));
    }

    [Fact]
    public async Task StageRun_FlagsInlineSecretPatternsAsWarnings()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();
        var service = new RemediationScriptService(db, fixture.CommandExecutor, fixture.Dispatcher);

        var host = fixture.AddHost("linux-01", "linux_debian");

        var response = await service.StageRunAsync(new StageScriptRunRequest
        {
            Title = "secret-y", OsType = "linux", Shell = "sh",
            ScriptBody = "curl -H 'Authorization: Bearer abc123' https://example.test\ncpat_leaked_token\n",
            HostIds = [host.Id],
        }, "agent");

        Assert.NotEmpty(response.SecretWarnings);
        Assert.Contains(response.SecretWarnings, w => w.Contains("bearer", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(response.SecretWarnings, w => w.Contains("cpat_", StringComparison.OrdinalIgnoreCase));

        // The approval notice names the required role + digest.
        Assert.Contains(response.Run.Run.ScriptSha256, response.ApprovalNotice, StringComparison.Ordinal);
        Assert.Contains("LocalSystem", response.ServiceIdentityNotice, StringComparison.Ordinal);
    }

    // -----------------------------------------------------------------
    // Approval gates (RBAC + SHA-256)
    // -----------------------------------------------------------------

    [Fact]
    public async Task ApproveRun_RequiresExactSha256Digest_FailsClosed()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();
        var service = new RemediationScriptService(db, fixture.CommandExecutor, fixture.Dispatcher);

        var host = fixture.AddHost("linux-01", "linux_debian");
        var staged = await service.StageRunAsync(LinuxRequest(host.Id), "agent");
        var runId = staged.Run.Run.Id;

        // Missing digest → 409-class conflict.
        await Assert.ThrowsAsync<RemediationConflictException>(
            () => service.ApproveRunAsync(runId, "", "admin@test", callerIsAdmin: true));

        // Mismatched digest → conflict, run stays PendingApproval.
        await Assert.ThrowsAsync<RemediationConflictException>(
            () => service.ApproveRunAsync(runId, new string('a', 64), "admin@test", callerIsAdmin: true));

        using var verifyDb = fixture.CreateDb();
        var run = await verifyDb.ScriptRuns.SingleAsync(r => r.Id == runId);
        Assert.Equal(ScriptRunStatuses.PendingApproval, run.Status);
        Assert.Empty(fixture.Dispatcher.Enqueued);
    }

    [Fact]
    public async Task ApproveRun_ElevatedRunRequiresAdmin()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();
        var service = new RemediationScriptService(db, fixture.CommandExecutor, fixture.Dispatcher);

        var host = fixture.AddHost("linux-01", "linux_debian");
        var staged = await service.StageRunAsync(new StageScriptRunRequest
        {
            Title = "elevated", OsType = "linux", Shell = "sh", ScriptBody = "echo hi",
            HostIds = [host.Id], RunElevated = true,
        }, "agent");
        var runId = staged.Run.Run.Id;
        var sha = staged.Run.Run.ScriptSha256;

        // Operator (non-admin) approving an elevated run → 403-class.
        await Assert.ThrowsAsync<RemediationAuthorizationException>(
            () => service.ApproveRunAsync(runId, sha, "operator@test", callerIsAdmin: false));

        // Admin approval succeeds and enqueues dispatch.
        var approved = await service.ApproveRunAsync(runId, sha, "admin@test", callerIsAdmin: true);
        Assert.Equal(ScriptRunStatuses.Approved, approved.Run.Status);
        Assert.Equal("admin@test", approved.Run.ApprovedBy);
        Assert.Contains(runId, fixture.Dispatcher.Enqueued);
    }

    [Fact]
    public async Task ApproveRun_NonElevatedRunAllowsOperator()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();
        var service = new RemediationScriptService(db, fixture.CommandExecutor, fixture.Dispatcher);

        var host = fixture.AddHost("linux-01", "linux_debian");
        var staged = await service.StageRunAsync(LinuxRequest(host.Id), "agent");

        var approved = await service.ApproveRunAsync(
            staged.Run.Run.Id, staged.Run.Run.ScriptSha256, "operator@test", callerIsAdmin: false);
        Assert.Equal(ScriptRunStatuses.Approved, approved.Run.Status);
    }

    [Fact]
    public async Task ApproveRun_TerminalRunConflicts()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();
        var service = new RemediationScriptService(db, fixture.CommandExecutor, fixture.Dispatcher);

        var host = fixture.AddHost("linux-01", "linux_debian");
        var staged = await service.StageRunAsync(LinuxRequest(host.Id), "agent");
        var runId = staged.Run.Run.Id;

        await service.CancelRunAsync(runId, null, "admin@test");

        await Assert.ThrowsAsync<RemediationConflictException>(
            () => service.ApproveRunAsync(runId, staged.Run.Run.ScriptSha256, "admin@test", callerIsAdmin: true));
    }

    // -----------------------------------------------------------------
    // Cancellation
    // -----------------------------------------------------------------

    [Fact]
    public async Task CancelRun_MarksPendingHostsCancelledAndRoutesCancelCommandForRunning()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();
        var service = new RemediationScriptService(db, fixture.CommandExecutor, fixture.Dispatcher);

        var host = fixture.AddHost("linux-01", "linux_debian");
        var staged = await service.StageRunAsync(LinuxRequest(host.Id), "agent");
        var runId = staged.Run.Run.Id;

        // Simulate a running host row (as the dispatcher would have left it).
        using (var mutateDb = fixture.CreateDb())
        {
            var runHost = await mutateDb.ScriptRunHosts.SingleAsync();
            runHost.Status = ScriptRunHostStatuses.Running;
            await mutateDb.SaveChangesAsync();
        }

        // Fresh service+context: the earlier `service` shares the outer db whose
        // change tracker still holds the pre-mutation (Pending) host rows.
        using var cancelDb = fixture.CreateDb();
        var cancelService = new RemediationScriptService(cancelDb, fixture.CommandExecutor, fixture.Dispatcher);
        var cancelled = await cancelService.CancelRunAsync(runId, "maintenance window over", "admin@test");

        Assert.Equal(ScriptRunStatuses.Cancelled, cancelled.Run.Status);
        Assert.Equal("admin@test", cancelled.Run.CancelledBy);
        Assert.Equal("maintenance window over", cancelled.Run.CancelReason);
        Assert.Equal(ScriptRunHostStatuses.Cancelled, cancelled.Hosts[0].Status);

        // The running host received a CANCEL_COMMAND (process-tree kill on the node).
        Assert.Single(fixture.CommandExecutor.CancelledCommands);
        Assert.Equal("remediation_script", fixture.CommandExecutor.CancelledCommands[0].Command);

        // Local processing loop was asked to abort.
        Assert.Contains(runId, fixture.Dispatcher.CancelRequested);
    }

    [Fact]
    public async Task CancelRun_TerminalRunConflicts()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();
        var service = new RemediationScriptService(db, fixture.CommandExecutor, fixture.Dispatcher);

        var host = fixture.AddHost("linux-01", "linux_debian");
        var staged = await service.StageRunAsync(LinuxRequest(host.Id), "agent");

        await service.CancelRunAsync(staged.Run.Run.Id, null, "admin@test");
        await Assert.ThrowsAsync<RemediationConflictException>(
            () => service.CancelRunAsync(staged.Run.Run.Id, null, "admin@test"));
    }

    // -----------------------------------------------------------------
    // Retry failed hosts
    // -----------------------------------------------------------------

    [Fact]
    public async Task RetryFailedHosts_StagesChildRunTargetingOnlyRetryableHosts()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();
        var service = new RemediationScriptService(db, fixture.CommandExecutor, fixture.Dispatcher);

        var okHost = fixture.AddHost("ok-host", "linux_debian");
        var badHost = fixture.AddHost("bad-host", "linux_debian");
        var offlineHost = fixture.AddHost("offline-host", "linux_debian");

        var staged = await service.StageRunAsync(LinuxRequest(okHost.Id, badHost.Id, offlineHost.Id), "agent");
        var runId = staged.Run.Run.Id;

        // Simulate converged outcomes: one succeeded, one failed, one offline.
        using (var mutateDb = fixture.CreateDb())
        {
            var rows = await mutateDb.ScriptRunHosts.ToListAsync();
            foreach (var row in rows)
            {
                row.Status = row.HostId == okHost.Id
                    ? ScriptRunHostStatuses.Succeeded
                    : row.HostId == badHost.Id
                        ? ScriptRunHostStatuses.Failed
                        : ScriptRunHostStatuses.Offline;
            }

            var parentRun = await mutateDb.ScriptRuns.SingleAsync();
            parentRun.Status = ScriptRunStatuses.CompletedWithErrors;
            await mutateDb.SaveChangesAsync();
        }

        // Fresh service+context so the retry scan sees the mutated host statuses.
        using var retryDb = fixture.CreateDb();
        var retryService = new RemediationScriptService(retryDb, fixture.CommandExecutor, fixture.Dispatcher);
        var retry = await retryService.StageRetryFailedHostsAsync(runId, null, "agent");

        Assert.Equal(ScriptRunStatuses.PendingApproval, retry.Run.Run.Status);
        Assert.Equal(runId, retry.Run.Run.ParentRunId);
        Assert.Equal(2, retry.Run.Hosts.Count);
        Assert.Contains(retry.Run.Hosts, h => h.HostId == badHost.Id);
        Assert.Contains(retry.Run.Hosts, h => h.HostId == offlineHost.Id);
        Assert.DoesNotContain(retry.Run.Hosts, h => h.HostId == okHost.Id);

        // The child run requires fresh approval (never auto-dispatched).
        Assert.Empty(fixture.Dispatcher.Enqueued);
    }

    [Fact]
    public async Task RetryFailedHosts_WithoutRetryableHostsConflicts()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();
        var service = new RemediationScriptService(db, fixture.CommandExecutor, fixture.Dispatcher);

        var host = fixture.AddHost("ok-host", "linux_debian");
        var staged = await service.StageRunAsync(LinuxRequest(host.Id), "agent");

        using (var mutateDb = fixture.CreateDb())
        {
            var hostRowToSucceed = await mutateDb.ScriptRunHosts.SingleAsync();
            hostRowToSucceed.Status = ScriptRunHostStatuses.Succeeded;
            await mutateDb.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<RemediationConflictException>(
            () => service.StageRetryFailedHostsAsync(staged.Run.Run.Id, null, "agent"));
    }

    // -----------------------------------------------------------------
    // List / query
    // -----------------------------------------------------------------

    [Fact]
    public async Task ListRuns_FiltersByStatusCveFindingAndHost_PaginatesAndCountsPending()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();
        var service = new RemediationScriptService(db, fixture.CommandExecutor, fixture.Dispatcher);

        var host = fixture.AddHost("linux-01", "linux_debian");

        // Seed the CVE finding so staging by cveId resolves (no findings → rejected).
        db.SecurityFindings.Add(new SecurityFinding
        {
            AssetType = "host", AssetId = host.Id.ToString(), AssetName = host.Hostname,
            CveId = "CVE-2026-0002", Title = "t", PackageName = "p", Severity = "High",
            Status = "Open", Source = "agent_native", Fingerprint = "listruns-f1",
        });
        await db.SaveChangesAsync();

        var first = await service.StageRunAsync(new StageScriptRunRequest
        {
            Title = "first", OsType = "linux", Shell = "sh", ScriptBody = "echo 1",
            HostIds = [host.Id], CveIds = ["CVE-2026-0002"],
        }, "agent");

        var windowsHost = fixture.AddHost("win-01", "windows");
        var second = await service.StageRunAsync(new StageScriptRunRequest
        {
            Title = "second", OsType = "windows", Shell = "powershell", ScriptBody = "Write-Output 2",
            HostIds = [windowsHost.Id],
        }, "agent");

        // Status filter.
        var pending = await service.ListRunsAsync(new ScriptRunListFilter { Status = ScriptRunStatuses.PendingApproval });
        Assert.Equal(2, pending.TotalCount);
        Assert.Equal(2, pending.PendingApprovalCount);

        // CVE filter.
        var byCve = await service.ListRunsAsync(new ScriptRunListFilter { CveId = "cve-2026-0002" });
        Assert.Single(byCve.Items);
        Assert.Equal(first.Run.Run.Id, byCve.Items[0].Id);

        // OS filter.
        var byOs = await service.ListRunsAsync(new ScriptRunListFilter { OsType = "windows" });
        Assert.Single(byOs.Items);
        Assert.Equal(second.Run.Run.Id, byOs.Items[0].Id);

        // Host filter.
        var byHost = await service.ListRunsAsync(new ScriptRunListFilter { HostId = host.Id });
        Assert.Single(byHost.Items);
        Assert.Equal(first.Run.Run.Id, byHost.Items[0].Id);

        // Pagination.
        var page2 = await service.ListRunsAsync(new ScriptRunListFilter { Page = 2, PageSize = 1 });
        Assert.Single(page2.Items);
        Assert.Equal(2, page2.TotalCount);
    }

    // -----------------------------------------------------------------
    // MCP write gate (default-deny)
    // -----------------------------------------------------------------

    [Fact]
    public void McpWriteGate_RemediationScripts_DefaultDeny()
    {
        var deniedOptions = new McpAuthorizationOptions { AllowRemediationScriptWrites = false };
        var allowedOptions = new McpAuthorizationOptions { AllowRemediationScriptWrites = true };

        var user = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity(
                new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, AuthConstants.RoleOperator) },
                "test"));

        var denied = McpToolAuthorizationFilter.Evaluate(user, deniedOptions, "stage_script_run", AuthConstants.RoleOperator, McpWriteGate.RemediationScripts);
        Assert.False(denied.Allowed);
        Assert.Contains("AllowRemediationScriptWrites", denied.Reason);

        var allowed = McpToolAuthorizationFilter.Evaluate(user, allowedOptions, "stage_script_run", AuthConstants.RoleOperator, McpWriteGate.RemediationScripts);
        Assert.True(allowed.Allowed);
    }

    // -----------------------------------------------------------------
    // Preview truncation (UTF-8 rune-safe)
    // -----------------------------------------------------------------

    [Fact]
    public void Truncator_KeepsFullTextWithinBudget()
    {
        var content = Encoding.UTF8.GetBytes(new string('x', 1024));
        var result = ScriptOutputTruncator.Truncate(content);

        Assert.False(result.Truncated);
        Assert.Equal(1024, result.TotalBytes);
        Assert.Equal(new string('x', 1024), result.Preview);
    }

    [Fact]
    public void Truncator_RuneSafeHeadTailWithMarkerAndExactTotal()
    {
        // Build a payload with multi-byte runes straddling both cut boundaries.
        var head = new string('a', ScriptOutputTruncator.DefaultHeadBytes - 1) + "é✓";
        var middle = new string('m', 200_000);
        var tail = "ü🚀" + new string('z', ScriptOutputTruncator.DefaultTailBytes - 5);
        var content = Encoding.UTF8.GetBytes(head + middle + tail);

        var result = ScriptOutputTruncator.Truncate(content);

        Assert.True(result.Truncated);
        Assert.Equal(content.Length, result.TotalBytes);
        Assert.NotNull(result.Preview);

        // The preview decodes as valid UTF-8 without replacement chars.
        Assert.DoesNotContain("\uFFFD", result.Preview!);

        // Head + tail content survived; the marker names the omitted bytes.
        Assert.StartsWith(new string('a', ScriptOutputTruncator.DefaultHeadBytes - 1), result.Preview!);
        Assert.Contains("truncated", result.Preview!, StringComparison.Ordinal);
        Assert.EndsWith(new string('z', 10), result.Preview!);
        Assert.True(result.Preview!.Length < content.Length);
    }

    [Theory]
    [InlineData(new byte[] { }, 0)]
    [InlineData(new byte[] { 0x41 }, 1)]                     // ASCII complete
    [InlineData(new byte[] { 0xC3, 0xA9 }, 2)]               // é complete
    [InlineData(new byte[] { 0xC3 }, 0)]                     // é lead-only: drop
    [InlineData(new byte[] { 0x41, 0xC3 }, 1)]               // é lead truncated: drop
    [InlineData(new byte[] { 0xE2, 0x9C, 0x93 }, 3)]         // ✓ complete
    [InlineData(new byte[] { 0x41, 0xE2, 0x9C }, 1)]         // ✓ truncated after 2: drop
    [InlineData(new byte[] { 0xF0, 0x9F, 0x9A, 0x80 }, 4)]   // 🚀 complete
    [InlineData(new byte[] { 0x61, 0xF0, 0x9F }, 1)]         // 🚀 truncated: drop
    public void TrimIncompleteTrailingCodepoint_BoundaryCases(byte[] data, int expected)
    {
        Assert.Equal(expected, ScriptOutputTruncator.TrimIncompleteTrailingCodepoint(data));
    }

    [Fact]
    public void Accumulator_TrimsIncompleteTrailingRuneAtHeadBoundary()
    {
        // Review blocker #3: the head buffer can end MID-codepoint (the stream
        // continued past the head budget). The pre-fix boundary trim was dead
        // code — IsContinuation(data, index) requires index < data.Length while
        // headEnd started AT data.Length — so the split rune decoded as U+FFFD.
        var acc = new BoundedOutputAccumulator(headBytes: 4, tailBytes: 4);
        acc.Append(new byte[] { 0x61, 0x62, 0xE2, 0x9C }); // "ab" + first 2 bytes of U+2713 (E2 9C 93)
        acc.Append(Encoding.UTF8.GetBytes("tail-content-here")); // total (21) > head+tail (8)

        var result = acc.BuildPreview();

        Assert.True(result.Truncated);
        Assert.Equal(21, result.TotalBytes);
        Assert.DoesNotContain("\uFFFD", result.Preview!);
        Assert.StartsWith("ab", result.Preview!); // incomplete E2 9C sequence dropped entirely
        Assert.Contains("truncated 15 bytes", result.Preview!, StringComparison.Ordinal);
        Assert.EndsWith("here", result.Preview!); // tail window intact (last 4 bytes)
    }

    [Fact]
    public void Accumulator_TrimsIncompleteLeadingRuneAtTailBoundary()
    {
        // Review blocker (round-2 twin of the head-boundary bug): the tail
        // window can START mid-codepoint — the rune's lead bytes were pushed
        // out of the rolling tail queue. The pre-fix IsContinuation predicate
        // carried an `index > 0` guard, so the forward trim never checked
        // index 0 and the split rune decoded as U+FFFD at the tail start.
        var acc = new BoundedOutputAccumulator(headBytes: 4, tailBytes: 4);
        acc.Append(Encoding.UTF8.GetBytes("abcd"));         // fills the head exactly
        acc.Append(new byte[] { 0xE2, 0x9C });              // lead + 1st continuation of U+2713 (✓)
        acc.Append(new byte[] { 0x93, 0x41, 0x42, 0x43 });  // ✓'s last byte + "ABC" -> tail window = [93 41 42 43]

        var result = acc.BuildPreview();

        Assert.True(result.Truncated);
        Assert.Equal(10, result.TotalBytes);

        // No replacement characters: the tail trimmed FORWARD past the split
        // rune's leading continuation byte (tail now starts at 'A').
        Assert.DoesNotContain("\uFFFD", result.Preview!);
        Assert.StartsWith("abcd", result.Preview!);
        Assert.EndsWith("ABC", result.Preview!);

        // omitted = 10 total - 4 head - 3 tail = 3 (E2 9C 93 region).
        Assert.Contains("truncated 3 bytes", result.Preview!, StringComparison.Ordinal);
    }

    [Fact]
    public void Accumulator_ProducesFullTextWhenWithinBudget_AndHeadTailWhenExceeded()
    {
        var acc = new BoundedOutputAccumulator(headBytes: 64, tailBytes: 64);
        acc.Append(Encoding.UTF8.GetBytes("hello "));
        acc.Append(Encoding.UTF8.GetBytes("world\n"));

        var small = acc.BuildPreview();
        Assert.False(small.Truncated);
        Assert.Equal("hello world\n", small.Preview);
        Assert.Equal(12, small.TotalBytes);

        var big = new BoundedOutputAccumulator(headBytes: 64, tailBytes: 64);
        var payload = Encoding.UTF8.GetBytes(new string('q', 5000));
        big.Append(payload);

        var result = big.BuildPreview();
        Assert.True(result.Truncated);
        Assert.Equal(5000, result.TotalBytes);
        Assert.StartsWith(new string('q', 64), result.Preview);
        Assert.EndsWith(new string('q', 64), result.Preview);
        Assert.Contains("truncated", result.Preview, StringComparison.Ordinal);
    }

    // -----------------------------------------------------------------
    // Archive keys + local disk store
    // -----------------------------------------------------------------

    [Fact]
    public void ArchiveKeys_ValidateStrictlyAgainstTraversal()
    {
        var runId = Guid.NewGuid();
        var hostId = Guid.NewGuid();

        Assert.True(ScriptLogArchiveKeys.IsValid(ScriptLogArchiveKeys.Build(runId, hostId, "stdout")));
        Assert.True(ScriptLogArchiveKeys.IsValid(ScriptLogArchiveKeys.Build(runId, hostId, "stderr")));

        Assert.False(ScriptLogArchiveKeys.IsValid(null));
        Assert.False(ScriptLogArchiveKeys.IsValid(""));
        Assert.False(ScriptLogArchiveKeys.IsValid("../../etc/passwd"));
        Assert.False(ScriptLogArchiveKeys.IsValid($"{runId}/{hostId}/../../secret.log.gz"));
        Assert.False(ScriptLogArchiveKeys.IsValid($"{runId}/{hostId}/random.log.gz"));
        Assert.False(ScriptLogArchiveKeys.IsValid("not-a-guid/not-a-guid/stdout.log.gz"));
    }

    [Fact]
    public async Task FileSystemArchiveStore_PutsOpensAndRejectsInvalidKeys()
    {
        var root = Path.Combine(Path.GetTempPath(), $"cp-remediation-store-{Guid.NewGuid():N}");
        var options = Options.Create(new RemediationOptions { Provider = "Local", LocalPath = root });
        var store = new FileSystemScriptLogArchiveStore(options, NullLogger<FileSystemScriptLogArchiveStore>.Instance);

        Assert.Equal("Local", store.ProviderName);

        var runId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var key = ScriptLogArchiveKeys.Build(runId, hostId, "stdout");
        var gzBytes = new byte[] { 0x1f, 0x8b, 1, 2, 3, 4 };
        var contentSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("log content"))).ToLowerInvariant();

        await using (var content = new MemoryStream(gzBytes))
        {
            var artifact = await store.PutAsync(key, content, gzBytes.Length, contentSha);
            Assert.Equal(key, artifact.Key);
            Assert.Equal(gzBytes.Length, artifact.Bytes);
            Assert.Equal(contentSha, artifact.Sha256);
        }

        Assert.True(await store.ExistsAsync(key));

        await using var opened = await store.OpenAsync(key);
        Assert.NotNull(opened);
        var readBack = new byte[gzBytes.Length];
        Assert.Equal(gzBytes.Length, await opened!.ReadAsync(readBack));
        Assert.Equal(gzBytes, readBack);

        // No temp debris left behind.
        Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));

        // Invalid keys are rejected on every operation.
        await Assert.ThrowsAsync<ArgumentException>(() => store.PutAsync("../evil", new MemoryStream(gzBytes), 4, contentSha));
        Assert.False(await store.ExistsAsync("../evil"));
    }

    // -----------------------------------------------------------------
    // SeaweedFS S3 store (SigV4 via mocked handler)
    // -----------------------------------------------------------------

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        public List<byte[]> Bodies { get; } = new();
        public HttpResponseMessage Response { get; set; } = new(HttpStatusCode.OK) { Content = new StringContent("") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? Array.Empty<byte>() : await request.Content.ReadAsByteArrayAsync(cancellationToken));
            return Response;
        }
    }

    private sealed class FixedFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public FixedFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    [Fact]
    public async Task SeaweedFsS3Store_SignsPutsWithSigV4AndStreamsBody()
    {
        var handler = new CaptureHandler();
        var options = Options.Create(new RemediationOptions
        {
            Provider = "S3",
            S3Endpoint = "https://seaweed.test:8333",
            S3Bucket = "remediation-logs",
            S3Region = "us-east-1",
            S3AccessKey = "test-access-key",
            S3SecretKey = "test-secret-key",
        });

        var store = new SeaweedFsS3LogArchiveStore(options, new FixedFactory(handler), NullLogger<SeaweedFsS3LogArchiveStore>.Instance);

        var runId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var key = ScriptLogArchiveKeys.Build(runId, hostId, "stdout");
        var gzBytes = Encoding.UTF8.GetBytes("fake-gzip-body");
        var uncompressedSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("content"))).ToLowerInvariant();

        await using var content = new MemoryStream(gzBytes);
        var artifact = await store.PutAsync(key, content, gzBytes.Length, uncompressedSha);

        Assert.Single(handler.Requests);
        var request = handler.Requests[0];

        // Path-style addressing against the SeaweedFS gateway.
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal($"https://seaweed.test:8333/remediation-logs/{runId:D}/{hostId:D}/stdout.log.gz", request.RequestUri!.ToString());

        // SigV4 headers present.
        Assert.True(request.Headers.Contains("x-amz-date"));
        Assert.True(request.Headers.Contains("x-amz-content-sha256"));
        var authorization = request.Headers.GetValues("Authorization").Single();
        Assert.StartsWith("AWS4-HMAC-SHA256 Credential=test-access-key/", authorization);
        Assert.Contains("SignedHeaders=host;x-amz-content-sha256;x-amz-date", authorization);
        Assert.Contains("Signature=", authorization);

        // Exact Content-Length + streamed body bytes.
        Assert.Equal(gzBytes.Length, request.Content!.Headers.ContentLength);
        Assert.Equal(gzBytes, handler.Bodies[0]);

        Assert.Equal(uncompressedSha, artifact.Sha256);
        Assert.Equal(gzBytes.Length, artifact.Bytes);
    }

    [Fact]
    public void SigV4Signer_IsDeterministicAndSecretSensitive()
    {
        var timestamp = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        HttpRequestMessage Build(string secret)
        {
            var request = new HttpRequestMessage(HttpMethod.Put, "https://seaweed.test:8333/bucket/key.log.gz");
            AwsSigV4Signer.Sign(request, "ak", secret, "us-east-1", "s3", SeaweedFsS3LogArchiveStore.EmptyBodySha256, timestamp);
            return request;
        }

        var a = Build("secret-one");
        var b = Build("secret-one");
        var c = Build("secret-two");

        Assert.Equal(
            a.Headers.GetValues("Authorization").Single(),
            b.Headers.GetValues("Authorization").Single());
        Assert.NotEqual(
            a.Headers.GetValues("Authorization").Single(),
            c.Headers.GetValues("Authorization").Single());

        Assert.Equal("20260101T120000Z", a.Headers.GetValues("x-amz-date").Single());
    }

    // -----------------------------------------------------------------
    // CVE → affected hosts projection
    // -----------------------------------------------------------------

    [Fact]
    public async Task GetCveAffectedHosts_DeduplicatesGroupsByOsAndFlagsAuthHealth()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();

        var linuxHost = fixture.AddHost("linux-01", "linux_debian");
        var windowsHost = fixture.AddHost("win-01", "windows");
        var unhealthyHost = fixture.AddHost("linux-unhealthy", "linux_rhel", authUnhealthy: true);

        // Two findings on the SAME linux host (dedup) + one each elsewhere.
        db.SecurityFindings.AddRange(
            new SecurityFinding
            {
                AssetType = "host", AssetId = linuxHost.Id.ToString(), AssetName = linuxHost.Hostname,
                CveId = "CVE-2026-0003", Title = "t1", PackageName = "openssl", Severity = "High",
                Status = "Open", Source = "agent_native", Fingerprint = "f1", FixAvailable = true, FixedVersion = "3.2.1",
            },
            new SecurityFinding
            {
                AssetType = "host", AssetId = linuxHost.Id.ToString(), AssetName = linuxHost.Hostname,
                CveId = "CVE-2026-0003", Title = "t2", PackageName = "libssl3", Severity = "Critical",
                Status = "Open", Source = "agent_native", Fingerprint = "f2",
            },
            new SecurityFinding
            {
                AssetType = "host", AssetId = windowsHost.Id.ToString(), AssetName = windowsHost.Hostname,
                CveId = "CVE-2026-0003", Title = "t3", PackageName = "cryptopp", Severity = "High",
                Status = "Open", Source = "agent_native", Fingerprint = "f3",
            },
            new SecurityFinding
            {
                AssetType = "host", AssetId = unhealthyHost.Id.ToString(), AssetName = unhealthyHost.Hostname,
                CveId = "CVE-2026-0003", Title = "t4", PackageName = "openssl", Severity = "High",
                Status = "Open", Source = "agent_native", Fingerprint = "f4",
            },
            // Non-host asset with the same CVE must NOT appear.
            new SecurityFinding
            {
                AssetType = "workload", AssetId = "default/ns/app", AssetName = "app",
                CveId = "CVE-2026-0003", Title = "t5", PackageName = "openssl", Severity = "High",
                Status = "Open", Source = "trivy", Fingerprint = "f5",
            });
        await db.SaveChangesAsync();

        var service = new SecurityAuditService(
            fixture.Provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SecurityAuditService>.Instance);

        var result = await service.GetCveAffectedHostsAsync("cve-2026-0003");

        Assert.Equal(3, result.TotalHosts);
        Assert.Equal(1, result.WindowsHostCount);
        Assert.Equal(2, result.LinuxHostCount);

        var deduped = result.Hosts.Single(h => h.Hostname == "linux-01");
        Assert.Equal(2, deduped.Findings.Count); // both packages on one host row
        Assert.Equal("linux", deduped.OsType);

        var unhealthy = result.Hosts.Single(h => h.Hostname == "linux-unhealthy");
        Assert.False(unhealthy.AuthHealthy);
        // No AgentConnectionManager in the fixture and no LastSeenAt stamp:
        // the fallback reports the host as offline.
        Assert.False(unhealthy.AgentOnline);

        // OS filter.
        var linuxOnly = await service.GetCveAffectedHostsAsync("CVE-2026-0003", osType: "linux");
        Assert.Equal(2, linuxOnly.TotalHosts);
        Assert.All(linuxOnly.Hosts, h => Assert.Equal("linux", h.OsType));
    }

    [Fact]
    public async Task QueryFindings_CveIdFilterIsExactCaseInsensitive()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();
        db.SecurityFindings.AddRange(
            new SecurityFinding
            {
                AssetType = "host", AssetId = Guid.NewGuid().ToString(), AssetName = "h",
                CveId = "CVE-2026-0004", Title = "t", PackageName = "p", Severity = "High",
                Status = "Open", Source = "agent_native", Fingerprint = "f1",
            },
            new SecurityFinding
            {
                AssetType = "host", AssetId = Guid.NewGuid().ToString(), AssetName = "h",
                CveId = "CVE-2026-00044", Title = "t", PackageName = "p", Severity = "High",
                Status = "Open", Source = "agent_native", Fingerprint = "f2",
            });
        await db.SaveChangesAsync();

        var service = new SecurityAuditService(
            fixture.Provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SecurityAuditService>.Instance);

        var exact = await service.QueryFindingsAsync(cveId: "cve-2026-0004");
        Assert.Single(exact.Items);
        Assert.All(exact.Items, f => Assert.Equal("CVE-2026-0004", f.CveId));
    }

    // -----------------------------------------------------------------
    // Execution dispatcher: lease helpers + orphan recovery
    // -----------------------------------------------------------------

    [Fact]
    public async Task TryMarkHostRunningAsync_GuardsOnPendingStatus()
    {
        // Review blocker #3: the Pending -> Running mark must be conditional.
        // A row converged by a concurrent CancelRunAsync (any pod) must never
        // be resurrected — the dispatcher aborts dispatch when the guard fails.
        using var fixture = new RemediationFixture();
        var host = fixture.AddHost("guard-host", "linux_debian");

        Guid runHostId;
        using (var seedDb = fixture.CreateDb())
        {
            var run = new ScriptRun
            {
                Title = "guard", OsType = "linux", Shell = "sh", ScriptBody = "echo x",
                ScriptSha256 = new string('g', 64), Status = ScriptRunStatuses.Approved, CreatedBy = "agent",
            };
            var row = new ScriptRunHost
            {
                HostId = host.Id, HostnameSnapshot = "guard-host", OsTypeSnapshot = "linux",
                Status = ScriptRunHostStatuses.Pending,
            };
            run.Hosts.Add(row);
            seedDb.ScriptRuns.Add(run);
            await seedDb.SaveChangesAsync();
            runHostId = row.Id;
        }

        using var db = fixture.CreateDb();
        var startedAt = DateTimeOffset.UtcNow;

        // Pending row: the guarded transition succeeds...
        Assert.True(await RemediationExecutionDispatcher.TryMarkHostRunningAsync(
            db, runHostId, Guid.NewGuid(), startedAt, CancellationToken.None));

        // ...and a second mark (row now Running) affects nothing.
        Assert.False(await RemediationExecutionDispatcher.TryMarkHostRunningAsync(
            db, runHostId, Guid.NewGuid(), startedAt, CancellationToken.None));

        // A Cancelled row (CancelRunAsync's verdict) is never resurrected.
        await db.ScriptRunHosts.Where(h => h.Id == runHostId)
            .ExecuteUpdateAsync(s => s.SetProperty(h => h.Status, ScriptRunHostStatuses.Cancelled));
        Assert.False(await RemediationExecutionDispatcher.TryMarkHostRunningAsync(
            db, runHostId, Guid.NewGuid(), startedAt, CancellationToken.None));

        var final = await db.ScriptRunHosts.AsNoTracking().SingleAsync(h => h.Id == runHostId);
        Assert.Equal(ScriptRunHostStatuses.Cancelled, final.Status);
    }

    [Fact]
    public async Task Dispatcher_RunCancelledMidExecution_RoutesCancelCommandAndConverges()
    {
        // Review blocker #3 (end-to-end): a run cancelled externally while its
        // script is in flight must (a) route CANCEL_COMMAND for the agent job
        // (the service's own command may have raced ahead of the agent's job
        // creation and been lost), (b) never resurrect the Cancelled row, and
        // (c) converge the run to Cancelled.
        using var fixture = new RemediationFixture();
        var host = fixture.AddHost("cancel-mid-host", "linux_debian");

        Guid runId;
        using (var seedDb = fixture.CreateDb())
        {
            var run = new ScriptRun
            {
                Title = "cancel-mid", OsType = "linux", Shell = "sh", ScriptBody = "echo hi",
                ScriptSha256 = new string('c', 64), Status = ScriptRunStatuses.Approved, CreatedBy = "agent",
            };
            run.Hosts.Add(new ScriptRunHost
            {
                HostId = host.Id, HostnameSnapshot = "cancel-mid-host", OsTypeSnapshot = "linux",
            });
            seedDb.ScriptRuns.Add(run);
            await seedDb.SaveChangesAsync();
            runId = run.Id;
        }

        var dispatcher = new RemediationExecutionDispatcher(
            fixture.Provider.GetRequiredService<IServiceScopeFactory>(),
            fixture.CommandExecutor,
            NullLogger<RemediationExecutionDispatcher>.Instance);

        // The script dispatches and keeps "running" until the test flips the
        // run to Cancelled externally.
        fixture.CommandExecutor.StartResponder = _ => new AgentDetachedCommandResponse
        {
            Accepted = true,
            State = "running",
        };
        fixture.CommandExecutor.PollResponder = (_, _) => new AgentDetachedCommandResponse
        {
            Accepted = true,
            State = "running",
        };

        dispatcher.Enqueue(runId);

        using var verifyDb = fixture.CreateDb();

        // Wait for dispatch (host Running) and capture the agent job id.
        var deadline = DateTime.UtcNow.AddSeconds(15);
        ScriptRunHost? runningRow = null;
        while (DateTime.UtcNow < deadline)
        {
            runningRow = await verifyDb.ScriptRunHosts.AsNoTracking()
                .FirstOrDefaultAsync(h => h.ScriptRunId == runId);
            if (runningRow is { Status: ScriptRunHostStatuses.Running })
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.NotNull(runningRow);
        Assert.Equal(ScriptRunHostStatuses.Running, runningRow!.Status);
        Assert.Single(fixture.CommandExecutor.StartResponses);
        var agentJobId = runningRow.AgentJobId;

        // Simulate CancelRunAsync committing on any pod: run -> Cancelled and
        // host -> Cancelled (its own CANCEL_COMMAND delivery is not assumed —
        // the dispatcher's per-cycle guard must cover it).
        using (var cancelDb = fixture.CreateDb())
        {
            var runRow = await cancelDb.ScriptRuns.SingleAsync(r => r.Id == runId);
            runRow.Status = ScriptRunStatuses.Cancelled;
            var hostRow = await cancelDb.ScriptRunHosts.SingleAsync(h => h.ScriptRunId == runId);
            hostRow.Status = ScriptRunHostStatuses.Cancelled;
            await cancelDb.SaveChangesAsync();
        }

        // The dispatcher's per-cycle run-status guard must detect the cancel
        // and route CANCEL_COMMAND for the in-flight job...
        var cancelDeadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < cancelDeadline && fixture.CommandExecutor.CancelledCommands.Count == 0)
        {
            await Task.Delay(100);
        }

        Assert.Contains(fixture.CommandExecutor.CancelledCommands,
            c => c.HostId == host.Id && c.JobId == agentJobId && c.Command == "remediation_script");

        // ...and converge: the host row stays Cancelled (never resurrected).
        var finalRow = await verifyDb.ScriptRunHosts.AsNoTracking()
            .FirstAsync(h => h.ScriptRunId == runId);
        Assert.Equal(ScriptRunHostStatuses.Cancelled, finalRow.Status);

        // The run converges to Cancelled (the guarded run write never downgrades).
        var finalRun = await verifyDb.ScriptRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
        Assert.Equal(ScriptRunStatuses.Cancelled, finalRun.Status);
    }

    [Fact]
    public void ResolveLogDelivery_ServesArchivedStreamEvenWhenSiblingFailed()
    {
        // Review blocker #2: a failed sibling stream (aggregate status
        // 'Failed') must never block a validly archived stream — the requested
        // stream's OWN archive key is the source of truth.
        var runHost = new ScriptRunHost
        {
            ScriptRunId = Guid.NewGuid(),
            HostId = Guid.NewGuid(),
            HostnameSnapshot = "h",
            OsTypeSnapshot = "linux",
            LogArchiveStatus = ScriptLogArchiveStatuses.Failed,
            LogArchiveError = "stderr: archive store unreachable",
            StdoutArchiveKey = "run/host/stdout.log.gz",
            // StderrArchiveKey stays null (stderr's upload failed).
        };

        var stdout = RemediationEndpoints.ResolveLogDelivery(runHost, "stdout");
        Assert.Equal("run/host/stdout.log.gz", stdout.Key);
        Assert.Null(stdout.ConflictMessage);

        var stderr = RemediationEndpoints.ResolveLogDelivery(runHost, "stderr");
        Assert.Null(stderr.Key);
        Assert.NotNull(stderr.ConflictMessage);

        // No key + non-Failed status -> plain NotFound (nothing archived yet).
        runHost.LogArchiveStatus = ScriptLogArchiveStatuses.Pending;
        runHost.LogArchiveError = null;
        var missing = RemediationEndpoints.ResolveLogDelivery(runHost, "stderr");
        Assert.Null(missing.Key);
        Assert.Null(missing.ConflictMessage);
    }

    [Fact]
    public async Task Dispatcher_StopAsync_IsIdempotentAndDisposalSafe()
    {
        // CI regression (PR #44 backend job): WebApplicationFactory test
        // teardown re-entered Host.StopAsync, and the second StopAsync called
        // Cancel() on the already-disposed sweep CTS -> ObjectDisposedException
        // (OidcAuthAndRbacTests.GetAuthConfig_...). StopAsync must be
        // idempotent: the first call owns and disposes the CTS; later (or
        // concurrent) calls observe null and no-op.
        using var fixture = new RemediationFixture();
        var dispatcher = new RemediationExecutionDispatcher(
            fixture.Provider.GetRequiredService<IServiceScopeFactory>(),
            fixture.CommandExecutor,
            NullLogger<RemediationExecutionDispatcher>.Instance);

        await dispatcher.StartAsync(CancellationToken.None);
        await dispatcher.StopAsync(CancellationToken.None);

        // Repeated stops must not throw (the pre-fix code threw
        // ObjectDisposedException on the second call).
        await dispatcher.StopAsync(CancellationToken.None);
        await dispatcher.StopAsync(CancellationToken.None);

        // The dispatcher still tolerates a stop without a preceding start.
        var fresh = new RemediationExecutionDispatcher(
            fixture.Provider.GetRequiredService<IServiceScopeFactory>(),
            fixture.CommandExecutor,
            NullLogger<RemediationExecutionDispatcher>.Instance);
        await fresh.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task LeaseHelpers_AcquireRenewReleasePerHostKey()
    {
        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();

        var key = "REMEDIATION_HOST:" + Guid.NewGuid();

        Assert.True(await RemediationExecutionDispatcher.TryAcquireOrRenewLeaseAsync(
            db, key, "holder-a", TimeSpan.FromMinutes(2), CancellationToken.None));

        // A different holder cannot take a live lease.
        Assert.False(await RemediationExecutionDispatcher.TryAcquireOrRenewLeaseAsync(
            db, key, "holder-b", TimeSpan.FromMinutes(2), CancellationToken.None));

        // The same holder can renew.
        Assert.True(await RemediationExecutionDispatcher.TryAcquireOrRenewLeaseAsync(
            db, key, "holder-a", TimeSpan.FromMinutes(2), CancellationToken.None));

        var lease = await db.ClusterLeases.SingleAsync(l => l.LeaseKey == key);
        Assert.Equal("holder-a", lease.HolderIdentifier);
    }

    [Fact]
    public async Task HostLeaseHolder_DistinguishesConcurrentRunsOnSamePod()
    {
        // Review blocker #1: the per-host lease holder must differ per RUN even
        // within one process — a process-scoped holder let two concurrent runs
        // on the SAME pod both acquire REMEDIATION_HOST:{hostId} (acquire/
        // renew/release all match on holder), executing the script twice and
        // letting the first release delete the second run's lease.
        var runA = Guid.NewGuid();
        var runB = Guid.NewGuid();

        Assert.NotEqual(
            RemediationExecutionDispatcher.HostLeaseHolder(runA),
            RemediationExecutionDispatcher.HostLeaseHolder(runB));

        // Renewal/release by the same run still match.
        Assert.Equal(
            RemediationExecutionDispatcher.HostLeaseHolder(runA),
            RemediationExecutionDispatcher.HostLeaseHolder(runA));

        using var fixture = new RemediationFixture();
        using var db = fixture.CreateDb();

        var key = "REMEDIATION_HOST:" + Guid.NewGuid();
        var holderA = RemediationExecutionDispatcher.HostLeaseHolder(runA);
        var holderB = RemediationExecutionDispatcher.HostLeaseHolder(runB);

        // Run A acquires; run B (same pod, different run) is REJECTED while live.
        Assert.True(await RemediationExecutionDispatcher.TryAcquireOrRenewLeaseAsync(
            db, key, holderA, TimeSpan.FromMinutes(2), CancellationToken.None));
        Assert.False(await RemediationExecutionDispatcher.TryAcquireOrRenewLeaseAsync(
            db, key, holderB, TimeSpan.FromMinutes(2), CancellationToken.None));

        // Run A can still renew its own lease...
        Assert.True(await RemediationExecutionDispatcher.TryAcquireOrRenewLeaseAsync(
            db, key, holderA, TimeSpan.FromMinutes(2), CancellationToken.None));

        // ...and run A's release removes the lease.
        await db.ClusterLeases
            .Where(l => l.LeaseKey == key && l.HolderIdentifier == holderA)
            .ExecuteDeleteAsync();
        Assert.Null(await db.ClusterLeases.AsNoTracking().FirstOrDefaultAsync(l => l.LeaseKey == key));
    }

    [Fact]
    public async Task Dispatcher_ConcurrentRunsSamePodSameHost_OnlyOneDispatches()
    {
        // End-to-end proof of the per-run host lease holder: two Approved runs
        // on the same pod targeting the SAME host — the second must fail on the
        // lease instead of executing the script concurrently.
        using var fixture = new RemediationFixture();

        var sharedHost = fixture.AddHost("shared-host", "linux_debian");

        Guid runAId;
        Guid runBId;
        using (var seedDb = fixture.CreateDb())
        {
            var runA = new ScriptRun
            {
                Title = "run-a", OsType = "linux", Shell = "sh", ScriptBody = "echo a",
                ScriptSha256 = new string('a', 64), Status = ScriptRunStatuses.Approved, CreatedBy = "agent",
            };
            runA.Hosts.Add(new ScriptRunHost { HostId = sharedHost.Id, HostnameSnapshot = "shared-host", OsTypeSnapshot = "linux" });

            var runB = new ScriptRun
            {
                Title = "run-b", OsType = "linux", Shell = "sh", ScriptBody = "echo b",
                ScriptSha256 = new string('b', 64), Status = ScriptRunStatuses.Approved, CreatedBy = "agent",
            };
            runB.Hosts.Add(new ScriptRunHost { HostId = sharedHost.Id, HostnameSnapshot = "shared-host", OsTypeSnapshot = "linux" });

            seedDb.ScriptRuns.AddRange(runA, runB);
            await seedDb.SaveChangesAsync();
            runAId = runA.Id;
            runBId = runB.Id;
        }

        var dispatcher = new RemediationExecutionDispatcher(
            fixture.Provider.GetRequiredService<IServiceScopeFactory>(),
            fixture.CommandExecutor,
            NullLogger<RemediationExecutionDispatcher>.Instance);

        // Run A's polls block until the test releases them, so run A holds the
        // host lease (host row 'Running') while run B attempts the same host.
        var releasePoll = new TaskCompletionSource<AgentDetachedCommandResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.CommandExecutor.StartResponder = _ => new AgentDetachedCommandResponse
        {
            Accepted = true,
            State = "running",
        };
        fixture.CommandExecutor.PollAsyncResponder = (_, _) => releasePoll.Task;

        dispatcher.Enqueue(runAId);

        using var verifyDb = fixture.CreateDb();

        // Wait for run A to dispatch and enter its blocking poll loop.
        var deadline = DateTime.UtcNow.AddSeconds(15);
        ScriptRunHost? runAHost = null;
        while (DateTime.UtcNow < deadline)
        {
            runAHost = await verifyDb.ScriptRunHosts.AsNoTracking()
                .FirstOrDefaultAsync(h => h.ScriptRunId == runAId);
            if (runAHost is { Status: ScriptRunHostStatuses.Running })
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.NotNull(runAHost);
        Assert.Equal(ScriptRunHostStatuses.Running, runAHost!.Status);

        // Run B targets the same host on the same pod: the per-host lease must
        // reject it (pre-fix the shared process-scoped holder let BOTH acquire).
        dispatcher.Enqueue(runBId);

        ScriptRunHost? runBHost = null;
        deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            runBHost = await verifyDb.ScriptRunHosts.AsNoTracking()
                .FirstOrDefaultAsync(h => h.ScriptRunId == runBId);
            if (runBHost is { Status: not ScriptRunHostStatuses.Pending })
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.NotNull(runBHost);
        Assert.Equal(ScriptRunHostStatuses.Failed, runBHost!.Status);
        Assert.Contains("lease", runBHost.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Only run A ever dispatched a script.
        Assert.Single(fixture.CommandExecutor.StartResponses);

        // Release run A and let it converge cleanly.
        releasePoll.TrySetResult(new AgentDetachedCommandResponse
        {
            Accepted = true,
            State = "completed",
            ExitCode = 0,
            NextStdoutOffset = 6,
            StdoutBytes = 6,
        });

        deadline = DateTime.UtcNow.AddSeconds(15);
        ScriptRun? runAConverged = null;
        while (DateTime.UtcNow < deadline)
        {
            runAConverged = await verifyDb.ScriptRuns.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == runAId);
            if (runAConverged is { Status: ScriptRunStatuses.Completed })
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.Equal(ScriptRunStatuses.Completed, runAConverged?.Status);

        // Run A released its host lease on convergence.
        Assert.False(await verifyDb.ClusterLeases.AsNoTracking()
            .AnyAsync(l => l.LeaseKey == "REMEDIATION_HOST:" + sharedHost.Id));
    }

    [Fact]
    public async Task Dispatcher_RecoverOrphanedRuns_ConvergesStaleRunningHostsAndResumesPending()
    {
        using var fixture = new RemediationFixture();

        var hostA = fixture.AddHost("host-a", "linux_debian");
        var hostB = fixture.AddHost("host-b", "linux_debian");

        using (var seedDb = fixture.CreateDb())
        {
            var run = new ScriptRun
            {
                Title = "orphaned",
                OsType = "linux",
                Shell = "sh",
                ScriptBody = "echo hi",
                ScriptSha256 = new string('b', 64),
                Status = ScriptRunStatuses.Running,
                CreatedBy = "agent",
                // High threshold: the orphan-converged host-a must NOT halt the
                // resumed rollout of host-b (default 1 would stop after one failure).
                StopOnFailureThreshold = 5,
            };
            run.Hosts.Add(new ScriptRunHost { HostId = hostA.Id, HostnameSnapshot = "host-a", OsTypeSnapshot = "linux", Status = ScriptRunHostStatuses.Running, LastHeartbeatAt = DateTimeOffset.UtcNow.AddHours(-2) });
            run.Hosts.Add(new ScriptRunHost { HostId = hostB.Id, HostnameSnapshot = "host-b", OsTypeSnapshot = "linux", Status = ScriptRunHostStatuses.Pending });
            seedDb.ScriptRuns.Add(run);
            await seedDb.SaveChangesAsync();

            // No run lease row at all → the run is orphaned (owner pod crashed).
        }

        var dispatcher = new RemediationExecutionDispatcher(
            fixture.Provider.GetRequiredService<IServiceScopeFactory>(),
            fixture.CommandExecutor,
            NullLogger<RemediationExecutionDispatcher>.Instance);

        // The stub executor converges every host immediately.
        fixture.CommandExecutor.PollResponder = (_, _) => new AgentDetachedCommandResponse
        {
            Accepted = true,
            State = "completed",
            ExitCode = 0,
            NextStdoutOffset = 8,
            StdoutBytes = 8,
        };

        await dispatcher.RecoverOrphanedRunsAsync(CancellationToken.None);

        // Bounded-deadline wait for the resumed run to converge (no fixed sleeps).
        using var verifyDb = fixture.CreateDb();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        ScriptRun? converged = null;
        while (DateTime.UtcNow < deadline)
        {
            converged = await verifyDb.ScriptRuns
                .AsNoTracking()
                .Include(r => r.Hosts)
                .FirstOrDefaultAsync();

            if (converged is not null &&
                converged.Status is ScriptRunStatuses.Completed or ScriptRunStatuses.CompletedWithErrors or ScriptRunStatuses.Failed)
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.NotNull(converged);

        var hostARow = converged!.Hosts.Single(h => h.HostId == hostA.Id);
        var hostBRow = converged.Hosts.Single(h => h.HostId == hostB.Id);

        // The orphaned Running host was converged to Failed by recovery (a
        // partially executed remediation script is never blindly re-dispatched),
        // and the Pending host was resumed and completed → mixed verdict.
        Assert.Equal(ScriptRunHostStatuses.Failed, hostARow.Status);
        Assert.Contains("Orphaned", hostARow.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(ScriptRunHostStatuses.Succeeded, hostBRow.Status);
        Assert.Equal(ScriptRunStatuses.CompletedWithErrors, converged.Status);
    }

    [Fact]
    public async Task Dispatcher_CanaryFailureStopsRolloutBeforeRemainingHosts()
    {
        using var fixture = new RemediationFixture();

        var canaryHost = fixture.AddHost("canary-host", "linux_debian");
        var otherHost = fixture.AddHost("other-host", "linux_debian");

        Guid runId;
        using (var seedDb = fixture.CreateDb())
        {
            var run = new ScriptRun
            {
                Title = "canary-fail",
                OsType = "linux",
                Shell = "sh",
                ScriptBody = "echo hi",
                ScriptSha256 = new string('c', 64),
                Status = ScriptRunStatuses.Approved,
                CreatedBy = "agent",
                CanaryFirst = true,
                MaxConcurrency = 1,
                StopOnFailureThreshold = 1,
            };
            run.Hosts.Add(new ScriptRunHost { HostId = canaryHost.Id, HostnameSnapshot = "canary-host", OsTypeSnapshot = "linux", IsCanary = true, ExecutionOrder = 0 });
            run.Hosts.Add(new ScriptRunHost { HostId = otherHost.Id, HostnameSnapshot = "other-host", OsTypeSnapshot = "linux", IsCanary = false, ExecutionOrder = 1 });
            seedDb.ScriptRuns.Add(run);
            await seedDb.SaveChangesAsync();
            runId = run.Id;
        }

        var dispatcher = new RemediationExecutionDispatcher(
            fixture.Provider.GetRequiredService<IServiceScopeFactory>(),
            fixture.CommandExecutor,
            NullLogger<RemediationExecutionDispatcher>.Instance);

        // The canary fails; the remaining host must NEVER be dispatched.
        fixture.CommandExecutor.StartResponder = hostId => hostId == canaryHost.Id
            ? new AgentDetachedCommandResponse { Accepted = true, State = "running" }
            : new AgentDetachedCommandResponse { Accepted = true, State = "running" };
        fixture.CommandExecutor.PollResponder = (_, _) => new AgentDetachedCommandResponse
        {
            Accepted = true,
            State = "failed",
            ExitCode = 1,
            Error = "script exited non-zero",
        };

        dispatcher.Enqueue(runId);

        using var verifyDb = fixture.CreateDb();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        ScriptRun? converged = null;
        while (DateTime.UtcNow < deadline)
        {
            converged = await verifyDb.ScriptRuns.AsNoTracking().Include(r => r.Hosts).FirstOrDefaultAsync(r => r.Id == runId);
            if (converged is not null && converged.Status is not (ScriptRunStatuses.Approved or ScriptRunStatuses.Running))
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.NotNull(converged);
        Assert.Equal(ScriptRunStatuses.Failed, converged!.Status);

        var canaryRow = converged.Hosts.Single(h => h.HostId == canaryHost.Id);
        var otherRow = converged.Hosts.Single(h => h.HostId == otherHost.Id);
        Assert.Equal(ScriptRunHostStatuses.Failed, canaryRow.Status);
        Assert.Equal(ScriptRunHostStatuses.Cancelled, otherRow.Status);
        Assert.Contains("Canary", otherRow.ErrorMessage ?? string.Empty, StringComparison.Ordinal);

        // Only the canary was ever dispatched.
        Assert.Single(fixture.CommandExecutor.StartResponses);
    }

    [Fact]
    public async Task Dispatcher_AuthUnhealthyHostIsMarkedAuthFailedBeforeDispatch()
    {
        using var fixture = new RemediationFixture();

        var unhealthyHost = fixture.AddHost("unhealthy-host", "linux_debian", authUnhealthy: true);

        Guid runId;
        using (var seedDb = fixture.CreateDb())
        {
            var run = new ScriptRun
            {
                Title = "auth-fail",
                OsType = "linux",
                Shell = "sh",
                ScriptBody = "echo hi",
                ScriptSha256 = new string('d', 64),
                Status = ScriptRunStatuses.Approved,
                CreatedBy = "agent",
            };
            run.Hosts.Add(new ScriptRunHost { HostId = unhealthyHost.Id, HostnameSnapshot = "unhealthy-host", OsTypeSnapshot = "linux" });
            seedDb.ScriptRuns.Add(run);
            await seedDb.SaveChangesAsync();
            runId = run.Id;
        }

        var dispatcher = new RemediationExecutionDispatcher(
            fixture.Provider.GetRequiredService<IServiceScopeFactory>(),
            fixture.CommandExecutor,
            NullLogger<RemediationExecutionDispatcher>.Instance);

        dispatcher.Enqueue(runId);

        using var verifyDb = fixture.CreateDb();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        ScriptRunHost? hostRow = null;
        while (DateTime.UtcNow < deadline)
        {
            hostRow = await verifyDb.ScriptRunHosts.AsNoTracking().FirstOrDefaultAsync(h => h.ScriptRunId == runId);
            if (hostRow is not null && hostRow.Status != ScriptRunHostStatuses.Pending)
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.NotNull(hostRow);
        Assert.Equal(ScriptRunHostStatuses.AuthFailed, hostRow!.Status);
        Assert.Contains("get_host_auth_health", hostRow.ErrorMessage ?? string.Empty, StringComparison.Ordinal);

        // No script was ever dispatched to the unhealthy host.
        Assert.Empty(fixture.CommandExecutor.StartResponses);
    }
}