using System.Net;
using System.Text.Json;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.SecurityAudit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Regression coverage for the PR #26 review findings on managed syft
/// provisioning:
///
///  1. The binary endpoint must answer HEAD as well as GET — minimal APIs do
///     NOT match HEAD on MapGet (405), which silently broke header probing in
///     the installer scripts.
///  2. Every installer script (repo files + embedded API fallbacks) must be
///     FAIL CLOSED: syft is only placed where the agent would execute it after
///     its SHA-256 has been verified, and no script may issue HEAD requests
///     (curl -I/-fsSIL, wget --spider) or install unverified binaries.
///
/// Runs on the in-memory TestServer (no Docker/Postgres required).
/// </summary>
public class SyftToolEndpointTests : IAsyncLifetime
{
    private const string FakeSha256 =
        "a1b2c3d4e5f60718293a4b5c6d7e8f90123456789abcdefabcdef0123456789";

    private sealed class FakeSyftBinaryService : ISyftBinaryService
    {
        public string BinaryPath { get; }
        public Exception? Failure { get; set; }

        public FakeSyftBinaryService()
        {
            BinaryPath = Path.Combine(Path.GetTempPath(), $"fake-syft-{Guid.NewGuid():N}");
            File.WriteAllText(BinaryPath, "#!/bin/sh\necho 'syft 1.58.0'\n");
        }

        public Task<SyftBinaryInfo> GetOrDownloadAsync(string arch, CancellationToken cancellationToken = default)
        {
            if (Failure is not null) throw Failure;
            return Task.FromResult(new SyftBinaryInfo(
                FilePath: BinaryPath,
                Version: "1.58.0",
                Arch: "linux-amd64",
                Sha256: FakeSha256,
                FileName: "syft-linux-amd64",
                SizeBytes: new FileInfo(BinaryPath).Length));
        }

        public SyftBinaryInfo? TryGetCachedMetadata(string arch) => null;
    }

    private FakeSyftBinaryService _fake = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _fake = new FakeSyftBinaryService();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddLogging();
        builder.Services.AddSingleton<ISyftBinaryService>(_fake);

        // MapAgentManagementEndpoints maps sibling endpoints whose handler
        // parameters (AgentBinaryService, MassAgentUpdateService,
        // IAgentBinarySyncService) must be DI-registered or minimal-API
        // parameter inference rejects them as "Body (Inferred)" at map time.
        // They are never invoked by these tests; throw-on-resolve stubs keep
        // the registrations honest without pulling in DB/connection managers.
        builder.Services.AddSingleton<AgentBinaryService>(_ => throw new InvalidOperationException("AgentBinaryService is not used by these tests."));
        builder.Services.AddScoped<MassAgentUpdateService>(_ => throw new InvalidOperationException("MassAgentUpdateService is not used by these tests."));
        builder.Services.AddSingleton<IAgentBinarySyncService>(_ => throw new InvalidOperationException("IAgentBinarySyncService is not used by these tests."));

        _app = builder.Build();
        _app.MapAgentManagementEndpoints();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        if (File.Exists(_fake.BinaryPath))
        {
            try { File.Delete(_fake.BinaryPath); } catch { }
        }
    }

    // ------------------------------------------------------------------
    // Binary endpoint contract (GET + HEAD + checksum metadata)
    // ------------------------------------------------------------------

    [Fact]
    public async Task SyftBinaryEndpoint_Get_ReturnsBinaryWithVerificationHeaders()
    {
        var response = await _client.GetAsync("/api/v1/agents/tools/syft/linux-amd64");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("1.58.0", response.Headers.GetValues("X-Syft-Version").Single());
        Assert.Equal(FakeSha256, response.Headers.GetValues("X-Syft-Sha256").Single());
        Assert.Contains("max-age=86400", string.Join(",", response.Headers.GetValues("Cache-Control")));
        Assert.Contains("syft-linux-amd64", response.Content.Headers.ContentDisposition?.FileNameStar
            ?? response.Content.Headers.ContentDisposition?.FileName
            ?? string.Empty, StringComparison.Ordinal);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(await File.ReadAllTextAsync(_fake.BinaryPath), body);
    }

    [Fact]
    public async Task SyftBinaryEndpoint_Head_IsAllowedAndCarriesVerificationHeaders()
    {
        // Regression: MapGet-only routing answered HEAD with 405, so installer
        // scripts could never probe X-Syft-Sha256 and silently fell through.
        using var request = new HttpRequestMessage(HttpMethod.Head, "/api/v1/agents/tools/syft/linux-amd64");
        var response = await _client.SendAsync(request, CancellationToken.None);

        Assert.NotEqual(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(FakeSha256, response.Headers.GetValues("X-Syft-Sha256").Single());
        Assert.Equal("1.58.0", response.Headers.GetValues("X-Syft-Version").Single());
    }

    [Fact]
    public async Task SyftChecksumEndpoint_ReturnsVerificationMetadata()
    {
        var response = await _client.GetAsync("/api/v1/agents/tools/syft/linux-amd64/checksum");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal("1.58.0", root.GetProperty("version").GetString());
        Assert.Equal("linux-amd64", root.GetProperty("arch").GetString());
        Assert.Equal("syft-linux-amd64", root.GetProperty("fileName").GetString());
        Assert.Equal(FakeSha256, root.GetProperty("sha256").GetString());
        Assert.True(root.GetProperty("sizeBytes").GetInt64() > 0);
    }

    [Fact]
    public async Task SyftBinaryEndpoint_UnsupportedArch_Returns400()
    {
        _fake.Failure = new NotSupportedException("Unsupported architecture 'linux-386'.");
        var response = await _client.GetAsync("/api/v1/agents/tools/syft/linux-386");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task SyftBinaryEndpoint_UpstreamFailure_Returns502()
    {
        _fake.Failure = new HttpRequestException("Upstream returned HTTP 503.");
        var response = await _client.GetAsync("/api/v1/agents/tools/syft/linux-arm64");
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
    }

    // ------------------------------------------------------------------
    // Installer scripts: fail-closed provisioning, no HEAD requests
    // (repo scripts served via the install endpoints + embedded fallbacks)
    // ------------------------------------------------------------------

    /// <summary>
    /// Invariants every Linux installer script (repo file or API fallback) must
    /// satisfy: plain GETs only for the syft endpoints, sha256 verification
    /// required before install, and no code path that places an unverified
    /// binary where the agent would execute it.
    /// </summary>
    private static void AssertFailClosedLinuxSyftProvisioning(string script)
    {
        // Issue 1: no HEAD requests anywhere (minimal-API MapGet would 405 and
        // the error was previously swallowed, leaving EXPECTED_SHA empty).
        Assert.DoesNotContain("--spider", script, StringComparison.Ordinal);
        Assert.DoesNotContain("-fsSIL", script, StringComparison.Ordinal);
        Assert.DoesNotContain("curl -I ", script, StringComparison.Ordinal);
        Assert.DoesNotContain("--head", script, StringComparison.Ordinal);

        // The script must provision syft from the API and verify the digest.
        Assert.Contains("api/v1/agents/tools/syft/", script, StringComparison.Ordinal);
        Assert.Contains("/checksum", script, StringComparison.Ordinal);
        Assert.Contains("sha256sum", script, StringComparison.Ordinal);

        // Issue 2: fail closed — the removed fail-open branch installed
        // unverified binaries; guard both its wording and its replacement.
        Assert.DoesNotContain("install anyway", script, StringComparison.Ordinal);
        Assert.DoesNotContain("checksum tool unavailable; agent will verify on use", script, StringComparison.Ordinal);
        Assert.Contains("not installing an unverified", script, StringComparison.Ordinal);
        Assert.Contains("SHA-256 verified", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServedLinuxInstallScript_IsFailClosedWithoutHeadRequests()
    {
        // GetLinuxInstallScript() resolves src/agent/scripts/install-agent.sh by
        // walking up from the test base directory, so this asserts the REPO file.
        var response = await _client.GetAsync("/api/v1/agents/install.sh");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var script = await response.Content.ReadAsStringAsync();
        AssertFailClosedLinuxSyftProvisioning(script);
    }

    [Fact]
    public void FallbackLinuxInstallScript_IsFailClosedWithoutHeadRequests()
    {
        AssertFailClosedLinuxSyftProvisioning(AgentManagementEndpoints.FallbackLinuxInstallScript);
    }

    /// <summary>
    /// Invariants every Windows installer script (repo file or API fallback)
    /// must satisfy: the digest comes from the GET response header, and a
    /// missing/mismatched digest never installs the binary.
    /// </summary>
    private static void AssertFailClosedWindowsSyftProvisioning(string script)
    {
        Assert.Contains("X-Syft-Sha256", script, StringComparison.Ordinal);
        Assert.Contains("Get-FileHash", script, StringComparison.Ordinal);

        // Fail closed on a missing header (previously installed unverified).
        Assert.Contains("not installing an unverified binary", script, StringComparison.Ordinal);
        Assert.DoesNotContain("installing without local verification", script, StringComparison.Ordinal);

        // The digest is read from the actual GET response (Invoke-WebRequest
        // -PassThru), never from a HEAD/spider probe.
        Assert.DoesNotContain("--spider", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Method.Head", script, StringComparison.Ordinal);
        Assert.Contains("Invoke-WebRequest -Uri $syftUrl", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServedWindowsInstallScript_IsFailClosed()
    {
        var response = await _client.GetAsync("/api/v1/agents/install.ps1");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var script = await response.Content.ReadAsStringAsync();
        AssertFailClosedWindowsSyftProvisioning(script);
    }

    [Fact]
    public void FallbackWindowsInstallScript_IsFailClosed()
    {
        AssertFailClosedWindowsSyftProvisioning(AgentManagementEndpoints.FallbackInstallScript);
    }

    // ------------------------------------------------------------------
    // The repo scripts and the embedded fallbacks must stay in sync on the
    // critical verification tokens (byte-equality is not required: the
    // fallbacks are condensed variants).
    // ------------------------------------------------------------------

    [Fact]
    public void RepoInstallScripts_MatchFallbackVerificationTokens()
    {
        var repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);

        var shPath = Path.Combine(repoRoot!, "src", "agent", "scripts", "install-agent.sh");
        var ps1Path = Path.Combine(repoRoot!, "src", "agent", "scripts", "install-agent.ps1");
        Assert.True(File.Exists(shPath), $"missing {shPath}");
        Assert.True(File.Exists(ps1Path), $"missing {ps1Path}");

        var repoSh = File.ReadAllText(shPath);
        var repoPs1 = File.ReadAllText(ps1Path);

        // Same verification tokens the fallbacks carry.
        Assert.Contains("tools/syft/", repoSh, StringComparison.Ordinal);
        Assert.Contains("/checksum", repoSh, StringComparison.Ordinal);
        Assert.Contains("not installing an unverified", repoSh, StringComparison.Ordinal);
        Assert.DoesNotContain("--spider", repoSh, StringComparison.Ordinal);
        Assert.DoesNotContain("-fsSIL", repoSh, StringComparison.Ordinal);

        Assert.Contains("X-Syft-Sha256", repoPs1, StringComparison.Ordinal);
        Assert.Contains("not installing an unverified binary", repoPs1, StringComparison.Ordinal);
        Assert.DoesNotContain("installing without local verification", repoPs1, StringComparison.Ordinal);
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "agent", "scripts")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }
}