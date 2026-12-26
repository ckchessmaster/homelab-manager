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

    [Fact]
    public void EvaluateDrift_FlagsProxiedVpnHostname_AsCriticalProxyWarning()
    {
        var records = new List<CloudflareDnsRecordDto>
        {
            new("r1", "vpn.example.com", "A", "203.0.113.10", 1, true, true, null, null, null)
        };
        var statuses = new DriftSourceStatusesDto(
            new("ok"), new("ok"), new("ok"), new("unsupported"), new("ok"), new("ok"));

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(MakeZone(), records)], "203.0.113.10", [], [], [], [], statuses);

        Assert.Contains(findings, f => f.Category == "proxy_warning" && f.Severity == "critical" && f.Hostname == "vpn.example.com");
    }

    [Fact]
    public void EvaluateDrift_FlagsTargetMismatchAgainstWanIpOrOverride()
    {
        var records = new List<CloudflareDnsRecordDto>
        {
            new("r1", "app.example.com", "A", "198.51.100.5", 1, true, true, null, null, null)
        };
        var statuses = new DriftSourceStatusesDto(
            new("ok"), new("ok"), new("ok"), new("ok"), new("ok"), new("ok"));

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(MakeZone(expectedIps: ["203.0.113.10"]), records)],
            "203.0.113.10", [], [], [],
            [new K8sIngressSummaryDto("app", "default", "nginx", ["app.example.com"], [], [], new(), null)],
            statuses);

        Assert.Contains(findings, f => f.Category == "target_mismatch" && f.ExpectedTarget == "203.0.113.10");
    }

    [Fact]
    public void EvaluateDrift_SuppressesOrphanedDns_WhenKubernetesUnavailable()
    {
        var records = new List<CloudflareDnsRecordDto>
        {
            new("r1", "ghost.example.com", "A", "203.0.113.10", 1, false, true, null, null, null)
        };
        var statuses = new DriftSourceStatusesDto(
            new("ok"), new("ok"), new("ok"), new("ok"), new("ok"), new("unavailable", "k8s down"));

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(MakeZone(), records)], "203.0.113.10", [], [], [], [], statuses);

        Assert.DoesNotContain(findings, f => f.Category == "orphaned_dns");
    }

    [Fact]
    public void EvaluateDrift_MatchesWildcardIngressHost_AndFlagsInternalOnlyExposure()
    {
        var records = new List<CloudflareDnsRecordDto>
        {
            new("r1", "dash.example.com", "A", "203.0.113.10", 1, true, true, null, null, null),
            new("r2", "secret.example.com", "A", "203.0.113.10", 1, true, true, null, null, null)
        };
        var zone = MakeZone(overrides: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["secret.example.com"] = "internal_only"
        });
        var statuses = new DriftSourceStatusesDto(
            new("ok"), new("ok"), new("ok"), new("ok"), new("ok"), new("ok"));
        var ingresses = new List<K8sIngressSummaryDto>
        {
            new("wild", "ingress", "traefik", ["*.example.com"], [], [], new(), null)
        };

        var findings = CloudflareDriftAuditService.EvaluateDrift(
            [(zone, records)], "203.0.113.10", [], [], [], ingresses, statuses);

        Assert.DoesNotContain(findings, f => f.Hostname == "dash.example.com" && f.Category == "orphaned_dns");
        Assert.Contains(findings, f => f.Hostname == "secret.example.com" && f.Category == "unexpected_exposure" && f.Severity == "critical");
    }
}
