using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.SecurityAudit;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Coverage for the configurable SBOM exclude patterns:
///  - <see cref="SbomExcludePatternValidator"/> normalization/validation/JSON helpers,
///  - PUT /api/v1/security/settings  (global SbomExtraExcludes: save / 400 / clear / preserve),
///  - PATCH /api/v1/hosts/{hostId}/sbom-settings (per-host excludes: partial-update semantics,
///    clear, 400 invalid, 404 unknown host),
///  - GET /api/v1/security/sboms (SbomExcludePatterns projection).
///
/// Runs on the in-memory TestServer against SQLite (dual-topology portable, no
/// Docker/Postgres required), mirroring SbomCancelEndpointTests.
/// </summary>
public class SbomExcludePatternsTests : IAsyncLifetime
{
    /// <summary>
    /// Stub dispatcher for fixtures that map the SBOM endpoints but never
    /// dispatch (this suite covers excludes/settings/upload projections).
    /// </summary>
    private sealed class NoOpSbomDispatcher : ISbomCollectionDispatcher
    {
        public bool TryDispatch(Guid hostId, string hostname, string trigger, SbomCollectOptions? options = null) => true;
        public Task<bool> CancelAsync(Guid hostId, CancellationToken ct = default) => Task.FromResult(false);
        public Task<int> CancelAllAsync(CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class AdminAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public AdminAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder) : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "admin"), new Claim(ClaimTypes.Role, AuthConstants.RoleAdmin)],
                "Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    // ------------------------------------------------------------------
    // Validator unit tests (pure functions)
    // ------------------------------------------------------------------

    [Fact]
    public void Validate_NormalizesTrimsBackslashesAndDeduplicates()
    {
        var (normalized, invalid) = SbomExcludePatternValidator.Validate(new[]
        {
            "  ./data/custom/**  ",   // trimmed
            ".\\windows\\path\\**",   // backslashes -> forward slashes
            "./data/custom/**",       // duplicate (after normalization) -> dropped
            "   ",                    // blank -> dropped silently
            "",                       // blank -> dropped silently
            null!,                    // null -> dropped silently
        });

        Assert.Empty(invalid);
        Assert.Equal(new[] { "./data/custom/**", "./windows/path/**" }, normalized);
    }

    [Fact]
    public void Validate_RejectsInvalidPatterns()
    {
        var (normalized, invalid) = SbomExcludePatternValidator.Validate(new[]
        {
            "./ok/**",
            "/proc/**",                                  // absolute path
            "C:\\foo\\**",                               // drive letter (colon after normalization)
            "./bad\x01char/**",                          // control character
            "var/lib/**",                                // missing './', '*/', '**/' prefix
            "./" + new string('x', SbomExcludePatternValidator.MaxPatternLength), // over length cap
        });

        Assert.Equal(new[] { "./ok/**" }, normalized);
        Assert.Equal(5, invalid.Count);
        Assert.Contains("/proc/**", invalid);
        Assert.Contains("C:/foo/**", invalid);
    }

    [Fact]
    public void ValidateOrThrow_ThrowsWithInvalidListAndEnforcesCountCap()
    {
        // Valid input passes through normalized.
        var ok = SbomExcludePatternValidator.ValidateOrThrow(new[] { "./a/**", "./a/**" }, "test scope");
        Assert.Equal(new[] { "./a/**" }, ok);

        // Invalid patterns throw with the offending list in the message.
        var ex = Assert.Throws<ArgumentException>(
            () => SbomExcludePatternValidator.ValidateOrThrow(new[] { "./ok/**", "/abs/**" }, "global SBOM extra excludes"));
        Assert.Contains("/abs/**", ex.Message);
        Assert.Contains("global SBOM extra excludes", ex.Message);

        // Count cap: MaxPatternsPerScope + 1 distinct valid patterns throws.
        var tooMany = Enumerable.Range(0, SbomExcludePatternValidator.MaxPatternsPerScope + 1)
            .Select(i => $"./pattern-{i:000}/**")
            .ToArray();
        var capEx = Assert.Throws<ArgumentException>(
            () => SbomExcludePatternValidator.ValidateOrThrow(tooMany, "host SBOM excludes"));
        Assert.Contains("max 50", capEx.Message);
    }

    [Fact]
    public void PatternJsonHelpers_RoundTripAndTolerateLegacyValues()
    {
        var patterns = new[] { "./data/custom/**", "./shared/**" };
        var json = SbomExcludePatternValidator.SerializePatterns(patterns);
        Assert.NotNull(json);
        Assert.Equal(patterns, SbomExcludePatternValidator.DeserializePatterns(json));

        // Empty/null serialize to null (the column stays nullable + compact).
        Assert.Null(SbomExcludePatternValidator.SerializePatterns(Array.Empty<string>()));
        Assert.Null(SbomExcludePatternValidator.SerializePatterns(null));

        // Legacy/corrupt values deserialize to an empty list, never throw.
        Assert.Empty(SbomExcludePatternValidator.DeserializePatterns(null));
        Assert.Empty(SbomExcludePatternValidator.DeserializePatterns(""));
        Assert.Empty(SbomExcludePatternValidator.DeserializePatterns("not-json"));
        Assert.Empty(SbomExcludePatternValidator.DeserializePatterns("""{"wrong":"shape"}"""));
    }

    // ------------------------------------------------------------------
    // Endpoint tests (TestServer + SQLite)
    // ------------------------------------------------------------------

    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;

    public async Task InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"cp-sbom-excludes-{Guid.NewGuid():N}.db");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddLogging();
        builder.Services.AddOptions();
        builder.Services.AddDbContext<ControlPlaneDbContext>(opts => opts.UseSqlite($"Data Source={_dbPath}"));
        builder.Services.AddScoped<ISecurityAuditService, SecurityAuditService>();
        builder.Services.AddSingleton<AgentConnectionManager>(sp =>
            new AgentConnectionManager(sp.GetRequiredService<ILogger<AgentConnectionManager>>()));
        // Unified agent auth (Option A) + the SBOM dispatcher are now endpoint
        // dependencies of MapHostSbomEndpoints; this fixture exercises the
        // keyless-mode upload path (Bearer {hostId}) and never dispatches, so a
        // default-constructed auth service and an always-true stub suffice.
        builder.Services.AddSingleton<AgentAuthenticationService>();
        builder.Services.AddSingleton<ISbomCollectionDispatcher, NoOpSbomDispatcher>();

        builder.Services.AddAuthentication("Test")
            .AddScheme<AuthenticationSchemeOptions, AdminAuthHandler>("Test", _ => { });
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthConstants.RequireAdmin, p => p.RequireRole(AuthConstants.RoleAdmin));
            options.AddPolicy(AuthConstants.RequireOperator, p => p.RequireRole(AuthConstants.RoleAdmin, AuthConstants.RoleOperator));
            options.AddPolicy(AuthConstants.RequireViewer, p => p.RequireRole(AuthConstants.RoleAdmin, AuthConstants.RoleOperator, AuthConstants.RoleViewer));
        });

        _app = builder.Build();

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Database.EnsureCreated();

            var withExcludes = new HostEntity { Hostname = "sbom-excl-01", IpAddress = "10.9.9.1", OsFamily = "linux_ubuntu" };
            withExcludes.Agent.Installed = true;
            withExcludes.Agent.SbomExcludePatternsJson = """["./data/custom/**","./host-only/**"]""";

            var withoutExcludes = new HostEntity { Hostname = "sbom-excl-02", IpAddress = "10.9.9.2", OsFamily = "linux_ubuntu" };
            withoutExcludes.Agent.Installed = true;

            db.Hosts.AddRange(withExcludes, withoutExcludes);
            db.SaveChanges();
        }

        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapSecurityAuditEndpoints();
        _app.MapHostSbomEndpoints();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        if (File.Exists(_dbPath))
        {
            try { File.Delete(_dbPath); } catch { }
        }
    }

    private async Task<Guid> HostIdByNameAsync(string hostname)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        return await db.Hosts.AsNoTracking().Where(h => h.Hostname == hostname).Select(h => h.Id).FirstAsync();
    }

    private async Task<JsonDocument> GetSettingsAsync()
    {
        var response = await _client.GetAsync("/api/v1/security/settings");
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    // --- PUT /api/v1/security/settings ---------------------------------

    [Fact]
    public async Task PutSettings_SavesValidExtraExcludes()
    {
        var response = await _client.PutAsJsonAsync("/api/v1/security/settings", new
        {
            enabled = true,
            sbomExtraExcludes = new[] { "./data/custom/**", "  ./shared\\path/**  " },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var excludes = doc.RootElement.GetProperty("sbomExtraExcludes").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(new[] { "./data/custom/**", "./shared/path/**" }, excludes);

        // The normalized list survives a refetch (persisted in the settings JSON blob).
        using var refetched = await GetSettingsAsync();
        var persisted = refetched.RootElement.GetProperty("sbomExtraExcludes").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(new[] { "./data/custom/**", "./shared/path/**" }, persisted);
    }

    [Fact]
    public async Task PutSettings_InvalidExtraExcludes_Returns400AndKeepsPersistedValue()
    {
        // Seed a valid persisted list first.
        var seed = await _client.PutAsJsonAsync("/api/v1/security/settings", new
        {
            sbomExtraExcludes = new[] { "./seeded/**" },
        });
        Assert.Equal(HttpStatusCode.OK, seed.StatusCode);

        // An update mixing valid + invalid patterns is rejected wholesale.
        var response = await _client.PutAsJsonAsync("/api/v1/security/settings", new
        {
            sbomExtraExcludes = new[] { "./ok/**", "/absolute/**", "C:\\drive\\**" },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var message = doc.RootElement.GetProperty("message").GetString()!;
        Assert.Contains("/absolute/**", message, StringComparison.Ordinal);
        Assert.Contains("C:/drive/**", message, StringComparison.Ordinal);

        // The persisted value is unchanged.
        using var refetched = await GetSettingsAsync();
        var persisted = refetched.RootElement.GetProperty("sbomExtraExcludes").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(new[] { "./seeded/**" }, persisted);
    }

    [Fact]
    public async Task PutSettings_EmptyList_ClearsExcludes_OmittedPreserves()
    {
        await _client.PutAsJsonAsync("/api/v1/security/settings", new
        {
            sbomExtraExcludes = new[] { "./seeded/**", "./more/**" },
        });

        // Omitting the field preserves the persisted list (partial update).
        var preserved = await _client.PutAsJsonAsync("/api/v1/security/settings", new { intervalHours = 12 });
        Assert.Equal(HttpStatusCode.OK, preserved.StatusCode);
        using (var doc = JsonDocument.Parse(await preserved.Content.ReadAsStringAsync()))
        {
            var list = doc.RootElement.GetProperty("sbomExtraExcludes").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Equal(new[] { "./seeded/**", "./more/**" }, list);
        }

        // An empty list explicitly clears it.
        var cleared = await _client.PutAsJsonAsync("/api/v1/security/settings", new
        {
            sbomExtraExcludes = Array.Empty<string>(),
        });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        using var clearedDoc = JsonDocument.Parse(await cleared.Content.ReadAsStringAsync());
        Assert.Equal(0, clearedDoc.RootElement.GetProperty("sbomExtraExcludes").GetArrayLength());
    }

    // --- PATCH /api/v1/hosts/{hostId}/sbom-settings ---------------------

    [Fact]
    public async Task PatchSbomSettings_ToggleOnly_PreservesExcludePatterns()
    {
        var hostId = await HostIdByNameAsync("sbom-excl-01");

        var response = await _client.PatchAsJsonAsync($"/api/v1/hosts/{hostId}/sbom-settings", new
        {
            sbomScanEnabled = false,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("sbomScanEnabled").GetBoolean());
        var patterns = doc.RootElement.GetProperty("sbomExcludePatterns").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(new[] { "./data/custom/**", "./host-only/**" }, patterns);
    }

    [Fact]
    public async Task PatchSbomSettings_ExcludesOnly_PreservesToggle()
    {
        var hostId = await HostIdByNameAsync("sbom-excl-02");

        // Disable first so the "toggle untouched" assertion is meaningful.
        await _client.PatchAsJsonAsync($"/api/v1/hosts/{hostId}/sbom-settings", new { sbomScanEnabled = false });

        var response = await _client.PatchAsJsonAsync($"/api/v1/hosts/{hostId}/sbom-settings", new
        {
            sbomExcludePatterns = new[] { " ./new/only/** ", "./new/only/**" }, // trim + dedup
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        // Toggle untouched by the excludes-only update: still disabled from the
        // PATCH above (proves "preserve", not "reset to the enabled default").
        Assert.False(doc.RootElement.GetProperty("sbomScanEnabled").GetBoolean());
        var patterns = doc.RootElement.GetProperty("sbomExcludePatterns").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(new[] { "./new/only/**" }, patterns);
    }

    [Fact]
    public async Task PatchSbomSettings_EmptyList_ClearsExcludePatterns()
    {
        var hostId = await HostIdByNameAsync("sbom-excl-01");

        var response = await _client.PatchAsJsonAsync($"/api/v1/hosts/{hostId}/sbom-settings", new
        {
            sbomExcludePatterns = Array.Empty<string>(),
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(0, doc.RootElement.GetProperty("sbomExcludePatterns").GetArrayLength());

        // The cleared state persists (column back to NULL).
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var host = await db.Hosts.AsNoTracking().FirstAsync(h => h.Id == hostId);
        Assert.Null(host.Agent.SbomExcludePatternsJson);
    }

    [Fact]
    public async Task PatchSbomSettings_InvalidPattern_Returns400WithInvalidList()
    {
        var hostId = await HostIdByNameAsync("sbom-excl-01");

        var response = await _client.PatchAsJsonAsync($"/api/v1/hosts/{hostId}/sbom-settings", new
        {
            sbomExcludePatterns = new[] { "./ok/**", "/absolute/**" },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains("/absolute/**", doc.RootElement.GetProperty("message").GetString()!, StringComparison.Ordinal);
        var invalid = doc.RootElement.GetProperty("invalidPatterns").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(new[] { "/absolute/**" }, invalid);

        // The persisted patterns are unchanged.
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var host = await db.Hosts.AsNoTracking().FirstAsync(h => h.Id == hostId);
        Assert.Equal("""["./data/custom/**","./host-only/**"]""", host.Agent.SbomExcludePatternsJson);
    }

    [Fact]
    public async Task PatchSbomSettings_UnknownHost_Returns404()
    {
        var response = await _client.PatchAsJsonAsync($"/api/v1/hosts/{Guid.NewGuid()}/sbom-settings", new
        {
            sbomScanEnabled = false,
        });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // --- GET /api/v1/security/sboms projection ---------------------------

    [Fact]
    public async Task GetSboms_ProjectsPerHostExcludePatterns()
    {
        var response = await _client.GetAsync("/api/v1/security/sboms");
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var hosts = doc.RootElement.GetProperty("hosts").EnumerateArray().ToList();

        var withExcludes = hosts.First(h => h.GetProperty("hostname").GetString() == "sbom-excl-01");
        var patterns = withExcludes.GetProperty("sbomExcludePatterns").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(new[] { "./data/custom/**", "./host-only/**" }, patterns);

        var withoutExcludes = hosts.First(h => h.GetProperty("hostname").GetString() == "sbom-excl-02");
        Assert.Equal(0, withoutExcludes.GetProperty("sbomExcludePatterns").GetArrayLength());
    }

    // --- Built-in default excludes & parity with Go agent ----------------

    [Fact]
    public async Task GetSbomDefaults_ReturnsLinuxWindowsAndDynamicNote()
    {
        var response = await _client.GetAsync("/api/v1/security/sboms/defaults");
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var linux = doc.RootElement.GetProperty("linux").EnumerateArray().Select(e => e.GetString()).ToArray();
        var windows = doc.RootElement.GetProperty("windows").EnumerateArray().Select(e => e.GetString()).ToArray();

        Assert.Contains("./data/replicas/**", linux);
        Assert.Contains("./AgentMesh/**", windows);
        Assert.Contains("./GitLab-Runner/**", windows);
        Assert.Contains("**/OneDrive/**", windows);
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("dynamicMountsNote").GetString()));
    }

    [Fact]
    public void SbomDefaultExcludes_MatchGoAgentCollectorLists()
    {
        // Locate src/agent/internal/sbom/collector.go from test bin directory.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? collectorPath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "agent", "internal", "sbom", "collector.go");
            if (File.Exists(candidate))
            {
                collectorPath = candidate;
                break;
            }
            dir = dir.Parent;
        }

        if (collectorPath is null) return; // skip gracefully outside full repo checkout

        var goSource = File.ReadAllText(collectorPath);
        static string[] ExtractGoSlice(string source, string name)
        {
            var start = source.IndexOf($"var {name} = []string{{", StringComparison.Ordinal);
            Assert.True(start >= 0, $"Could not find {name} in collector.go");
            var open = source.IndexOf('{', start);
            var close = source.IndexOf("\n}", open, StringComparison.Ordinal);
            Assert.True(close > open, $"Could not find closing brace for {name}");
            var block = source[(open + 1)..close];

            var entries = new List<string>();
            foreach (var rawLine in block.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("//", StringComparison.Ordinal) || line.Length == 0) continue;
                if (line.StartsWith('"'))
                {
                    var endQuote = line.IndexOf('"', 1);
                    entries.Add(line[1..endQuote]);
                }
                else if (line.StartsWith('`'))
                {
                    var endTick = line.IndexOf('`', 1);
                    entries.Add(line[1..endTick]);
                }
            }
            return entries.ToArray();
        }

        Assert.Equal(ExtractGoSlice(goSource, "unixExcludes"), SbomDefaultExcludes.UnixExcludes);
        Assert.Equal(ExtractGoSlice(goSource, "windowsExcludes"), SbomDefaultExcludes.WindowsExcludes);
    }

    [Fact]
    public void IsAuthErrorStatus_DetectsOnlyFailedHttp401()
    {
        Assert.True(HostSbomEndpoints.IsAuthErrorStatus(SbomCollectStatuses.Failed, "Process error: SBOM collection failed: API returned HTTP 401: "));
        Assert.False(HostSbomEndpoints.IsAuthErrorStatus(SbomCollectStatuses.Succeeded, "HTTP 401"));
        Assert.False(HostSbomEndpoints.IsAuthErrorStatus(SbomCollectStatuses.Failed, "syft scan timed out"));
    }

    [Fact]
    public async Task UploadSbom_PersistsDynamicExcludesHeader_AndProjectsInGetSboms()
    {
        var hostId = await HostIdByNameAsync("sbom-excl-01");
        var jsonBytes = System.Text.Encoding.UTF8.GetBytes("""{"bomFormat":"CycloneDX","specVersion":"1.6","components":[{"type":"library","name":"pkg","version":"1.0"}]}""");
        using var gzStream = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(gzStream, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        {
            gz.Write(jsonBytes);
        }
        var payload = gzStream.ToArray();

        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/agents/{hostId}/sbom")
        {
            Content = new ByteArrayContent(payload),
        };
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/gzip");
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", hostId.ToString());
        req.Headers.Add("X-Syft-Version", "1.58.0");
        req.Headers.Add("X-Syft-Dynamic-Excludes", "./data/kubelet/plugins/csi/**, /invalid/abs/**, ./var/lib/overlay/**");

        var uploadResp = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, uploadResp.StatusCode);

        var listResp = await _client.GetAsync("/api/v1/security/sboms");
        listResp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync());
        var host = doc.RootElement.GetProperty("hosts").EnumerateArray()
            .First(h => h.GetProperty("hostname").GetString() == "sbom-excl-01");

        var dynamicExcludes = host.GetProperty("dynamicExcludePatterns").EnumerateArray()
            .Select(e => e.GetString()).ToArray();
        Assert.Equal(new[] { "./data/kubelet/plugins/csi/**", "./var/lib/overlay/**" }, dynamicExcludes);
        Assert.False(host.GetProperty("hasAuthError").GetBoolean());
        Assert.Equal(SbomDefaultExcludes.UnixExcludes.Count, host.GetProperty("defaultExcludePatterns").GetArrayLength());
    }
}