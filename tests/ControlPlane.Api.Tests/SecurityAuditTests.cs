using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Notifications;
using ControlPlane.Api.Features.SecurityAudit;
using ControlPlane.Api.Features.Workloads;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using EFCore.NamingConventions;
using Microsoft.AspNetCore.Mvc.Testing;
using ControlPlane.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

public class SecurityAuditTests
{
    // -----------------------------------------------------------------
    // Severity normalization
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("Critical", "Critical")]
    [InlineData("CRITICAL", "Critical")]
    [InlineData("critical", "Critical")]
    [InlineData("Important", "High")]
    [InlineData("HIGH", "High")]
    [InlineData("Moderate", "Medium")]
    [InlineData("moderate", "Medium")]
    [InlineData("Low", "Low")]
    [InlineData("9", "Critical")]
    [InlineData("9.0", "Critical")]
    [InlineData("8.9", "High")]
    [InlineData("", "Unknown")]
    [InlineData(null, "Unknown")]
    [InlineData("garbage", "Unknown")]
    public void Normalize_MapsHeterogeneousSeverities(string? input, string expected)
    {
        Assert.Equal(expected, SecuritySeverity.Normalize(input));
    }

    [Theory]
    [InlineData(9.8, "Critical")]
    [InlineData(9.0, "Critical")]
    [InlineData(7.5, "High")]
    [InlineData(7.0, "High")]
    [InlineData(6.9, "Medium")]
    [InlineData(4.0, "Medium")]
    [InlineData(3.9, "Low")]
    [InlineData(0.1, "Low")]
    [InlineData(0.0, "Unknown")]
    [InlineData(null, "Unknown")]
    public void FromCvss_MapsScoreBands(double? score, string expected)
    {
        Assert.Equal(expected, SecuritySeverity.FromCvss(score));
    }

    [Fact]
    public void Rank_OrdersSeveritiesDescending()
    {
        Assert.True(SecuritySeverity.Rank("Critical") > SecuritySeverity.Rank("High"));
        Assert.True(SecuritySeverity.Rank("High") > SecuritySeverity.Rank("Medium"));
        Assert.True(SecuritySeverity.Rank("Medium") > SecuritySeverity.Rank("Low"));
        Assert.True(SecuritySeverity.Rank("Low") > SecuritySeverity.Rank("Unknown"));
        Assert.Equal(0, SecuritySeverity.Rank(null));
    }

    // -----------------------------------------------------------------
    // CVSS v3 base score calculator
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H", 9.8)]
    [InlineData("CVSS:3.1/AV:N/AC:L/PR:N/UI:R/S:U/C:H/I:H/A:H", 8.8)]
    [InlineData("CVSS:3.1/AV:L/AC:L/PR:L/UI:N/S:U/C:H/I:H/A:H", 7.8)]
    public void CvssV3Calculator_KnownVectors(string vector, double expected)
    {
        var score = CvssV3Calculator.ComputeBaseScore(vector);
        Assert.NotNull(score);
        Assert.Equal(expected, score!.Value, 1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("CVSS:3.1/AV:X/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H")]
    public void CvssV3Calculator_InvalidVectorsReturnNull(string? vector)
    {
        Assert.Null(CvssV3Calculator.ComputeBaseScore(vector));
    }

    // -----------------------------------------------------------------
    // OSV.dev parsing
    // -----------------------------------------------------------------

    [Fact]
    public void TryParseVulnerability_ExtractsAliasesSeverityAndFixedVersion()
    {
        const string json = """
        {
          "id": "GHSA-37f7-9h2-88mv",
          "aliases": ["CVE-2024-1234", "USN-7003-1"],
          "summary": "openssl vulnerability",
          "database_specific": { "severity": "HIGH" },
          "affected": [
            {
              "package": { "ecosystem": "Ubuntu", "name": "openssl" },
              "ranges": [
                { "events": [ { "introduced": "0" }, { "fixed": "3.0.13-0ubuntu3.9" } ] }
              ]
            }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var query = new OsvPackageQuery("Ubuntu", "openssl", "3.0.13-0ubuntu3.5");
        var vuln = OsvClient.TryParseVulnerability(doc.RootElement, query);

        Assert.NotNull(vuln);
        Assert.Equal("GHSA-37f7-9h2-88mv", vuln!.Id);
        Assert.Equal("High", vuln.Severity);
        Assert.Equal("3.0.13-0ubuntu3.9", vuln.FixedVersion);
        Assert.Contains("CVE-2024-1234", vuln.Aliases);
        Assert.Equal("openssl vulnerability", vuln.Summary);
    }

    [Fact]
    public void TryParseVulnerability_ComputesSeverityFromCvssVector()
    {
        const string json = """
        {
          "id": "OSV-1",
          "severity": [ { "type": "CVSS_V3", "score": "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H" } ],
          "affected": [ { "package": { "name": "curl" }, "ranges": [ { "events": [ { "fixed": "8.6.0" } ] } ] } ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var vuln = OsvClient.TryParseVulnerability(doc.RootElement, new OsvPackageQuery("Ubuntu", "curl", "8.5.0"));

        Assert.NotNull(vuln);
        Assert.Equal("Critical", vuln!.Severity);
        Assert.Equal(9.8, vuln.CvssScore!.Value, 1);
        Assert.Equal("8.6.0", vuln.FixedVersion);
    }

    [Fact]
    public void TryParseVulnerability_IgnoresNonMatchingPackage()
    {
        const string json = """
        {
          "id": "OSV-2",
          "affected": [ { "package": { "name": "other-package" }, "ranges": [] } ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var vuln = OsvClient.TryParseVulnerability(doc.RootElement, new OsvPackageQuery("Ubuntu", "openssl", "3.0.13"));
        Assert.Null(vuln);
    }

    [Theory]
    [InlineData("ubuntu", "Ubuntu")]
    [InlineData("Ubuntu", "Ubuntu")]
    [InlineData("debian", "Debian")]
    [InlineData("rocky", "Rocky Linux")]
    [InlineData("alpine", "Alpine")]
    [InlineData("windows", null)]
    [InlineData("fedora", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void MapDistroToEcosystem_MapsKnownDistros(string? distro, string? expected)
    {
        Assert.Equal(expected, OsvClient.MapDistroToEcosystem(distro));
    }

    [Theory]
    [InlineData("debian", "13", "Debian:13")]
    [InlineData("debian", null, "Debian")]
    [InlineData("debian", "", "Debian")]
    [InlineData("debian", "bookworm", "Debian")]
    [InlineData("ubuntu", "24.04", "Ubuntu:24.04")]
    [InlineData("ubuntu", "24.04.1", "Ubuntu:24.04")]
    [InlineData("ubuntu", "", "Ubuntu")]
    [InlineData("ubuntu", "noble", "Ubuntu")]
    [InlineData("alpine", "3.20.3", "Alpine:v3.20")]
    [InlineData("alpine", "v3.20", "Alpine:v3.20")]
    [InlineData("alpine", "3.20", "Alpine:v3.20")]
    [InlineData("alpine", null, "Alpine")]
    [InlineData("rocky", "9.4", "Rocky Linux:9")]
    [InlineData("rocky linux", "9", "Rocky Linux:9")]
    [InlineData("rocky", null, "Rocky Linux")]
    [InlineData("windows", "10", null)]
    [InlineData("fedora", "40", null)]
    public void MapDistroToEcosystem_QualifiesWithOsVersion(string distro, string? osVersion, string? expected)
    {
        Assert.Equal(expected, OsvClient.MapDistroToEcosystem(distro, osVersion));
    }

    // -----------------------------------------------------------------
    // OSV.dev client (querybatch stub hydration, caching, caps)
    // -----------------------------------------------------------------

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public List<HttpRequestMessage> Requests { get; } = new();

        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            : this((request, _) => Task.FromResult(responder(request)))
        {
        }

        public StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
            {
                Requests.Add(request);
            }

            return await _responder(request, cancellationToken);
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new HttpClient(handler);
    }

    private static OsvClient CreateOsvClient(StubHttpHandler handler) =>
        new(new StubHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<OsvClient>.Instance);

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json) };

    [Fact]
    public async Task QueryBatchAsync_HydratesMinimalBatchStubsViaVulnDetailEndpoint()
    {
        const string batchJson = """
        { "results": [ { "vulns": [ { "id": "DSA-5800-1", "modified": "2025-06-01T00:00:00Z" } ] } ] }
        """;
        const string vulnJson = """
        {
          "id": "DSA-5800-1",
          "aliases": ["CVE-2025-31234"],
          "summary": "sudo vulnerability",
          "database_specific": { "severity": "HIGH" },
          "affected": [
            {
              "package": { "ecosystem": "Debian:13", "name": "sudo" },
              "ranges": [ { "events": [ { "introduced": "0" }, { "fixed": "1.9.16-1" } ] } ]
            }
          ],
          "references": [ { "type": "ADVISORY", "url": "https://www.debian.org/security/2025/dsa-5800" } ]
        }
        """;

        var handler = new StubHttpHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                return JsonResponse(batchJson);
            }

            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.EndsWith("/v1/vulns/DSA-5800-1", request.RequestUri!.AbsolutePath);
            return JsonResponse(vulnJson);
        });

        var client = CreateOsvClient(handler);
        var diagnostics = new List<string>();
        var results = await client.QueryBatchAsync(
            [new OsvPackageQuery("Debian:13", "sudo", "1.9.13-1")], diagnostics);

        Assert.Empty(diagnostics);
        var vuln = Assert.Single(results[0]);
        Assert.Equal("DSA-5800-1", vuln.Id);
        Assert.Contains("CVE-2025-31234", vuln.Aliases);
        Assert.Equal("High", vuln.Severity);
        Assert.Equal("1.9.16-1", vuln.FixedVersion);
        Assert.Equal(2, handler.Requests.Count); // 1 querybatch + 1 vuln detail hydration
    }

    [Fact]
    public async Task QueryBatchAsync_ParsesFullInlinePayloadsWithoutDetailFetch()
    {
        const string batchJson = """
        {
          "results": [
            {
              "vulns": [
                {
                  "id": "OSV-INLINE",
                  "affected": [ { "package": { "name": "openssl" }, "ranges": [ { "events": [ { "fixed": "3.0.14" } ] } ] } ]
                }
              ]
            }
          ]
        }
        """;

        var handler = new StubHttpHandler(_ => JsonResponse(batchJson));
        var client = CreateOsvClient(handler);

        var results = await client.QueryBatchAsync([new OsvPackageQuery("Ubuntu", "openssl", "3.0.13")]);

        var vuln = Assert.Single(results[0]);
        Assert.Equal("OSV-INLINE", vuln.Id);
        Assert.All(handler.Requests, r => Assert.Equal(HttpMethod.Post, r.Method));
    }

    [Fact]
    public async Task QueryBatchAsync_CachesResultsCaseInsensitivelyAcrossCalls()
    {
        const string batchJson = """
        { "results": [ { "vulns": [ { "id": "DSA-1" } ] } ] }
        """;
        const string vulnJson = """
        {
          "id": "DSA-1",
          "affected": [ { "package": { "name": "sudo" }, "ranges": [ { "events": [ { "fixed": "2.0" } ] } ] } ]
        }
        """;

        var handler = new StubHttpHandler(request =>
            request.Method == HttpMethod.Post ? JsonResponse(batchJson) : JsonResponse(vulnJson));
        var client = CreateOsvClient(handler);

        var first = await client.QueryBatchAsync([new OsvPackageQuery("Debian:13", "sudo", "1.9.13")]);
        Assert.Single(first[0]);
        var requestsAfterFirst = handler.Requests.Count;

        // Differently-cased ecosystem/name/version must hit the same cache entry.
        var second = await client.QueryBatchAsync([new OsvPackageQuery("debian:13", "Sudo", "1.9.13")]);
        Assert.Single(second[0]);
        Assert.Equal(requestsAfterFirst, handler.Requests.Count);
    }

    [Fact]
    public async Task QueryBatchAsync_RetriesUncachedVulnsAfterTransientHydrationFailure()
    {
        const string batchJson = """
        { "results": [ { "vulns": [ { "id": "DSA-500" } ] } ] }
        """;
        const string vulnJson = """
        {
          "id": "DSA-500",
          "affected": [ { "package": { "name": "sudo" }, "ranges": [ { "events": [ { "fixed": "2.0" } ] } ] } ]
        }
        """;

        var detailCalls = 0;
        var handler = new StubHttpHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                return JsonResponse(batchJson);
            }

            detailCalls++;
            return detailCalls == 1
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : JsonResponse(vulnJson);
        });

        var client = CreateOsvClient(handler);
        var queries = new List<OsvPackageQuery> { new("Debian:13", "sudo", "1.9.13") };
        var diagnostics = new List<string>();

        // First scan: transient hydration failure -> empty result, diagnostic, nothing cached.
        var first = await client.QueryBatchAsync(queries, diagnostics);
        Assert.Empty(first[0]);
        Assert.Contains(diagnostics, d => d.Contains("transient failure", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, detailCalls);

        // Second scan: retries the vuln detail (not negatively cached) and succeeds.
        var second = await client.QueryBatchAsync(queries);
        Assert.Single(second[0]);
        Assert.Equal(2, detailCalls);
    }

    [Fact]
    public async Task QueryBatchAsync_DegradesGracefullyWhenQueryBatchRequestTimesOut()
    {
        // Hung endpoint: block until the linked request timeout cancels the call.
        var handler = new StubHttpHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var client = CreateOsvClient(handler);
        client.RequestTimeoutOverride = TimeSpan.FromMilliseconds(150);

        // Must not throw TaskCanceledException (which would abort the entire scan run);
        // the timeout degrades to an empty, non-cached result.
        var results = await client.QueryBatchAsync([new OsvPackageQuery("Debian:13", "sudo", "1.9.13")]);
        Assert.Empty(results[0]);
    }

    [Fact]
    public async Task QueryBatchAsync_DegradesGracefullyWhenVulnDetailRequestTimesOut()
    {
        const string batchJson = """
        { "results": [ { "vulns": [ { "id": "DSA-500" } ] } ] }
        """;

        var handler = new StubHttpHandler(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(batchJson) };
            }

            // Hung vuln-detail endpoint: block until the linked request timeout cancels.
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var client = CreateOsvClient(handler);
        client.RequestTimeoutOverride = TimeSpan.FromMilliseconds(150);

        var diagnostics = new List<string>();
        var results = await client.QueryBatchAsync(
            [new OsvPackageQuery("Debian:13", "sudo", "1.9.13")], diagnostics);

        Assert.Empty(results[0]);
        Assert.Contains(diagnostics, d => d.Contains("transient failure", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task QueryBatchAsync_CapsHydrationAndRetriesTruncatedPackagesNextScan()
    {
        const int stubCount = 250;
        var stubs = string.Join(", ", Enumerable.Range(1, stubCount).Select(i => $$"""{ "id": "OSV-{{i:D4}}" }"""));
        var batchJson = $$"""{ "results": [ { "vulns": [ {{stubs}} ] } ] }""";

        var detailCalls = 0;
        var handler = new StubHttpHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                return JsonResponse(batchJson);
            }

            detailCalls++;
            var id = request.RequestUri!.AbsolutePath["/v1/vulns/".Length..];
            return JsonResponse($$"""
            { "id": "{{id}}", "affected": [ { "package": { "name": "sudo" }, "ranges": [ { "events": [ { "fixed": "2.0" } ] } ] } ] }
            """);
        });

        var client = CreateOsvClient(handler);
        var query = new OsvPackageQuery("Debian:13", "sudo", "1.9.13");
        var diagnostics = new List<string>();

        var first = await client.QueryBatchAsync([query], diagnostics);
        Assert.Equal(200, first[0].Count); // capped at MaxHydratedVulnsPerBatchCall
        Assert.Equal(200, detailCalls);
        Assert.Contains(diagnostics, d => d.Contains("capped", StringComparison.OrdinalIgnoreCase));

        // The truncated per-package result is not cached: the second call re-queries the
        // batch and fetches only the 50 vuln ids skipped by the cap.
        var second = await client.QueryBatchAsync([query]);
        Assert.Equal(250, second[0].Count);
        Assert.Equal(250, detailCalls);
    }

    private sealed class CapturingOsvClient : IOsvClient
    {
        public List<OsvPackageQuery> Queries { get; } = new();

        public Task<List<List<OsvVulnerability>>> QueryBatchAsync(
            IReadOnlyList<OsvPackageQuery> queries,
            List<string>? diagnostics = null,
            CancellationToken cancellationToken = default)
        {
            lock (Queries)
            {
                Queries.AddRange(queries);
            }

            return Task.FromResult(queries.Select(_ => new List<OsvVulnerability>()).ToList());
        }
    }

    [Fact]
    public async Task HostScanner_EmitsTruncationDiagnosticAndCapsOsvQueries()
    {
        using var fixture = new AuditTestFixture();

        var packages = Enumerable.Range(0, 61)
            .Select(i => new AgentSecurityPackage
            {
                Name = $"pkg-{i:D2}",
                InstalledVersion = "1.0.0",
                IsSecurity = i < 5
            })
            .ToList();

        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var host = db.Hosts.Single(h => h.Hostname == "host-a");
            host.Agent.OsDistro = "debian";
            host.Agent.OsVersion = "13";
            host.Agent.SecurityPackagesJson = JsonSerializer.Serialize(packages);
            db.SaveChanges();
        }

        var osvClient = new CapturingOsvClient();
        ScannerOutput output;
        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var scanner = new HostVulnerabilityScanner(db, osvClient, NullLogger<HostVulnerabilityScanner>.Instance);
            output = await scanner.ScanAsync(new SecurityScanRun(), new SecurityAuditSettings());
        }

        Assert.Equal(60, osvClient.Queries.Count);
        Assert.All(osvClient.Queries, q => Assert.Equal("Debian:13", q.Ecosystem));
        Assert.Contains(output.Diagnostics, d => d.Contains("capped OSV lookups at 60 of 61", StringComparison.Ordinal));
    }

    [Fact]
    public void MapNativePackages_MarksPendingWindowsUpdatesFixAvailableWithoutCandidateVersion()
    {
        var host = new HostEntity { Hostname = "win-01", OsFamily = "windows" };
        host.Agent.OsDistro = "windows";

        var packages = new List<AgentSecurityPackage>
        {
            // Pending Windows Update KBs report blank CandidateVersion even when installable.
            new() { Name = "KB5143580", IsSecurity = true, Severity = null, AdvisoryId = "KB5143580", CandidateVersion = "", InstalledVersion = "" },
            new() { Name = "KB5007651", IsSecurity = true, Severity = "", AdvisoryId = null, CandidateVersion = null },
            new() { Name = "advisory-only", IsSecurity = false, Severity = null, AdvisoryId = "ADV-42", CandidateVersion = "" },
            // Non-security, no advisory, no CVEs -> skipped entirely.
            new() { Name = "noise", IsSecurity = false, Severity = null, AdvisoryId = null, CandidateVersion = "" }
        };

        var findings = HostVulnerabilityScanner.MapNativePackages(host, packages, "windows").ToList();

        Assert.Equal(3, findings.Count);
        Assert.All(findings, f =>
        {
            Assert.True(f.FixAvailable);
            Assert.Equal("Unknown", f.Severity); // MSRC severity blank -> stays Unknown.
            Assert.Equal("agent_native", f.Source);
        });
        Assert.Contains(findings, f => f.AdvisoryId == "KB5143580");
        Assert.Contains(findings, f => f.AdvisoryId == "ADV-42");
    }

    [Fact]
    public void MapNativePackages_NonWindowsWithoutCandidateVersionStaysNotFixable()
    {
        var host = new HostEntity { Hostname = "deb-01", OsFamily = "linux_debian" };
        var packages = new List<AgentSecurityPackage>
        {
            new() { Name = "sudo", IsSecurity = true, Severity = null, AdvisoryId = "DSA-1", CandidateVersion = "" }
        };

        var findings = HostVulnerabilityScanner.MapNativePackages(host, packages, "debian").ToList();

        var finding = Assert.Single(findings);
        Assert.False(finding.FixAvailable);
    }

    // -----------------------------------------------------------------
    // Trivy JSON parsing
    // -----------------------------------------------------------------

    [Fact]
    public void ParseTrivyImageJson_MapsVulnerabilities()
    {
        const string json = """
        {
          "SchemaVersion": 2,
          "Results": [
            {
              "Target": "nginx:1.25",
              "Class": "os-pkgs",
              "Type": "debian",
              "Vulnerabilities": [
                {
                  "VulnerabilityID": "CVE-2024-9999",
                  "PkgName": "openssl",
                  "InstalledVersion": "1.1.2",
                  "FixedVersion": "1.1.3",
                  "Severity": "CRITICAL",
                  "Title": "openssl issue"
                },
                {
                  "VulnerabilityID": "CVE-2024-8888",
                  "PkgName": "zlib",
                  "InstalledVersion": "1.3",
                  "Severity": "LOW"
                }
              ]
            }
          ]
        }
        """;

        var findings = KubernetesVulnerabilityScanner.ParseTrivyImageJson(json, "k8s-default", "nginx:1.25");

        Assert.Equal(2, findings.Count);

        var critical = findings.Single(f => f.CveId == "CVE-2024-9999");
        Assert.Equal("Critical", critical.Severity);
        Assert.True(critical.FixAvailable);
        Assert.Equal("1.1.3", critical.FixedVersion);
        Assert.Equal("trivy", critical.Source);
        Assert.Equal("k8s-default/image/nginx:1.25", critical.AssetId);

        var low = findings.Single(f => f.CveId == "CVE-2024-8888");
        Assert.Equal("Low", low.Severity);
        Assert.False(low.FixAvailable);
    }

    [Fact]
    public void ParseTrivyImageJson_EmptyResults()
    {
        Assert.Empty(KubernetesVulnerabilityScanner.ParseTrivyImageJson("""{"Results":[]}""", "c", "img"));
        Assert.Empty(KubernetesVulnerabilityScanner.ParseTrivyImageJson("""{"Results":[{"Target":"x"}]}""", "c", "img"));
        Assert.Empty(KubernetesVulnerabilityScanner.ParseTrivyImageJson("{}", "c", "img"));
    }

    [Theory]
    [InlineData("nginx", "docker.io")]
    [InlineData("nginx:1.25", "docker.io")]
    [InlineData("ghcr.io/org/app:v1", "ghcr.io")]
    [InlineData("registry.example.com:5000/team/app@sha256:abc123", "registry.example.com:5000")]
    [InlineData("localhost:5000/app", "localhost:5000")]
    [InlineData("docker.io/library/nginx:latest", "docker.io")]
    [InlineData("", null)]
    public void ExtractRegistryHost_ParsesImageReferences(string image, string? expected)
    {
        Assert.Equal(expected, KubernetesVulnerabilityScanner.ExtractRegistryHost(image));
    }

    // -----------------------------------------------------------------
    // Artifact Hub security summary parsing
    // -----------------------------------------------------------------

    [Fact]
    public void ParseSecuritySummary_ReadsCamelCaseAndSnakeCase()
    {
        using var camel = JsonDocument.Parse("""
        { "security_report_summary": { "criticalCount": 2, "highCount": 5, "mediumCount": 1, "lowCount": 0, "totalCount": 8 } }
        """);
        var summary = KubernetesVulnerabilityScanner.ParseSecuritySummary(camel.RootElement);
        Assert.NotNull(summary);
        Assert.Equal(2, summary!.CriticalCount);
        Assert.Equal(5, summary.HighCount);
        Assert.Equal(8, summary.TotalCount);

        using var snake = JsonDocument.Parse("""
        { "security_report_summary": { "critical_count": 1, "high_count": 0, "total_count": 1 } }
        """);
        var snakeSummary = KubernetesVulnerabilityScanner.ParseSecuritySummary(snake.RootElement);
        Assert.NotNull(snakeSummary);
        Assert.Equal(1, snakeSummary!.CriticalCount);
    }

    [Fact]
    public void ParseSecuritySummary_MissingOrEmptyReturnsNull()
    {
        using var missing = JsonDocument.Parse("""{ "name": "chart" }""");
        Assert.Null(KubernetesVulnerabilityScanner.ParseSecuritySummary(missing.RootElement));

        using var zeros = JsonDocument.Parse("""
        { "security_report_summary": { "criticalCount": 0, "highCount": 0, "mediumCount": 0, "lowCount": 0, "totalCount": 0 } }
        """);
        Assert.Null(KubernetesVulnerabilityScanner.ParseSecuritySummary(zeros.RootElement));
    }

    // -----------------------------------------------------------------
    // OPNsense VuXML mapping
    // -----------------------------------------------------------------

    [Fact]
    public void MapVulnXml_ProducesFindingPerCve()
    {
        var instance = new ControlPlane.Api.Features.Adapters.Config.OPNsenseInstanceDto(
            Id: "opn-1", Name: "Core Gateway", BaseUrl: "https://fw", ApiKey: "k", ApiSecretMasked: "***",
            HasSecret: true, AllowSelfSignedCert: true, UpdatedAt: null);

        var audit = new ControlPlane.Api.Features.Adapters.OPNsense.OPNsenseFirmwareAudit(
            Success: true,
            Version: "24.7",
            Vulnerabilities:
            [
                new(
                    Identifier: "OpenSSL issue",
                    Title: "OpenSSL vulnerabilities",
                    Description: "desc",
                    CveIds: ["CVE-2024-1", "CVE-2024-2"],
                    References: null,
                    Severity: "High",
                    Publisher: "OpenSSL",
                    PackageVersion: "3.0.1",
                    Range: "< 3.0.2")
            ]);

        var findings = OpnsenseVulnerabilityScanner.MapVulnXml(instance, audit).ToList();

        Assert.Equal(2, findings.Count);
        Assert.All(findings, f =>
        {
            Assert.Equal("appliance", f.AssetType);
            Assert.Equal("opn-1", f.AssetId);
            Assert.Equal("High", f.Severity);
            Assert.Equal("opnsense_vuxml", f.Source);
            Assert.True(f.FixAvailable);
        });
        Assert.Contains(findings, f => f.CveId == "CVE-2024-1");
        Assert.Contains(findings, f => f.CveId == "CVE-2024-2");
    }

    // -----------------------------------------------------------------
    // Host scanner helpers
    // -----------------------------------------------------------------

    [Fact]
    public void DeserializePackages_HandlesAgentJsonAndGarbage()
    {
        const string json = """
        [
          {
            "name": "openssl",
            "installedVersion": "3.0.13",
            "candidateVersion": "3.0.14",
            "isSecurity": true,
            "severity": "High",
            "advisoryId": "USN-1-1",
            "cveIds": ["CVE-2024-1"],
            "title": "openssl update"
          }
        ]
        """;

        var packages = HostVulnerabilityScanner.DeserializePackages(json);
        Assert.Single(packages);
        Assert.Equal("openssl", packages[0].Name);
        Assert.True(packages[0].IsSecurity);

        Assert.Empty(HostVulnerabilityScanner.DeserializePackages(null));
        Assert.Empty(HostVulnerabilityScanner.DeserializePackages("{not json"));
    }

    [Theory]
    [InlineData("linux_ubuntu", "", "ubuntu")]
    [InlineData("linux_debian", "", "debian")]
    [InlineData("linux_rhel", "", "rhel")]
    [InlineData("windows", "", "windows")]
    [InlineData("linux_ubuntu", "fedora", "fedora")]
    public void ResolveDistro_PrefersAgentReportedDistro(string osFamily, string osDistro, string expected)
    {
        var host = new HostEntity { OsFamily = osFamily };
        host.Agent.OsDistro = string.IsNullOrWhiteSpace(osDistro) ? null : osDistro;
        Assert.Equal(expected, HostVulnerabilityScanner.ResolveDistro(host));
    }

    [Fact]
    public void MapNativePackages_MapsWindowsAndDnfAdvisories()
    {
        var host = new HostEntity
        {
            Hostname = "win-srv-01",
            OsFamily = "windows"
        };
        host.Agent.OsDistro = "windows";

        var packages = new List<AgentSecurityPackage>
        {
            new()
            {
                Name = "KB5044284",
                InstalledVersion = "10.0.20348.2322",
                CandidateVersion = "10.0.20348.2697",
                IsSecurity = true,
                Severity = "Important",
                AdvisoryId = "KB5044284",
                CveIds = ["CVE-2024-38106", "CVE-2024-38107"],
                Title = "Windows Kernel EoP"
            },
            new()
            {
                Name = "some-driver",
                IsSecurity = false,
                Severity = null,
                CveIds = null,
                AdvisoryId = null
            },
            new()
            {
                Name = "openssl",
                IsSecurity = true,
                Severity = "",
                AdvisoryId = "USN-7003-1",
                CveIds = null,
                InstalledVersion = "3.0.13",
                CandidateVersion = "3.0.14"
            }
        };

        var findings = HostVulnerabilityScanner.MapNativePackages(host, packages, "windows").ToList();

        // 2 CVE findings for the Windows update + 1 advisory-level finding; non-security skipped.
        Assert.Equal(3, findings.Count);
        Assert.Equal(2, findings.Count(f => f.CveId is not null));
        Assert.Contains(findings, f => f.CveId == "CVE-2024-38106");
        Assert.Contains(findings, f => f.CveId == "CVE-2024-38107");
        Assert.All(findings.Where(f => f.CveId is not null), f =>
        {
            Assert.Equal("High", f.Severity); // Important -> High
            Assert.Equal("agent_native", f.Source);
            Assert.True(f.FixAvailable);
        });
        Assert.Contains(findings, f => f.CveId is null && f.AdvisoryId == "USN-7003-1");
    }

    // -----------------------------------------------------------------
    // Orchestrator helpers
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("hosts", "hosts")]
    [InlineData("KUBERNETES", "kubernetes")]
    [InlineData("appliances", "appliances")]
    [InlineData("nonsense", "all")]
    [InlineData(null, "all")]
    public void NormalizeScope_HandlesKnownValues(string? scope, string expected)
    {
        Assert.Equal(expected, SecurityAuditService.NormalizeScope(scope));
    }

    [Fact]
    public void ComputeFingerprint_IsStableAndBounded()
    {
        var a = new RawSecurityFinding("host", "h1", "h1", "High", null, "CVE-1", null, "t", "pkg", null, null, true, "osv");
        // Same CVE + package => same finding even if severity/title drift between scans.
        var severityDrift = new RawSecurityFinding("host", "h1", "other", "Critical", null, "CVE-1", null, "different", "pkg", null, null, true, "osv");
        var differentCve = new RawSecurityFinding("host", "h1", "h1", "High", null, "CVE-2", null, "t", "pkg", null, null, true, "osv");

        Assert.Equal(SecurityAuditService.ComputeFingerprint(a), SecurityAuditService.ComputeFingerprint(a));
        Assert.Equal(SecurityAuditService.ComputeFingerprint(a), SecurityAuditService.ComputeFingerprint(severityDrift));
        Assert.NotEqual(SecurityAuditService.ComputeFingerprint(a), SecurityAuditService.ComputeFingerprint(differentCve));

        var longTitle = new RawSecurityFinding("host", "h1", "h1", "Low", null, null, new string('A', 600), "t", "pkg", null, null, false, "osv");
        var longFingerprint = SecurityAuditService.ComputeFingerprint(longTitle);
        Assert.Equal(64, longFingerprint.Length); // SHA-256 hex fallback
    }

    // -----------------------------------------------------------------
    // Service integration (SQLite in-memory)
    // -----------------------------------------------------------------

    private sealed class FakeHostScanner(IReadOnlyList<RawSecurityFinding> findings, IReadOnlySet<string> scannedIds) : IHostVulnerabilityScanner
    {
        public Task<ScannerOutput> ScanAsync(SecurityScanRun run, SecurityAuditSettings settings, CancellationToken cancellationToken = default)
            => Task.FromResult(new ScannerOutput(findings, scannedIds, []));
    }

    private sealed class FakeK8sScanner(
        IReadOnlyList<RawSecurityFinding> findings,
        IReadOnlySet<string> scannedIds,
        IReadOnlyDictionary<string, IReadOnlySet<string>>? scannedByType = null) : IKubernetesVulnerabilityScanner
    {
        public Task<ScannerOutput> ScanAsync(SecurityScanRun run, SecurityAuditSettings settings, CancellationToken cancellationToken = default)
            => Task.FromResult(new ScannerOutput(findings, scannedIds, [], scannedByType));
    }

    private sealed class FakeOpnScanner : IOpnsenseVulnerabilityScanner
    {
        public Task<ScannerOutput> ScanAsync(SecurityScanRun run, SecurityAuditSettings settings, CancellationToken cancellationToken = default)
            => Task.FromResult(ScannerOutput.Empty);
    }

    private sealed class RecordingPushService : IPushNotificationService
    {
        public List<(PushNotificationCategory Category, PushNotificationPayload Payload)> Sent { get; } = new();

        public Task<IReadOnlyList<PushSubscriptionDto>> ListForUserAsync(string userId, bool isAdmin, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PushSubscriptionDto>>([]);
        public Task<PushSubscriptionDto> UpsertAsync(string userId, string userName, UpsertPushSubscriptionRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<PushSubscriptionDto?> UpdatePreferencesAsync(Guid id, string userId, bool isAdmin, UpdatePushPreferencesRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<bool> DeleteAsync(Guid id, string userId, bool isAdmin, CancellationToken ct = default) => Task.FromResult(false);
        public Task<SendTestPushResponse?> SendTestAsync(Guid id, string userId, bool isAdmin, CancellationToken ct = default) => Task.FromResult<SendTestPushResponse?>(null);
        public Task NotifyAsync(PushNotificationCategory category, PushNotificationPayload payload, CancellationToken ct = default)
        {
            Sent.Add((category, payload));
            return Task.CompletedTask;
        }
    }

    private sealed class AuditTestFixture : IDisposable
    {
        private readonly string _connectionString;
        public SharedTestPostgres.TestPostgresDatabase Connection { get; }
        public ServiceProvider Provider { get; }
        public RecordingPushService PushService { get; } = new();

        public List<RawSecurityFinding> HostFindings { get; set; } = new();
        public HashSet<string> HostScannedIds { get; set; } = new();
        public List<RawSecurityFinding> K8sFindings { get; set; } = new();
        public HashSet<string> K8sScannedIds { get; set; } = new();
        public Dictionary<string, IReadOnlySet<string>>? K8sScannedByType { get; set; }

        public AuditTestFixture(SecurityAuditOptions? auditOptions = null)
        {
            // Use a named shared-cache in-memory database with an anchor connection so each
            // DbContext gets its own SharedTestPostgres.TestPostgresDatabase handle (avoiding SQLite Error 5 when
            // StartScanAsync's background Task.Run overlaps with test queries).
            _connectionString = $"Data Source=cp-audit-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            Connection = SharedTestPostgres.CreateDatabase();
            Connection.Open();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ControlPlaneDbContext>(opts =>
                opts.UseNpgsql(SharedTestPostgres.CreateDatabase().ConnectionString).UseSnakeCaseNamingConvention());

            if (auditOptions is not null)
            {
                services.AddSingleton<IOptions<SecurityAuditOptions>>(Options.Create(auditOptions));
            }

            var self = this;
            services.AddScoped<IHostVulnerabilityScanner>(_ =>
                new FakeHostScanner(self.HostFindings, self.HostScannedIds));
            services.AddScoped<IKubernetesVulnerabilityScanner>(_ =>
                new FakeK8sScanner(self.K8sFindings, self.K8sScannedIds, self.K8sScannedByType));
            services.AddScoped<IOpnsenseVulnerabilityScanner>(_ => new FakeOpnScanner());
            services.AddScoped<IPushNotificationService>(_ => self.PushService);
            services.AddScoped<ISecurityAuditService, SecurityAuditService>();

            Provider = services.BuildServiceProvider();

            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Database.EnsureCreated();

            var hostA = new HostEntity { Hostname = "host-a", IpAddress = "10.0.0.1", OsFamily = "linux_ubuntu" };
            var hostB = new HostEntity { Hostname = "host-b", IpAddress = "10.0.0.2", OsFamily = "linux_ubuntu" };
            hostA.Agent.Installed = true;
            hostB.Agent.Installed = true;
            db.Hosts.AddRange(hostA, hostB);
            db.SaveChanges();

            HostAId = hostA.Id;
            HostBId = hostB.Id;
        }

        public Guid HostAId { get; }
        public Guid HostBId { get; }

        public async Task<SecurityScanRun> CreateRunAsync(string scanScope = "all")
        {
            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var run = new SecurityScanRun { Scope = scanScope, TriggeredBy = "Manual" };
            db.SecurityScanRuns.Add(run);
            await db.SaveChangesAsync();
            return run;
        }

        public async Task RunScanAsync(Guid runId)
        {
            using var scope = Provider.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<ISecurityAuditService>();
            await ((SecurityAuditService)service).RunScanCoreAsync(runId, CancellationToken.None);
        }

        public async Task<List<SecurityFinding>> GetFindingsAsync()
        {
            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var list = await db.SecurityFindings.AsNoTracking().ToListAsync();
            return list.OrderBy(f => f.FirstDetectedAt).ThenBy(f => f.Fingerprint).ToList();
        }

        public void Dispose()
        {
            Provider.Dispose();
            Connection.Dispose();
        }
    }

    private static RawSecurityFinding HostFinding(string hostId, string severity, string cve, string pkg = "openssl") =>
        new("host", hostId, "host-a", severity, null, cve, null, $"{cve} in {pkg}", pkg, "1.0", "1.1", true, "osv");

    [Fact]
    public async Task RunScan_PersistsFindingsAndAlertsOnNewCritical()
    {
        using var fixture = new AuditTestFixture();
        fixture.HostFindings =
        [
            HostFinding(fixture.HostAId.ToString(), "Critical", "CVE-2024-0001"),
            HostFinding(fixture.HostBId.ToString(), "Low", "CVE-2024-0002")
        ];
        fixture.HostScannedIds = [fixture.HostAId.ToString(), fixture.HostBId.ToString()];

        var run = await fixture.CreateRunAsync();
        await fixture.RunScanAsync(run.Id);

        var findings = await fixture.GetFindingsAsync();
        Assert.Equal(2, findings.Count);
        Assert.All(findings, f => Assert.True(f.IsNew));

        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var stored = await db.SecurityScanRuns.SingleAsync(r => r.Id == run.Id);
            Assert.Equal("Completed", stored.Status);
            Assert.Equal(2, stored.FindingsNew);
            Assert.Equal(2, stored.HostsScanned);
            Assert.NotNull(stored.CompletedAt);

            var stamped = await db.Hosts.Where(h => h.Id == fixture.HostAId).SingleAsync();
            Assert.NotNull(stamped.Agent.LastSecurityScanAt);
        }

        Assert.Contains(fixture.PushService.Sent, s => s.Category == PushNotificationCategory.CriticalSecurityFinding);
    }

    [Fact]
    public async Task RunScan_RescansUpdateExistingAndAutoResolveDisappeared()
    {
        using var fixture = new AuditTestFixture();
        fixture.HostScannedIds = [fixture.HostAId.ToString(), fixture.HostBId.ToString()];

        // First scan detects a High finding on host A.
        fixture.HostFindings = [HostFinding(fixture.HostAId.ToString(), "High", "CVE-2024-0001")];
        var run1 = await fixture.CreateRunAsync();
        await fixture.RunScanAsync(run1.Id);
        var first = Assert.Single(await fixture.GetFindingsAsync());
        Assert.True(first.IsNew);

        // Second scan: same finding re-detected -> not new, no duplicate.
        var run2 = await fixture.CreateRunAsync();
        await fixture.RunScanAsync(run2.Id);
        var second = Assert.Single(await fixture.GetFindingsAsync());
        Assert.False(second.IsNew);
        Assert.Equal(first.Id, second.Id);

        // Re-scan raised no additional alerts (the first scan alerted once for the new Critical/High).
        Assert.Single(fixture.PushService.Sent);
        Assert.Equal(PushNotificationCategory.CriticalSecurityFinding, fixture.PushService.Sent[0].Category);

        // Third scan: host A scanned but finding gone -> auto-resolved.
        fixture.HostFindings = [];
        var run3 = await fixture.CreateRunAsync();
        await fixture.RunScanAsync(run3.Id);
        var third = Assert.Single(await fixture.GetFindingsAsync());
        Assert.Equal("Resolved", third.Status);
        Assert.NotNull(third.ResolvedAt);

        // Fourth scan: finding reappears -> reopened.
        fixture.HostFindings = [HostFinding(fixture.HostAId.ToString(), "High", "CVE-2024-0001")];
        var run4 = await fixture.CreateRunAsync();
        await fixture.RunScanAsync(run4.Id);
        var fourth = Assert.Single(await fixture.GetFindingsAsync());
        Assert.Equal("Open", fourth.Status);
        Assert.Null(fourth.ResolvedAt);
    }

    [Fact]
    public async Task RunScan_RespectsMinSeveritySetting()
    {
        using var fixture = new AuditTestFixture();

        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SecurityAuditSettings.SettingKey,
                ValueJson = JsonSerializer.Serialize(new SecurityAuditSettings { MinSeverityToReport = "High" })
            });
            await db.SaveChangesAsync();
        }

        fixture.HostScannedIds = [fixture.HostAId.ToString()];
        fixture.HostFindings =
        [
            HostFinding(fixture.HostAId.ToString(), "Critical", "CVE-C"),
            HostFinding(fixture.HostAId.ToString(), "Medium", "CVE-M"),
            HostFinding(fixture.HostAId.ToString(), "Low", "CVE-L"),
            new("host", fixture.HostAId.ToString(), "host-a", "Unknown", null, "CVE-U", null, "unknown sev", "pkg", null, null, false, "osv")
        ];

        var run = await fixture.CreateRunAsync();
        await fixture.RunScanAsync(run.Id);

        var findings = await fixture.GetFindingsAsync();
        Assert.Single(findings);
        Assert.Equal("Critical", findings[0].Severity);
    }

    [Fact]
    public async Task RunScan_NeverAlertsWhenNotificationsDisabled()
    {
        using var fixture = new AuditTestFixture();

        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SecurityAuditSettings.SettingKey,
                ValueJson = JsonSerializer.Serialize(new SecurityAuditSettings { NotifyCriticalHigh = false })
            });
            await db.SaveChangesAsync();
        }

        fixture.HostScannedIds = [fixture.HostAId.ToString()];
        fixture.HostFindings = [HostFinding(fixture.HostAId.ToString(), "Critical", "CVE-2024-0001")];

        var run = await fixture.CreateRunAsync();
        await fixture.RunScanAsync(run.Id);

        Assert.Empty(fixture.PushService.Sent);
    }

    [Fact]
    public async Task QueryFindings_FiltersOrdersAndPages()
    {
        using var fixture = new AuditTestFixture();
        fixture.HostScannedIds = [fixture.HostAId.ToString()];
        fixture.HostFindings =
        [
            HostFinding(fixture.HostAId.ToString(), "Critical", "CVE-1", "openssl"),
            HostFinding(fixture.HostAId.ToString(), "High", "CVE-2", "curl"),
            HostFinding(fixture.HostAId.ToString(), "Low", "CVE-3", "zlib")
        ];

        var run = await fixture.CreateRunAsync();
        await fixture.RunScanAsync(run.Id);

        using var scope = fixture.Provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ISecurityAuditService>();

        // Ignore-marked finding is excluded from default (Open) queries.
        var page = await service.QueryFindingsAsync(page: 1, pageSize: 10);
        Assert.Equal(3, page.TotalCount);
        Assert.Equal("Critical", page.Items[0].Severity);
        Assert.Equal("High", page.Items[1].Severity);
        Assert.Equal("Low", page.Items[2].Severity);

        var criticalOnly = await service.QueryFindingsAsync(severity: "Critical,High");
        Assert.Equal(2, criticalOnly.TotalCount);

        var search = await service.QueryFindingsAsync(search: "zlib");
        Assert.Single(search.Items);
        Assert.Equal("CVE-3", search.Items[0].CveId);

        var fixNone = await service.QueryFindingsAsync(fixAvailable: false);
        Assert.Empty(fixNone.Items);

        var byStatusResolved = await service.QueryFindingsAsync(status: "Resolved");
        Assert.Empty(byStatusResolved.Items);

        var paged = await service.QueryFindingsAsync(page: 2, pageSize: 2);
        Assert.Single(paged.Items);
    }

    [Fact]
    public async Task SummaryAndAssetSummaries_AggregateCorrectly()
    {
        using var fixture = new AuditTestFixture();
        fixture.HostScannedIds = [fixture.HostAId.ToString(), fixture.HostBId.ToString()];
        fixture.HostFindings =
        [
            HostFinding(fixture.HostAId.ToString(), "Critical", "CVE-1"),
            HostFinding(fixture.HostAId.ToString(), "High", "CVE-2"),
            HostFinding(fixture.HostBId.ToString(), "Medium", "CVE-3")
        ];

        var run = await fixture.CreateRunAsync();
        await fixture.RunScanAsync(run.Id);

        using var scope = fixture.Provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ISecurityAuditService>();

        var summary = await service.GetSummaryAsync();
        Assert.Equal(1, summary.CriticalCount);
        Assert.Equal(1, summary.HighCount);
        Assert.Equal(1, summary.MediumCount);
        Assert.Equal(3, summary.TotalOpen);
        Assert.Equal(2, summary.AffectedAssets);
        Assert.Equal(3, summary.NewSinceLastScan);
        Assert.NotNull(summary.LastScan);
        Assert.Equal("Completed", summary.LastScan!.Status);

        var assets = await service.GetAssetSummariesAsync();
        Assert.Equal(2, assets.Count);
        var hostA = assets.Single(a => a.AssetId == fixture.HostAId.ToString());
        Assert.Equal(1, hostA.CriticalCount);
        Assert.Equal(1, hostA.HighCount);
        Assert.Equal(2, hostA.TotalOpen);
    }

    [Fact]
    public async Task UpdateFindingStatus_ValidatesAndTransitions()
    {
        using var fixture = new AuditTestFixture();
        fixture.HostScannedIds = [fixture.HostAId.ToString()];
        fixture.HostFindings = [HostFinding(fixture.HostAId.ToString(), "High", "CVE-1")];

        var run = await fixture.CreateRunAsync();
        await fixture.RunScanAsync(run.Id);
        var finding = Assert.Single(await fixture.GetFindingsAsync());

        using var scope = fixture.Provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ISecurityAuditService>();

        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateFindingStatusAsync(finding.Id, "Bogus"));

        var ignored = await service.UpdateFindingStatusAsync(finding.Id, "Ignored");
        Assert.NotNull(ignored);
        Assert.Equal("Ignored", ignored!.Status);
        Assert.NotNull(ignored.ResolvedAt);

        // Ignored findings are not returned by default Open queries.
        var openQuery = await service.QueryFindingsAsync();
        Assert.Empty(openQuery.Items);

        var reopened = await service.UpdateFindingStatusAsync(finding.Id, "Open");
        Assert.Equal("Open", reopened!.Status);
        Assert.Null(reopened.ResolvedAt);
    }

    [Fact]
    public async Task StartScan_RejectsConcurrentRuns()
    {
        using var fixture = new AuditTestFixture();

        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.SecurityScanRuns.Add(new SecurityScanRun { Status = "Running" });
            await db.SaveChangesAsync();
        }

        using var serviceScope = fixture.Provider.CreateScope();
        var service = serviceScope.ServiceProvider.GetRequiredService<ISecurityAuditService>();
        var result = await service.StartScanAsync("all", "Manual");
        Assert.Null(result);
    }

    [Fact]
    public async Task AgentHeartbeatHandler_ClearsStaleSecurityPackagesJson_WhenHostIsPatched()
    {
        using var fixture = new AuditTestFixture();
        var connectionManager = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);
        var handler = new AgentHeartbeatHandler(
            fixture.Provider.GetRequiredService<IServiceScopeFactory>(),
            connectionManager,
            NullLogger<AgentHeartbeatHandler>.Instance);

        // First heartbeat reports an upgradable security package.
        await handler.HandleHeartbeatAsync(fixture.HostAId, new AgentHeartbeatMessage
        {
            Hostname = "host-a",
            PackageSummary = new AgentPackageSummary
            {
                PackageManager = "apt",
                UpgradableCount = 1,
                SecurityCount = 1,
                SecurityPackages =
                [
                    new AgentSecurityPackage
                    {
                        Name = "openssl",
                        InstalledVersion = "3.0.2-0ubuntu1.10",
                        CandidateVersion = "3.0.2-0ubuntu1.15",
                        IsSecurity = true,
                        Severity = "Critical",
                        CveIds = ["CVE-2024-9999"]
                    }
                ]
            }
        });

        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var host = await db.Hosts.SingleAsync(h => h.Id == fixture.HostAId);
            Assert.Equal(1, host.Agent.SecurityPackagesCount);
            Assert.False(string.IsNullOrWhiteSpace(host.Agent.SecurityPackagesJson));
        }

        // Subsequent heartbeat after patching reports 0 upgradable packages and empty SecurityPackages.
        await handler.HandleHeartbeatAsync(fixture.HostAId, new AgentHeartbeatMessage
        {
            Hostname = "host-a",
            PackageSummary = new AgentPackageSummary
            {
                PackageManager = "apt",
                UpgradableCount = 0,
                SecurityCount = 0,
                SecurityPackages = []
            }
        });

        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var host = await db.Hosts.SingleAsync(h => h.Id == fixture.HostAId);
            Assert.Equal(0, host.Agent.UpgradablePackagesCount);
            Assert.Equal(0, host.Agent.SecurityPackagesCount);
            Assert.Null(host.Agent.SecurityPackagesJson);
        }
    }

    private sealed class StubbedTrivyK8sScanner(string? trivyJson) : KubernetesVulnerabilityScanner(
        kubernetesClientFactory: null!,
        workloadService: null!,
        adapterConfigService: null!,
        credentialStore: null!,
        httpClientFactory: null!,
        options: Options.Create(new SecurityAuditOptions()),
        logger: NullLogger<KubernetesVulnerabilityScanner>.Instance)
    {
        internal override bool IsTrivyAvailable(string trivyPath) => true;

        internal override Task<(string? Json, string? Error)> RunTrivyImageAsync(string trivyPath, string image, CancellationToken ct)
            => Task.FromResult<(string? Json, string? Error)>((trivyJson, null));
    }

    [Fact]
    public async Task KubernetesScanner_ScanImagesWithTrivy_RecordsScannedWorkloads_WhenZeroFindings()
    {
        var scanner = new StubbedTrivyK8sScanner("""{"Results":[]}""");
        var workloads = new List<WorkloadSummaryDto>
        {
            new(
                ClusterId: "prod-k8s",
                ClusterName: "Prod K8s",
                Namespace: "default",
                Name: "web",
                DesiredReplicas: 2,
                ReadyReplicas: 2,
                AvailableReplicas: 2,
                Images: ["nginx:1.27.0"],
                CreationTimestamp: DateTime.UtcNow,
                Status: "Healthy",
                Kind: "Deployment")
        };

        var scannedAssets = new HashSet<string>(StringComparer.Ordinal);
        var diagnostics = new List<string>();

        var findings = await scanner.ScanImagesWithTrivyAsync(
            "prod-k8s",
            workloads,
            ["nginx:1.27.0"],
            scannedAssets,
            diagnostics,
            CancellationToken.None);

        Assert.Empty(findings);
        Assert.Contains("prod-k8s/default/web", scannedAssets);
    }

    [Fact]
    public void ParseVulnerabilityReport_UsesTrivyOperatorOwnerLabelsWhenInvolvedObjectsAbsent()
    {
        const string json = """
        {
          "metadata": {
            "labels": {
              "trivy-operator.resource.kind": "Deployment",
              "trivy-operator.resource.name": "api",
              "trivy-operator.resource.namespace": "prod"
            }
          },
          "report": {
            "artifact": { "repository": "registry.example.com/api", "tags": ["1.0"] },
            "vulnerabilities": [
              {
                "severity": "HIGH",
                "vulnerabilityID": "CVE-2025-0002",
                "packageName": "openssl",
                "installedVersion": "3.0.0",
                "fixedVersions": ["3.0.1"],
                "title": "openssl issue"
              }
            ]
          }
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var findings = new List<RawSecurityFinding>();
        var scannedAssets = new HashSet<string>(StringComparer.Ordinal);

        KubernetesVulnerabilityScanner.ParseVulnerabilityReport(doc.RootElement, "c1", findings, scannedAssets);

        Assert.Contains("c1/prod/api", scannedAssets);
        var finding = Assert.Single(findings);
        Assert.Equal("c1/prod/api", finding.AssetId);
        Assert.Equal("CVE-2025-0002", finding.CveId);
        Assert.Equal("trivy_operator", finding.Source);
    }

    [Fact]
    public void TryExtractVulnerabilityReportItems_RejectsUnexpectedShapes()
    {
        Assert.False(KubernetesVulnerabilityScanner.TryExtractVulnerabilityReportItems(null, out _));
        Assert.False(KubernetesVulnerabilityScanner.TryExtractVulnerabilityReportItems("not-a-json-element", out _));
        Assert.False(KubernetesVulnerabilityScanner.TryExtractVulnerabilityReportItems(new { items = "nope" }, out _));

        using var missingItems = JsonDocument.Parse("""{ "kind": "VulnerabilityReportList" }""");
        Assert.False(KubernetesVulnerabilityScanner.TryExtractVulnerabilityReportItems(missingItems.RootElement, out _));

        using var valid = JsonDocument.Parse("""{ "items": [ { "report": {} } ] }""");
        Assert.True(KubernetesVulnerabilityScanner.TryExtractVulnerabilityReportItems(valid.RootElement, out var items));
        Assert.Equal(1, items.GetArrayLength());
    }

    [Theory]
    [InlineData(0, 0, 0, false)]
    [InlineData(2, 0, 0, true)]   // CRD installed but zero reports for known workloads.
    [InlineData(2, 5, 0, true)]   // Reports exist but match none of the known workloads.
    [InlineData(2, 5, 2, false)]
    public void ShouldFallbackToTrivyCli_OnlyWhenWorkloadsExistWithoutCoverage(int workloads, int reports, int matched, bool expected)
    {
        Assert.Equal(expected, KubernetesVulnerabilityScanner.ShouldFallbackToTrivyCli(workloads, reports, matched));
    }

    private static WorkloadSummaryDto TrivyTestWorkload(string clusterId, string ns, string name) =>
        new(
            ClusterId: clusterId,
            ClusterName: "Test Cluster",
            Namespace: ns,
            Name: name,
            DesiredReplicas: 1,
            ReadyReplicas: 1,
            AvailableReplicas: 1,
            Images: ["registry.example.com/api:1.0"],
            CreationTimestamp: DateTime.UtcNow,
            Status: "Healthy",
            Kind: "Deployment");

    [Fact]
    public void ProcessTrivyOperatorReports_DoesNotMarkAssetsScannedWhenFallingBackToTrivyCli()
    {
        var scanner = new StubbedTrivyK8sScanner("""{"Results":[]}""");
        var workloads = new List<WorkloadSummaryDto> { TrivyTestWorkload("c1", "prod", "api") };
        var scannedAssets = new HashSet<string>(StringComparer.Ordinal);
        var diagnostics = new List<string>();

        // CRD exists but reports zero VulnerabilityReports -> CLI fallback, no scanned markers.
        using var emptyDoc = JsonDocument.Parse("""{ "items": [] }""");
        var emptyResult = scanner.ProcessTrivyOperatorReports(
            emptyDoc.RootElement.GetProperty("items"), "c1", workloads, scannedAssets, diagnostics);

        Assert.Null(emptyResult);
        Assert.Empty(scannedAssets);
        Assert.Contains(diagnostics, d => d.Contains("falling back to trivy CLI", StringComparison.Ordinal));

        // Reports exist but match none of the known workloads -> CLI fallback, and the
        // synthetic image asset ids from the discarded parse must not leak into scannedAssets.
        const string unmatchedReport = """
        {
          "report": {
            "artifact": { "repository": "registry.example.com/other", "tags": ["2.0"] },
            "vulnerabilities": [
              { "severity": "HIGH", "vulnerabilityID": "CVE-2025-9999", "packageName": "openssl", "title": "unrelated" }
            ]
          }
        }
        """;
        using var unmatchedDoc = JsonDocument.Parse($$"""{ "items": [ {{unmatchedReport}} ] }""");
        var unmatchedResult = scanner.ProcessTrivyOperatorReports(
            unmatchedDoc.RootElement.GetProperty("items"), "c1", workloads, scannedAssets, diagnostics);

        Assert.Null(unmatchedResult);
        Assert.Empty(scannedAssets);
        Assert.DoesNotContain("c1/image/registry.example.com/other:2.0", scannedAssets);
    }

    [Fact]
    public void ProcessTrivyOperatorReports_MarksMatchedAssetsScannedOnSuccess()
    {
        var scanner = new StubbedTrivyK8sScanner("""{"Results":[]}""");
        var workloads = new List<WorkloadSummaryDto> { TrivyTestWorkload("c1", "prod", "api") };
        var scannedAssets = new HashSet<string>(StringComparer.Ordinal);
        var diagnostics = new List<string>();

        const string matchedReport = """
        {
          "metadata": {
            "labels": {
              "trivy-operator.resource.kind": "Deployment",
              "trivy-operator.resource.name": "api",
              "trivy-operator.resource.namespace": "prod"
            }
          },
          "report": {
            "artifact": { "repository": "registry.example.com/api", "tags": ["1.0"] },
            "vulnerabilities": [
              { "severity": "HIGH", "vulnerabilityID": "CVE-2025-0002", "packageName": "openssl", "title": "openssl issue" }
            ]
          }
        }
        """;
        using var doc = JsonDocument.Parse($$"""{ "items": [ {{matchedReport}} ] }""");
        var result = scanner.ProcessTrivyOperatorReports(
            doc.RootElement.GetProperty("items"), "c1", workloads, scannedAssets, diagnostics);

        Assert.NotNull(result);
        Assert.Single(result!);
        Assert.Equal("c1/prod/api", result![0].AssetId);
        Assert.Contains("c1/prod/api", scannedAssets);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task RunScan_AutoResolvesPatchedWorkloadsAndHelmReleases()
    {
        using var fixture = new AuditTestFixture();
        const string workloadId = "prod-k8s/default/api";
        const string helmId = "prod-k8s/default/helm/ingress-nginx";

        fixture.K8sFindings =
        [
            new(SecurityAssetTypes.Workload, workloadId, "api", "Critical", 9.8, "CVE-2025-1001", null,
                "Critical image CVE", "openssl", "3.0.1", "3.0.2", true, "trivy-cli"),
            new(SecurityAssetTypes.HelmRelease, helmId, "ingress-nginx", "High", null, null, "ARTIFACTHUB-HIGH",
                "Helm chart has High vulnerabilities", "ingress-nginx", "4.10.0", "4.11.0", true, "artifacthub")
        ];
        fixture.K8sScannedIds = [workloadId, helmId];
        fixture.K8sScannedByType = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            [SecurityAssetTypes.Workload] = new HashSet<string>(StringComparer.Ordinal) { workloadId },
            [SecurityAssetTypes.HelmRelease] = new HashSet<string>(StringComparer.Ordinal) { helmId }
        };

        var run1 = await fixture.CreateRunAsync("kubernetes");
        await fixture.RunScanAsync(run1.Id);

        var openFindings = await fixture.GetFindingsAsync();
        Assert.Equal(2, openFindings.Count);
        Assert.All(openFindings, f => Assert.Equal("Open", f.Status));

        // Second scan: both workload and Helm release are patched -> 0 findings, both scanned.
        fixture.K8sFindings = [];
        var run2 = await fixture.CreateRunAsync("kubernetes");
        await fixture.RunScanAsync(run2.Id);

        var afterPatch = await fixture.GetFindingsAsync();
        Assert.Equal(2, afterPatch.Count);
        Assert.All(afterPatch, f =>
        {
            Assert.Equal("Resolved", f.Status);
            Assert.NotNull(f.ResolvedAt);
        });
    }

    [Fact]
    public async Task StartScan_ReapsStaleRunningRun_AfterTimeout()
    {
        using var fixture = new AuditTestFixture(new SecurityAuditOptions { StaleRunTimeoutMinutes = 10 });

        Guid staleRunId;
        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var staleRun = new SecurityScanRun
            {
                Status = "Running",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-25),
                Scope = "all",
                TriggeredBy = "Manual"
            };
            db.SecurityScanRuns.Add(staleRun);
            await db.SaveChangesAsync();
            staleRunId = staleRun.Id;
        }

        Guid newRunId;
        using (var scope = fixture.Provider.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<ISecurityAuditService>();
            var started = await service.StartScanAsync("hosts", "Manual");
            Assert.NotNull(started);
            Assert.NotEqual(staleRunId, started!.Run.Id);
            newRunId = started.Run.Id;
        }

        // Wait for the background scan spawned by StartScanAsync to finish before disposing the fixture.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            using var pollScope = fixture.Provider.CreateScope();
            var pollDb = pollScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var current = await pollDb.SecurityScanRuns.AsNoTracking().SingleAsync(r => r.Id == newRunId);
            if (current.Status != "Running")
            {
                break;
            }
            await Task.Delay(25);
        }

        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var reaped = await db.SecurityScanRuns.SingleAsync(r => r.Id == staleRunId);
            Assert.Equal("Failed", reaped.Status);
            Assert.NotNull(reaped.CompletedAt);
            Assert.Contains("timed out", reaped.Error, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task SecurityAuditWorker_RecoversOrphanedRunsOnStartup_AndReapsStaleRuns()
    {
        using var fixture = new AuditTestFixture(new SecurityAuditOptions { StaleRunTimeoutMinutes = 15 });
        var worker = new SecurityAuditWorker(
            fixture.Provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SecurityAuditWorker>.Instance);

        Guid orphanedRunId;
        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var orphanedRun = new SecurityScanRun
            {
                Status = "Running",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                Scope = "all",
                TriggeredBy = "Scheduled"
            };
            db.SecurityScanRuns.Add(orphanedRun);
            await db.SaveChangesAsync();
            orphanedRunId = orphanedRun.Id;
        }

        // Startup recovery should mark leftover 'Running' runs as Failed in single-process SQLite mode.
        await worker.RecoverOrphanedRunsOnStartupAsync(CancellationToken.None);

        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var recovered = await db.SecurityScanRuns.SingleAsync(r => r.Id == orphanedRunId);
            Assert.Equal("Failed", recovered.Status);
            Assert.Contains("restart", recovered.Error, StringComparison.OrdinalIgnoreCase);
        }

        // Now insert a stale 'Running' run older than StaleRunTimeoutMinutes and verify scheduled tick reaps it.
        Guid staleRunId;
        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var staleRun = new SecurityScanRun
            {
                Status = "Running",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-45),
                Scope = "all",
                TriggeredBy = "Scheduled"
            };
            db.SecurityScanRuns.Add(staleRun);
            await db.SaveChangesAsync();
            staleRunId = staleRun.Id;
        }

        await worker.TryRunScheduledScanAsync(CancellationToken.None);

        // Wait for any scheduled background scan spawned by TryRunScheduledScanAsync to finish before disposing.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            using var pollScope = fixture.Provider.CreateScope();
            var pollDb = pollScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var anyRunning = await pollDb.SecurityScanRuns.AsNoTracking().AnyAsync(r => r.Status == "Running");
            if (!anyRunning)
            {
                break;
            }
            await Task.Delay(25);
        }

        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var stale = await db.SecurityScanRuns.SingleAsync(r => r.Id == staleRunId);
            Assert.Equal("Failed", stale.Status);
            Assert.Contains("timed out", stale.Error, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Settings_RoundTripWithDefaults()
    {
        using var fixture = new AuditTestFixture();

        using var scope = fixture.Provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ISecurityAuditService>();

        var defaults = await service.GetSettingsAsync();
        Assert.True(defaults.Enabled);
        Assert.Equal(24, defaults.IntervalHours);
        Assert.True(defaults.NotifyCriticalHigh);
        Assert.Equal("Low", defaults.MinSeverityToReport);

        var updated = await service.UpdateSettingsAsync(new UpdateSecurityAuditSettingsRequest(
            Enabled: false,
            IntervalHours: 0, // clamped to 1
            NotifyCriticalHigh: true,
            MinSeverityToReport: "nonsense"));
        Assert.False(updated.Enabled);
        Assert.Equal(1, updated.IntervalHours);
        Assert.Equal("Low", updated.MinSeverityToReport);

        var persisted = await service.GetSettingsAsync();
        Assert.False(persisted.Enabled);
    }

    // -----------------------------------------------------------------
    // Endpoint wiring (full app, standby SQLite, API-key auth)
    // -----------------------------------------------------------------

    private sealed class SecurityAuditAppFactory : WebApplicationFactory<Program>
    {
        private readonly string _tempDbFile = Path.Combine(Path.GetTempPath(), $"cp-test-security-{Guid.NewGuid():N}.db");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Temporal:Enabled", "false");
        builder.UseSetting("ConnectionStrings:ControlPlaneDatabase", SharedTestPostgres.CreateDatabase().ConnectionString);
            builder.UseSetting("ControlPlane:ApiKey", "dev-secret-key-123");
            builder.UseSetting("ConnectionStrings:PostgresDatabase", "");
            builder.UseEnvironment("Development");

            builder.ConfigureServices(services =>
            {
                var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<ControlPlaneDbContext>));
                if (descriptor != null)
                {
                    services.Remove(descriptor);
                }

                services.AddDbContext<ControlPlaneDbContext>(options =>
                {
                    options.UseNpgsql(SharedTestPostgres.CreateDatabase().ConnectionString)
                        .UseSnakeCaseNamingConvention();
                });
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (File.Exists(_tempDbFile))
            {
                try { File.Delete(_tempDbFile); } catch { }
            }
        }
    }

    private static HttpClient CreateAuthClient(SecurityAuditAppFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-ControlPlane-Key", "dev-secret-key-123");
        return client;
    }

    [Fact]
    public async Task SecurityEndpoints_RequireAuthAndReturnShapes()
    {
        await using var factory = new SecurityAuditAppFactory();

        // Unauthenticated request is rejected.
        var anonymous = factory.CreateClient();
        var unauthorized = await anonymous.GetAsync("/api/v1/security/summary");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var client = CreateAuthClient(factory);

        var summaryResponse = await client.GetAsync("/api/v1/security/summary");
        Assert.Equal(HttpStatusCode.OK, summaryResponse.StatusCode);
        var summary = await summaryResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(summary.TryGetProperty("totalOpen", out _));
        Assert.True(summary.TryGetProperty("criticalCount", out _));

        var findingsResponse = await client.GetAsync("/api/v1/security/findings");
        Assert.Equal(HttpStatusCode.OK, findingsResponse.StatusCode);
        var findings = await findingsResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, findings.GetProperty("totalCount").GetInt32());
        Assert.Equal(JsonValueKind.Array, findings.GetProperty("items").ValueKind);

        var scansResponse = await client.GetAsync("/api/v1/security/scans");
        Assert.Equal(HttpStatusCode.OK, scansResponse.StatusCode);

        var settingsResponse = await client.GetAsync("/api/v1/security/settings");
        Assert.Equal(HttpStatusCode.OK, settingsResponse.StatusCode);
        var settings = await settingsResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(settings.GetProperty("enabled").GetBoolean());
        Assert.Equal(24, settings.GetProperty("intervalHours").GetInt32());

        // PATCH with an invalid status -> 400.
        var badPatch = await client.PatchAsJsonAsync("/api/v1/security/findings/00000000-0000-0000-0000-000000000001", new { status = "Bogus" });
        Assert.Equal(HttpStatusCode.BadRequest, badPatch.StatusCode);
    }
}