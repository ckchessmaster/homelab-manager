using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.SecurityAudit;
using ControlPlane.Api.Features.SecurityAudit.Enrichment;
using ControlPlane.Api.Features.Workloads;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

/// <summary>
/// Unit tests for the Trivy Security Scanning Enhancements pipeline: severity
/// normalization (OSV CVSS v3/v4 + distro urgency), agent_native dedup, Windows
/// Defender/MSRT heuristics, Trivy JSON CVSS extraction, trivy sbom/k8s parsing,
/// enrichment clients (KEV/EPSS/NVD/MSRC), the composite risk score, suppression
/// rule evaluation, and exposure correlation helpers. All tests are pure/unit
/// level (no Docker, no network).
/// </summary>
public class SecurityAuditEnhancementsTests
{
    // -----------------------------------------------------------------
    // Test doubles
    // -----------------------------------------------------------------

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string> Uris { get; } = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
            {
                Requests.Add(request);
                Uris.Add(request.RequestUri?.ToString() ?? string.Empty);
            }

            return Task.FromResult(_responder(request));
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public StubHttpClientFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private static HttpResponseMessage Json(string content, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };

    private static readonly MemoryCacheOptions CacheOptions = new();

    private sealed class FakeKevClient : ICisaKevClient
    {
        public Dictionary<string, KevCatalogEntry> Catalog { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Task<Dictionary<string, KevCatalogEntry>> GetCatalogAsync(CancellationToken ct = default) =>
            Task.FromResult(Catalog);
    }

    private sealed class FakeEpssClient : IEpssClient
    {
        public Dictionary<string, EpssScore> Scores { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Task<Dictionary<string, EpssScore>> GetScoresAsync(IReadOnlyList<string> cveIds, List<string>? diagnostics = null, CancellationToken ct = default) =>
            Task.FromResult(Scores);
    }

    private sealed class FakeNvdClient : INvdClient
    {
        public Dictionary<string, NvdCvssResult> Results { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int CallCount;
        public Task<NvdCvssResult?> GetCvssAsync(string cveId, List<string>? diagnostics = null, CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(Results.TryGetValue(cveId, out var r) ? r : null);
        }
    }

    private sealed class FakeMsrcClient : IMsrcCvrfClient
    {
        public Dictionary<string, List<MsrcKbVulnerability>?> KbIndex { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Task<IReadOnlyList<MsrcKbVulnerability>?> ExpandKbAsync(string kbArticleId, List<string>? diagnostics = null, CancellationToken ct = default) =>
            Task.FromResult(KbIndex.TryGetValue(kbArticleId, out var list) ? list : (IReadOnlyList<MsrcKbVulnerability>?)Array.Empty<MsrcKbVulnerability>());
    }

    private static SecurityFinding BuildFinding(
        string assetId = "host-1",
        string? cveId = "CVE-2026-12345",
        string? advisoryId = "DSA-6727-2",
        string packageName = "sudo",
        string fingerprint = "host|host-1|CVE-2026-12345|sudo") =>
        new()
        {
            AssetType = SecurityAssetTypes.Host,
            AssetId = assetId,
            AssetName = "proxmox",
            Severity = SecuritySeverity.Unknown,
            CveId = cveId,
            AdvisoryId = advisoryId,
            Title = "sudo security update",
            PackageName = packageName,
            Fingerprint = fingerprint,
            Status = SecurityFindingStatuses.Open
        };

    // -----------------------------------------------------------------
    // OsvClient: severity + CVSS resolution
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("high", SecuritySeverity.High)]
    [InlineData("HIGH", SecuritySeverity.High)]
    [InlineData("end-of-life", SecuritySeverity.High)]
    [InlineData("medium", SecuritySeverity.Medium)]
    [InlineData("low", SecuritySeverity.Low)]
    [InlineData("unimportant", SecuritySeverity.Low)]
    [InlineData("not yet assigned", SecuritySeverity.Unknown)]
    [InlineData("", SecuritySeverity.Unknown)]
    [InlineData(null, SecuritySeverity.Unknown)]
    public void MapDistroUrgency_MapsDebianUrgencyValues(string? urgency, string expected)
    {
        Assert.Equal(expected, OsvClient.MapDistroUrgency(urgency));
    }

    private const string CvssV3_98_Vector = "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H";
    private const string CvssV3_75_Vector = "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:N/I:H/A:N";

    private static OsvPackageQuery SudoQuery => new("Debian:13", "sudo", "1.9.16p2-3+deb13u8");

    private static string BuildOsvVulnJson(string id, string severityBlock, string extraBlock = "") =>
        $@"{{
            ""id"": ""{id}"",
            ""affected"": [{{ ""package"": {{ ""name"": ""sudo"", ""ecosystem"": ""Debian:13"" }},
                            ""ranges"": [{{ ""events"": [{{ ""fixed"": ""1.9.16p2-3+deb13u9"" }}] }}] }}],
            {severityBlock}
            {extraBlock}
        }}";

    [Fact]
    public void TryParseVulnerability_ExtractsCvssV3ScoreAndSeverity()
    {
        var json = BuildOsvVulnJson("DSA-6727-2",
            $@"""severity"": [{{ ""type"": ""CVSS_V3"", ""score"": ""{CvssV3_98_Vector}"" }}],
            ""summary"": ""sudo privilege escalation""");

        using var doc = JsonDocument.Parse(json);
        var vuln = OsvClient.TryParseVulnerability(doc.RootElement, SudoQuery);

        Assert.NotNull(vuln);
        Assert.Equal("DSA-6727-2", vuln!.Id);
        Assert.Equal(SecuritySeverity.Critical, vuln.Severity);
        Assert.Equal(9.8, vuln.CvssScore!.Value, 1);
        Assert.Equal("1.9.16p2-3+deb13u9", vuln.FixedVersion);
    }

    [Fact]
    public void TryParseVulnerability_KeepsDbSeverityAndStillExtractsScore()
    {
        // database_specific.severity wins for the band, but the CVSS score must
        // still be extracted (plan: 'always extract CvssScore even when severity populated').
        var json = BuildOsvVulnJson("DEBIAN-CVE-2026-82474",
            $@"""database_specific"": {{ ""severity"": ""Critical"" }},
            ""severity"": [{{ ""type"": ""CVSS_V3"", ""score"": ""{CvssV3_75_Vector}"" }}]");

        using var doc = JsonDocument.Parse(json);
        var vuln = OsvClient.TryParseVulnerability(doc.RootElement, SudoQuery);

        Assert.NotNull(vuln);
        Assert.Equal(SecuritySeverity.Critical, vuln!.Severity);
        Assert.Equal(7.5, vuln.CvssScore!.Value, 1);
    }

    [Fact]
    public void TryParseVulnerability_ParsesNumericCvssV4()
    {
        var json = BuildOsvVulnJson("GHSA-v4-test",
            @"""severity"": [{ ""type"": ""CVSS_V4"", ""score"": ""8.9"" }]");

        using var doc = JsonDocument.Parse(json);
        var vuln = OsvClient.TryParseVulnerability(doc.RootElement, SudoQuery);

        Assert.NotNull(vuln);
        Assert.Equal(SecuritySeverity.High, vuln!.Severity);
        Assert.Equal(8.9, vuln.CvssScore!.Value, 1);
    }

    [Fact]
    public void TryParseVulnerability_FallsBackToEcosystemUrgency()
    {
        var json = BuildOsvVulnJson("DEBIAN-CVE-2026-82474",
            @"""ecosystem_specific"": { ""urgency"": ""high"" }");

        using var doc = JsonDocument.Parse(json);
        var vuln = OsvClient.TryParseVulnerability(doc.RootElement, SudoQuery);

        Assert.NotNull(vuln);
        Assert.Equal(SecuritySeverity.High, vuln!.Severity);
        Assert.Null(vuln.CvssScore);
    }

    [Fact]
    public void TryParseVulnerability_NotYetAssignedStaysUnknownForNvd()
    {
        var json = BuildOsvVulnJson("DEBIAN-CVE-2005-1119",
            @"""ecosystem_specific"": { ""urgency"": ""not yet assigned"" }");

        using var doc = JsonDocument.Parse(json);
        var vuln = OsvClient.TryParseVulnerability(doc.RootElement, SudoQuery);

        Assert.NotNull(vuln);
        Assert.Equal(SecuritySeverity.Unknown, vuln!.Severity);
        Assert.Null(vuln.CvssScore);
    }

    [Fact]
    public void TryParseVulnerability_ReadsDatabaseSpecificCvssScore()
    {
        var json = BuildOsvVulnJson("DSA-1",
            @"""database_specific"": { ""cvss_score"": 8.1 }",
            extraBlock: string.Empty);

        using var doc = JsonDocument.Parse(json);
        var vuln = OsvClient.TryParseVulnerability(doc.RootElement, SudoQuery);

        Assert.NotNull(vuln);
        Assert.Equal(8.1, vuln!.CvssScore!.Value, 1);
        // The score-derived band keeps the finding out of the Unknown bucket.
        Assert.Equal(SecuritySeverity.High, vuln.Severity);
    }

    // -----------------------------------------------------------------
    // HostVulnerabilityScanner: CVE normalization, dedup, Windows heuristics
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("DEBIAN-CVE-2026-82474", "CVE-2026-82474")]
    [InlineData("UBUNTU-CVE-2026-1", "CVE-2026-1")]
    [InlineData("CVE-2026-82474", "CVE-2026-82474")]
    [InlineData("DSA-6727-2", null)]
    [InlineData("USN-7000-1", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void NormalizeCveId_StripsDistroPrefixes(string? input, string? expected)
    {
        Assert.Equal(expected, HostVulnerabilityScanner.NormalizeCveId(input));
    }

    [Theory]
    [InlineData("2026-12 Security Intelligence Update for Microsoft Defender Antivirus - KB2267602 (Version 1.441.1234.0)", null, true)]
    [InlineData("Malicious Software Removal Tool x64 - v5.141 (KB890830)", null, true)]
    [InlineData(null, "890830", true)]
    [InlineData(null, "KB2267602", true)]
    [InlineData(null, "KB890830", true)]
    [InlineData("2026-12 Cumulative Update for Windows 11 (KB5143580)", "5143580", false)]
    [InlineData(null, null, false)]
    public void IsDefenderOrMsrtUpdate_ClassifiesInformationalUpdates(string? title, string? advisoryId, bool expected)
    {
        Assert.Equal(expected, HostVulnerabilityScanner.IsDefenderOrMsrtUpdate(title, advisoryId, null));
    }

    private static HostEntity BuildHost(string distro = "debian") => new()
    {
        Id = Guid.NewGuid(),
        Hostname = "proxmox",
        IpAddress = "192.168.1.10",
        OsFamily = "linux_debian",
        Agent = new AgentState { Installed = true, OsDistro = distro }
    };

    [Fact]
    public void MapNativePackages_DefenderUpdateGetsLowHeuristicSeverity()
    {
        var host = BuildHost("windows");
        host.Agent.OsDistro = "windows";

        var packages = new List<AgentSecurityPackage>
        {
            new()
            {
                Name = "2026-12 Security Intelligence Update for Microsoft Defender Antivirus - KB2267602 (Version 1.441.1234.0)",
                Title = "2026-12 Security Intelligence Update for Microsoft Defender Antivirus - KB2267602 (Version 1.441.1234.0)",
                IsSecurity = true,
                Severity = "",
                AdvisoryId = "2267602"
            }
        };

        var findings = HostVulnerabilityScanner.MapNativePackages(host, packages, "windows").ToList();

        Assert.Single(findings);
        Assert.Equal(SecuritySeverity.Low, findings[0].Severity);
        Assert.Equal(CvssSources.Heuristic, findings[0].CvssSource);
        Assert.Equal("agent_native", findings[0].Source);
    }

    [Fact]
    public void MapNativePackages_OtherWindowsKbStaysUnknownForMsrcExpansion()
    {
        var host = BuildHost("windows");
        host.Agent.OsDistro = "windows";

        var packages = new List<AgentSecurityPackage>
        {
            new()
            {
                Name = "2026-12 Cumulative Update for Windows 11 version 24H2 (KB5143580)",
                Title = "2026-12 Cumulative Update for Windows 11 version 24H2 (KB5143580)",
                IsSecurity = true,
                Severity = "",
                AdvisoryId = "5143580"
            }
        };

        var findings = HostVulnerabilityScanner.MapNativePackages(host, packages, "windows").ToList();

        Assert.Single(findings);
        Assert.Equal(SecuritySeverity.Unknown, findings[0].Severity);
        Assert.Null(findings[0].CvssSource);
    }

    [Fact]
    public void DeduplicateNativeAgainstOsv_RemovesCoveredAgentNativeRows()
    {
        var native = new List<RawSecurityFinding>
        {
            new(SecurityAssetTypes.Host, "host-1", "proxmox", SecuritySeverity.Unknown, null, null, "DSA-6727-2",
                "sudo security update", "sudo", "1.9.16p2-3+deb13u8", "1.9.16p2-3+deb13u9", true, "agent_native"),
            new(SecurityAssetTypes.Host, "host-1", "proxmox", SecuritySeverity.Unknown, null, null, "DSA-1111-1",
                "other package update", "otherpkg", "1.0", "1.1", true, "agent_native")
        };

        var osv = new List<RawSecurityFinding>
        {
            new(SecurityAssetTypes.Host, "host-1", "proxmox", SecuritySeverity.High, 7.8, "CVE-2026-12345", "DSA-6727-2",
                "sudo vuln", "sudo", "1.9.16p2-3+deb13u8", "1.9.16p2-3+deb13u9", true, "osv")
        };

        var deduped = HostVulnerabilityScanner.DeduplicateNativeAgainstOsv(native, osv);

        Assert.Single(deduped);
        Assert.Equal("otherpkg", deduped[0].PackageName);
    }

    [Fact]
    public void ParseTrivySbomJson_ExtractsFindingsAndSkipsDedupedOsPackages()
    {
        var json = """
        {
          "SchemaVersion": 5,
          "Results": [
            {
              "TargetName": "sbom",
              "Vulnerabilities": [
                {
                  "VulnerabilityID": "CVE-2026-9999",
                  "PkgName": "sudo",
                  "InstalledVersion": "1.9.16p2-3+deb13u8",
                  "FixedVersion": "1.9.16p2-3+deb13u9",
                  "Severity": "HIGH",
                  "Title": "sudo vuln",
                  "CVSS": { "nvd": { "V3Score": 7.8 } }
                },
                {
                  "VulnerabilityID": "CVE-2026-8888",
                  "PkgName": "express",
                  "InstalledVersion": "4.19.2",
                  "Severity": "CRITICAL",
                  "PkgPath": "/usr/lib/node_modules/express",
                  "CVSS": { "ghsa": { "V3Score": 9.1 }, "nvd": { "V3Score": 9.8 } }
                }
              ]
            }
          ]
        }
        """;

        var host = BuildHost();
        var skipPackageVersion = new HashSet<string>(StringComparer.Ordinal)
        {
            HostVulnerabilityScanner.BuildPackageVersionKey("sudo", "1.9.16p2-3+deb13u8")
        };
        var skipCve = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "sudo|CVE-2026-9999"
        };

        var findings = HostVulnerabilityScanner.ParseTrivySbomJson(json, host, skipPackageVersion, skipCve);

        // The deb-managed sudo finding is deduped against the native/osv passes.
        Assert.Single(findings);
        var finding = findings[0];
        Assert.Equal("trivy_sbom", finding.Source);
        Assert.Equal("CVE-2026-8888", finding.CveId);
        Assert.Equal("express", finding.PackageName);
        Assert.Equal(SecuritySeverity.Critical, finding.Severity);
        Assert.Equal(9.8, finding.CvssScore!.Value, 1); // NVD preferred over GHSA
        Assert.Equal(CvssSources.Trivy, finding.CvssSource);
        Assert.True(finding.FixAvailable is false);
    }

    // -----------------------------------------------------------------
    // TrivyJson CVSS extraction
    // -----------------------------------------------------------------

    [Fact]
    public void ExtractCvssScore_PrefersNvdOverOtherSources()
    {
        using var doc = JsonDocument.Parse("""
        { "CVSS": { "ghsa": { "V3Score": 9.1 }, "nvd": { "V3Score": 9.8 }, "redhat": { "V3Score": 7.5 } } }
        """);

        Assert.Equal(9.8, TrivyJson.ExtractCvssScore(doc.RootElement));
    }

    [Fact]
    public void ExtractCvssScore_FallsBackToMaxAcrossSources()
    {
        using var doc = JsonDocument.Parse("""
        { "cvss": { "ghsa": { "V3Score": 9.1 }, "redhat": { "V3Score": 7.5 } } }
        """);

        Assert.Equal(9.1, TrivyJson.ExtractCvssScore(doc.RootElement));
    }

    [Fact]
    public void ExtractCvssScore_ReadsFlatScoreAndRejectsOutOfRange()
    {
        using var flat = JsonDocument.Parse("""{ "score": 7.7 }""");
        Assert.Equal(7.7, TrivyJson.ExtractCvssScore(flat.RootElement));

        using var invalid = JsonDocument.Parse("""{ "score": 42 }""");
        Assert.Null(TrivyJson.ExtractCvssScore(invalid.RootElement));

        using var none = JsonDocument.Parse("""{ "severity": "HIGH" }""");
        Assert.Null(TrivyJson.ExtractCvssScore(none.RootElement));
    }

    // -----------------------------------------------------------------
    // KubernetesVulnerabilityScanner: operator/CLI CVSS + k8s misconfigs
    // -----------------------------------------------------------------

    [Fact]
    public void ParseTrivyImageJson_ExtractsCvssScore()
    {
        var json = """
        {
          "Results": [
            {
              "Vulnerabilities": [
                {
                  "VulnerabilityID": "CVE-2026-6666",
                  "PkgName": "libssl3",
                  "InstalledVersion": "3.0.0",
                  "FixedVersion": "3.0.2",
                  "Severity": "CRITICAL",
                  "Title": "openssl vuln",
                  "CVSS": { "nvd": { "V3Score": 9.8 }, "ghsa": { "V3Score": 9.1 } }
                }
              ]
            }
          ]
        }
        """;

        var findings = KubernetesVulnerabilityScanner.ParseTrivyImageJson(json, "home", "nginx:1.25");

        Assert.Single(findings);
        Assert.Equal(9.8, findings[0].CvssScore!.Value, 1);
        Assert.Equal(CvssSources.Trivy, findings[0].CvssSource);
        Assert.Equal("trivy", findings[0].Source);
    }

    [Fact]
    public void ParseVulnerabilityReport_ExtractsFlatOperatorScore()
    {
        var json = """
        {
          "metadata": { "name": "report-1" },
          "report": {
            "artifact": { "repository": "nginx", "tags": ["1.25"] },
            "involvedObjects": {
              "Deployment:web": { "kind": "Deployment", "namespace": "default", "name": "web" }
            },
            "vulnerabilities": [
              {
                "vulnerabilityID": "CVE-2026-7777",
                "severity": "HIGH",
                "packageName": "openssl",
                "installedVersion": "3.0.0",
                "fixedVersions": ["3.0.1"],
                "title": "openssl vuln",
                "score": 7.7
              }
            ]
          }
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var findings = new List<RawSecurityFinding>();
        var scanned = new HashSet<string>(StringComparer.Ordinal);

        KubernetesVulnerabilityScanner.ParseVulnerabilityReport(doc.RootElement, "home", findings, scanned);

        Assert.Single(findings);
        Assert.Equal(7.7, findings[0].CvssScore!.Value, 1);
        Assert.Equal(CvssSources.Trivy, findings[0].CvssSource);
        Assert.Equal("trivy_operator", findings[0].Source);
        Assert.Contains("home/default/web", scanned);
    }

    private static WorkloadSummaryDto BuildWorkload(string clusterId, string ns, string name, string kind = "Deployment") =>
        new(clusterId, clusterId, ns, name, 1, 1, 1, new List<string>(), null, "Running", kind);

    [Fact]
    public void ParseTrivyK8sMisconfigJson_MapsKnownWorkloadAndSyntheticTargets()
    {
        var json = """
        {
          "SchemaVersion": 5,
          "Results": [
            {
              "Target": "deployment kube-system coredns",
              "Misconfigurations": [
                {
                  "ID": "KSV005",
                  "AVDID": "AVD-KSV-005",
                  "Title": "Container is running as root",
                  "Severity": "HIGH",
                  "Message": "container running as root user",
                  "Description": "Pods should not run as root",
                  "Resolution": "Set securityContext.runAsNonRoot=true",
                  "PrimaryURL": "https://avd.aquasec.com/misconfig/ksv005"
                }
              ]
            },
            {
              "Target": "ingress default/public-app",
              "Misconfigurations": [
                { "ID": "KSV010", "Severity": "MEDIUM", "Title": "Ingress without TLS" }
              ]
            }
          ]
        }
        """;

        var workloads = new List<WorkloadSummaryDto> { BuildWorkload("home", "kube-system", "coredns") };
        var scanned = new HashSet<string>(StringComparer.Ordinal);

        var findings = KubernetesVulnerabilityScanner.ParseTrivyK8sMisconfigJson(json, "home", workloads, scanned);

        Assert.Equal(2, findings.Count);

        var mapped = findings.Single(f => f.AssetId == "home/kube-system/coredns");
        Assert.Equal(SecurityFindingTypes.Misconfiguration, mapped.FindingType);
        Assert.Equal("trivy_k8s", mapped.Source);
        Assert.Equal("AVD-KSV-005", mapped.AdvisoryId);
        Assert.Equal(SecuritySeverity.High, mapped.Severity);
        Assert.True(mapped.FixAvailable);
        Assert.Contains("runAsNonRoot", mapped.MetadataJson);
        // Mapped workloads are not registered as scanned by the misconfig pass
        // (vulnerability auto-resolve stays governed by the image/operator passes).
        Assert.DoesNotContain("home/kube-system/coredns", scanned);

        var synthetic = findings.Single(f => f.AssetId.StartsWith("home/misconfig/", StringComparison.Ordinal));
        Assert.Equal(SecuritySeverity.Medium, synthetic.Severity);
        Assert.Contains(synthetic.AssetId, scanned);
    }

    [Fact]
    public void MapMisconfigTarget_DerivesKindAndNamespaceFromTarget()
    {
        var workloads = new List<WorkloadSummaryDto>();

        var mapping = KubernetesVulnerabilityScanner.MapMisconfigTarget("home", "ingress default/public-app", workloads);

        Assert.True(mapping.IsSynthetic);
        Assert.Equal("Ingress", mapping.Kind);
        Assert.Equal("default", mapping.Namespace);
        Assert.Equal("home/misconfig/ingress/default/public-app", mapping.AssetId);

        var empty = KubernetesVulnerabilityScanner.MapMisconfigTarget("home", null, workloads);
        Assert.Equal("home/misconfig/unknown", empty.AssetId);
    }

    // -----------------------------------------------------------------
    // CISA KEV client
    // -----------------------------------------------------------------

    private const string kevFeedJson = """
    {
      "title": "CISA Catalog of Known Exploited Vulnerabilities",
      "catalogVersion": "2026.12.01",
      "dateReleased": "2026-12-01T00:00:00",
      "count": 2,
      "vulnerabilities": [
        {
          "cveID": "CVE-2021-44228",
          "vendorProject": "Apache",
          "product": "Log4j",
          "dateAdded": "2021-12-10",
          "dueDate": "2021-12-24",
          "knownRansomwareCampaignUse": "Known",
          "shortDescription": "Log4Shell JNDI injection"
        },
        {
          "cveID": "CVE-2024-0001",
          "vendorProject": "Palo Alto",
          "product": "PAN-OS",
          "dateAdded": "2024-01-05",
          "knownRansomwareCampaignUse": "Unknown"
        }
      ]
    }
    """;

    [Fact]
    public void CisaKev_ParseCatalogExtractsEntries()
    {
        var catalog = CisaKevClient.ParseCatalog(kevFeedJson);

        Assert.Equal(2, catalog.Count);
        Assert.True(catalog.ContainsKey("CVE-2021-44228"));

        var log4j = catalog["CVE-2021-44228"];
        Assert.True(log4j.KnownRansomwareCampaignUse);
        Assert.NotNull(log4j.DueDate);
        Assert.Equal(2021, log4j.DueDate!.Value.Year);
        Assert.Equal(12, log4j.DueDate.Value.Month);
        Assert.Equal(24, log4j.DueDate.Value.Day);

        // Npgsql maps SecurityFinding.KevDueDate to a PostgreSQL 'timestamp with time
        // zone' column and rejects DateTimeKind.Unspecified — the parser must always
        // produce Utc values.
        Assert.Equal(DateTimeKind.Utc, log4j.DueDate.Value.Kind);

        var panos = catalog["CVE-2024-0001"];
        Assert.False(panos.KnownRansomwareCampaignUse);
        Assert.Null(panos.DueDate);
    }

    [Theory]
    [InlineData("2021-12-24", 2021, 12, 24)]
    [InlineData("2027-01-15T00:00:00Z", 2027, 1, 15)]
    [InlineData("2027-01-15T12:00:00+02:00", 2027, 1, 15)]
    public void CisaKev_ParseKeDueDate_AlwaysProducesUtcKind(string raw, int year, int month, int day)
    {
        var parsed = CisaKevClient.ParseKeDueDate(raw);

        Assert.NotNull(parsed);
        Assert.Equal(DateTimeKind.Utc, parsed!.Value.Kind);
        Assert.Equal(year, parsed.Value.Year);
        Assert.Equal(month, parsed.Value.Month);
        Assert.Equal(day, parsed.Value.Day);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("not-a-date")]
    public void CisaKev_ParseKeDueDate_InvalidInputReturnsNull(string? raw)
    {
        Assert.Null(CisaKevClient.ParseKeDueDate(raw));
    }

    [Fact]
    public async Task CisaKevClient_CachesAndFallsBackToStaleOnFailure()
    {
        var cache = new MemoryCache(CacheOptions);
        var calls = 0;

        var handler = new StubHandler(_ =>
        {
            calls++;
            return calls == 1
                ? Json(kevFeedJson)
                : Json("{}", HttpStatusCode.InternalServerError);
        });

        var client = new CisaKevClient(new StubHttpClientFactory(handler), cache, NullLogger<CisaKevClient>.Instance);

        var first = await client.GetCatalogAsync();
        Assert.Equal(2, first.Count);

        // Second call served from cache (no additional HTTP request).
        var second = await client.GetCatalogAsync();
        Assert.Equal(2, second.Count);
        Assert.Equal(1, calls);

        // Evict the cache to force a fetch that fails -> stale fallback wins.
        cache.Remove("kev:catalog");
        var third = await client.GetCatalogAsync();
        Assert.Equal(2, calls);
        Assert.Equal(2, third.Count); // served from _lastGoodCatalog despite HTTP 500
    }

    // -----------------------------------------------------------------
    // FIRST EPSS client
    // -----------------------------------------------------------------

    [Fact]
    public void Epss_ParseResponseHandlesStringAndNumericValues()
    {
        var json = """
        {
          "status": "OK",
          "total_results": 2,
          "data": [
            { "cve": "CVE-2026-1", "epss": "0.5", "percentile": "0.9" },
            { "cve": "CVE-2026-2", "epss": 0.1, "percentile": 0.5 },
            { "cve": "CVE-2026-3", "epss": "not-a-number" }
          ]
        }
        """;

        var parsed = EpssClient.ParseResponse(json);

        Assert.Equal(2, parsed.Count);
        Assert.Equal(0.5, parsed["CVE-2026-1"].Score);
        Assert.Equal(0.9, parsed["CVE-2026-1"].Percentile);
        Assert.Equal(0.1, parsed["CVE-2026-2"].Score);
        Assert.False(parsed.ContainsKey("CVE-2026-3"));
    }

    [Fact]
    public async Task EpssClient_BatchesBy100AndCachesPerCve()
    {
        var cache = new MemoryCache(CacheOptions);
        var cveIds = Enumerable.Range(1, 150).Select(i => $"CVE-2026-{i:D4}").ToList();

        var handler = new StubHandler(request =>
        {
            var data = string.Join(",", cveIds
                .Where(c => request.RequestUri!.Query.Contains(Uri.EscapeDataString(c)))
                .Select(c => $$"""{ "cve": "{{c}}", "epss": "0.25", "percentile": "0.75" }"""));
            return Json($$"""{ "status": "OK", "data": [{{data}}] }""");
        });

        var client = new EpssClient(new StubHttpClientFactory(handler), cache, NullLogger<EpssClient>.Instance);

        var scores = await client.GetScoresAsync(cveIds);

        Assert.Equal(150, scores.Count);
        Assert.Equal(2, handler.Requests.Count); // 100 + 50 batched

        // Second call fully served from the per-CVE cache.
        var scores2 = await client.GetScoresAsync(cveIds);
        Assert.Equal(150, scores2.Count);
        Assert.Equal(2, handler.Requests.Count);
    }

    // -----------------------------------------------------------------
    // NVD client
    // -----------------------------------------------------------------

    [Fact]
    public void Nvd_ParseCvssPrefersV31ThenV30ThenV40ThenV2()
    {
        var json = """
        {
          "resultsPerPage": 1,
          "totalResults": 1,
          "vulnerabilities": [
            {
              "cve": {
                "id": "CVE-2026-3",
                "metrics": {
                  "cvssMetricV31": [ { "cvssData": { "baseScore": 7.5, "vectorString": "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:N/I:H/A:N", "baseSeverity": "HIGH" } } ],
                  "cvssMetricV2": [ { "cvssData": { "baseScore": 6.8 } } ]
                }
              }
            }
          ]
        }
        """;

        var result = NvdClient.ParseCvss(json);
        Assert.NotNull(result);
        Assert.Equal(7.5, result!.Score);
        Assert.Equal("HIGH", result.Severity);

        var v40Only = """
        {
          "vulnerabilities": [
            { "cve": { "id": "CVE-2026-4", "metrics": { "cvssMetricV40": [ { "cvssData": { "baseScore": 8.9 } } ] } } }
          ]
        }
        """;
        var v40 = NvdClient.ParseCvss(v40Only);
        Assert.NotNull(v40);
        Assert.Equal(8.9, v40!.Score);

        var unknown = """{ "totalResults": 0, "vulnerabilities": [] } """;
        Assert.Null(NvdClient.ParseCvss(unknown));
    }

    [Fact]
    public async Task NvdClient_SendsApiKeyHeaderAndCachesResult()
    {
        var cache = new MemoryCache(CacheOptions);
        var nvdJson = """
        {
          "vulnerabilities": [
            { "cve": { "id": "CVE-2026-5", "metrics": { "cvssMetricV31": [ { "cvssData": { "baseScore": 9.1 } } ] } } }
          ]
        }
        """;

        var handler = new StubHandler(_ => Json(nvdJson));
        var options = Options.Create(new SecurityAuditOptions { NvdApiKey = "test-nvd-key" });
        var client = new NvdClient(new StubHttpClientFactory(handler), cache, NullLogger<NvdClient>.Instance, options);

        var first = await client.GetCvssAsync("CVE-2026-5");
        Assert.NotNull(first);
        Assert.Equal(9.1, first!.Score);

        Assert.Single(handler.Requests);
        Assert.True(handler.Requests[0].Headers.Contains("apiKey"));
        Assert.Equal("test-nvd-key", handler.Requests[0].Headers.GetValues("apiKey").Single());

        // Cached: no second HTTP request.
        var second = await client.GetCvssAsync("CVE-2026-5");
        Assert.Equal(9.1, second!.Score);
        Assert.Single(handler.Requests);
    }

    // -----------------------------------------------------------------
    // MSRC CVRF client
    // -----------------------------------------------------------------

    [Fact]
    public void Msrc_ParseRecentDocumentIds_FiltersWindowAndCaps()
    {
        var now = new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);

        var json = """
        {
          "value": [
            { "cvrf_id": "CVRF-2026-0012", "current_release_date": "2026-12-09T00:00:00Z" },
            { "cvrf_id": "CVRF-2026-0010", "current_release_date": "2026-10-14T00:00:00Z" },
            { "cvrf_id": "CVRF-2026-0008", "current_release_date": "2026-08-01T00:00:00Z" },
            { "cvrf_id": "CVRF-2025-0099", "current_release_date": "2025-01-01T00:00:00Z" },
            { "cvrf_id": "CVRF-2026-0011", "current_release_date": "2026-11-10T00:00:00Z" }
          ]
        }
        """;

        var docs = MsrcCvrfClient.ParseRecentDocumentIds(json, now);

        // 2026-08-01 is outside the 4-month lookback; cap keeps the 3 newest.
        Assert.Equal(3, docs.Count);
        Assert.Equal("CVRF-2026-0012", docs[0]);
        Assert.Equal("CVRF-2026-0011", docs[1]);
        Assert.Equal("CVRF-2026-0010", docs[2]);
        Assert.DoesNotContain("CVRF-2026-0008", docs);
    }

    [Theory]
    [InlineData("5001234", "KB5001234")]
    [InlineData("KB5001234", "KB5001234")]
    [InlineData("kb5001234", "KB5001234")]
    [InlineData("CVE-2026-1", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Msrc_NormalizeKbId_NormalizesArticleIds(string? input, string? expected)
    {
        Assert.Equal(expected, MsrcCvrfClient.NormalizeKbId(input));
    }

    [Fact]
    public void Msrc_FindKbInText_ExtractsFromTitles()
    {
        Assert.Equal("KB5143580", MsrcCvrfClient.FindKbInText("2026-12 Cumulative Update for Windows 11 (KB5143580)"));
        Assert.Null(MsrcCvrfClient.FindKbInText("Security Intelligence Update for Microsoft Defender"));
        Assert.Null(MsrcCvrfClient.FindKbInText(null));
    }

    [Fact]
    public void Msrc_ParseDocumentVulnerabilities_ExtractsCveKbAndScore()
    {
        var json = """
        {
          "Vulnerabilities": [
            {
              "CVE-ID": "CVE-2026-1111",
              "Title": "Windows Kernel Elevation of Privilege",
              "Notes": "Affected software: KB5001234",
              "CVSSData": { "BaseScore": 7.8 }
            },
            {
              "CVE-ID": "CVE-2026-2222",
              "Title": "Win32 Elevation of Privilege",
              "Notes": "KB5001234, KB5005678",
              "CVSSData": { "BaseScore": 8.8 }
            }
          ]
        }
        """;

        var parsed = MsrcCvrfClient.ParseDocumentVulnerabilities(json);

        Assert.Equal(2, parsed.Count);

        var first = parsed[0];
        Assert.Equal("CVE-2026-1111", first.Vulnerability.CveId);
        Assert.Equal(7.8, first.Vulnerability.CvssScore);
        Assert.Equal(SecuritySeverity.High, first.Vulnerability.Severity);
        Assert.Contains("KB5001234", first.KbArticleIds);

        Assert.Contains("KB5005678", parsed[1].KbArticleIds);
    }

    [Fact]
    public async Task MsrcClient_ExpandKbIndexesRecentRollups()
    {
        var cache = new MemoryCache(CacheOptions);

        var updatesJson = """
        {
          "value": [
            { "cvrf_id": "CVRF-2026-0012", "current_release_date": "2026-12-09T00:00:00Z" }
          ]
        }
        """;

        var documentJson = """
        {
          "Vulnerabilities": [
            {
              "CVE-ID": "CVE-2026-1111",
              "Title": "Windows Kernel Elevation of Privilege",
              "Notes": "KB5001234",
              "CVSSData": { "BaseScore": 7.8 }
            }
          ]
        }
        """;

        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/updates", StringComparison.Ordinal)) return Json(updatesJson);
            if (path.Contains("CVRF-2026-0012", StringComparison.Ordinal)) return Json(documentJson);
            return Json("{}", HttpStatusCode.NotFound);
        });

        var client = new MsrcCvrfClient(new StubHttpClientFactory(handler), cache, NullLogger<MsrcCvrfClient>.Instance);

        // Bare numeric KB id (as reported by the Windows agent) resolves.
        var expanded = await client.ExpandKbAsync("5001234");

        Assert.NotNull(expanded);
        Assert.Single(expanded!);
        Assert.Equal("CVE-2026-1111", expanded![0].CveId);
        Assert.Equal(7.8, expanded[0].CvssScore);
    }

    // -----------------------------------------------------------------
    // VulnerabilityEnrichmentService
    // -----------------------------------------------------------------

    [Theory]
    // CVSS 9.8 -> 49 base, no modifiers.
    [InlineData(9.8, SecuritySeverity.Critical, null, false, true, false, 49)]
    // CVSS 7.5 (37.5) + EPSS 0.5 (12.5) = 50.
    [InlineData(7.5, SecuritySeverity.High, 0.5, false, true, false, 50)]
    // Unknown severity band fallback 5 + EPSS 0 -> -10 unfixable/non-KEV/low-EPSS -> clamp 0.
    [InlineData(null, SecuritySeverity.Unknown, 0.0, false, false, false, 0)]
    // High band 37.5 + KEV 25 = 62.5 -> KEV floor 85.
    [InlineData(null, SecuritySeverity.High, null, true, true, false, 85)]
    // CVSS 5.0 (25) + internet-facing 10 = 35.
    [InlineData(5.0, SecuritySeverity.Medium, null, false, true, true, 35)]
    // Everything maxed -> clamp 100.
    [InlineData(10.0, SecuritySeverity.Critical, 1.0, true, true, true, 100)]
    // CVSS 9.8 (49) + EPSS 1.0 (25) = 74; high EPSS exempts the unfixable -10 penalty.
    [InlineData(9.8, SecuritySeverity.Critical, 1.0, false, false, false, 74)]
    // CVSS 9.8 (49) + EPSS 0 (0) - 10 unfixable/non-KEV/low-EPSS = 39.
    [InlineData(9.8, SecuritySeverity.Critical, 0.0, false, false, false, 39)]
    public void ComputeRiskScore_AppliesTruStyleFormula(
        double? cvss, string severity, double? epss, bool kev, bool fixAvailable, bool internetFacing, int expected)
    {
        var score = VulnerabilityEnrichmentService.ComputeRiskScore(cvss, severity, epss, kev, fixAvailable, internetFacing);
        Assert.Equal(expected, score);
    }

    private static RawSecurityFinding BuildRawFinding(
        string source = "agent_native",
        string? cveId = null,
        string severity = SecuritySeverity.Unknown,
        string packageName = "sudo",
        string? advisoryId = null,
        string title = "test finding") =>
        new(SecurityAssetTypes.Host, "host-1", "proxmox", severity, null, cveId, advisoryId, title,
            packageName, "1.0", "1.1", true, source);

    [Fact]
    public async Task EnrichAsync_MarksKevAndAppliesEpss()
    {
        var kev = new FakeKevClient();
        kev.Catalog["CVE-2026-12345"] = new KevCatalogEntry("CVE-2026-12345", null, new DateTime(2027, 1, 15), true);

        var epss = new FakeEpssClient();
        epss.Scores["CVE-2026-12345"] = new EpssScore(0.6, 0.95);

        var service = new VulnerabilityEnrichmentService(kev, epss, new FakeNvdClient(), new FakeMsrcClient());
        var diagnostics = new List<string>();

        var findings = new[] { BuildRawFinding(source: "osv", cveId: "CVE-2026-12345", severity: SecuritySeverity.Critical) };
        var enriched = await service.EnrichAsync(findings, new SecurityAuditSettings(), diagnostics);

        Assert.Single(enriched);
        Assert.True(enriched[0].IsKev);
        Assert.Equal(new DateTime(2027, 1, 15), enriched[0].KevDueDate);
        Assert.Equal(0.6, enriched[0].EpssScore);
        Assert.Equal(0.95, enriched[0].EpssPercentile);
        Assert.NotNull(enriched[0].EnrichedAt);
        // 49 (CVSS null -> Critical band 47.5) + 15 (EPSS 0.6*25) + 25 KEV -> floor 85+
        Assert.True(enriched[0].RiskScore >= 85);
    }

    [Fact]
    public async Task EnrichAsync_FillsMissingCvssFromNvd()
    {
        var nvd = new FakeNvdClient();
        nvd.Results["CVE-2026-9999"] = new NvdCvssResult(7.5, "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:N/I:H/A:N", "HIGH");

        var service = new VulnerabilityEnrichmentService(new FakeKevClient(), new FakeEpssClient(), nvd, new FakeMsrcClient());
        var diagnostics = new List<string>();

        var findings = new[] { BuildRawFinding(source: "osv", cveId: "CVE-2026-9999") };
        var enriched = await service.EnrichAsync(findings, new SecurityAuditSettings(), diagnostics);

        Assert.Equal(7.5, enriched[0].CvssScore);
        Assert.Equal(SecuritySeverity.High, enriched[0].Severity);
        Assert.Equal(CvssSources.Nvd, enriched[0].CvssSource);
    }

    [Fact]
    public async Task EnrichAsync_RespectsNvdLookupCap()
    {
        var options = Options.Create(new SecurityAuditOptions { NvdMaxLookupsPerScan = 2 });
        var nvd = new FakeNvdClient();
        nvd.Results["CVE-2026-A"] = new NvdCvssResult(5.0, null, "MEDIUM");
        nvd.Results["CVE-2026-B"] = new NvdCvssResult(6.0, null, "MEDIUM");
        nvd.Results["CVE-2026-C"] = new NvdCvssResult(7.0, null, "HIGH");

        var service = new VulnerabilityEnrichmentService(
            new FakeKevClient(), new FakeEpssClient(), nvd, new FakeMsrcClient(), options);
        var diagnostics = new List<string>();

        var findings = new[]
        {
            BuildRawFinding(cveId: "CVE-2026-A"),
            BuildRawFinding(cveId: "CVE-2026-B"),
            BuildRawFinding(cveId: "CVE-2026-C")
        };

        var enriched = await service.EnrichAsync(findings, new SecurityAuditSettings(), diagnostics);

        Assert.Equal(2, nvd.CallCount);
        Assert.NotNull(enriched[0].CvssScore);
        Assert.NotNull(enriched[1].CvssScore);
        Assert.Null(enriched[2].CvssScore); // capped out
        Assert.Contains(diagnostics, d => d.Contains("NVD enrichment capped"));
    }

    [Fact]
    public async Task EnrichAsync_ExpandsWindowsKbViaMsrc()
    {
        var msrc = new FakeMsrcClient();
        msrc.KbIndex["KB5001234"] = new List<MsrcKbVulnerability>
        {
            new("CVE-2026-1111", "Windows Kernel Elevation of Privilege", 7.8, SecuritySeverity.High),
            new("CVE-2026-2222", "Win32 Elevation of Privilege", 8.8, SecuritySeverity.High)
        };

        var service = new VulnerabilityEnrichmentService(new FakeKevClient(), new FakeEpssClient(), new FakeNvdClient(), msrc);
        var diagnostics = new List<string>();

        var kbFinding = new RawSecurityFinding(
            SecurityAssetTypes.Host, "win-tita", "WIN-TITA-SERVER", SecuritySeverity.Unknown, null, null, "5001234",
            "2026-12 Cumulative Update for Windows 11 (KB5001234)",
            "2026-12 Cumulative Update for Windows 11 (KB5001234)", null, null, true, "agent_native");

        var enriched = await service.EnrichAsync(new[] { kbFinding }, new SecurityAuditSettings(), diagnostics);

        Assert.Equal(2, enriched.Count);
        Assert.All(enriched, f =>
        {
            Assert.StartsWith("CVE-2026-", f.CveId);
            Assert.Equal(CvssSources.Msrc, f.CvssSource);
            Assert.NotEqual(SecuritySeverity.Unknown, f.Severity);
        });
        Assert.Contains(enriched, f => f.CveId == "CVE-2026-1111" && Math.Abs(f.CvssScore!.Value - 7.8) < 0.01);
        Assert.Contains(enriched, f => f.CveId == "CVE-2026-2222");
    }

    [Fact]
    public async Task EnrichAsync_UnindexedKbGetsMediumHeuristic()
    {
        var msrc = new FakeMsrcClient(); // empty index -> no data for any KB
        var service = new VulnerabilityEnrichmentService(new FakeKevClient(), new FakeEpssClient(), new FakeNvdClient(), msrc);
        var diagnostics = new List<string>();

        var kbFinding = new RawSecurityFinding(
            SecurityAssetTypes.Host, "win-tita", "WIN-TITA-SERVER", SecuritySeverity.Unknown, null, null, "5137282",
            "2026-11 Security Update (KB5137282)", "KB5137282", null, null, true, "agent_native");

        var enriched = await service.EnrichAsync(new[] { kbFinding }, new SecurityAuditSettings(), diagnostics);

        Assert.Single(enriched);
        Assert.Equal(SecuritySeverity.Medium, enriched[0].Severity);
        Assert.Equal(CvssSources.Heuristic, enriched[0].CvssSource);
    }

    [Fact]
    public async Task EnrichAsync_SkipsMsrcWhenDisabled()
    {
        var msrc = new FakeMsrcClient();
        msrc.KbIndex["KB5001234"] = new List<MsrcKbVulnerability>
        {
            new("CVE-2026-1111", "EoP", 7.8, SecuritySeverity.High)
        };

        var service = new VulnerabilityEnrichmentService(new FakeKevClient(), new FakeEpssClient(), new FakeNvdClient(), msrc);
        var settings = new SecurityAuditSettings { EnableMsrcEnrichment = false };

        var kbFinding = new RawSecurityFinding(
            SecurityAssetTypes.Host, "win-tita", "WIN-TITA-SERVER", SecuritySeverity.Unknown, null, null, "5001234",
            "2026-12 Cumulative Update (KB5001234)", "KB5001234", null, null, true, "agent_native");

        var enriched = await service.EnrichAsync(new[] { kbFinding }, settings, new List<string>());

        // Expansion skipped: finding unchanged except risk scoring/timestamp.
        Assert.Single(enriched);
        Assert.Null(enriched[0].CveId);
        Assert.Equal(SecuritySeverity.Unknown, enriched[0].Severity);
    }

    // -----------------------------------------------------------------
    // Suppression rule evaluator
    // -----------------------------------------------------------------

    private static SecuritySuppressionRule BuildRule(string matchType, string matchValue, string? assetId = null, DateTimeOffset? expiresAt = null, bool isActive = true) =>
        new()
        {
            MatchType = matchType,
            MatchValue = matchValue,
            AssetId = assetId,
            Reason = "test suppression",
            CreatedBy = "tester",
            ExpiresAt = expiresAt,
            IsActive = isActive
        };

    [Fact]
    public void Suppression_MatchTypePrecedence_FingerprintBeatsCveBeatsAdvisoryBeatsPackage()
    {
        var finding = BuildFinding();
        var now = DateTimeOffset.UtcNow;

        var rules = new[]
        {
            BuildRule("package", "sudo"),
            BuildRule("advisory", "DSA-6727-2"),
            BuildRule("cve", "CVE-2026-12345"),
            BuildRule("fingerprint", finding.Fingerprint)
        };

        var best = SuppressionRuleEvaluator.SelectBestMatch(finding, rules, now);
        Assert.NotNull(best);
        Assert.Equal("fingerprint", best!.MatchType);

        var withoutFingerprint = SuppressionRuleEvaluator.SelectBestMatch(finding, rules.Where(r => r.MatchType != "fingerprint"), now);
        Assert.Equal("cve", withoutFingerprint!.MatchType);

        var withoutCve = SuppressionRuleEvaluator.SelectBestMatch(finding, rules.Where(r => r.MatchType is not ("fingerprint" or "cve")), now);
        Assert.Equal("advisory", withoutCve!.MatchType);

        var packageOnly = SuppressionRuleEvaluator.SelectBestMatch(finding, rules.Where(r => r.MatchType == "package"), now);
        Assert.Equal("package", packageOnly!.MatchType);
    }

    [Fact]
    public void Suppression_AssetScope_LimitsRuleToMatchingAsset()
    {
        var finding = BuildFinding(assetId: "host-1");
        var now = DateTimeOffset.UtcNow;

        var otherAssetRule = BuildRule("cve", "CVE-2026-12345", assetId: "host-2");
        Assert.Null(SuppressionRuleEvaluator.SelectBestMatch(finding, new[] { otherAssetRule }, now));

        var fleetWideRule = BuildRule("cve", "CVE-2026-12345", assetId: null);
        Assert.NotNull(SuppressionRuleEvaluator.SelectBestMatch(finding, new[] { fleetWideRule }, now));

        // Asset-scoped rule wins over fleet-wide at equal precedence.
        var scopedRule = BuildRule("cve", "CVE-2026-12345", assetId: "host-1");
        var best = SuppressionRuleEvaluator.SelectBestMatch(finding, new[] { fleetWideRule, scopedRule }, now);
        Assert.Equal("host-1", best!.AssetId);
    }

    [Fact]
    public void Suppression_ExpiryAndActivation_AreRespected()
    {
        var finding = BuildFinding();
        var now = DateTimeOffset.UtcNow;

        var expired = BuildRule("cve", "CVE-2026-12345", expiresAt: now.AddHours(-1));
        Assert.False(SuppressionRuleEvaluator.IsRuleActive(expired, now));
        Assert.Null(SuppressionRuleEvaluator.SelectBestMatch(finding, new[] { expired }, now));

        var inactive = BuildRule("cve", "CVE-2026-12345", isActive: false);
        Assert.False(SuppressionRuleEvaluator.IsRuleActive(inactive, now));

        var futureExpiry = BuildRule("cve", "CVE-2026-12345", expiresAt: now.AddDays(7));
        Assert.True(SuppressionRuleEvaluator.IsRuleActive(futureExpiry, now));
        Assert.NotNull(SuppressionRuleEvaluator.SelectBestMatch(finding, new[] { futureExpiry }, now));
    }

    [Theory]
    [InlineData("fingerprint", true)]
    [InlineData("CVE", true)]
    [InlineData("package", true)]
    [InlineData("bogus", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Suppression_IsValidMatchType(string? matchType, bool expected)
    {
        Assert.Equal(expected, SuppressionRuleEvaluator.IsValidMatchType(matchType));
    }

    // -----------------------------------------------------------------
    // SecurityAuditService helpers
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("all", "all")]
    [InlineData("hosts", "hosts")]
    [InlineData("kubernetes", "kubernetes")]
    [InlineData("appliances", "appliances")]
    [InlineData("sbom", "sbom")]
    [InlineData("misconfigs", "misconfigs")]
    [InlineData("SBOM", "sbom")]
    [InlineData("bogus", "all")]
    [InlineData(null, "all")]
    public void NormalizeScope_AcceptsEnhancedScopes(string? scope, string expected)
    {
        Assert.Equal(expected, SecurityAuditService.NormalizeScope(scope));
    }

    [Fact]
    public void FindingDto_MapsEnrichmentFields()
    {
        var finding = BuildFinding();
        finding.FindingType = SecurityFindingTypes.Misconfiguration;
        finding.IsKev = true;
        finding.KevDueDate = new DateTime(2027, 1, 15);
        finding.EpssScore = 0.42;
        finding.EpssPercentile = 0.91;
        finding.RiskScore = 88;
        finding.CvssSource = CvssSources.Nvd;
        finding.EnrichedAt = DateTimeOffset.UtcNow;
        finding.IsInternetFacing = true;
        finding.ExposedHostnamesJson = """["app.example.com"]""";
        finding.SuppressedByRuleId = Guid.NewGuid();
        finding.SuppressionReason = "no fix available";

        var dto = SecurityAuditService.ToDto(finding);

        Assert.Equal(SecurityFindingTypes.Misconfiguration, dto.FindingType);
        Assert.True(dto.IsKev);
        Assert.Equal(new DateTime(2027, 1, 15), dto.KevDueDate);
        Assert.Equal(0.42, dto.EpssScore);
        Assert.Equal(88, dto.RiskScore);
        Assert.Equal(CvssSources.Nvd, dto.CvssSource);
        Assert.True(dto.IsInternetFacing);
        Assert.NotNull(dto.ExposedHostnames);
        Assert.Equal("app.example.com", dto.ExposedHostnames![0]);
        Assert.Equal(finding.SuppressedByRuleId, dto.SuppressedByRuleId);
        Assert.Equal("no fix available", dto.SuppressionReason);
    }

    // -----------------------------------------------------------------
    // Cloudflare exposure snapshot helpers
    // -----------------------------------------------------------------

    [Fact]
    public void Exposure_IsPublicHostname_MatchesExactAndWildcard()
    {
        var exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "app.chriskingdon.com" };
        var wildcards = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".chriskingdon.com" };

        Assert.True(CloudflareExposureSnapshotService.IsPublicHostname("app.chriskingdon.com", exact, wildcards));
        Assert.True(CloudflareExposureSnapshotService.IsPublicHostname("manage.chriskingdon.com", exact, wildcards));
        Assert.True(CloudflareExposureSnapshotService.IsPublicHostname("chriskingdon.com", exact, wildcards));
        Assert.False(CloudflareExposureSnapshotService.IsPublicHostname("evil.example.com", exact, wildcards));
        Assert.False(CloudflareExposureSnapshotService.IsPublicHostname("notchriskingdon.com", exact, wildcards));
    }

    [Theory]
    [InlineData("home/kube-system/coredns", "home", "kube-system", "coredns")]
    [InlineData("default/web", null, null, null)]
    [InlineData("host-guid", null, null, null)]
    [InlineData("", null, null, null)]
    public void Exposure_SplitAssetId_ParsesCompositeIds(string assetId, string? cluster, string? ns, string? name)
    {
        var parts = CloudflareExposureSnapshotService.SplitAssetId(assetId);
        if (cluster is null)
        {
            Assert.Null(parts);
            return;
        }

        Assert.NotNull(parts);
        Assert.Equal(cluster, parts!.Value.ClusterId);
        Assert.Equal(ns, parts.Value.Namespace);
        Assert.Equal(name, parts.Value.Name);
    }

    [Fact]
    public void Exposure_AddDnsRecordName_WildcardBecomesSingleDotSuffix()
    {
        var exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wildcards = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Regression: '*.zone.com' previously produced '..zone.com' (double dot), so
        // wildcard Cloudflare records never matched any hostname.
        CloudflareExposureSnapshotService.AddDnsRecordName("*.ChrisKingdon.com", exact, wildcards);
        CloudflareExposureSnapshotService.AddDnsRecordName("app.chriskingdon.com", exact, wildcards);
        CloudflareExposureSnapshotService.AddDnsRecordName("  ", exact, wildcards);

        Assert.DoesNotContain("..chriskingdon.com", wildcards);
        Assert.Contains(".chriskingdon.com", wildcards);
        Assert.Contains("app.chriskingdon.com", exact);

        // Wildcard suffix now matches subdomains AND the bare zone apex.
        Assert.True(CloudflareExposureSnapshotService.IsPublicHostname("manage.chriskingdon.com", exact, wildcards));
        Assert.True(CloudflareExposureSnapshotService.IsPublicHostname("chriskingdon.com", exact, wildcards));
        Assert.False(CloudflareExposureSnapshotService.IsPublicHostname("notchriskingdon.com.evil.test", exact, wildcards));
    }

    [Fact]
    public void Exposure_GetNamespaceKeyForFinding_OnlyCompositeIds()
    {
        Assert.Equal("home/kube-system", CloudflareExposureSnapshotService.GetNamespaceKeyForFinding("home/kube-system/coredns"));
        Assert.Equal(string.Empty, CloudflareExposureSnapshotService.GetNamespaceKeyForFinding("host-guid"));
        Assert.Equal(string.Empty, CloudflareExposureSnapshotService.GetNamespaceKeyForFinding("a/b"));
    }

    [Fact]
    public void Exposure_ShouldClearExposureStamp_OnlyWhenClusterSucceededAndNamespaceGone()
    {
        var succeeded = new HashSet<string>(StringComparer.Ordinal) { "home" };
        var exposed = new Dictionary<string, List<string>>(StringComparer.Ordinal)
        {
            ["home/kube-system"] = new List<string> { "app.chriskingdon.com" }
        };

        // Still exposed -> never clear.
        Assert.False(CloudflareExposureSnapshotService.ShouldClearExposureStamp(
            "home/kube-system/coredns", true, succeeded, exposed));

        // Cluster ingress listing FAILED -> conservative: never clear (transient outage
        // must not wipe previously stamped exposure).
        Assert.False(CloudflareExposureSnapshotService.ShouldClearExposureStamp(
            "other/kube-system/coredns", true, succeeded, exposed));

        // Cluster succeeded but the namespace lost its public hostnames -> clear.
        Assert.True(CloudflareExposureSnapshotService.ShouldClearExposureStamp(
            "home/default/internal-web", true, succeeded, exposed));

        // Not currently stamped -> nothing to clear.
        Assert.False(CloudflareExposureSnapshotService.ShouldClearExposureStamp(
            "home/default/internal-web", false, succeeded, exposed));

        // Non-composite asset id -> never clear.
        Assert.False(CloudflareExposureSnapshotService.ShouldClearExposureStamp(
            "host-guid", true, succeeded, exposed));
    }

    [Fact]
    public void Exposure_RiskModifierIsDeterministicAcrossRescans()
    {
        // The exposure stage recomputes the score from persisted components every scan;
        // the internet-facing modifier must therefore be idempotent (never compounded,
        // never lost when IsInternetFacing was already true).
        const double cvss = 7.5;
        const double epss = 0.4;

        var withoutExposure = VulnerabilityEnrichmentService.ComputeRiskScore(
            cvss, SecuritySeverity.High, epss, isKev: false, fixAvailable: true, isInternetFacing: false);
        var withExposure = VulnerabilityEnrichmentService.ComputeRiskScore(
            cvss, SecuritySeverity.High, epss, isKev: false, fixAvailable: true, isInternetFacing: true);

        // Recomputing twice yields the identical score (no +10 accumulation).
        var again = VulnerabilityEnrichmentService.ComputeRiskScore(
            cvss, SecuritySeverity.High, epss, isKev: false, fixAvailable: true, isInternetFacing: true);

        Assert.Equal(withoutExposure + 10, withExposure);
        Assert.Equal(withExposure, again);
    }

    // -----------------------------------------------------------------
    // trivy k8s misconfig scan ordering (failed runs must not auto-resolve)
    // -----------------------------------------------------------------

    /// <summary>
    /// Scanner test double: all heavy dependencies are unused because every I/O seam
    /// (trivy availability, kubeconfig resolution, trivy execution, stale-asset loading)
    /// is overridden.
    /// </summary>
    private sealed class TestMisconfigScanner : KubernetesVulnerabilityScanner
    {
        private readonly (string? Json, string? Error) _runResult;
        private readonly List<string> _staleAssetIds;

        public TestMisconfigScanner((string? Json, string? Error) runResult, List<string>? staleAssetIds)
            : base(
                null!, null!, null!, null!, null!,
                Options.Create(new SecurityAuditOptions { TrivyPath = "trivy" }),
                NullLogger<KubernetesVulnerabilityScanner>.Instance,
                db: null)
        {
            _runResult = runResult;
            _staleAssetIds = staleAssetIds ?? new List<string>();
        }

        internal override bool IsTrivyAvailable(string trivyPath) => true;

        internal override Task<string?> ResolveKubeConfigContentAsync(string clusterId, CancellationToken ct) =>
            Task.FromResult<string?>(null);

        internal override Task<(string? Json, string? Error)> RunTrivyK8sAsync(string trivyPath, string? kubeConfigFile, CancellationToken ct) =>
            Task.FromResult(_runResult);

        internal override Task<List<string>> LoadOpenSyntheticMisconfigAssetIdsAsync(string clusterId, CancellationToken ct) =>
            Task.FromResult(_staleAssetIds);
    }

    [Fact]
    public async Task MisconfigScan_FailedTrivyRunDoesNotMarkStaleAssetsAsScanned()
    {
        // Regression: stale synthetic asset ids used to be added to scannedAssets BEFORE
        // the trivy run, so an RBAC/timeout failure silently auto-resolved every open
        // misconfiguration finding for the cluster.
        var scanner = new TestMisconfigScanner(
            (null, "forbidden (user cannot list clusterroles)"),
            new List<string> { "home/misconfig/old-deployment" });

        var scanned = new HashSet<string>(StringComparer.Ordinal);
        var completedSources = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var diagnostics = new List<string>();

        var findings = await scanner.ScanMisconfigurationsAsync(
            "home", Array.Empty<WorkloadSummaryDto>(), scanned, diagnostics, completedSources, CancellationToken.None);

        Assert.Empty(findings);
        Assert.Empty(scanned);
        // Failed runs must not mark 'trivy_k8s' complete for any asset either.
        Assert.Empty(completedSources);
        Assert.Contains(diagnostics, d => d.Contains("misconfig scan failed"));
    }

    [Fact]
    public async Task MisconfigScan_CorruptJsonOutputDoesNotMutateResolveState()
    {
        // Regression: RunTrivyK8sAsync surfaces non-empty stdout even on non-zero exit
        // codes, so corrupt/truncated output reaches the parser and throws JsonException.
        // Parsing must happen BEFORE scannedAssets/completedSources are mutated —
        // otherwise a single malformed report silently auto-resolved every open
        // trivy_k8s finding for the cluster once ScanAsync caught and continued.
        var scanner = new TestMisconfigScanner(
            ("<html>truncated output{{{</html>", null),
            new List<string> { "home/misconfig/old-deployment" });

        var scanned = new HashSet<string>(StringComparer.Ordinal);
        var completedSources = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var diagnostics = new List<string>();

        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() =>
            scanner.ScanMisconfigurationsAsync(
                "home", new List<WorkloadSummaryDto>(), scanned, diagnostics, completedSources, CancellationToken.None));

        Assert.Empty(scanned);
        Assert.Empty(completedSources);
    }

    [Fact]
    public async Task MisconfigScan_SuccessfulRunMarksStaleSyntheticAssetsAndParsesResults()
    {
        var scanner = new TestMisconfigScanner(
            ("""{"SchemaVersion":5,"Results":[]}""", null),
            new List<string> { "home/misconfig/old-deployment" });

        var scanned = new HashSet<string>(StringComparer.Ordinal);
        var completedSources = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var diagnostics = new List<string>();

        var findings = await scanner.ScanMisconfigurationsAsync(
            "home", new List<WorkloadSummaryDto>(), scanned, diagnostics, completedSources, CancellationToken.None);

        Assert.Empty(findings);
        // Successful run: stale synthetic assets are marked so fixed misconfigs auto-resolve.
        Assert.Contains("home/misconfig/old-deployment", scanned);
        // ...and their 'trivy_k8s' source is recorded complete (gates auto-resolve).
        Assert.Contains("trivy_k8s", completedSources["home/misconfig/old-deployment"]);
        Assert.DoesNotContain(diagnostics, d => d.Contains("misconfig scan failed"));
    }

    [Fact]
    public async Task MisconfigScan_SuccessfulRunMarksClusterWorkloadsSourceCompleted()
    {
        // Issue: mapped trivy_k8s findings share workload asset ids with vulnerability
        // findings; a successful cluster-wide misconfig pass must record 'trivy_k8s'
        // completion for every workload so only verified resources can auto-resolve.
        var scanner = new TestMisconfigScanner(
            ("""{"SchemaVersion":5,"Results":[]}""", null),
            null);

        var scanned = new HashSet<string>(StringComparer.Ordinal);
        var completedSources = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var diagnostics = new List<string>();

        var workloads = new List<WorkloadSummaryDto>
        {
            BuildWorkload("home", "kube-system", "coredns"),
            BuildWorkload("home", "default", "web")
        };

        await scanner.ScanMisconfigurationsAsync(
            "home", workloads, scanned, diagnostics, completedSources, CancellationToken.None);

        Assert.Contains("trivy_k8s", completedSources["home/kube-system/coredns"]);
        Assert.Contains("trivy_k8s", completedSources["home/default/web"]);
    }

    [Fact]
    public async Task MisconfigScan_SuccessfulRunRegistersNewSyntheticAssetsAsScanned()
    {
        var json = """
        {
          "SchemaVersion": 5,
          "Results": [
            {
              "Target": "daemonset kube-system/unknown-agent",
              "Misconfigurations": [
                { "ID": "KSV001", "AVDID": "AVD-KSV-001", "Severity": "HIGH", "Title": "Privileged container" }
              ]
            }
          ]
        }
        """;

        var scanner = new TestMisconfigScanner((json, null), null);
        var scanned = new HashSet<string>(StringComparer.Ordinal);
        var completedSources = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var diagnostics = new List<string>();

        var findings = await scanner.ScanMisconfigurationsAsync(
            "home", new List<WorkloadSummaryDto>(), scanned, diagnostics, completedSources, CancellationToken.None);

        Assert.Single(findings);
        Assert.Contains(findings[0].AssetId, scanned);
    }

    // -----------------------------------------------------------------
    // Suppression rule expiry clearing
    // -----------------------------------------------------------------

    [Fact]
    public void Suppression_ResolveExpiry_ClearFlagWinsOverExplicitValue()
    {
        var current = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var newDate = new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // Regression: the UI sends expiresAt: null to clear an expiry, which previously
        // was ignored by HasValue — clearing silently failed while reporting success.
        Assert.Null(SecurityAuditService.ResolveSuppressionExpiry(current, new UpdateSuppressionRuleRequest { ClearExpiresAt = true }));
        Assert.Null(SecurityAuditService.ResolveSuppressionExpiry(current, new UpdateSuppressionRuleRequest
        {
            ExpiresAt = null,
            ClearExpiresAt = true
        }));

        // Explicit new date wins over the current value.
        Assert.Equal(newDate, SecurityAuditService.ResolveSuppressionExpiry(current, new UpdateSuppressionRuleRequest { ExpiresAt = newDate }));
        Assert.Equal(newDate, SecurityAuditService.ResolveSuppressionExpiry(current, new UpdateSuppressionRuleRequest
        {
            ExpiresAt = newDate,
            ClearExpiresAt = false
        }));

        // Omitting both preserves the current expiry (e.g. Pause/Resume sends isActive only).
        Assert.Equal(current, SecurityAuditService.ResolveSuppressionExpiry(current, new UpdateSuppressionRuleRequest { IsActive = false }));
        Assert.Equal(current, SecurityAuditService.ResolveSuppressionExpiry(current, new UpdateSuppressionRuleRequest()));

        // Null current + clear flag stays null.
        Assert.Null(SecurityAuditService.ResolveSuppressionExpiry(null, new UpdateSuppressionRuleRequest { ClearExpiresAt = true }));
    }

    // -----------------------------------------------------------------
    // Review round 2: ingress listing truthfulness (issue 1)
    // -----------------------------------------------------------------

    [Fact]
    public void Exposure_EnumerateIngressHosts_CollectsRuleAndTlsHosts()
    {
        var ingress = new k8s.Models.V1Ingress
        {
            Metadata = new k8s.Models.V1ObjectMeta { Name = "app", NamespaceProperty = "default" },
            Spec = new k8s.Models.V1IngressSpec
            {
                Rules = new List<k8s.Models.V1IngressRule>
                {
                    new() { Host = "app.chriskingdon.com" },
                    new() { Host = null }
                },
                Tls = new List<k8s.Models.V1IngressTLS>
                {
                    new() { Hosts = new List<string> { "secure.chriskingdon.com", "" } }
                }
            }
        };

        var hosts = CloudflareExposureSnapshotService.EnumerateIngressHosts(ingress).ToList();

        Assert.Equal(2, hosts.Count);
        Assert.Contains("app.chriskingdon.com", hosts);
        Assert.Contains("secure.chriskingdon.com", hosts);

        // A spec-less ingress yields no hosts and never throws.
        Assert.Empty(CloudflareExposureSnapshotService.EnumerateIngressHosts(new k8s.Models.V1Ingress()));
    }

    // -----------------------------------------------------------------
    // Review round 2: enrichment client DI lifetimes (issue 2)
    // -----------------------------------------------------------------

    [Fact]
    public void EnrichmentClients_AreRegisteredAsSingletons()
    {
        // The KEV stale-fallback catalog, the NVD rate gate, and the shared memory
        // caches only work when the clients live across scans/scopes.
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddSecurityAuditServices(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

        foreach (var serviceType in new[]
                 {
                     typeof(ICisaKevClient), typeof(IEpssClient), typeof(INvdClient),
                     typeof(IMsrcCvrfClient), typeof(IVulnerabilityEnrichmentService)
                 })
        {
            var descriptor = Assert.Single(services, d => d.ServiceType == serviceType);
            Assert.Equal(Microsoft.Extensions.DependencyInjection.ServiceLifetime.Singleton, descriptor.Lifetime);
        }
    }

    // -----------------------------------------------------------------
    // Review round 2: MSRC negative cache + transient failure handling (issue 3)
    // -----------------------------------------------------------------

    [Fact]
    public async Task MsrcClient_DocumentFetchFailureIsTransientNotCached()
    {
        // Regression: transient document fetch failures used to cache an empty KB index
        // for 6h, misclassifying real Windows KB advisories as Medium heuristic.
        var cache = new MemoryCache(CacheOptions);
        var documentCalls = 0;

        var updatesJson = """
        { "value": [ { "cvrf_id": "CVRF-2026-0012", "current_release_date": "2026-12-09T00:00:00Z" } ] }
        """;

        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/updates", StringComparison.Ordinal)) return Json(updatesJson);
            documentCalls++;
            return Json("{}", HttpStatusCode.BadGateway); // every document fetch fails
        });

        var client = new MsrcCvrfClient(new StubHttpClientFactory(handler), cache, NullLogger<MsrcCvrfClient>.Instance);

        var diagnostics = new List<string>();
        var first = await client.ExpandKbAsync("KB5001234", diagnostics);
        Assert.Null(first); // transient: null (NOT an empty "unindexed" result)
        Assert.Contains(diagnostics, d => d.Contains("deferred"));

        // Nothing cached: a second call retries the feed instead of serving the
        // bogus 6h empty index.
        diagnostics.Clear();
        var second = await client.ExpandKbAsync("KB5001234", diagnostics);
        Assert.Null(second);
        Assert.Equal(2, documentCalls);
    }

    [Fact]
    public async Task MsrcClient_PartialDocumentFailureEmitsDiagnosticAndServesParsedData()
    {
        // Regression: the partial-failure diagnostic was nested inside the
        // index.Count == 0 branch, so when at least one rollup parsed while others
        // failed, the incomplete index was cached for 24h with NO diagnostic and KBs
        // from the failed documents were negative-cached as "unindexed".
        var cache = new MemoryCache(CacheOptions);

        var updatesJson = """
        { "value": [
            { "cvrf_id": "CVRF-2026-0012", "current_release_date": "2026-12-09T00:00:00Z" },
            { "cvrf_id": "CVRF-2026-0011", "current_release_date": "2026-11-10T00:00:00Z" }
        ] }
        """;
        var goodDocJson = """
        { "Vulnerabilities": [ { "CVE-ID": "CVE-2026-3333", "Notes": "KB7001111", "CVSSData": { "BaseScore": 7.5 } } ] }
        """;

        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/updates", StringComparison.Ordinal)) return Json(updatesJson);
            if (path.Contains("CVRF-2026-0012", StringComparison.Ordinal)) return Json(goodDocJson);
            return Json("{}", HttpStatusCode.BadGateway); // second rollup document fails
        });

        var client = new MsrcCvrfClient(new StubHttpClientFactory(handler), cache, NullLogger<MsrcCvrfClient>.Instance);

        var diagnostics = new List<string>();
        var result = await client.ExpandKbAsync("KB7001111", diagnostics);

        // Data from the successfully parsed document is still served.
        Assert.NotNull(result);
        Assert.Single(result!);
        Assert.Equal("CVE-2026-3333", result![0].CveId);

        // The incompleteness IS reported even though index.Count > 0.
        Assert.Contains(diagnostics, d => d.Contains("1/2 rollup documents failed"));
    }

    [Fact]
    public async Task MsrcClient_UnindexedKbNegativeCacheIsReadable()
    {
        // Regression: the negative cache stored an ARRAY but TryGetValue asked for a
        // LIST, so the entry never hit. The stored value must be List<...>.
        var cache = new MemoryCache(CacheOptions);

        var updatesJson = """
        { "value": [ { "cvrf_id": "CVRF-2026-0012", "current_release_date": "2026-12-09T00:00:00Z" } ] }
        """;
        var docJson = """{ "Vulnerabilities": [] }"""; // parses fine, yields no KB mappings

        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/updates", StringComparison.Ordinal)) return Json(updatesJson);
            return Json(docJson);
        });

        var client = new MsrcCvrfClient(new StubHttpClientFactory(handler), cache, NullLogger<MsrcCvrfClient>.Instance);

        var first = await client.ExpandKbAsync("KB5001234");
        Assert.NotNull(first);
        Assert.Empty(first);
        Assert.IsType<List<MsrcKbVulnerability>>(first); // cache-readable runtime type

        var requestsAfterFirst = handler.Requests.Count;
        var second = await client.ExpandKbAsync("KB5001234");
        Assert.NotNull(second);
        Assert.Empty(second);
        Assert.Equal(requestsAfterFirst, handler.Requests.Count); // served from cache, no refetch
    }

    // -----------------------------------------------------------------
    // Review round 2: OSV urgency location + Ubuntu scale (issue 4)
    // -----------------------------------------------------------------

    [Fact]
    public void TryParseVulnerability_ReadsUrgencyFromAffectedEntry()
    {
        // Real Debian/Ubuntu OSV records nest ecosystem_specific.urgency INSIDE the
        // matching affected[] entry — the root-level lookup never matched.
        var json = """
        {
          "id": "DEBIAN-CVE-2026-82474",
          "affected": [
            {
              "package": { "name": "sudo", "ecosystem": "Debian:13" },
              "ecosystem_specific": { "urgency": "high" },
              "ranges": [ { "events": [ { "fixed": "1.9.16p2-3+deb13u9" } ] } ]
            }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var vuln = OsvClient.TryParseVulnerability(doc.RootElement, SudoQuery);

        Assert.NotNull(vuln);
        Assert.Equal(SecuritySeverity.High, vuln!.Severity);
        Assert.Equal("1.9.16p2-3+deb13u9", vuln.FixedVersion);
    }

    [Fact]
    public void TryParseVulnerability_UrgencyInNonMatchingAffectedEntryIsIgnored()
    {
        // Urgency must come from the entry that matched the queried package.
        var json = """
        {
          "id": "DSA-1",
          "affected": [
            {
              "package": { "name": "otherpkg", "ecosystem": "Debian:13" },
              "ecosystem_specific": { "urgency": "high" }
            },
            {
              "package": { "name": "sudo", "ecosystem": "Debian:13" },
              "ecosystem_specific": { "urgency": "medium" },
              "ranges": [ { "events": [ { "fixed": "1.9.16p2-3+deb13u9" } ] } ]
            }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var vuln = OsvClient.TryParseVulnerability(doc.RootElement, SudoQuery);

        Assert.NotNull(vuln);
        Assert.Equal(SecuritySeverity.Medium, vuln!.Severity);
    }

    // -----------------------------------------------------------------
    // Review round 2: source-scoped auto-resolve (issue 5)
    // -----------------------------------------------------------------

    [Fact]
    public void AutoResolve_ClassicSourcesResolveOnAssetScan()
    {
        // osv/agent_native/trivy findings keep the classic behavior.
        Assert.True(SecurityAuditService.CanAutoResolveFinding("osv", "host-1", assetScanned: true, fingerprintPresent: false, completedSourcesByAsset: null));
        Assert.True(SecurityAuditService.CanAutoResolveFinding("agent_native", "host-1", assetScanned: true, fingerprintPresent: false, completedSourcesByAsset: null));
        Assert.False(SecurityAuditService.CanAutoResolveFinding("osv", "host-1", assetScanned: false, fingerprintPresent: false, completedSourcesByAsset: null));
        Assert.False(SecurityAuditService.CanAutoResolveFinding("osv", "host-1", assetScanned: true, fingerprintPresent: true, completedSourcesByAsset: null));
    }

    [Fact]
    public void AutoResolve_TrivySourcesRequireCompletedSourceForAsset()
    {
        var completed = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["host-2"] = new HashSet<string>(StringComparer.Ordinal) { "trivy_sbom" },
            ["home/ns/web"] = new HashSet<string>(StringComparer.Ordinal) { "osv" } // not trivy_k8s
        };

        // Failed/disabled trivy_sbom pass: host scanned (native path) but source not
        // completed -> open trivy_sbom findings must NOT auto-resolve.
        Assert.False(SecurityAuditService.CanAutoResolveFinding("trivy_sbom", "host-1", assetScanned: true, fingerprintPresent: false, completedSourcesByAsset: completed));
        Assert.False(SecurityAuditService.CanAutoResolveFinding("trivy_sbom", "host-1", assetScanned: true, fingerprintPresent: false, completedSourcesByAsset: null));

        // Successful trivy_sbom pass -> resolve.
        Assert.True(SecurityAuditService.CanAutoResolveFinding("trivy_sbom", "host-2", assetScanned: true, fingerprintPresent: false, completedSourcesByAsset: completed));

        // Failed trivy_k8s pass on a cluster whose workloads were image-scanned.
        Assert.False(SecurityAuditService.CanAutoResolveFinding("trivy_k8s", "home/ns/web", assetScanned: true, fingerprintPresent: false, completedSourcesByAsset: completed));

        // Successful trivy_k8s pass -> resolve.
        completed["home/ns/web"].Add("trivy_k8s");
        Assert.True(SecurityAuditService.CanAutoResolveFinding("trivy_k8s", "home/ns/web", assetScanned: true, fingerprintPresent: false, completedSourcesByAsset: completed));
    }

    [Fact]
    public void MarkSourceCompleted_AccumulatesSourcesPerAsset()
    {
        var completed = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        HostVulnerabilityScanner.MarkSourceCompleted(completed, "host-1", "trivy_sbom");
        HostVulnerabilityScanner.MarkSourceCompleted(completed, "host-1", "trivy_k8s");
        HostVulnerabilityScanner.MarkSourceCompleted(completed, "host-2", "trivy_sbom");

        Assert.Equal(2, completed.Count);
        Assert.Contains("trivy_sbom", completed["host-1"]);
        Assert.Contains("trivy_k8s", completed["host-1"]);
        Assert.DoesNotContain("trivy_k8s", completed["host-2"]);
    }

    // -----------------------------------------------------------------
    // Review round 2: risk score recomputed from merged state (issue 6)
    // -----------------------------------------------------------------

    [Fact]
    public void RiskScore_RecomputePreservesStickyKevAndExposureAcrossRescans()
    {
        // Simulates a rescan whose KEV/EPSS feeds were down: the raw observation would
        // compute 49, but persistence recomputes from the MERGED entity state (sticky
        // IsKev/Epss + standing internet-facing stamp) so the score never drops.
        var finding = new SecurityFinding
        {
            Severity = SecuritySeverity.Critical,
            CvssScore = 9.8,
            EpssScore = 0.6,
            IsKev = true,
            FixAvailable = true,
            IsInternetFacing = true,
            RiskScore = 99
        };

        // 49 (CVSS) + 15 (EPSS) + 25 (KEV) + 10 (exposure) = 99
        Assert.Equal(99, SecurityAuditService.RecomputeFindingRiskScore(finding));

        // Unexposed rescan (exposure not re-stamped this pass) still keeps +10 because
        // the standing stamp is part of the merged state.
        Assert.Equal(99, SecurityAuditService.RecomputeFindingRiskScore(finding));

        // Non-KEV finding without exposure: plain CVSS+EPSS math (37.5 + 10 = 47.5 -> 48).
        var plain = new SecurityFinding
        {
            Severity = SecuritySeverity.High,
            CvssScore = 7.5,
            EpssScore = 0.4,
            FixAvailable = true
        };
        Assert.Equal(48, SecurityAuditService.RecomputeFindingRiskScore(plain));
    }

    // -----------------------------------------------------------------
    // Review round 2: temp file hygiene (issue 7)
    // -----------------------------------------------------------------

    [Fact]
    public void TempFiles_GetTempFileNameIsOwnerOnlyAndTryMakeFilePrivateEnforces0600()
    {
        if (OperatingSystem.IsWindows()) return;

        // Both scanners now create temp files via Path.GetTempFileName(), which must
        // yield owner-only (0600) permissions atomically — no world-readable window.
        var path = Path.GetTempFileName();
        try
        {
            var expected = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Assert.Equal(expected, File.GetUnixFileMode(path));

            HostVulnerabilityScanner.TryMakeFilePrivate(path);
            Assert.Equal(expected, File.GetUnixFileMode(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TempFiles_SbomAndKubeconfigScannersDoNotUsePredictableNames()
    {
        // Guard against regressing to predictable /tmp names (symlink pre-creation risk).
        var scannerSource = File.ReadAllText(FindRepoFile("src/ControlPlane.Api/Features/SecurityAudit/HostVulnerabilityScanner.cs"));
        Assert.DoesNotContain("controlplane-sbom-", scannerSource);
        Assert.Contains("Path.GetTempFileName()", scannerSource);

        var k8sSource = File.ReadAllText(FindRepoFile("src/ControlPlane.Api/Features/SecurityAudit/KubernetesVulnerabilityScanner.cs"));
        Assert.DoesNotContain("controlplane-kubeconfig-", k8sSource);
        Assert.Contains("Path.GetTempFileName()", k8sSource);
    }

    private static string FindRepoFile(string relativePath)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, relativePath)))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(dir);
        return Path.Combine(dir!, relativePath);
    }

    // -----------------------------------------------------------------
    // Review round 2: SBOM upload endpoint hardening (issue 8)
    // -----------------------------------------------------------------

    private sealed class FixedOptionsMonitor : Microsoft.Extensions.Options.IOptionsMonitor<ApiKeyAuthenticationOptions>
    {
        public ApiKeyAuthenticationOptions CurrentValue { get; set; } = new();
        public ApiKeyAuthenticationOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<ApiKeyAuthenticationOptions, string?> listener) => null;
    }

    private static Microsoft.AspNetCore.Http.DefaultHttpContext HttpContextWithBearer(string? token)
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        if (token is not null)
        {
            http.Request.Headers["Authorization"] = $"Bearer {token}";
        }

        return http;
    }

    private static Microsoft.AspNetCore.Http.DefaultHttpContext HttpContextWithQueryToken(string? token)
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        if (token is not null)
        {
            http.Request.Query = new Microsoft.AspNetCore.Http.QueryCollection(
                new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
                {
                    ["token"] = token,
                });
        }

        return http;
    }

    [Fact]
    public void SbomAuth_RequiresApiKeyWhenConfigured_RejectsHostGuid()
    {
        var host = new HostEntity { Id = Guid.NewGuid(), Hostname = "kube-host-01" };

        // API key configured: the key is required; the non-secret host GUID must NOT
        // authorize (regression: any Viewer could overwrite a host's SBOM).
        var monitor = new FixedOptionsMonitor { CurrentValue = new ApiKeyAuthenticationOptions { ApiKey = "secret-key" } };

        Assert.True(HostSbomEndpoints.IsAgentAuthorized(HttpContextWithBearer("secret-key"), host, monitor));
        Assert.False(HostSbomEndpoints.IsAgentAuthorized(HttpContextWithBearer(host.Id.ToString()), host, monitor));
        Assert.False(HostSbomEndpoints.IsAgentAuthorized(HttpContextWithBearer("wrong-key"), host, monitor));
        Assert.False(HostSbomEndpoints.IsAgentAuthorized(HttpContextWithBearer(null), host, monitor));
    }

    [Fact]
    public void SbomAuth_HostGuidTokenAcceptedOnlyWhenNoApiKeyConfigured()
    {
        var host = new HostEntity { Id = Guid.NewGuid(), Hostname = "kube-host-01" };

        // No API key configured: the host GUID node token is the platform credential.
        var monitor = new FixedOptionsMonitor { CurrentValue = new ApiKeyAuthenticationOptions() };
        Assert.True(HostSbomEndpoints.IsAgentAuthorized(HttpContextWithBearer(host.Id.ToString()), host, monitor));
        Assert.False(HostSbomEndpoints.IsAgentAuthorized(HttpContextWithBearer("someone-else"), host, monitor));

        // AUTH_BYPASS (local dev) accepts anything.
        var bypass = new FixedOptionsMonitor { CurrentValue = new ApiKeyAuthenticationOptions { BypassAuth = true } };
        Assert.True(HostSbomEndpoints.IsAgentAuthorized(HttpContextWithBearer(null), host, bypass));
    }

    [Fact]
    public void SbomAuth_FixedTimeEquals_Basics()
    {
        Assert.True(HostSbomEndpoints.FixedTimeEquals("same-token", "same-token"));
        Assert.False(HostSbomEndpoints.FixedTimeEquals("same-token", "other-token"));
        Assert.False(HostSbomEndpoints.FixedTimeEquals("short", "a-much-longer-token"));
        Assert.False(HostSbomEndpoints.FixedTimeEquals("", "x"));
    }

    [Fact]
    public void SbomAuth_WhitespaceOnlyBearerHeader_FallsBackToQueryToken()
    {
        // Regression guard: an empty 'Authorization: Bearer ' header used to
        // yield "" (not null), which blocked the ?? fallback to ?token= and
        // produced a spurious 401 for agents that only send the query token.
        var host = new HostEntity { Id = Guid.NewGuid(), Hostname = "win-tita-server" };
        var monitor = new FixedOptionsMonitor { CurrentValue = new ApiKeyAuthenticationOptions { ApiKey = "secret-key" } };

        var http = HttpContextWithBearer("   ");
        http.Request.Query = new Microsoft.AspNetCore.Http.QueryCollection(
            new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
            {
                ["token"] = "secret-key",
            });

        Assert.True(HostSbomEndpoints.IsAgentAuthorized(http, host, monitor));
    }

    [Fact]
    public void SbomAuth_TrimmedQueryTokenAndConfiguredApiKey_Match()
    {
        // Accidental whitespace in a query string or config value must never
        // produce a spurious 401.
        var host = new HostEntity { Id = Guid.NewGuid(), Hostname = "win-tita-server" };
        var monitor = new FixedOptionsMonitor { CurrentValue = new ApiKeyAuthenticationOptions { ApiKey = "  secret-key  " } };

        Assert.True(HostSbomEndpoints.IsAgentAuthorized(
            HttpContextWithQueryToken("  secret-key \n"), host, monitor));
        Assert.False(HostSbomEndpoints.IsAgentAuthorized(
            HttpContextWithQueryToken("  wrong-key "), host, monitor));
    }

    [Fact]
    public void SbomAuth_HostGuidStillRejected_WhenApiKeyConfigured_WithQueryToken()
    {
        // The security contract holds for BOTH credential channels: with an API
        // key configured, the (non-secret) host GUID must never authorize.
        var host = new HostEntity { Id = Guid.NewGuid(), Hostname = "win-tita-server" };
        var monitor = new FixedOptionsMonitor { CurrentValue = new ApiKeyAuthenticationOptions { ApiKey = "secret-key" } };

        Assert.False(HostSbomEndpoints.IsAgentAuthorized(
            HttpContextWithQueryToken(host.Id.ToString()), host, monitor));
        Assert.False(HostSbomEndpoints.IsAgentAuthorized(
            HttpContextWithQueryToken(null), host, monitor));
    }

    [Fact]
    public void SbomAuth_FailureReason_NeverLeaksTokenOrKeyValues()
    {
        var host = new HostEntity { Id = Guid.NewGuid(), Hostname = "win-tita-server" };
        var monitor = new FixedOptionsMonitor { CurrentValue = new ApiKeyAuthenticationOptions { ApiKey = "secret-key" } };

        // Wrong token: the reason describes the failure mode WITHOUT echoing
        // the supplied credential or the configured key.
        var reason = HostSbomEndpoints.GetAuthFailureReason(
            HttpContextWithBearer("supplied-token-value"), monitor);
        Assert.DoesNotContain("supplied-token-value", reason, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-key", reason, StringComparison.Ordinal);
        Assert.Contains("API key", reason, StringComparison.Ordinal);

        // Missing credential.
        reason = HostSbomEndpoints.GetAuthFailureReason(
            HttpContextWithBearer(null), monitor);
        Assert.Contains("no bearer token", reason, StringComparison.Ordinal);

        // No API key configured: GUID mismatch reason.
        var noKey = new FixedOptionsMonitor { CurrentValue = new ApiKeyAuthenticationOptions() };
        reason = HostSbomEndpoints.GetAuthFailureReason(
            HttpContextWithBearer("wrong"), noKey);
        Assert.Contains("host GUID", reason, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void SbomValidation_AcceptsCycloneDxAndCountsComponents()
    {
        var json = """
        {"bomFormat":"CycloneDX","specVersion":"1.6",
         "components":[{"type":"library","name":"express","version":"4.19.2"},
                       {"type":"library","name":"lodash","version":"4.17.21"}]}
        """;

        Assert.Equal(2, HostSbomEndpoints.ValidateCycloneDxAndCountComponents(Encoding.UTF8.GetBytes(json)));

        // Valid CycloneDX without components counts zero.
        var minimal = """{"bomFormat":"CycloneDX","specVersion":"1.6"}""";
        Assert.Equal(0, HostSbomEndpoints.ValidateCycloneDxAndCountComponents(Encoding.UTF8.GetBytes(minimal)));
    }

    [Theory]
    [InlineData("{}")]                                            // empty object: no bomFormat
    [InlineData("""{"bomFormat":"SPDX"}""")]                     // wrong format
    [InlineData("[]")]                                            // array root
    [InlineData("""{"bomFormat":"CycloneDX","components":"nope"}""")] // components not an array -> count 0, still valid
    public void SbomValidation_RejectsOrToleratesNonCycloneDxShapes(string json)
    {
        if (json.Contains("\"components\":\"nope\""))
        {
            // A non-array components value is tolerated (counted as 0) as long as
            // bomFormat is CycloneDX — the strict failure modes are covered separately.
            Assert.Equal(0, HostSbomEndpoints.ValidateCycloneDxAndCountComponents(Encoding.UTF8.GetBytes(json)));
            return;
        }

        Assert.Throws<InvalidDataException>(
            () => HostSbomEndpoints.ValidateCycloneDxAndCountComponents(Encoding.UTF8.GetBytes(json)));
    }

    private static byte[] Gzip(string content)
    {
        using var ms = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(Encoding.UTF8.GetBytes(content));
        }

        return ms.ToArray();
    }

    [Fact]
    public void SbomUpload_DecompressValidateCount_EndToEnd()
    {
        var json = """{"bomFormat":"CycloneDX","components":[{"name":"a"},{"name":"b"},{"name":"c"}]}""";
        var (count, bytes) = HostSbomEndpoints.DecompressValidateAndCount(Gzip(json), 1024 * 1024);
        Assert.Equal(3, count);
        Assert.Equal(json.Length, bytes);

        // Malformed JSON inside a valid gzip -> InvalidDataException.
        Assert.Throws<InvalidDataException>(
            () => HostSbomEndpoints.DecompressValidateAndCount(Gzip("not json"), 1024 * 1024));

        // Non-CycloneDX JSON -> InvalidDataException.
        Assert.Throws<InvalidDataException>(
            () => HostSbomEndpoints.DecompressValidateAndCount(Gzip("""{"hello":"world"}"""), 1024 * 1024));

        // Gzip bomb: inflated payload over the cap -> InvalidDataException.
        var bomb = Gzip(new string('a', 64 * 1024));
        Assert.Throws<InvalidDataException>(
            () => HostSbomEndpoints.DecompressValidateAndCount(bomb, 1024));
    }

    // -----------------------------------------------------------------
    // Review round 2: MapDistroUrgency Ubuntu scale
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("critical", SecuritySeverity.Critical)]
    [InlineData("negligible", SecuritySeverity.Low)]
    public void MapDistroUrgency_CoversUbuntuScale(string urgency, string expected)
    {
        Assert.Equal(expected, OsvClient.MapDistroUrgency(urgency));
    }

    // -----------------------------------------------------------------
    // SecurityAuditSettings: global SBOM scan timeout (dispatcher budget)
    // -----------------------------------------------------------------

    /// <summary>
    /// Minimal SQLite-backed fixture for exercising ISecurityAuditService
    /// settings persistence without PostgreSQL (dual-topology portable).
    /// </summary>
    private sealed class SettingsFixture : IDisposable
    {
        public string DbPath { get; }
        public ServiceProvider Provider { get; }

        public SettingsFixture()
        {
            DbPath = Path.Combine(Path.GetTempPath(), $"cp-audit-settings-{Guid.NewGuid():N}.db");
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ControlPlaneDbContext>(opts => opts.UseSqlite($"Data Source={DbPath}"));
            services.AddScoped<ISecurityAuditService, SecurityAuditService>();
            Provider = services.BuildServiceProvider();

            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Database.EnsureCreated();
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
                // Best effort cleanup
            }
        }
    }

    [Fact]
    public void SecurityAuditSettings_SbomScanTimeoutDefaultsTo15()
    {
        var settings = new SecurityAuditSettings();
        Assert.Equal(SecurityAuditSettings.DefaultSbomScanTimeoutMinutes, settings.SbomScanTimeoutMinutes);
        Assert.Equal(15, settings.SbomScanTimeoutMinutes);

        // UNCAPPED timeout semantics: 0 = unlimited (no deadline), >= 1 accepted
        // as-is with NO upper bound; only negative (invalid) values normalize to
        // the default in the DTO.
        Assert.Equal(0, SecurityAuditService.ToDto(new SecurityAuditSettings { SbomScanTimeoutMinutes = 0 }).SbomScanTimeoutMinutes);
        Assert.Equal(999, SecurityAuditService.ToDto(new SecurityAuditSettings { SbomScanTimeoutMinutes = 999 }).SbomScanTimeoutMinutes);
        Assert.Equal(30, SecurityAuditService.ToDto(new SecurityAuditSettings { SbomScanTimeoutMinutes = 30 }).SbomScanTimeoutMinutes);
        Assert.Equal(15, SecurityAuditService.ToDto(new SecurityAuditSettings { SbomScanTimeoutMinutes = -5 }).SbomScanTimeoutMinutes);

        // Chunking/concurrency settings default sanely.
        var defaults = SecurityAuditService.ToDto(new SecurityAuditSettings());
        Assert.Equal(SecurityAuditSettings.DefaultSbomMaxConcurrentCollections, defaults.SbomMaxConcurrentCollections);
        Assert.Equal(1, defaults.SbomPerHostChunkConcurrency);
        Assert.False(defaults.SbomSplitUserDirs);
    }

    [Fact]
    public async Task UpdateSettings_PersistsUncappedSbomScanTimeout()
    {
        using var fixture = new SettingsFixture();
        using var scope = fixture.Provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ISecurityAuditService>();

        // Valid value persists and survives a refetch.
        var updated = await service.UpdateSettingsAsync(new UpdateSecurityAuditSettingsRequest(SbomScanTimeoutMinutes: 30));
        Assert.Equal(30, updated.SbomScanTimeoutMinutes);
        var persisted = await service.GetSettingsAsync();
        Assert.Equal(30, persisted.SbomScanTimeoutMinutes);

        // 0 = unlimited persists as 0 (no lower clamp to 1 anymore).
        updated = await service.UpdateSettingsAsync(new UpdateSecurityAuditSettingsRequest(SbomScanTimeoutMinutes: 0));
        Assert.Equal(0, updated.SbomScanTimeoutMinutes);

        // Large values persist UNCHANGED (no 120-minute upper cap anymore)...
        updated = await service.UpdateSettingsAsync(new UpdateSecurityAuditSettingsRequest(SbomScanTimeoutMinutes: 999));
        Assert.Equal(999, updated.SbomScanTimeoutMinutes);

        // ...but extreme values clamp at the TimeSpan-conversion ceiling so no
        // persisted value can ever overflow TimeSpan.FromMinutes downstream
        // (review #23). int.MaxValue minutes (~4085 years) clamps to the ceiling.
        updated = await service.UpdateSettingsAsync(new UpdateSecurityAuditSettingsRequest(
            SbomScanTimeoutMinutes: int.MaxValue));
        Assert.Equal(SbomCollectionDispatcher.MaxSafeScanTimeoutMinutes, updated.SbomScanTimeoutMinutes);
        var refetched = await service.GetSettingsAsync();
        Assert.Equal(SbomCollectionDispatcher.MaxSafeScanTimeoutMinutes, refetched.SbomScanTimeoutMinutes);

        // Negative values are rejected with HTTP 400 semantics (ArgumentException).
        await Assert.ThrowsAsync<ArgumentException>(
            () => service.UpdateSettingsAsync(new UpdateSecurityAuditSettingsRequest(SbomScanTimeoutMinutes: -5)));

        // Partial updates omitting the field preserve the persisted value.
        updated = await service.UpdateSettingsAsync(new UpdateSecurityAuditSettingsRequest(IntervalHours: 12));
        Assert.Equal(SbomCollectionDispatcher.MaxSafeScanTimeoutMinutes, updated.SbomScanTimeoutMinutes);
        Assert.Equal(12, updated.IntervalHours);

        // New chunking settings: concurrency floors at 1, split toggle persists.
        updated = await service.UpdateSettingsAsync(new UpdateSecurityAuditSettingsRequest(
            SbomMaxConcurrentCollections: 0, SbomPerHostChunkConcurrency: 3, SbomSplitUserDirs: true));
        Assert.Equal(1, updated.SbomMaxConcurrentCollections);
        Assert.Equal(3, updated.SbomPerHostChunkConcurrency);
        Assert.True(updated.SbomSplitUserDirs);
    }

    [Fact]
    public async Task UpdateSettings_LegacyJsonWithoutSbomTimeoutDeserializesToDefault()
    {
        using var fixture = new SettingsFixture();

        // Simulate a SystemSettings row persisted before the field existed.
        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SecurityAuditSettings.SettingKey,
                ValueJson = """{"enabled":true,"intervalHours":24,"minSeverityToReport":"Low"}""",
            });
            await db.SaveChangesAsync();
        }

        using var readScope = fixture.Provider.CreateScope();
        var db2 = readScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var settings = await SecurityAuditService.LoadSettingsAsync(db2, CancellationToken.None);
        Assert.Equal(SecurityAuditSettings.DefaultSbomScanTimeoutMinutes, settings.SbomScanTimeoutMinutes);
    }

    // -----------------------------------------------------------------
    // Central `trivy sbom` scan reliability: process lifecycle, once-per-run
    // DB refresh, 'sbom' scope isolation, incremental progress, and the
    // run.Error failure summary. All SQLite-backed / pure (no Docker, no network).
    // -----------------------------------------------------------------

    private const string SbomTrivyJson = """
    {
      "SchemaVersion": 2,
      "Results": [
        {
          "Target": "sbom.cdx.json",
          "Vulnerabilities": [
            {
              "VulnerabilityID": "CVE-2026-0001",
              "PkgName": "express",
              "InstalledVersion": "4.17.1",
              "FixedVersion": "4.17.3",
              "Severity": "HIGH",
              "Title": "express prototype pollution"
            }
          ]
        }
      ]
    }
    """;

    private sealed class RecordingOsvClient : IOsvClient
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

    /// <summary>
    /// Host scanner stub with all trivy seams faked: no real process is ever
    /// spawned and the once-per-run DB refresh is observable via <see cref="RefreshCalls"/>.
    /// </summary>
    private sealed class StubbedHostSbomScanner : HostVulnerabilityScanner
    {
        private readonly string? _trivyJson;

        public int RefreshCalls { get; private set; }
        public string? RefreshDiagnostic { get; set; }

        public StubbedHostSbomScanner(ControlPlaneDbContext db, IOsvClient osvClient, string? trivyJson)
            : base(db, osvClient, NullLogger<HostVulnerabilityScanner>.Instance)
        {
            _trivyJson = trivyJson;
        }

        internal override bool IsTrivyAvailable(string trivyPath) => true;

        internal override Task<(string? Json, string? Error)> RunTrivySbomAsync(string trivyPath, string sbomFile, CancellationToken ct)
            => Task.FromResult<(string? Json, string? Error)>((_trivyJson, null));

        internal override Task<string?> TryRefreshTrivyDatabasesAsync(CancellationToken ct)
        {
            RefreshCalls++;
            return Task.FromResult(RefreshDiagnostic);
        }
    }

    /// <summary>
    /// Minimal SQLite-backed fixture with hosts + stored SBOMs for the host
    /// scanner (dual-topology portable, no Docker required).
    /// </summary>
    private sealed class SbomScanFixture : IDisposable
    {
        private int _ipOctet;

        public string DbPath { get; }
        public ServiceProvider Provider { get; }

        public SbomScanFixture()
        {
            DbPath = Path.Combine(Path.GetTempPath(), $"cp-audit-sbom-{Guid.NewGuid():N}.db");
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ControlPlaneDbContext>(opts => opts.UseSqlite($"Data Source={DbPath}"));
            Provider = services.BuildServiceProvider();

            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Database.EnsureCreated();
        }

        public HostEntity AddHost(string hostname, bool withSecurityPackages = false)
        {
            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

            var host = new HostEntity
            {
                Hostname = hostname,
                IpAddress = $"10.0.0.{Interlocked.Increment(ref _ipOctet)}",
                OsFamily = "linux_debian"
            };
            host.Agent.Installed = true;
            host.Agent.OsDistro = "debian";
            host.Agent.OsVersion = "13";

            if (withSecurityPackages)
            {
                host.Agent.SecurityPackagesJson = JsonSerializer.Serialize(new List<AgentSecurityPackage>
                {
                    new() { Name = "sudo", InstalledVersion = "1.9.13", IsSecurity = true, Severity = "High" }
                });
            }

            db.Hosts.Add(host);
            db.SaveChanges();
            return host;
        }

        public void AddSbom(Guid hostId)
        {
            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            const string cycloneDx = """{"bomFormat":"CycloneDX","components":[]}""";

            db.HostSboms.Add(new HostSbom
            {
                HostId = hostId,
                ContentGzip = Gzip(cycloneDx),
                UncompressedBytes = cycloneDx.Length,
                PackageCount = 0,
                Sha256 = "test-sha",
                UploadedAt = DateTimeOffset.UtcNow
            });
            db.SaveChanges();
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
                // Best effort cleanup
            }
        }
    }

    [Fact]
    public async Task HostScanner_SbomScopeSkipsNativeAndOsvPaths()
    {
        using var fixture = new SbomScanFixture();
        var host = fixture.AddHost("deb-01", withSecurityPackages: true);
        fixture.AddSbom(host.Id);

        using var scope = fixture.Provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var osv = new RecordingOsvClient();
        var scanner = new StubbedHostSbomScanner(db, osv, SbomTrivyJson);

        var run = new SecurityScanRun { Scope = "sbom" };
        var output = await scanner.ScanAsync(run, new SecurityAuditSettings());

        // Only the central trivy_sbom pass runs: no agent_native findings, no OSV lookups.
        Assert.All(output.Findings, f => Assert.Equal("trivy_sbom", f.Source));
        Assert.Contains(output.Findings, f => f.CveId == "CVE-2026-0001");
        Assert.Empty(osv.Queries);

        // The 'trivy_sbom' source is the only completed detection source for the asset.
        var completed = Assert.Single(output.CompletedSourcesByAsset!);
        Assert.Equal(host.Id.ToString(), completed.Key);
        Assert.Contains("trivy_sbom", completed.Value);
        Assert.DoesNotContain("agent_native", completed.Value);
        Assert.DoesNotContain("osv", completed.Value);

        // Incremental progress is reflected on the run entity.
        Assert.Equal(1, run.HostsScanned);
    }

    [Fact]
    public async Task HostScanner_FullScopeStillRunsNativeAndOsvPaths()
    {
        using var fixture = new SbomScanFixture();
        var host = fixture.AddHost("deb-01", withSecurityPackages: true);
        fixture.AddSbom(host.Id);

        using var scope = fixture.Provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var osv = new RecordingOsvClient();
        var scanner = new StubbedHostSbomScanner(db, osv, SbomTrivyJson);

        var run = new SecurityScanRun { Scope = "all" };
        var output = await scanner.ScanAsync(run, new SecurityAuditSettings());

        // Control: non-sbom scopes keep the classic native + OSV behavior.
        Assert.Contains(output.Findings, f => f.Source == "agent_native" && f.PackageName == "sudo");
        Assert.Contains(output.Findings, f => f.Source == "trivy_sbom" && f.CveId == "CVE-2026-0001");
        var query = Assert.Single(osv.Queries);
        Assert.Equal("Debian:13", query.Ecosystem);
        Assert.Equal(1, run.HostsScanned);
    }

    [Fact]
    public async Task HostScanner_RefreshesTrivyDatabasesOncePerRunAndDegradesGracefully()
    {
        using var fixture = new SbomScanFixture();
        var hostA = fixture.AddHost("deb-a");
        var hostB = fixture.AddHost("deb-b");
        fixture.AddSbom(hostA.Id);
        fixture.AddSbom(hostB.Id);

        using var scope = fixture.Provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var scanner = new StubbedHostSbomScanner(db, new RecordingOsvClient(), SbomTrivyJson)
        {
            // Simulate a failed/timed-out run-level refresh: scans must still proceed.
            RefreshDiagnostic = "vulnerability DB refresh failed: trivy image refresh timed out after 120s"
        };

        var run = new SecurityScanRun { Scope = "sbom" };
        var output = await scanner.ScanAsync(run, new SecurityAuditSettings());

        // At most one refresh attempt per scan run, regardless of host count.
        Assert.Equal(1, scanner.RefreshCalls);

        // The refresh failure degrades gracefully: diagnostic recorded, scans continue.
        Assert.Contains(output.Diagnostics, d => d.Contains("vulnerability DB refresh failed", StringComparison.Ordinal));
        Assert.Contains(output.Findings, f => f.CveId == "CVE-2026-0001");
        Assert.Equal(2, run.HostsScanned);
    }

    [Fact]
    public async Task HostScanner_SbomScopeSuppressesFindingsAlreadyTrackedAsNativeOrOsv()
    {
        using var fixture = new SbomScanFixture();
        var host = fixture.AddHost("deb-01");
        fixture.AddSbom(host.Id);

        // Seed the host's already-tracked agent_native/osv findings from an earlier
        // full scan: Open and Ignored rows are tracked; a Resolved row (patched) is not.
        using (var seedScope = fixture.Provider.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.SecurityFindings.AddRange(
                new SecurityFinding
                {
                    AssetType = SecurityAssetTypes.Host,
                    AssetId = host.Id.ToString(),
                    AssetName = "deb-01",
                    Severity = "High",
                    Title = "sudo security update",
                    PackageName = "sudo",
                    InstalledVersion = "1.9.13",
                    AdvisoryId = "DSA-6727-2", // tracked under an advisory id, no CVE
                    Fingerprint = "host|native|sudo",
                    Status = SecurityFindingStatuses.Open,
                    Source = "agent_native",
                    FirstDetectedAt = DateTimeOffset.UtcNow,
                    LastSeenAt = DateTimeOffset.UtcNow
                },
                new SecurityFinding
                {
                    AssetType = SecurityAssetTypes.Host,
                    AssetId = host.Id.ToString(),
                    AssetName = "deb-01",
                    Severity = "High",
                    Title = "express issue",
                    PackageName = "express",
                    InstalledVersion = "4.17.1",
                    CveId = "CVE-2026-0001",
                    Fingerprint = "host|osv|express",
                    Status = SecurityFindingStatuses.Ignored, // rule-suppressed but still tracked
                    Source = "osv",
                    FirstDetectedAt = DateTimeOffset.UtcNow,
                    LastSeenAt = DateTimeOffset.UtcNow
                },
                new SecurityFinding
                {
                    AssetType = SecurityAssetTypes.Host,
                    AssetId = host.Id.ToString(),
                    AssetName = "deb-01",
                    Severity = "Low",
                    Title = "nginx issue (patched)",
                    PackageName = "nginx",
                    InstalledVersion = "1.24.0",
                    CveId = "CVE-2026-0009",
                    Fingerprint = "host|osv|nginx",
                    Status = SecurityFindingStatuses.Resolved, // patched: no longer tracked
                    Source = "osv",
                    ResolvedAt = DateTimeOffset.UtcNow,
                    FirstDetectedAt = DateTimeOffset.UtcNow,
                    LastSeenAt = DateTimeOffset.UtcNow
                });
            await db.SaveChangesAsync();
        }

        // trivy reports: sudo (same package+version as the tracked native row but a
        // MISMATCHED CVE), express (matches the tracked/ignored osv row), nginx
        // (tracked but resolved -> must be emitted again), and lodash (untracked).
        const string trivyJson = """
        {
          "SchemaVersion": 2,
          "Results": [
            {
              "Target": "sbom.cdx.json",
              "Vulnerabilities": [
                { "VulnerabilityID": "CVE-2026-0002", "PkgName": "sudo", "InstalledVersion": "1.9.13", "Severity": "HIGH" },
                { "VulnerabilityID": "CVE-2026-0001", "PkgName": "express", "InstalledVersion": "4.17.1", "Severity": "HIGH" },
                { "VulnerabilityID": "CVE-2026-0009", "PkgName": "nginx", "InstalledVersion": "1.24.0", "Severity": "LOW" },
                { "VulnerabilityID": "CVE-2026-0003", "PkgName": "lodash", "InstalledVersion": "4.17.20", "Severity": "CRITICAL" }
              ]
            }
          ]
        }
        """;

        using var scope = fixture.Provider.CreateScope();
        var scanDb = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var scanner = new StubbedHostSbomScanner(scanDb, new RecordingOsvClient(), trivyJson);

        var output = await scanner.ScanAsync(new SecurityScanRun { Scope = "sbom" }, new SecurityAuditSettings());

        // OS-package vulnerabilities already tracked as agent_native/osv must NOT be
        // re-emitted as duplicate trivy_sbom findings, even under mismatched CVE ids.
        Assert.DoesNotContain(output.Findings, f => f.PackageName == "sudo");
        Assert.DoesNotContain(output.Findings, f => f.PackageName == "express");

        // Untracked (lodash) and previously-resolved (nginx) packages are still emitted.
        Assert.Contains(output.Findings, f => f.PackageName == "lodash" && f.CveId == "CVE-2026-0003");
        Assert.Contains(output.Findings, f => f.PackageName == "nginx" && f.CveId == "CVE-2026-0009");
        Assert.All(output.Findings, f => Assert.Equal("trivy_sbom", f.Source));
    }

    [Fact]
    public void BuildSbomScanArgs_SkipsDbUpdatesAfterRunLevelRefresh()
    {
        var skipped = HostVulnerabilityScanner.BuildSbomScanArgs("/tmp/sbom.json", skipDbUpdate: true);
        Assert.Contains("--skip-db-update", skipped);
        Assert.Contains("--skip-java-db-update", skipped);
        Assert.DoesNotContain("--skip-db-update=false", skipped);
        Assert.Equal("sbom", skipped[0]);
        Assert.Equal("/tmp/sbom.json", skipped[^1]);

        var withCheck = HostVulnerabilityScanner.BuildSbomScanArgs("/tmp/sbom.json", skipDbUpdate: false);
        Assert.Contains("--skip-db-update=false", withCheck);
        Assert.DoesNotContain("--skip-java-db-update", withCheck);
        Assert.Equal("/tmp/sbom.json", withCheck[^1]);
    }

    [Fact]
    public void BuildImageScanArgs_SkipsDbUpdatesAfterRunLevelRefresh()
    {
        var skipped = KubernetesVulnerabilityScanner.BuildImageScanArgs("nginx:1.27", skipDbUpdate: true);
        Assert.Contains("--skip-db-update", skipped);
        Assert.Contains("--skip-java-db-update", skipped);
        Assert.DoesNotContain("--skip-db-update=false", skipped);
        Assert.Equal("image", skipped[0]);
        Assert.Equal("nginx:1.27", skipped[^1]);

        var withCheck = KubernetesVulnerabilityScanner.BuildImageScanArgs("nginx:1.27", skipDbUpdate: false);
        Assert.Contains("--skip-db-update=false", withCheck);
        Assert.DoesNotContain("--skip-java-db-update", withCheck);
    }

    [Fact]
    public void ResolveSbomTrivyTimeoutSeconds_DefaultsAndFallbacks()
    {
        // Default: dedicated SBOM timeout below the image-scan timeout.
        Assert.Equal(120, HostVulnerabilityScanner.ResolveSbomTrivyTimeoutSeconds(new SecurityAuditOptions()));

        // Zero/unset falls back to TrivyTimeoutSeconds.
        Assert.Equal(
            new SecurityAuditOptions().TrivyTimeoutSeconds,
            HostVulnerabilityScanner.ResolveSbomTrivyTimeoutSeconds(new SecurityAuditOptions { SbomTrivyTimeoutSeconds = 0 }));

        // Hard 30s floor.
        Assert.Equal(30, HostVulnerabilityScanner.ResolveSbomTrivyTimeoutSeconds(new SecurityAuditOptions { SbomTrivyTimeoutSeconds = 5 }));
    }

    [Fact]
    public void TrivyProcessHelper_KillTree_ToleratesNullAndExitedProcesses()
    {
        // Null and already-exited processes are no-ops; KillTree never throws.
        TrivyProcessHelper.KillTree(null);

        if (OperatingSystem.IsWindows()) return;

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "/bin/true",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        process!.WaitForExit();
        TrivyProcessHelper.KillTree(process);
    }

    [Fact]
    public async Task TrivyProcessHelper_RunAsync_KillsProcessTreeOnTimeout()
    {
        if (OperatingSystem.IsWindows()) return; // POSIX-only: uses /bin/sh + sleep.

        var pidFile = Path.GetTempFileName();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "/bin/sh",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"echo $$ > {pidFile}; exec sleep 30");

            var (stdout, error) = await TrivyProcessHelper.RunAsync(psi, timeoutSeconds: 1, "trivy test scan", CancellationToken.None);

            Assert.Null(stdout);
            Assert.NotNull(error);
            Assert.Contains("timed out", error, StringComparison.OrdinalIgnoreCase);

            // The orphaned child must be killed, not left running on the pod.
            var pid = int.Parse(await File.ReadAllTextAsync(pidFile));
            await Task.Delay(200);
            Assert.True(ProcessHasExited(pid));
        }
        finally
        {
            try { File.Delete(pidFile); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task TrivyProcessHelper_RunAsync_KillsProcessTreeOnCallerCancellation()
    {
        if (OperatingSystem.IsWindows()) return; // POSIX-only: uses /bin/sh + sleep.

        var pidFile = Path.GetTempFileName();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "/bin/sh",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"echo $$ > {pidFile}; exec sleep 30");

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            // WaitForExitAsync surfaces TaskCanceledException (an OperationCanceledException).
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => TrivyProcessHelper.RunAsync(psi, timeoutSeconds: 60, "trivy test scan", cts.Token));

            // Caller cancellation must kill the child and propagate (scan run aborts).
            var pid = int.Parse(await File.ReadAllTextAsync(pidFile));
            await Task.Delay(200);
            Assert.True(ProcessHasExited(pid));
        }
        finally
        {
            try { File.Delete(pidFile); } catch { /* best effort */ }
        }
    }

    private static bool ProcessHasExited(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true; // Already reaped: the process is gone.
        }
    }

    [Fact]
    public async Task TrivyProcessHelper_RefreshDatabases_DegradesGracefullyWhenBinaryMissing()
    {
        // A missing/unlaunchable trivy binary yields a diagnostic instead of throwing:
        // scans proceed with cached DBs (offline/air-gapped graceful degradation).
        var diagnostic = await TrivyProcessHelper.RefreshDatabasesAsync(
            "/nonexistent/trivy-binary-for-test", "/tmp", NullLogger.Instance, CancellationToken.None);

        Assert.NotNull(diagnostic);
        Assert.Contains("refresh failed", diagnostic, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TrivyRunDbRefresher_AttemptsRefreshAtMostOncePerRun()
    {
        var refresher = new TrivyRunDbRefresher(new SecurityAuditOptions(), NullLogger.Instance, isTrivyAvailable: () => true);

        var first = await refresher.EnsureRefreshedAsync("/nonexistent/trivy-binary-for-test", CancellationToken.None);
        var second = await refresher.EnsureRefreshedAsync("/nonexistent/trivy-binary-for-test", CancellationToken.None);

        Assert.NotNull(first);  // Graceful diagnostic, never throws.
        Assert.Null(second);    // No re-attempt within the same run.
        Assert.True(refresher.RefreshAttempted);

        // Unavailable binary: short-circuits without spawning anything.
        var unavailable = new TrivyRunDbRefresher(new SecurityAuditOptions(), NullLogger.Instance, isTrivyAvailable: () => false);
        Assert.Null(await unavailable.EnsureRefreshedAsync("trivy", CancellationToken.None));
        Assert.True(unavailable.RefreshAttempted);
    }

    [Fact]
    public void AutoResolve_SbomOnlyRunRestrictsToTrivySbom()
    {
        // In an 'sbom'-scoped run the native/OSV/image detectors did not run, so
        // their findings must NOT auto-resolve even though the asset was scanned.
        Assert.False(SecurityAuditService.CanAutoResolveFinding(
            "agent_native", "host-1", assetScanned: true, fingerprintPresent: false,
            completedSourcesByAsset: null, restrictToSbomSources: true));
        Assert.False(SecurityAuditService.CanAutoResolveFinding(
            "osv", "host-1", assetScanned: true, fingerprintPresent: false,
            completedSourcesByAsset: null, restrictToSbomSources: true));
        Assert.False(SecurityAuditService.CanAutoResolveFinding(
            "trivy", "host-1", assetScanned: true, fingerprintPresent: false,
            completedSourcesByAsset: null, restrictToSbomSources: true));

        // trivy_sbom still resolves when its source completed for the asset...
        var completed = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["host-1"] = new HashSet<string>(StringComparer.Ordinal) { "trivy_sbom" }
        };
        Assert.True(SecurityAuditService.CanAutoResolveFinding(
            "trivy_sbom", "host-1", assetScanned: true, fingerprintPresent: false,
            completedSourcesByAsset: completed, restrictToSbomSources: true));

        // ...and never without a completed source (failed/disabled SBOM pass).
        Assert.False(SecurityAuditService.CanAutoResolveFinding(
            "trivy_sbom", "host-2", assetScanned: true, fingerprintPresent: false,
            completedSourcesByAsset: completed, restrictToSbomSources: true));
    }

    // -----------------------------------------------------------------
    // Orchestrator: run.Error failure summary, incremental progress, cancellation
    // -----------------------------------------------------------------

    private sealed class ConfigurableHostScanner : IHostVulnerabilityScanner
    {
        public Func<SecurityScanRun, CancellationToken, Task<ScannerOutput>>? Scan { get; set; }

        /// <summary>
        /// The scan scope's service provider, wired by <see cref="OrchestratorFixture"/> so
        /// tests can resolve the SAME scoped ControlPlaneDbContext the orchestrator uses
        /// (e.g. to stage pending ChangeTracker mutations before a cancellation).
        /// </summary>
        public IServiceProvider? ScopeProvider { get; set; }

        public Task<ScannerOutput> ScanAsync(
            SecurityScanRun run,
            SecurityAuditSettings settings,
            CancellationToken cancellationToken = default)
            => Scan is null
                ? Task.FromResult(ScannerOutput.Empty)
                : Scan(run, cancellationToken);
    }

    private sealed class EmptyK8sScanner : IKubernetesVulnerabilityScanner
    {
        public Task<ScannerOutput> ScanAsync(SecurityScanRun run, SecurityAuditSettings settings, CancellationToken cancellationToken = default)
            => Task.FromResult(ScannerOutput.Empty);
    }

    private sealed class EmptyOpnScanner : IOpnsenseVulnerabilityScanner
    {
        public Task<ScannerOutput> ScanAsync(SecurityScanRun run, SecurityAuditSettings settings, CancellationToken cancellationToken = default)
            => Task.FromResult(ScannerOutput.Empty);
    }

    private sealed class OrchestratorFixture : IDisposable
    {
        public string DbPath { get; }
        public ServiceProvider Provider { get; }
        public ConfigurableHostScanner HostScanner { get; } = new();

        public OrchestratorFixture()
        {
            DbPath = Path.Combine(Path.GetTempPath(), $"cp-audit-orch-{Guid.NewGuid():N}.db");
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ControlPlaneDbContext>(opts => opts.UseSqlite($"Data Source={DbPath}"));

            var self = this;
            services.AddScoped<IHostVulnerabilityScanner>(sp =>
            {
                self.HostScanner.ScopeProvider = sp;
                return self.HostScanner;
            });
            services.AddScoped<IKubernetesVulnerabilityScanner>(_ => new EmptyK8sScanner());
            services.AddScoped<IOpnsenseVulnerabilityScanner>(_ => new EmptyOpnScanner());
            services.AddScoped<ISecurityAuditService, SecurityAuditService>();

            Provider = services.BuildServiceProvider();

            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Database.EnsureCreated();
        }

        public async Task<SecurityScanRun> CreateRunAsync(string scanScope)
        {
            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var run = new SecurityScanRun { Scope = scanScope, TriggeredBy = "Manual" };
            db.SecurityScanRuns.Add(run);
            await db.SaveChangesAsync();
            return run;
        }

        public async Task RunScanAsync(Guid runId, CancellationToken ct = default)
        {
            using var scope = Provider.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<ISecurityAuditService>();
            await ((SecurityAuditService)service).RunScanCoreAsync(runId, ct);
        }

        public async Task<SecurityScanRun> GetRunAsync(Guid runId)
        {
            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            return await db.SecurityScanRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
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
                // Best effort cleanup
            }
        }
    }

    [Fact]
    public async Task RunScan_SbomScope_OnlyAutoResolvesTrivySbomFindings()
    {
        using var fixture = new OrchestratorFixture();
        var hostId = Guid.NewGuid().ToString();

        // Run 1 (scope 'all'): an agent_native finding and a trivy_sbom finding coexist.
        fixture.HostScanner.Scan = (run, ct) => Task.FromResult(new ScannerOutput(
            Findings:
            [
                new(SecurityAssetTypes.Host, hostId, "host-a", "High", null, "CVE-2026-0001", null,
                    "sudo security update", "sudo", "1.9.13", null, false, "agent_native"),
                new(SecurityAssetTypes.Host, hostId, "host-a", "High", null, "CVE-2026-0002", null,
                    "express issue", "express", "4.17.1", "4.17.3", true, "trivy_sbom")
            ],
            ScannedAssetIds: new HashSet<string>(StringComparer.Ordinal) { hostId },
            Diagnostics: [],
            CompletedSourcesByAsset: new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
            {
                [hostId] = new HashSet<string>(StringComparer.Ordinal) { "trivy_sbom" }
            }));

        var run1 = await fixture.CreateRunAsync("all");
        await fixture.RunScanAsync(run1.Id);

        // Run 2 (scope 'sbom'): trivy no longer reports the SBOM CVE; the native/OSV
        // passes did NOT run, so only the trivy_sbom finding may auto-resolve.
        fixture.HostScanner.Scan = (run, ct) => Task.FromResult(new ScannerOutput(
            Findings: [],
            ScannedAssetIds: new HashSet<string>(StringComparer.Ordinal) { hostId },
            Diagnostics: [],
            CompletedSourcesByAsset: new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
            {
                [hostId] = new HashSet<string>(StringComparer.Ordinal) { "trivy_sbom" }
            }));

        var run2 = await fixture.CreateRunAsync("sbom");
        await fixture.RunScanAsync(run2.Id);

        using var scope = fixture.Provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var findings = await db.SecurityFindings.AsNoTracking().ToListAsync();

        var sbomFinding = findings.Single(f => f.Source == "trivy_sbom");
        var nativeFinding = findings.Single(f => f.Source == "agent_native");

        Assert.Equal("Resolved", sbomFinding.Status); // Re-verified by the completed trivy_sbom pass.
        Assert.NotNull(sbomFinding.ResolvedAt);
        Assert.Equal("Open", nativeFinding.Status);   // Native path did not run: must NOT be resolved.
        Assert.Null(nativeFinding.ResolvedAt);
    }

    [Fact]
    public async Task RunScan_WritesHostFailureSummaryToRunError()
    {
        using var fixture = new OrchestratorFixture();
        var hostId = Guid.NewGuid().ToString();

        fixture.HostScanner.Scan = (run, ct) => Task.FromResult(new ScannerOutput(
            Findings: [],
            ScannedAssetIds: new HashSet<string>(StringComparer.Ordinal) { hostId },
            Diagnostics: ["trivy sbom scan failed for 'host-a': trivy sbom timed out after 120s"],
            FailureSummaries: ["SBOM scan failed for 'host-a': trivy sbom timed out after 120s"]));

        var run = await fixture.CreateRunAsync("sbom");
        await fixture.RunScanAsync(run.Id);

        var stored = await fixture.GetRunAsync(run.Id);
        Assert.Equal("Completed", stored.Status);
        Assert.NotNull(stored.Error);
        Assert.Contains("host-a", stored.Error, StringComparison.Ordinal);
        Assert.Contains("timed out", stored.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunScan_PersistsIncrementalHostsScannedAndError_WhenScannerFails()
    {
        using var fixture = new OrchestratorFixture();

        fixture.HostScanner.Scan = (run, ct) =>
        {
            // The real scanner reports incremental progress on the run entity as
            // hosts complete; a mid-scan failure must persist that progress.
            run.HostsScanned = 1;
            throw new InvalidOperationException("trivy cache lock timeout");
        };

        var run = await fixture.CreateRunAsync("sbom");
        await fixture.RunScanAsync(run.Id);

        var stored = await fixture.GetRunAsync(run.Id);
        Assert.Equal("Failed", stored.Status);
        Assert.Equal(1, stored.HostsScanned); // Incremental progress survives the failure.
        Assert.Contains("trivy cache lock timeout", stored.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunScan_Cancellation_MarksRunFailedWithIncrementalProgress()
    {
        using var fixture = new OrchestratorFixture();
        using var cts = new CancellationTokenSource();

        fixture.HostScanner.Scan = (run, ct) =>
        {
            run.HostsScanned = 2;
            cts.Cancel();
            throw new OperationCanceledException(ct);
        };

        var run = await fixture.CreateRunAsync("sbom");
        await fixture.RunScanAsync(run.Id, cts.Token);

        var stored = await fixture.GetRunAsync(run.Id);
        Assert.Equal("Failed", stored.Status);
        Assert.Equal("Scan cancelled.", stored.Error);
        Assert.Equal(2, stored.HostsScanned); // Real progress instead of 0 on cancelled runs.
    }

    [Fact]
    public async Task RunScan_CancellationDuringPersistence_DoesNotFlushPartialFindingsMutations()
    {
        using var fixture = new OrchestratorFixture();
        using var cts = new CancellationTokenSource();

        // Stage a SecurityFinding mutation in the orchestrator's OWN scoped DbContext
        // (mirroring what PersistFindingsAsync leaves pending in the ChangeTracker),
        // then fire the stale-run token so the cancellation lands in the persistence
        // stage: the first ct-aware query there throws before anything is committed.
        fixture.HostScanner.Scan = (run, ct) =>
        {
            var db = fixture.HostScanner.ScopeProvider!.GetRequiredService<ControlPlaneDbContext>();
            db.SecurityFindings.Add(new SecurityFinding
            {
                AssetType = SecurityAssetTypes.Host,
                AssetId = "ghost-host",
                AssetName = "ghost",
                Severity = "High",
                Title = "partial mutation that must not be committed",
                PackageName = "pkg",
                Fingerprint = "ghost|fp",
                Status = SecurityFindingStatuses.Open,
                Source = "trivy_sbom",
                FirstDetectedAt = DateTimeOffset.UtcNow,
                LastSeenAt = DateTimeOffset.UtcNow
            });
            // Intentionally NO SaveChanges: the entity stays pending in the tracker.
            cts.Cancel();

            return Task.FromResult(new ScannerOutput(
                [new(SecurityAssetTypes.Host, "ghost-host", "ghost", "High", null, "CVE-2026-0001", null, "t", "pkg", null, null, false, "trivy_sbom")],
                new HashSet<string>(StringComparer.Ordinal) { "ghost-host" },
                []));
        };

        var run = await fixture.CreateRunAsync("sbom");
        await fixture.RunScanAsync(run.Id, cts.Token);

        // The run terminates as Failed...
        var stored = await fixture.GetRunAsync(run.Id);
        Assert.Equal("Failed", stored.Status);
        Assert.Equal("Scan cancelled.", stored.Error);

        // ...and the pending finding mutation is discarded rather than flushed
        // alongside the terminal status (no partial findings state for a cancelled run).
        using var verifyScope = fixture.Provider.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Equal(0, await verifyDb.SecurityFindings.CountAsync());
    }

    // -----------------------------------------------------------------
    // Age-based reaper: orphaned ad-hoc command jobs + stuck 'Collecting'
    // SBOM host statuses left behind by API pod evictions/crashes
    // -----------------------------------------------------------------

    private sealed class ReaperFixture : IDisposable
    {
        public string DbPath { get; }
        public ServiceProvider Provider { get; }
        public SecurityAuditOptions Options { get; } = new();

        public ReaperFixture()
        {
            DbPath = Path.Combine(Path.GetTempPath(), $"cp-reaper-{Guid.NewGuid():N}.db");

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ControlPlaneDbContext>(opts => opts.UseSqlite($"Data Source={DbPath}"));
            services.AddSingleton(Microsoft.Extensions.Options.Options.Create(Options));
            services.AddScoped<ISecurityAuditService, SecurityAuditService>();
            Provider = services.BuildServiceProvider();

            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.Database.EnsureCreated();
        }

        public SecurityAuditService CreateService() => new(
            Provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SecurityAuditService>.Instance,
            Microsoft.Extensions.Options.Options.Create(Options));

        public SecurityAuditWorker CreateWorker() => new(
            Provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SecurityAuditWorker>.Instance);

        public ControlPlaneDbContext CreateDb() =>
            Provider.CreateScope().ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        /// <summary>Persists a security_audit settings row (Web-default JSON, as the service writes).</summary>
        public async Task SeedSettingsAsync(SecurityAuditSettings settings)
        {
            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SecurityAuditSettings.SettingKey,
                ValueJson = JsonSerializer.Serialize(settings, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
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
    public async Task Reaper_AdhocJobs_StaleRunningReaped_FreshAndDagJobsUntouched()
    {
        using var fixture = new ReaperFixture();
        using var db = fixture.CreateDb();

        var host = new HostEntity { Hostname = "win-tita-server", IpAddress = "10.0.0.5", OsFamily = "windows" };
        host.Agent.Installed = true;
        db.Hosts.Add(host);
        await db.SaveChangesAsync();

        var now = DateTimeOffset.UtcNow;
        // Default settings: StaleRunTimeoutMinutes=30, SbomScanTimeout=15+4m headroom
        // → cutoff = 30m.
        var staleAdhoc = new UpdateJob
        {
            PipelineId = "adhoc-command", TargetHostId = host.Id, InitiatedBy = "Operator",
            Status = "Running", StartedAt = now.AddMinutes(-60), ActiveStep = "Command Execution"
        };
        var staleCommand = new UpdateJob
        {
            PipelineId = "command", TargetHostId = host.Id, InitiatedBy = "AI Agent via MCP",
            Status = "Running", StartedAt = now.AddMinutes(-45), ActiveStep = "Command Execution"
        };
        var freshAdhoc = new UpdateJob
        {
            PipelineId = "adhoc-command", TargetHostId = host.Id, InitiatedBy = "Operator",
            Status = "Running", StartedAt = now.AddMinutes(-5), ActiveStep = "Command Execution"
        };
        var dagJob = new UpdateJob
        {
            PipelineId = "standard-os-upgrade", TargetHostId = host.Id, InitiatedBy = "Operator",
            Status = "Running", StartedAt = now.AddMinutes(-120)
        };
        db.UpdateJobs.AddRange(staleAdhoc, staleCommand, freshAdhoc, dagJob);
        await db.SaveChangesAsync();

        var (jobsReaped, hostStatusesReaped) =
            await fixture.CreateService().ReapStaleAdhocJobsAndSbomStatusesAsync(db, now);

        Assert.Equal(2, jobsReaped);
        Assert.Equal(0, hostStatusesReaped);

        var stored = await db.UpdateJobs.AsNoTracking().ToListAsync();
        var reapedAdhoc = stored.Single(j => j.Id == staleAdhoc.Id);
        Assert.Equal("Failed", reapedAdhoc.Status);
        Assert.Equal(now, reapedAdhoc.CompletedAt);
        Assert.Contains("orphaned/timed out after 30 minutes", reapedAdhoc.FailureReason, StringComparison.Ordinal);

        var reapedCommand = stored.Single(j => j.Id == staleCommand.Id);
        Assert.Equal("Failed", reapedCommand.Status);
        Assert.NotNull(reapedCommand.CompletedAt);

        // Fresh ad-hoc job and non-adhoc DAG pipeline job are untouched.
        Assert.Equal("Running", stored.Single(j => j.Id == freshAdhoc.Id).Status);
        Assert.Null(stored.Single(j => j.Id == freshAdhoc.Id).CompletedAt);
        Assert.Equal("Running", stored.Single(j => j.Id == dagJob.Id).Status);
        Assert.Null(stored.Single(j => j.Id == dagJob.Id).CompletedAt);
    }

    [Fact]
    public async Task Reaper_Hosts_StuckCollectingReaped_FreshAndTerminalUntouched()
    {
        using var fixture = new ReaperFixture();
        using var db = fixture.CreateDb();

        var now = DateTimeOffset.UtcNow;
        var stuck = new HostEntity { Hostname = "stuck-host", IpAddress = "10.0.0.6", OsFamily = "linux_ubuntu" };
        stuck.Agent.Installed = true;
        stuck.Agent.LastSbomCollectStatus = SbomCollectStatuses.Collecting;
        stuck.Agent.LastSbomCollectAttemptAt = now.AddMinutes(-90);

        var stuckNoAttempt = new HostEntity { Hostname = "stuck-no-attempt", IpAddress = "10.0.0.7", OsFamily = "linux_ubuntu" };
        stuckNoAttempt.Agent.Installed = true;
        stuckNoAttempt.Agent.LastSbomCollectStatus = SbomCollectStatuses.Collecting;
        stuckNoAttempt.Agent.LastSbomCollectAttemptAt = null;

        var fresh = new HostEntity { Hostname = "fresh-host", IpAddress = "10.0.0.8", OsFamily = "linux_ubuntu" };
        fresh.Agent.Installed = true;
        fresh.Agent.LastSbomCollectStatus = SbomCollectStatuses.Collecting;
        fresh.Agent.LastSbomCollectAttemptAt = now.AddMinutes(-5);

        var done = new HostEntity { Hostname = "done-host", IpAddress = "10.0.0.9", OsFamily = "linux_ubuntu" };
        done.Agent.Installed = true;
        done.Agent.LastSbomCollectStatus = SbomCollectStatuses.Succeeded;
        done.Agent.LastSbomCollectAttemptAt = now.AddMinutes(-90);

        db.Hosts.AddRange(stuck, stuckNoAttempt, fresh, done);
        await db.SaveChangesAsync();

        var (jobsReaped, hostStatusesReaped) =
            await fixture.CreateService().ReapStaleAdhocJobsAndSbomStatusesAsync(db, now);

        Assert.Equal(0, jobsReaped);
        Assert.Equal(2, hostStatusesReaped);

        var stored = await db.Hosts.AsNoTracking().ToListAsync();
        var reapedStuck = stored.Single(h => h.Id == stuck.Id);
        Assert.Equal(SbomCollectStatuses.Failed, reapedStuck.Agent.LastSbomCollectStatus);
        Assert.Contains("orphaned/timed out after 30 minutes", reapedStuck.Agent.LastSbomCollectError, StringComparison.Ordinal);
        Assert.Equal(now, reapedStuck.Agent.LastSbomCollectAttemptAt);

        var reapedNoAttempt = stored.Single(h => h.Id == stuckNoAttempt.Id);
        Assert.Equal(SbomCollectStatuses.Failed, reapedNoAttempt.Agent.LastSbomCollectStatus);
        Assert.NotNull(reapedNoAttempt.Agent.LastSbomCollectError);

        // Fresh 'Collecting' host and terminal-state hosts are untouched.
        Assert.Equal(SbomCollectStatuses.Collecting, stored.Single(h => h.Id == fresh.Id).Agent.LastSbomCollectStatus);
        Assert.Null(stored.Single(h => h.Id == fresh.Id).Agent.LastSbomCollectError);
        Assert.Equal(SbomCollectStatuses.Succeeded, stored.Single(h => h.Id == done.Id).Agent.LastSbomCollectStatus);
    }

    [Fact]
    public async Task Reaper_Cutoff_StaysAnchoredToHeartbeatWindow_IgnoringUncappedSbomTimeout()
    {
        // UNCAPPED timeout semantics: SbomScanTimeoutMinutes=120 (or 0 = unlimited)
        // no longer stretches the reaper cutoff. Live collections heartbeat
        // LastSbomCollectAttemptAt every 60s (PR #36) regardless of scan duration,
        // so the cutoff stays anchored to max(5, StaleRunTimeoutMinutes=30) and a
        // genuinely orphaned row (no heartbeat) is reaped even mid-"long" scan.
        using var fixture = new ReaperFixture();
        await fixture.SeedSettingsAsync(new SecurityAuditSettings { SbomScanTimeoutMinutes = 120 });

        using var db = fixture.CreateDb();
        var host = new HostEntity { Hostname = "longscan-host", IpAddress = "10.0.1.1", OsFamily = "linux_ubuntu" };
        host.Agent.Installed = true;
        db.Hosts.Add(host);
        await db.SaveChangesAsync();

        var now = DateTimeOffset.UtcNow;
        var fresh = new UpdateJob
        {
            PipelineId = "adhoc-command", TargetHostId = host.Id, InitiatedBy = "Operator",
            Status = "Running", StartedAt = now.AddMinutes(-5), ActiveStep = "Command Execution"
        };
        var orphaned = new UpdateJob
        {
            PipelineId = "adhoc-command", TargetHostId = host.Id, InitiatedBy = "Operator",
            Status = "Running", StartedAt = now.AddMinutes(-60), ActiveStep = "Command Execution"
        };
        db.UpdateJobs.AddRange(fresh, orphaned);
        await db.SaveChangesAsync();

        var (jobsReaped, _) =
            await fixture.CreateService().ReapStaleAdhocJobsAndSbomStatusesAsync(db, now);

        // Only the 60-minute-old orphan crosses the 30-minute heartbeat cutoff;
        // the 120-minute SBOM timeout no longer expands it.
        Assert.Equal(1, jobsReaped);
        var stored = await db.UpdateJobs.AsNoTracking().ToListAsync();
        Assert.Equal("Running", stored.Single(j => j.Id == fresh.Id).Status);
        Assert.Equal("Failed", stored.Single(j => j.Id == orphaned.Id).Status);
        Assert.Contains("30 minutes", stored.Single(j => j.Id == orphaned.Id).FailureReason, StringComparison.Ordinal);

        // A heartbeat-fresh 'Collecting' host survives even with an uncapped timeout,
        // while a stale-stamped one (dispatcher died with its pod) is reaped.
        var liveHost = new HostEntity { Hostname = "live-host", IpAddress = "10.0.1.5", OsFamily = "linux_ubuntu" };
        liveHost.Agent.Installed = true;
        liveHost.Agent.LastSbomCollectStatus = SbomCollectStatuses.Collecting;
        liveHost.Agent.LastSbomCollectAttemptAt = now.AddMinutes(-1);
        var deadHost = new HostEntity { Hostname = "dead-host", IpAddress = "10.0.1.6", OsFamily = "linux_ubuntu" };
        deadHost.Agent.Installed = true;
        deadHost.Agent.LastSbomCollectStatus = SbomCollectStatuses.Collecting;
        deadHost.Agent.LastSbomCollectAttemptAt = now.AddMinutes(-45);
        db.Hosts.AddRange(liveHost, deadHost);
        await db.SaveChangesAsync();

        var (_, hostStatusesReaped) =
            await fixture.CreateService().ReapStaleAdhocJobsAndSbomStatusesAsync(db, now);

        Assert.Equal(1, hostStatusesReaped);
        var hosts = await db.Hosts.AsNoTracking().ToListAsync();
        Assert.Equal(SbomCollectStatuses.Collecting, hosts.Single(h => h.Id == liveHost.Id).Agent.LastSbomCollectStatus);
        Assert.Equal(SbomCollectStatuses.Failed, hosts.Single(h => h.Id == deadHost.Id).Agent.LastSbomCollectStatus);
    }

    [Fact]
    public async Task Worker_ScheduledTick_ReapsAdhocJobs_EvenWhenScansDisabled()
    {
        // Orphaned ad-hoc SBOM jobs suppress HostOffline push alerts and must
        // converge on every worker tick — even when scheduled security scans
        // are disabled via settings.
        using var fixture = new ReaperFixture();
        await fixture.SeedSettingsAsync(new SecurityAuditSettings { Enabled = false });

        using (var seedScope = fixture.Provider.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var host = new HostEntity { Hostname = "orphan-host", IpAddress = "10.0.1.2", OsFamily = "windows" };
            host.Agent.Installed = true;
            host.Agent.LastSbomCollectStatus = SbomCollectStatuses.Collecting;
            host.Agent.LastSbomCollectAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-120);
            db.Hosts.Add(host);
            db.UpdateJobs.Add(new UpdateJob
            {
                PipelineId = "adhoc-command", TargetHostId = host.Id, InitiatedBy = "Operator",
                Status = "Running", StartedAt = DateTimeOffset.UtcNow.AddMinutes(-120),
                ActiveStep = "Command Execution"
            });
            await db.SaveChangesAsync();
        }

        await fixture.CreateWorker().TryRunScheduledScanAsync(CancellationToken.None);

        using var verifyScope = fixture.Provider.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var job = await verifyDb.UpdateJobs.AsNoTracking().SingleAsync();
        Assert.Equal("Failed", job.Status);
        Assert.NotNull(job.CompletedAt);

        var reapedHost = await verifyDb.Hosts.AsNoTracking().SingleAsync();
        Assert.Equal(SbomCollectStatuses.Failed, reapedHost.Agent.LastSbomCollectStatus);
    }
}