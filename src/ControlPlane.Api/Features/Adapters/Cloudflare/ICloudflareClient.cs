namespace ControlPlane.Api.Features.Adapters.Cloudflare;

public interface ICloudflareClient
{
    Task<CloudflareTestTokenResultDto> VerifyTokenAndListZonesAsync(string apiToken, CancellationToken ct = default);
    Task<List<CloudflareRemoteZone>> ListZonesAsync(string apiToken, CancellationToken ct = default);
    Task<List<CloudflareDnsRecordDto>> ListDnsRecordsAsync(string apiToken, string zoneId, CancellationToken ct = default);
    Task<CloudflareDnsRecordDto> CreateDnsRecordAsync(string apiToken, string zoneId, UpsertCloudflareDnsRecordRequest request, CancellationToken ct = default);
    Task<CloudflareDnsRecordDto> UpdateDnsRecordAsync(string apiToken, string zoneId, string recordId, UpsertCloudflareDnsRecordRequest request, CancellationToken ct = default);
    Task<bool> DeleteDnsRecordAsync(string apiToken, string zoneId, string recordId, CancellationToken ct = default);
    Task<string?> GetSslModeAsync(string apiToken, string zoneId, CancellationToken ct = default);
    Task<DateTimeOffset?> GetEarliestCertExpiryAsync(string apiToken, string zoneId, CancellationToken ct = default);
    Task<CloudflareEdgeMetricsDto> GetEdgeMetrics24hAsync(string apiToken, string zoneId, CancellationToken ct = default);
    Task<CloudflarePurgeCacheResultDto> PurgeCacheAsync(string apiToken, string zoneId, CloudflarePurgeCacheRequest request, CancellationToken ct = default);
}
