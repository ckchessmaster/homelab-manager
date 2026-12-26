using ControlPlane.Api.Features.Adapters.Config;

namespace ControlPlane.Api.Features.Adapters.OPNsense;

public interface IOPNsenseClient
{
    Task<OPNsenseTestResultDto> TestConnectionAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default);
    Task<OPNsenseTelemetryResponse> GetTelemetryAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default);
    Task<List<OPNsenseGatewayStatus>> GetGatewaysAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default);
    Task<List<OPNsenseInterfaceInfo>> GetInterfacesAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default);
    Task<List<OPNsenseServiceItem>> GetServicesAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default);
    Task<OPNsenseServiceActionResult> RestartServiceAsync(string baseUrl, string apiKey, string apiSecret, string serviceName, bool allowSelfSigned = true, CancellationToken ct = default);
    Task<List<OPNsenseDhcpLease>> GetDhcpLeasesAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default);
    Task<OPNsenseFirmwareInfo> GetFirmwareStatusAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default);
    Task<OPNsenseFirmwareInfo> CheckFirmwareUpdatesAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default);
    Task<OPNsenseVitalsInfo> GetVitalsAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default);
    Task<OPNsenseHAProxyStatus> GetHAProxyStatusAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default);
    Task<OPNsenseAcmeStatus> GetAcmeStatusAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default);
    Task<OPNsenseSecurityStatus> GetSecurityAlertsAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default);
    Task<OPNsenseFirmwareAudit> GetFirmwareAuditAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default);
    Task<OPNsenseFirewallStats> GetFirewallStatsAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default);
    Task<List<OPNsenseArpEntry>> GetArpTableAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default);
    Task<OPNsenseLayerFetchResult<OPNsenseFilterRule>> GetFilterRulesAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default)
        => Task.FromResult(new OPNsenseLayerFetchResult<OPNsenseFilterRule>(OPNsenseSourceStatus.Unsupported, []));
    Task<OPNsenseLayerFetchResult<OPNsenseNatRule>> GetNatPortForwardsAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default)
        => Task.FromResult(new OPNsenseLayerFetchResult<OPNsenseNatRule>(OPNsenseSourceStatus.Unsupported, []));
    Task<OPNsenseLayerFetchResult<OPNsenseWireGuardPeer>> GetWireGuardStatusAsync(string baseUrl, string apiKey, string apiSecret, bool allowSelfSigned = true, CancellationToken ct = default)
        => Task.FromResult(new OPNsenseLayerFetchResult<OPNsenseWireGuardPeer>(OPNsenseSourceStatus.Unsupported, []));
}
