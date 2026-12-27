using System.Net;
using System.Text.RegularExpressions;
using ControlPlane.Api.Features.Adapters.Config;
using ControlPlane.Api.Features.Adapters.Kubernetes;
using ControlPlane.Api.Features.Adapters.OPNsense;
using ControlPlane.Api.Features.Adapters.UniFi;

namespace ControlPlane.Api.Features.Adapters.Cloudflare;

public interface ICloudflareDriftAuditService
{
    Task<CloudflareDriftAuditResultDto> RunDriftAuditAsync(string? zoneId = null, CancellationToken ct = default);
    Task<NetworkOverviewDto> GetNetworkOverviewAsync(CancellationToken ct = default);
}

public class CloudflareDriftAuditService : ICloudflareDriftAuditService
{
    private readonly ICloudflareService _cloudflareService;
    private readonly IAdapterConfigService _adapterConfigService;
    private readonly IOPNsenseClientFactory _opnsenseClientFactory;
    private readonly IKubernetesClientFactory _kubernetesClientFactory;
    private readonly IUniFiClientFactory? _unifiClientFactory;
    private readonly ILogger<CloudflareDriftAuditService> _logger;

    public CloudflareDriftAuditService(
        ICloudflareService cloudflareService,
        IAdapterConfigService adapterConfigService,
        IOPNsenseClientFactory opnsenseClientFactory,
        IKubernetesClientFactory kubernetesClientFactory,
        ILogger<CloudflareDriftAuditService> logger,
        IUniFiClientFactory? unifiClientFactory = null)
    {
        _cloudflareService = cloudflareService;
        _adapterConfigService = adapterConfigService;
        _opnsenseClientFactory = opnsenseClientFactory;
        _kubernetesClientFactory = kubernetesClientFactory;
        _unifiClientFactory = unifiClientFactory;
        _logger = logger;
    }

    public async Task<CloudflareDriftAuditResultDto> RunDriftAuditAsync(string? zoneId = null, CancellationToken ct = default)
    {
        var zones = await _cloudflareService.ListZonesAsync(ct);
        if (!string.IsNullOrWhiteSpace(zoneId))
        {
            zones = zones.Where(z => string.Equals(z.ZoneId, zoneId, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        var cfStatus = zones.Count > 0
            ? new DriftSourceStatusDto(CloudflareSourceStatus.Ok, $"{zones.Count} zone(s) loaded.")
            : new DriftSourceStatusDto(CloudflareSourceStatus.Unavailable, "No Cloudflare zones configured or synced.");

        var zoneRecords = new List<(CloudflareZoneDto Zone, List<CloudflareDnsRecordDto> Records)>();
        foreach (var z in zones)
        {
            var recs = await _cloudflareService.GetDnsRecordsAsync(z.ZoneId, source: "cache", ct: ct);
            zoneRecords.Add((z, recs));
        }

        // OPNsense layer
        string? detectedWanIp = null;
        var wanStatus = new DriftSourceStatusDto(CloudflareSourceStatus.Unavailable, "No OPNsense instance configured.");
        var filterStatus = new DriftSourceStatusDto(CloudflareSourceStatus.Unavailable, "No OPNsense instance configured.");
        var natStatus = new DriftSourceStatusDto(CloudflareSourceStatus.Unavailable, "No OPNsense instance configured.");
        var wgStatus = new DriftSourceStatusDto(CloudflareSourceStatus.Unavailable, "No OPNsense instance configured.");
        var filterRules = new List<OPNsenseFilterRule>();
        var natRules = new List<OPNsenseNatRule>();
        var wgPeers = new List<OPNsenseWireGuardPeer>();

        try
        {
            var opnsenseInstances = await _adapterConfigService.GetOPNsenseInstancesAsync(ct);
            if (opnsenseInstances.Count > 0)
            {
                var (client, cfg, secret) = await _opnsenseClientFactory.ResolveAsync(opnsenseInstances[0].Id, ct);

                try
                {
                    var interfaces = await client.GetInterfacesAsync(cfg.BaseUrl, cfg.ApiKey, secret, cfg.AllowSelfSignedCert, ct);
                    var wanIface = interfaces.FirstOrDefault(i =>
                        string.Equals(i.Name, "wan", StringComparison.OrdinalIgnoreCase) ||
                        (i.Description?.Contains("wan", StringComparison.OrdinalIgnoreCase) ?? false));
                    if (!string.IsNullOrWhiteSpace(wanIface?.IpAddress))
                    {
                        detectedWanIp = wanIface.IpAddress.Split('/')[0].Trim();
                        wanStatus = new DriftSourceStatusDto(CloudflareSourceStatus.Ok, $"Detected WAN IP {detectedWanIp}.");
                    }
                    else
                    {
                        wanStatus = new DriftSourceStatusDto(CloudflareSourceStatus.Unavailable, "WAN interface IP not reported.");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    wanStatus = new DriftSourceStatusDto(CloudflareSourceStatus.Unavailable, ex.Message);
                }

                var filterRes = await client.GetFilterRulesAsync(cfg.BaseUrl, cfg.ApiKey, secret, cfg.AllowSelfSignedCert, ct);
                filterStatus = new DriftSourceStatusDto(filterRes.SourceStatus, filterRes.Message);
                filterRules = filterRes.Items;

                var natRes = await client.GetNatPortForwardsAsync(cfg.BaseUrl, cfg.ApiKey, secret, cfg.AllowSelfSignedCert, ct);
                natStatus = new DriftSourceStatusDto(natRes.SourceStatus, natRes.Message);
                natRules = natRes.Items;

                var wgRes = await client.GetWireGuardStatusAsync(cfg.BaseUrl, cfg.ApiKey, secret, cfg.AllowSelfSignedCert, ct);
                wgStatus = new DriftSourceStatusDto(wgRes.SourceStatus, wgRes.Message);
                wgPeers = wgRes.Items;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "OPNsense drift layer fetch failed.");
        }

        // Kubernetes layer (correlate across ALL configured clusters)
        var allIngresses = new List<K8sIngressSummaryDto>();
        DriftSourceStatusDto k8sStatus;
        try
        {
            var clusters = await _adapterConfigService.GetKubernetesClustersAsync(ct);
            if (clusters.Count == 0)
            {
                k8sStatus = new DriftSourceStatusDto(CloudflareSourceStatus.Unavailable, "No Kubernetes clusters configured.");
            }
            else
            {
                var okCount = 0;
                var errMsgs = new List<string>();
                foreach (var c in clusters)
                {
                    try
                    {
                        var adapter = await _kubernetesClientFactory.CreateAdapterAsync(c.Id, ct);
                        var ings = await adapter.ListIngressesAsync(null, ct);
                        allIngresses.AddRange(ings);
                        okCount++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        errMsgs.Add($"{c.Name}: {ex.Message}");
                    }
                }

                k8sStatus = okCount > 0
                    ? new DriftSourceStatusDto(CloudflareSourceStatus.Ok, $"{allIngresses.Count} ingress(es) across {okCount}/{clusters.Count} cluster(s).")
                    : new DriftSourceStatusDto(CloudflareSourceStatus.Unavailable, string.Join("; ", errMsgs));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            k8sStatus = new DriftSourceStatusDto(CloudflareSourceStatus.Unavailable, ex.Message);
        }

        var statuses = new DriftSourceStatusesDto(cfStatus, wanStatus, filterStatus, natStatus, wgStatus, k8sStatus);
        var findings = EvaluateDrift(zoneRecords, detectedWanIp, filterRules, natRules, wgPeers, allIngresses, statuses);

        return new CloudflareDriftAuditResultDto(DateTimeOffset.UtcNow, detectedWanIp, statuses, findings);
    }

    public async Task<NetworkOverviewDto> GetNetworkOverviewAsync(CancellationToken ct = default)
    {
        var zones = await _cloudflareService.ListZonesAsync(ct);
        var audit = await RunDriftAuditAsync(null, ct);

        var totalRecords = zones.Sum(z => z.RecordCount ?? 0);
        var totalProxied = zones.Sum(z => z.ProxiedCount ?? 0);
        var cfCard = new NetworkOverviewLayerCardDto(
            Layer: "Cloudflare Edge",
            Status: zones.Count > 0 ? CloudflareSourceStatus.Ok : CloudflareSourceStatus.Unavailable,
            Headline: zones.Count > 0 ? $"{zones.Count} Zone(s) · {totalRecords} DNS Records" : "Not configured",
            Metrics: new Dictionary<string, string>
            {
                ["Zones"] = zones.Count.ToString(),
                ["Proxied"] = totalProxied.ToString(),
                ["DNS-only"] = Math.Max(0, totalRecords - totalProxied).ToString(),
                ["Drift Findings"] = audit.Findings.Count.ToString()
            });

        var opnCount = (await _adapterConfigService.GetOPNsenseInstancesAsync(ct)).Count;
        var opnCard = new NetworkOverviewLayerCardDto(
            Layer: "OPNsense Firewall",
            Status: opnCount > 0 ? audit.SourceStatuses.OpnsenseWan.Status : CloudflareSourceStatus.Unavailable,
            Headline: opnCount > 0 ? (audit.DetectedWanIp != null ? $"WAN {audit.DetectedWanIp}" : "Firewall connected") : "Not configured",
            Metrics: new Dictionary<string, string>
            {
                ["Instances"] = opnCount.ToString(),
                ["Filter Rules"] = audit.SourceStatuses.OpnsenseFilterRules.Status,
                ["NAT / DNAT"] = audit.SourceStatuses.OpnsenseNat.Status,
                ["WireGuard"] = audit.SourceStatuses.OpnsenseWireGuard.Status
            });

        var unifiInstances = await _adapterConfigService.GetUniFiInstancesAsync(ct);
        var k8sClusters = await _adapterConfigService.GetKubernetesClustersAsync(ct);
        int unifiDevices = 0;
        if (_unifiClientFactory != null && unifiInstances.Count > 0)
        {
            try
            {
                var (uClient, uCfg, uPass, uKey) = await _unifiClientFactory.ResolveAsync(unifiInstances[0].Id, ct);
                var devs = await uClient.GetDevicesAsync(uCfg.ControllerUrl, uCfg.Username, uPass, uCfg.Site, uKey, ct);
                unifiDevices = devs.Count;
            }
            catch { /* best effort for overview card */ }
        }

        var clusterCard = new NetworkOverviewLayerCardDto(
            Layer: "UniFi & Kubernetes",
            Status: (unifiInstances.Count > 0 || k8sClusters.Count > 0) ? CloudflareSourceStatus.Ok : CloudflareSourceStatus.Unavailable,
            Headline: $"{k8sClusters.Count} K8s Cluster(s) · {unifiInstances.Count} UniFi Controller(s)",
            Metrics: new Dictionary<string, string>
            {
                ["K8s Clusters"] = k8sClusters.Count.ToString(),
                ["Ingresses"] = audit.SourceStatuses.Kubernetes.Status,
                ["UniFi Controllers"] = unifiInstances.Count.ToString(),
                ["UniFi Devices"] = unifiDevices.ToString()
            });

        return new NetworkOverviewDto(cfCard, opnCard, clusterCard, audit);
    }

    public static List<DriftFindingDto> EvaluateDrift(
        List<(CloudflareZoneDto Zone, List<CloudflareDnsRecordDto> Records)> zoneRecords,
        string? detectedWanIp,
        List<OPNsenseFilterRule> filterRules,
        List<OPNsenseNatRule> natRules,
        List<OPNsenseWireGuardPeer> wgPeers,
        List<K8sIngressSummaryDto> ingresses,
        DriftSourceStatusesDto statuses)
    {
        var findings = new List<DriftFindingDto>();
        var ingressHosts = ingresses
            .SelectMany(i => i.Hosts ?? [])
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();

        // Cross-zone name lookup so CNAME chains can be resolved across all loaded zones.
        // Only address/alias records participate in resolution — coexisting TXT/MX/NS/CAA records
        // at a target name must never shadow or break chain walking.
        var recordsByName = new Dictionary<string, List<CloudflareDnsRecordDto>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, records) in zoneRecords)
        {
            foreach (var r in records)
            {
                var recType = r.Type.Trim().ToUpperInvariant();
                if (recType is not ("A" or "AAAA" or "CNAME"))
                {
                    continue;
                }

                var key = NormalizeHostName(r.Name);
                if (key.Length == 0)
                {
                    continue;
                }

                if (!recordsByName.TryGetValue(key, out var bucket))
                {
                    bucket = [];
                    recordsByName[key] = bucket;
                }

                bucket.Add(r);
            }
        }

        foreach (var (zone, records) in zoneRecords)
        {
            var expectedIps = zone.ExpectedTargetIps.Count > 0
                ? new HashSet<string>(zone.ExpectedTargetIps, StringComparer.OrdinalIgnoreCase)
                : (!string.IsNullOrWhiteSpace(detectedWanIp) && statuses.OpnsenseWan.Status == CloudflareSourceStatus.Ok
                    ? new HashSet<string>([detectedWanIp], StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            foreach (var rec in records)
            {
                var type = rec.Type.ToUpperInvariant();
                if (type is not ("A" or "AAAA" or "CNAME"))
                {
                    continue;
                }

                var host = rec.Name.Trim().ToLowerInvariant();
                zone.ExpectedExposureOverrides.TryGetValue(host, out var exposureOverride);

                // Records triaged as external third-party or intentionally ignored are excluded from all drift checks.
                if (exposureOverride is "ignored" or "external")
                {
                    continue;
                }

                var (terminals, isExternal) = ResolveTerminalRecords(rec, recordsByName);
                var matchesIngress = MatchesAnyHostPattern(host, ingressHosts);
                var matchesWgHint = IsVpnOrUdpHostname(host) ||
                    wgPeers.Any(p => !string.IsNullOrWhiteSpace(p.Endpoint) && p.Endpoint.Contains(host, StringComparison.OrdinalIgnoreCase));

                // 1. Proxy warning (UDP/VPN hostnames proxied via Cloudflare HTTP edge)
                if (rec.Proxied && (exposureOverride == "public_dns_only_vpn" || (!isExternal && matchesWgHint)))
                {
                    findings.Add(new DriftFindingDto(
                        Id: $"proxy:{zone.ZoneId}:{rec.Id}",
                        ZoneId: zone.ZoneId,
                        ZoneName: zone.Name,
                        Category: "proxy_warning",
                        Severity: "critical",
                        Hostname: rec.Name,
                        RecordType: type,
                        CurrentTarget: rec.Content,
                        ExpectedTarget: "DNS-only (grey cloud)",
                        Proxied: true,
                        Evidence: exposureOverride == "public_dns_only_vpn"
                            ? "Marked as public_dns_only_vpn but currently orange-cloud Proxied."
                            : "Hostname resembles a VPN/WireGuard UDP endpoint but is orange-cloud Proxied (Cloudflare proxy drops non-HTTP UDP).",
                        Recommendation: "Switch proxy state to DNS-only (grey cloud) so direct UDP/VPN traffic reaches OPNsense."));
                }

                // 2. Target mismatch for A records against configured override or detected OPNsense WAN IP.
                // Emitted on the A record itself only — CNAME aliases pointing at it are not duplicated.
                if (type == "A" && expectedIps.Count > 0 && IPAddress.TryParse(rec.Content, out var ipAddr)
                    && !IsPrivateIp(ipAddr) && !IsOriginlessPlaceholder(ipAddr, rec.Proxied) && !expectedIps.Contains(rec.Content))
                {
                    // Skip intentionally external records marked public_proxied unless mismatched against zone override
                    if (exposureOverride != "public_proxied" || zone.ExpectedTargetIps.Count > 0)
                    {
                        findings.Add(new DriftFindingDto(
                            Id: $"target:{zone.ZoneId}:{rec.Id}",
                            ZoneId: zone.ZoneId,
                            ZoneName: zone.Name,
                            Category: "target_mismatch",
                            Severity: "warning",
                            Hostname: rec.Name,
                            RecordType: type,
                            CurrentTarget: rec.Content,
                            ExpectedTarget: string.Join(", ", expectedIps),
                            Proxied: rec.Proxied,
                            Evidence: zone.ExpectedTargetIps.Count > 0
                                ? "Record IP does not match zone expected target IP override."
                                : "Record IP does not match detected OPNsense WAN IP.",
                            Recommendation: "Update DNS target or add the intended IP to zone expected target overrides."));
                    }
                }

                // 3. Unexpected public exposure — internal_only records that are proxied, Ingress-bound,
                // CNAME'd to an external target, or resolving (via CNAME chain) to any public IP.
                // Round-robin target sets are checked exhaustively so a private first record can never
                // mask a publicly routed sibling.
                if (exposureOverride == "internal_only" &&
                    (rec.Proxied || matchesIngress || isExternal ||
                     terminals.Any(t => IPAddress.TryParse(t.Content, out var parsedPub) && !IsPrivateIp(parsedPub) && !IsOriginlessPlaceholder(parsedPub, t.Proxied))))
                {
                    findings.Add(new DriftFindingDto(
                        Id: $"exposure:{zone.ZoneId}:{rec.Id}",
                        ZoneId: zone.ZoneId,
                        ZoneName: zone.Name,
                        Category: "unexpected_exposure",
                        Severity: "critical",
                        Hostname: rec.Name,
                        RecordType: type,
                        CurrentTarget: rec.Content,
                        ExpectedTarget: "internal_only",
                        Proxied: rec.Proxied,
                        Evidence: "Hostname is tagged internal_only yet is publicly routed, proxied, externally CNAME'd, or bound to a Kubernetes Ingress.",
                        Recommendation: "Remove public DNS/Ingress route or update expectedExposure tag."));
                }
            }
        }

        return findings
            .OrderBy(f => f.Severity switch { "critical" => 0, "warning" => 1, _ => 2 })
            .ThenBy(f => f.Hostname, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Follows CNAME chains (across all loaded zones) to the terminal records, guarding against cycles
    /// and bounding chain depth. The lookup must contain only A/AAAA/CNAME records. Returns every
    /// terminal record — all A/AAAA records when the final hop is a round-robin set — and whether
    /// resolution left the managed zones (no in-zone address record was reached and a CNAME pointed
    /// at an external third-party target).
    /// </summary>
    public static (List<CloudflareDnsRecordDto> Terminals, bool IsExternal) ResolveTerminalRecords(
        CloudflareDnsRecordDto start,
        IReadOnlyDictionary<string, List<CloudflareDnsRecordDto>> byName)
    {
        var current = new List<CloudflareDnsRecordDto> { start };
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { NormalizeHostName(start.Name) };
        var depth = 0;
        var leftZones = false;

        while (depth < 8 && current.Any(r => string.Equals(r.Type, "CNAME", StringComparison.OrdinalIgnoreCase)))
        {
            var next = new List<CloudflareDnsRecordDto>();
            foreach (var rec in current)
            {
                if (!string.Equals(rec.Type, "CNAME", StringComparison.OrdinalIgnoreCase))
                {
                    next.Add(rec);
                    continue;
                }

                var target = NormalizeHostName(rec.Content);
                if (target.Length == 0 || !visited.Add(target))
                {
                    // Empty target or CNAME loop — stop here without classifying as external.
                    next.Add(rec);
                    continue;
                }

                if (byName.TryGetValue(target, out var targets) && targets.Count > 0)
                {
                    next.AddRange(targets);
                }
                else
                {
                    // Target is not managed by any loaded zone — this branch left the zones.
                    leftZones = true;
                    next.Add(rec);
                }
            }

            current = next;
            depth++;
        }

        var reachedInZoneAddress = current.Any(r => !string.Equals(r.Type, "CNAME", StringComparison.OrdinalIgnoreCase));
        return (current, IsExternal: leftZones && !reachedInZoneAddress);
    }

    /// <summary>
    /// Cloudflare's documented originless dummy origin IPs used by Redirect Rules, Page Rules, and
    /// Workers when a proxied record has no real origin. Only recognized while the record is proxied.
    /// </summary>
    public static bool IsOriginlessPlaceholder(IPAddress ip, bool proxied)
    {
        if (!proxied)
        {
            return false;
        }

        return ip.Equals(IPOriginlessPlaceholderV4) || ip.Equals(IPOriginlessPlaceholderV6);
    }

    private static readonly IPAddress IPOriginlessPlaceholderV4 = IPAddress.Parse("192.0.2.1");
    private static readonly IPAddress IPOriginlessPlaceholderV6 = IPAddress.Parse("100::");

    private static string NormalizeHostName(string name) => name.Trim().TrimEnd('.');

    public static bool MatchesAnyHostPattern(string hostname, IEnumerable<string> patterns)
    {
        var lower = hostname.Trim().ToLowerInvariant();
        foreach (var pat in patterns)
        {
            var p = pat.Trim().ToLowerInvariant();
            if (string.Equals(lower, p, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (p.StartsWith("*.", StringComparison.Ordinal))
            {
                var suffix = p[1..]; // ".example.com"
                if (lower.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && lower.Length > suffix.Length)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool IsVpnOrUdpHostname(string host) =>
        Regex.IsMatch(host, @"(^|[.\-])(vpn|wg|wireguard|udp)([.\-]|$)", RegexOptions.IgnoreCase);

    private static bool IsPrivateIp(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        if (bytes.Length != 4) return false;
        return bytes[0] == 10 ||
               (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
               (bytes[0] == 192 && bytes[1] == 168) ||
               bytes[0] == 127;
    }
}
