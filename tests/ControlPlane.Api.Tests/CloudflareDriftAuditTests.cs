using System.Net;
using ControlPlane.Api.Features.Adapters.Cloudflare;
using ControlPlane.Api.Features.Adapters.Kubernetes;
using ControlPlane.Api.Features.Adapters.OPNsense;
using Xunit;

namespace ControlPlane.Api.Tests;

public class CloudflareDriftAuditTests
{
    private static CloudflareZoneDto MakeZone(
        List<string>? expectedIps = null,
        Dictionary<string, string>? overrides = null) => new(
        Id: Guid.NewGuid(),
        ZoneId: "z1",
        Name: "example.com",
        Status: "active",
        PlanName: "Free",
        Enabled: true,
        ExpectedTargetIps: expectedIps ?? [],
        ExpectedExposureOverrides: overrides ?? new(StringComparer.OrdinalIgnoreCase),
        SslMode: "strict",
        CertExpiresAt: null,
        EdgeMetrics: null,
        LastSyncedAt: DateTimeOffset.UtcNow,
        LastSyncError: null,
        RecordCount: 0,
        ProxiedCount: 0);

    private static CloudflareDnsRecordDto Rec(string id, string name, string type, string content, bool proxied = false) =>
        new(id, name, type, content, 1, proxied, true, null, null, null);

    private static DriftSourceStatusesDto AllSourcesOk() => new(
        new("ok"), new("ok"), new("ok"), new("ok"), new("ok"), new("ok"));

    [Fact]
    public void EvaluateDrift_FlagsProxiedVpnHostname_AsCriticalProxyWarning()
    {
        var records = new List<CloudflareDnsRecordDto>
        {
            Rec("r1", "vpn.example.com", "A", "203.0.113.10", proxied: true)
        };

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(MakeZone(), records)], "203.0.113.10", [], [], [], [], AllSourcesOk());

        Assert.Contains(findings, f => f.Category == "proxy_warning" && f.Severity == "critical" && f.Hostname == "vpn.example.com");
    }

    [Fact]
    public void EvaluateDrift_FlagsProxiedRecordTaggedPublicDnsOnlyVpn_AsProxyWarning()
    {
        var records = new List<CloudflareDnsRecordDto>
        {
            Rec("r1", "app.example.com", "A", "203.0.113.10", proxied: true)
        };
        var zone = MakeZone(overrides: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["app.example.com"] = "public_dns_only_vpn"
        });

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(zone, records)], "203.0.113.10", [], [], [], [], AllSourcesOk());

        Assert.Contains(findings, f => f.Category == "proxy_warning" && f.Hostname == "app.example.com");
        Assert.DoesNotContain(findings, f => f.Category == "target_mismatch");
    }

    [Fact]
    public void EvaluateDrift_FlagsTargetMismatchAgainstWanIpOrOverride()
    {
        var records = new List<CloudflareDnsRecordDto>
        {
            Rec("r1", "app.example.com", "A", "198.51.100.5", proxied: true)
        };

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(MakeZone(expectedIps: ["203.0.113.10"]), records)],
            "203.0.113.10", [], [], [],
            [new K8sIngressSummaryDto("app", "default", "nginx", ["app.example.com"], [], [], new(), null)],
            AllSourcesOk());

        Assert.Contains(findings, f => f.Category == "target_mismatch" && f.ExpectedTarget == "203.0.113.10");
    }

    [Fact]
    public void EvaluateDrift_NeverEmitsOrphanedDns_EvenWhenKubernetesOkAndNoIngressMatches()
    {
        var records = new List<CloudflareDnsRecordDto>
        {
            Rec("r1", "ghost.example.com", "A", "203.0.113.10"),
            Rec("r2", "mystery.example.com", "CNAME", "some.external.service.net")
        };

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(MakeZone(), records)], "203.0.113.10", [], [], [], [], AllSourcesOk());

        Assert.DoesNotContain(findings, f => f.Category == "orphaned_dns");
        Assert.Empty(findings);
    }

    [Fact]
    public void EvaluateDrift_MatchesWildcardIngressHost_AndFlagsInternalOnlyExposure()
    {
        var records = new List<CloudflareDnsRecordDto>
        {
            Rec("r1", "dash.example.com", "A", "203.0.113.10", proxied: true),
            Rec("r2", "secret.example.com", "A", "203.0.113.10", proxied: true)
        };
        var zone = MakeZone(overrides: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["secret.example.com"] = "internal_only"
        });
        var ingresses = new List<K8sIngressSummaryDto>
        {
            new("wild", "ingress", "traefik", ["*.example.com"], [], [], new(), null)
        };

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(zone, records)], "203.0.113.10", [], [], [], ingresses, AllSourcesOk());

        Assert.DoesNotContain(findings, f => f.Hostname == "dash.example.com");
        Assert.Contains(findings, f => f.Hostname == "secret.example.com" && f.Category == "unexpected_exposure" && f.Severity == "critical");
    }

    [Fact]
    public void EvaluateDrift_FlagsInternalOnly_CnameChainResolvingToPublicARecord()
    {
        var records = new List<CloudflareDnsRecordDto>
        {
            Rec("r1", "public-home.example.com", "A", "203.0.113.10"),
            Rec("r2", "leak.example.com", "CNAME", "public-home.example.com"),
            Rec("r3", "leak-external.example.com", "CNAME", "outside.anything.net")
        };
        var zone = MakeZone(overrides: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["leak.example.com"] = "internal_only",
            ["leak-external.example.com"] = "internal_only"
        });

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(zone, records)], "203.0.113.10", [], [], [], [], AllSourcesOk());

        Assert.Contains(findings, f => f.Hostname == "leak.example.com" && f.Category == "unexpected_exposure");
        Assert.Contains(findings, f => f.Hostname == "leak-external.example.com" && f.Category == "unexpected_exposure");
        Assert.DoesNotContain(findings, f => f.Hostname == "public-home.example.com");
    }

    [Fact]
    public void EvaluateDrift_ProxiedOriginlessPlaceholderARecord_IsNotFlagged()
    {
        // Cloudflare Redirect Rules / Workers use dummy origin 192.0.2.1 on proxied records.
        var records = new List<CloudflareDnsRecordDto>
        {
            Rec("r1", "example.com", "A", "192.0.2.1", proxied: true)
        };

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(MakeZone(expectedIps: ["203.0.113.10"]), records)], "203.0.113.10", [], [], [], [], AllSourcesOk());

        Assert.DoesNotContain(findings, f => f.Category == "target_mismatch");
        Assert.Empty(findings);
    }

    [Fact]
    public void EvaluateDrift_UnproxiedOriginlessPlaceholderARecord_IsFlagged()
    {
        // 192.0.2.1 is only a valid originless placeholder while the record is proxied.
        var records = new List<CloudflareDnsRecordDto>
        {
            Rec("r1", "example.com", "A", "192.0.2.1", proxied: false)
        };

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(MakeZone(expectedIps: ["203.0.113.10"]), records)], "203.0.113.10", [], [], [], [], AllSourcesOk());

        Assert.Contains(findings, f => f.Category == "target_mismatch" && f.Hostname == "example.com");
    }

    [Fact]
    public void IsOriginlessPlaceholder_OnlyMatchesDummyIps_WhenProxied()
    {
        Assert.True(CloudflareDriftAuditService.IsOriginlessPlaceholder(IPAddress.Parse("192.0.2.1"), proxied: true));
        Assert.True(CloudflareDriftAuditService.IsOriginlessPlaceholder(IPAddress.Parse("100::"), proxied: true));
        Assert.False(CloudflareDriftAuditService.IsOriginlessPlaceholder(IPAddress.Parse("192.0.2.1"), proxied: false));
        Assert.False(CloudflareDriftAuditService.IsOriginlessPlaceholder(IPAddress.Parse("100::"), proxied: false));
        // Other RFC 5737 / RFC 2544 ranges remain valid public test addresses.
        Assert.False(CloudflareDriftAuditService.IsOriginlessPlaceholder(IPAddress.Parse("203.0.113.10"), proxied: true));
        Assert.False(CloudflareDriftAuditService.IsOriginlessPlaceholder(IPAddress.Parse("198.51.100.5"), proxied: true));
    }

    [Fact]
    public void EvaluateDrift_ExternalSaasAndVerificationCnames_ProduceZeroFindings()
    {
        var records = new List<CloudflareDnsRecordDto>
        {
            Rec("r1", "verify.example.com", "CNAME", "verify.bing.com."),
            Rec("r2", "rsend.example.com", "CNAME", "send.forge.rmta.net"),
            Rec("r3", "www.example.com", "CNAME", "lamb-on-site-solutions.odoo.com"),
            Rec("r4", "*.example.com", "CNAME", "home.example.com")
        };

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(MakeZone(expectedIps: ["203.0.113.10"]), records)], "203.0.113.10", [], [], [], [], AllSourcesOk());

        Assert.Empty(findings);
    }

    [Fact]
    public void EvaluateDrift_CnameChainToValidWanARecord_ProducesZeroFindings()
    {
        var records = new List<CloudflareDnsRecordDto>
        {
            Rec("r1", "home.example.com", "A", "203.0.113.10"),
            Rec("r2", "ha.example.com", "CNAME", "home.example.com"),
            Rec("r3", "mc.example.com", "CNAME", "home.example.com."),
            Rec("r4", "books.example.com", "CNAME", "ha.example.com")
        };

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(MakeZone(), records)], "203.0.113.10", [], [], [], [], AllSourcesOk());

        Assert.Empty(findings);
    }

    [Fact]
    public void EvaluateDrift_CnameLoop_TerminatesCleanly()
    {
        var records = new List<CloudflareDnsRecordDto>
        {
            Rec("r1", "a.example.com", "CNAME", "b.example.com"),
            Rec("r2", "b.example.com", "CNAME", "a.example.com")
        };

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(MakeZone(), records)], "203.0.113.10", [], [], [], [], AllSourcesOk());

        Assert.Empty(findings);
    }

    [Fact]
    public void EvaluateDrift_ExternalAndIgnoredOverrides_SuppressAllFindings()
    {
        var records = new List<CloudflareDnsRecordDto>
        {
            // Would normally fire proxy_warning (vpn hostname + proxied) AND target_mismatch (198.51.100.7).
            Rec("r1", "vpn.example.com", "A", "198.51.100.7", proxied: true),
            // Would normally fire target_mismatch (198.51.100.8).
            Rec("r2", "old.example.com", "A", "198.51.100.8", proxied: true)
        };
        var zone = MakeZone(expectedIps: ["203.0.113.10"], overrides: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["vpn.example.com"] = "external",
            ["old.example.com"] = "ignored"
        });

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(zone, records)], "203.0.113.10", [], [], [], [], AllSourcesOk());

        Assert.Empty(findings);
    }

    [Fact]
    public void EvaluateDrift_TargetMismatchNotDuplicatedOntoCnameAliases()
    {
        // Stale home A record + aliases pointing at it: only the A record yields a finding.
        var records = new List<CloudflareDnsRecordDto>
        {
            Rec("r1", "home.example.com", "A", "198.51.100.99"),
            Rec("r2", "ha.example.com", "CNAME", "home.example.com"),
            Rec("r3", "mc.example.com", "CNAME", "home.example.com")
        };

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(MakeZone(expectedIps: ["203.0.113.10"]), records)], "203.0.113.10", [], [], [], [], AllSourcesOk());

        Assert.Single(findings);
        Assert.Equal("target_mismatch", findings[0].Category);
        Assert.Equal("home.example.com", findings[0].Hostname);
    }

    [Fact]
    public void CloudflareConstants_ExposureModes_IncludeExternalAndIgnored()
    {
        Assert.Contains("external", CloudflareConstants.ExposureModes);
        Assert.Contains("ignored", CloudflareConstants.ExposureModes);
        Assert.Contains("internal_only", CloudflareConstants.ExposureModes);
        Assert.Contains("public_proxied", CloudflareConstants.ExposureModes);
        Assert.Contains("public_dns_only_vpn", CloudflareConstants.ExposureModes);
    }

    [Fact]
    public void ResolveTerminalRecords_FollowsChainAcrossZones_AndDetectsExternalTargets()
    {
        var byName = new Dictionary<string, List<CloudflareDnsRecordDto>>(StringComparer.OrdinalIgnoreCase)
        {
            ["a.example.com"] = [Rec("r1", "a.example.com", "CNAME", "b.example.com")],
            ["b.example.com"] = [Rec("r2", "b.example.com", "CNAME", "c.example.com.")],
            ["c.example.com"] = [Rec("r3", "c.example.com", "A", "203.0.113.10")]
        };

        var (terminals, isExternal) = CloudflareDriftAuditService.ResolveTerminalRecords(byName["a.example.com"][0], byName);

        var terminal = Assert.Single(terminals);
        Assert.Equal("c.example.com", terminal.Name);
        Assert.Equal("A", terminal.Type);
        Assert.False(isExternal);

        var (externalTerminals, externalFlag) = CloudflareDriftAuditService.ResolveTerminalRecords(
            Rec("r4", "verify.example.com", "CNAME", "verify.bing.com"), byName);

        Assert.Equal("verify.example.com", Assert.Single(externalTerminals).Name);
        Assert.True(externalFlag);
    }

    [Fact]
    public void ResolveTerminalRecords_RoundRobinTarget_ReturnsAllAddressTerminals()
    {
        var byName = new Dictionary<string, List<CloudflareDnsRecordDto>>(StringComparer.OrdinalIgnoreCase)
        {
            ["rr.example.com"] =
            [
                Rec("r1", "rr.example.com", "A", "192.168.50.20"),
                Rec("r2", "rr.example.com", "AAAA", "fd00::20"),
                Rec("r3", "rr.example.com", "A", "203.0.113.10")
            ]
        };

        var (terminals, isExternal) = CloudflareDriftAuditService.ResolveTerminalRecords(
            Rec("r4", "alias.example.com", "CNAME", "rr.example.com"), byName);

        Assert.Equal(3, terminals.Count);
        Assert.False(isExternal);
    }

    [Fact]
    public void EvaluateDrift_CoexistingTxtMxRecordsAtCnameTarget_DontSuppressInternalOnlyExposure()
    {
        // MX/TXT/CAA listed BEFORE the A record: an unfiltered name index would resolve the chain
        // to the first non-address record and silently drop the exposure finding.
        var records = new List<CloudflareDnsRecordDto>
        {
            new("r-mx", "home.example.com", "MX", "10 mail.example.com", 1, false, false, 10, null, null),
            new("r-txt", "home.example.com", "TXT", "v=spf1 -all", 1, false, false, null, null, null),
            new("r-caa", "home.example.com", "CAA", "0 issue \"letsencrypt.org\"", 1, false, false, null, null, null),
            Rec("r-a", "home.example.com", "A", "203.0.113.10"),
            Rec("r-cname", "ha.example.com", "CNAME", "home.example.com")
        };
        var zone = MakeZone(overrides: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ha.example.com"] = "internal_only"
        });

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(zone, records)], "203.0.113.10", [], [], [], [], AllSourcesOk());

        var finding = Assert.Single(findings);
        Assert.Equal("ha.example.com", finding.Hostname);
        Assert.Equal("unexpected_exposure", finding.Category);
    }

    [Fact]
    public void EvaluateDrift_RoundRobinCnameTarget_FlagsExposureWhenAnyTerminalIsPublic()
    {
        // Private address first, public second: checking only the first terminal record would
        // produce a false negative on the internal_only alias.
        var records = new List<CloudflareDnsRecordDto>
        {
            Rec("r1", "multi.example.com", "A", "192.168.50.20"),
            Rec("r2", "multi.example.com", "A", "203.0.113.10"),
            Rec("r3", "leak.example.com", "CNAME", "multi.example.com")
        };
        var zone = MakeZone(overrides: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["leak.example.com"] = "internal_only"
        });

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(zone, records)], "203.0.113.10", [], [], [], [], AllSourcesOk());

        Assert.Contains(findings, f => f.Hostname == "leak.example.com" && f.Category == "unexpected_exposure");
    }

    [Fact]
    public void EvaluateDrift_RoundRobinCnameTargetAllPrivate_DoesNotFlagExposure()
    {
        var records = new List<CloudflareDnsRecordDto>
        {
            Rec("r1", "multi.example.com", "A", "192.168.50.20"),
            Rec("r2", "multi.example.com", "A", "192.168.50.21"),
            Rec("r3", "leak.example.com", "CNAME", "multi.example.com")
        };
        var zone = MakeZone(overrides: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["leak.example.com"] = "internal_only"
        });

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(zone, records)], "203.0.113.10", [], [], [], [], AllSourcesOk());

        Assert.DoesNotContain(findings, f => f.Category == "unexpected_exposure");
    }
}