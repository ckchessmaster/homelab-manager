using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ControlPlane.Api.Features.Orchestration.Temporal.Scheduling;
using ControlPlane.Api.Features.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ControlPlane.Api.Features.Adapters.Cloudflare;

public interface ICloudflareService
{
    Task<CloudflareConfigDto> GetConfigAsync(CancellationToken ct = default);
    Task<CloudflareTestTokenResultDto> TestTokenAsync(string? apiToken, CancellationToken ct = default);
    Task<CloudflareConfigDto> SaveConfigAsync(SaveCloudflareConfigRequest request, CancellationToken ct = default);
    Task<bool> DeleteConfigAsync(CancellationToken ct = default);

    Task<List<CloudflareZoneDto>> ListZonesAsync(CancellationToken ct = default);
    Task<CloudflareZoneDto?> UpdateZoneAsync(string zoneId, UpdateCloudflareZoneRequest request, CancellationToken ct = default);
    Task<List<CloudflareDnsRecordDto>> GetDnsRecordsAsync(string zoneId, string source = "cache", string? search = null, string? type = null, bool? proxied = null, CancellationToken ct = default);
    Task<CloudflareZoneStatusDto?> GetZoneStatusAsync(string zoneId, CancellationToken ct = default);

    Task<CloudflareSyncResultDto> SyncZoneAsync(string zoneId, string trigger = "manual", string? initiatedBy = null, CancellationToken ct = default);
    Task<CloudflareDnsRecordDto> CreateDnsRecordAsync(string zoneId, UpsertCloudflareDnsRecordRequest request, string initiatedBy, CancellationToken ct = default);
    Task<CloudflareDnsRecordDto> UpdateDnsRecordAsync(string zoneId, string recordId, UpsertCloudflareDnsRecordRequest request, string initiatedBy, CancellationToken ct = default);
    Task<bool> DeleteDnsRecordAsync(string zoneId, string recordId, string initiatedBy, CancellationToken ct = default);
    Task<CloudflarePurgeCacheResultDto> PurgeCacheAsync(string zoneId, CloudflarePurgeCacheRequest request, string initiatedBy, CancellationToken ct = default);

    Task<List<CloudflareSnapshotSummaryDto>> ListSnapshotsAsync(string zoneId, CancellationToken ct = default);
    Task<CloudflareSnapshotDiffDto> DiffSnapshotsAsync(string zoneId, Guid fromSnapshotId, Guid? toSnapshotId, CancellationToken ct = default);
    Task<CloudflareRestorePreviewDto> PreviewRestoreAsync(string zoneId, Guid snapshotId, CancellationToken ct = default);
    Task<CloudflareRestoreResultDto> RestoreSnapshotAsync(string zoneId, Guid snapshotId, CloudflareRestoreRequest request, string initiatedBy, CancellationToken ct = default);
}

public class CloudflareService : ICloudflareService
{
    private const int SingletonConfigId = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly ControlPlaneDbContext _db;
    private readonly ICloudflareClient _client;
    private readonly ISecretEncryptionService _encryption;
    private readonly ITemporalScheduleService? _scheduleService;
    private readonly ILogger<CloudflareService> _logger;

    public CloudflareService(
        ControlPlaneDbContext db,
        ICloudflareClient client,
        ISecretEncryptionService encryption,
        ILogger<CloudflareService> logger,
        ITemporalScheduleService? scheduleService = null)
    {
        _db = db;
        _client = client;
        _encryption = encryption;
        _scheduleService = scheduleService;
        _logger = logger;
    }

    public async Task<CloudflareConfigDto> GetConfigAsync(CancellationToken ct = default)
    {
        var cfg = await _db.CloudflareConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Id == SingletonConfigId, ct);
        if (cfg == null)
        {
            return new CloudflareConfigDto(false, string.Empty, 60, null, [], null);
        }

        var hasToken = !string.IsNullOrWhiteSpace(cfg.EncryptedApiToken);
        return new CloudflareConfigDto(
            HasApiToken: hasToken,
            ApiTokenMasked: hasToken ? CloudflareConstants.MaskedPlaceholder : string.Empty,
            SyncIntervalMinutes: Math.Clamp(cfg.SyncIntervalMinutes, 15, 1440),
            LastTokenCheckAt: cfg.LastTokenCheckAt,
            TokenScopes: DeserializeStringList(cfg.TokenScopesJson),
            UpdatedAt: cfg.UpdatedAt
        );
    }

    public async Task<CloudflareTestTokenResultDto> TestTokenAsync(string? apiToken, CancellationToken ct = default)
    {
        var tokenToTest = await ResolveTokenOrOverrideAsync(apiToken, ct);
        if (string.IsNullOrWhiteSpace(tokenToTest))
        {
            return new CloudflareTestTokenResultDto(false, null, 0, [], [], "No Cloudflare API token configured or provided.");
        }

        return await _client.VerifyTokenAndListZonesAsync(tokenToTest, ct);
    }

    public async Task<CloudflareConfigDto> SaveConfigAsync(SaveCloudflareConfigRequest request, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var cfg = await _db.CloudflareConfigs.FirstOrDefaultAsync(c => c.Id == SingletonConfigId, ct);

        string? plainToken = null;
        if (!string.IsNullOrWhiteSpace(request.ApiToken) && request.ApiToken != CloudflareConstants.MaskedPlaceholder)
        {
            plainToken = request.ApiToken.Trim();
        }
        else if (cfg != null && !string.IsNullOrWhiteSpace(cfg.EncryptedApiToken))
        {
            plainToken = _encryption.Decrypt(cfg.EncryptedApiToken);
        }

        if (string.IsNullOrWhiteSpace(plainToken))
        {
            throw new ArgumentException("A Cloudflare API token is required.");
        }

        var interval = Math.Clamp(request.SyncIntervalMinutes <= 0 ? 60 : request.SyncIntervalMinutes, 15, 1440);
        var verify = await _client.VerifyTokenAndListZonesAsync(plainToken, ct);
        if (!verify.Success)
        {
            throw new InvalidOperationException($"Cloudflare token verification failed: {verify.Message}");
        }

        var encrypted = _encryption.Encrypt(plainToken);
        if (cfg == null)
        {
            cfg = new CloudflareConfig
            {
                Id = SingletonConfigId,
                EncryptedApiToken = encrypted,
                SyncIntervalMinutes = interval,
                LastTokenCheckAt = now,
                TokenScopesJson = JsonSerializer.Serialize(verify.TokenScopes, JsonOptions),
                UpdatedAt = now
            };
            _db.CloudflareConfigs.Add(cfg);
        }
        else
        {
            cfg.EncryptedApiToken = encrypted;
            cfg.SyncIntervalMinutes = interval;
            cfg.LastTokenCheckAt = now;
            cfg.TokenScopesJson = JsonSerializer.Serialize(verify.TokenScopes, JsonOptions);
            cfg.UpdatedAt = now;
        }

        await _db.SaveChangesAsync(ct);

        // Auto-discover zones while preserving user-set Enabled and drift overrides.
        var remoteZones = await _client.ListZonesAsync(plainToken, ct);
        var existingZones = await _db.CloudflareZones.ToListAsync(ct);
        foreach (var rz in remoteZones)
        {
            var match = existingZones.FirstOrDefault(z => string.Equals(z.ZoneId, rz.ZoneId, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                _db.CloudflareZones.Add(new CloudflareZone
                {
                    Id = Guid.NewGuid(),
                    ZoneId = rz.ZoneId,
                    Name = rz.Name,
                    Status = rz.Status,
                    PlanName = rz.PlanName,
                    Enabled = true,
                    UpdatedAt = now
                });
            }
            else
            {
                match.Name = rz.Name;
                match.Status = rz.Status;
                match.PlanName = rz.PlanName;
                match.UpdatedAt = now;
            }
        }
        await _db.SaveChangesAsync(ct);

        // Reconcile the Temporal schedule immediately so a freshly saved token is not
        // left paused until the next API restart. The schedule runs on the fixed poll
        // tick; the worker's per-zone cutoff decides when each zone is actually due.
        if (_scheduleService != null)
        {
            await _scheduleService.EnsureIntervalScheduleAsync(
                TemporalScheduleIds.CloudflareSync,
                nameof(Orchestration.Temporal.Scheduling.CloudflareSyncWorkflow),
                [],
                RecurringSyncCadence.DueCheckPollTick,
                paused: false,
                ct);
        }

        _logger.LogInformation("Saved Cloudflare API config and discovered {ZoneCount} zone(s).", remoteZones.Count);
        return await GetConfigAsync(ct);
    }

    public async Task<bool> DeleteConfigAsync(CancellationToken ct = default)
    {
        var cfg = await _db.CloudflareConfigs.FirstOrDefaultAsync(c => c.Id == SingletonConfigId, ct);
        if (cfg == null)
        {
            return false;
        }

        _db.CloudflareConfigs.Remove(cfg);
        await _db.SaveChangesAsync(ct);

        // Pause the schedule immediately (mirrors the startup reconciler's state for an
        // unconfigured deployment) instead of leaving it running against a deleted token.
        if (_scheduleService != null)
        {
            await _scheduleService.EnsureIntervalScheduleAsync(
                TemporalScheduleIds.CloudflareSync,
                nameof(Orchestration.Temporal.Scheduling.CloudflareSyncWorkflow),
                [],
                RecurringSyncCadence.DueCheckPollTick,
                paused: true,
                ct);
        }

        _logger.LogInformation("Removed Cloudflare API token configuration.");
        return true;
    }

    public async Task<List<CloudflareZoneDto>> ListZonesAsync(CancellationToken ct = default)
    {
        var zones = await _db.CloudflareZones
            .AsNoTracking()
            .OrderBy(z => z.Name)
            .ToListAsync(ct);

        var latestSnapshots = new Dictionary<string, (int Count, int Proxied)>(StringComparer.OrdinalIgnoreCase);
        foreach (var z in zones)
        {
            var snap = await _db.CloudflareSnapshots
                .AsNoTracking()
                .Where(s => s.ZoneId == z.ZoneId)
                .OrderByDescending(s => s.CapturedAt)
                .Select(s => new { s.RecordCount, s.RecordsJson })
                .FirstOrDefaultAsync(ct);

            if (snap != null)
            {
                var recs = DeserializeRecords(snap.RecordsJson);
                latestSnapshots[z.ZoneId] = (recs.Count, recs.Count(r => r.Proxied));
            }
        }

        return zones.Select(z =>
        {
            var counts = latestSnapshots.TryGetValue(z.ZoneId, out var c) ? c : (0, 0);
            return new CloudflareZoneDto(
                Id: z.Id,
                ZoneId: z.ZoneId,
                Name: z.Name,
                Status: z.Status,
                PlanName: z.PlanName,
                Enabled: z.Enabled,
                ExpectedTargetIps: DeserializeStringList(z.ExpectedTargetIpsJson),
                ExpectedExposureOverrides: DeserializeStringMap(z.ExpectedExposureOverridesJson),
                SslMode: z.SslMode,
                CertExpiresAt: z.CertExpiresAt,
                EdgeMetrics: DeserializeEdgeMetrics(z.EdgeMetricsJson),
                LastSyncedAt: z.LastSyncedAt,
                LastSyncError: z.LastSyncError,
                RecordCount: counts.Item1,
                ProxiedCount: counts.Item2
            );
        }).ToList();
    }

    public async Task<CloudflareZoneDto?> UpdateZoneAsync(string zoneId, UpdateCloudflareZoneRequest request, CancellationToken ct = default)
    {
        var zone = await _db.CloudflareZones.FirstOrDefaultAsync(z => z.ZoneId == zoneId, ct);
        if (zone == null)
        {
            return null;
        }

        if (request.Enabled.HasValue)
        {
            zone.Enabled = request.Enabled.Value;
        }
        if (request.ExpectedTargetIps != null)
        {
            var cleaned = request.ExpectedTargetIps
                .Where(ip => !string.IsNullOrWhiteSpace(ip))
                .Select(ip => ip.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            zone.ExpectedTargetIpsJson = cleaned.Count > 0 ? JsonSerializer.Serialize(cleaned, JsonOptions) : null;
        }
        if (request.ExpectedExposureOverrides != null)
        {
            var cleaned = request.ExpectedExposureOverrides
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && CloudflareConstants.ExposureModes.Contains(kv.Value, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(kv => kv.Key.Trim().ToLowerInvariant(), kv => kv.Value.Trim().ToLowerInvariant(), StringComparer.OrdinalIgnoreCase);
            zone.ExpectedExposureOverridesJson = cleaned.Count > 0 ? JsonSerializer.Serialize(cleaned, JsonOptions) : null;
        }

        zone.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        return (await ListZonesAsync(ct)).FirstOrDefault(z => z.ZoneId == zoneId);
    }

    public async Task<List<CloudflareDnsRecordDto>> GetDnsRecordsAsync(
        string zoneId,
        string source = "cache",
        string? search = null,
        string? type = null,
        bool? proxied = null,
        CancellationToken ct = default)
    {
        List<CloudflareDnsRecordDto> records;
        if (string.Equals(source, "live", StringComparison.OrdinalIgnoreCase))
        {
            var token = await RequireDecryptedTokenAsync(ct);
            records = await _client.ListDnsRecordsAsync(token, zoneId, ct);
        }
        else
        {
            var latest = await _db.CloudflareSnapshots
                .AsNoTracking()
                .Where(s => s.ZoneId == zoneId)
                .OrderByDescending(s => s.CapturedAt)
                .FirstOrDefaultAsync(ct);

            if (latest == null)
            {
                return [];
            }
            records = DeserializeRecords(latest.RecordsJson);
        }

        IEnumerable<CloudflareDnsRecordDto> filtered = records;
        if (!string.IsNullOrWhiteSpace(type))
        {
            var normType = type.Trim();
            filtered = filtered.Where(r => string.Equals(r.Type, normType, StringComparison.OrdinalIgnoreCase));
        }
        if (proxied.HasValue)
        {
            filtered = filtered.Where(r => r.Proxied == proxied.Value);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            filtered = filtered.Where(r =>
                r.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                r.Content.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                (r.Comment?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        return filtered
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Type, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<CloudflareZoneStatusDto?> GetZoneStatusAsync(string zoneId, CancellationToken ct = default)
    {
        var zone = await _db.CloudflareZones.AsNoTracking().FirstOrDefaultAsync(z => z.ZoneId == zoneId, ct);
        if (zone == null)
        {
            return null;
        }

        var latest = await _db.CloudflareSnapshots
            .AsNoTracking()
            .Where(s => s.ZoneId == zoneId)
            .OrderByDescending(s => s.CapturedAt)
            .FirstOrDefaultAsync(ct);

        var recs = latest != null ? DeserializeRecords(latest.RecordsJson) : [];
        var proxied = recs.Count(r => r.Proxied);
        int? daysRemaining = zone.CertExpiresAt.HasValue
            ? (int)Math.Floor((zone.CertExpiresAt.Value - DateTimeOffset.UtcNow).TotalDays)
            : null;

        return new CloudflareZoneStatusDto(
            ZoneId: zone.ZoneId,
            Name: zone.Name,
            Status: zone.Status,
            PlanName: zone.PlanName,
            Enabled: zone.Enabled,
            SslMode: zone.SslMode,
            CertExpiresAt: zone.CertExpiresAt,
            CertDaysRemaining: daysRemaining,
            EdgeMetrics: DeserializeEdgeMetrics(zone.EdgeMetricsJson),
            TotalRecords: recs.Count,
            ProxiedRecords: proxied,
            DnsOnlyRecords: recs.Count - proxied,
            LastSyncedAt: zone.LastSyncedAt,
            LastSyncError: zone.LastSyncError
        );
    }

    public async Task<CloudflareSyncResultDto> SyncZoneAsync(string zoneId, string trigger = "manual", string? initiatedBy = null, CancellationToken ct = default)
    {
        var zone = await _db.CloudflareZones.FirstOrDefaultAsync(z => z.ZoneId == zoneId, ct)
            ?? throw new KeyNotFoundException($"Cloudflare zone '{zoneId}' not found.");

        var token = await RequireDecryptedTokenAsync(ct);
        var now = DateTimeOffset.UtcNow;

        try
        {
            var records = await _client.ListDnsRecordsAsync(token, zone.ZoneId, ct);
            var sslMode = await _client.GetSslModeAsync(token, zone.ZoneId, ct);
            var certExpiry = await _client.GetEarliestCertExpiryAsync(token, zone.ZoneId, ct);
            var metrics = await _client.GetEdgeMetrics24hAsync(token, zone.ZoneId, ct);

            zone.SslMode = sslMode;
            zone.CertExpiresAt = certExpiry;
            zone.EdgeMetricsJson = JsonSerializer.Serialize(metrics, JsonOptions);
            zone.LastSyncedAt = now;
            zone.LastSyncError = null;
            zone.UpdatedAt = now;

            var contentHash = ComputeContentHash(records, sslMode);
            var latestSnap = await _db.CloudflareSnapshots
                .AsNoTracking()
                .Where(s => s.ZoneId == zone.ZoneId)
                .OrderByDescending(s => s.CapturedAt)
                .Select(s => new { s.Id, s.ContentHash })
                .FirstOrDefaultAsync(ct);

            if (string.Equals(trigger, "scheduled", StringComparison.OrdinalIgnoreCase) &&
                latestSnap != null &&
                string.Equals(latestSnap.ContentHash, contentHash, StringComparison.Ordinal))
            {
                await _db.SaveChangesAsync(ct);
                _logger.LogDebug("Cloudflare scheduled sync for '{ZoneName}' unchanged (hash deduped).", zone.Name);
                return new CloudflareSyncResultDto(
                    zone.ZoneId, zone.Name, records.Count, false, true, latestSnap.Id, sslMode, certExpiry, CloudflareSourceStatus.Ok,
                    "No DNS or SSL/TLS changes detected; snapshot deduplicated.");
            }

            var zoneState = new CloudflareZoneStateDto(sslMode, certExpiry, zone.PlanName, zone.Status);
            var snapshot = new CloudflareSnapshot
            {
                Id = Guid.NewGuid(),
                ZoneId = zone.ZoneId,
                Trigger = trigger,
                InitiatedBy = initiatedBy,
                CapturedAt = now,
                RecordsJson = JsonSerializer.Serialize(records, JsonOptions),
                ZoneStateJson = JsonSerializer.Serialize(zoneState, JsonOptions),
                EdgeMetricsJson = zone.EdgeMetricsJson,
                RecordCount = records.Count,
                ContentHash = contentHash
            };

            _db.CloudflareSnapshots.Add(snapshot);
            await _db.SaveChangesAsync(ct);
            await PruneSnapshotsAsync(zone.ZoneId, ct);

            _logger.LogInformation("Cloudflare sync ({Trigger}) captured snapshot {SnapshotId} for '{ZoneName}' ({Count} records).",
                trigger, snapshot.Id, zone.Name, records.Count);

            return new CloudflareSyncResultDto(
                zone.ZoneId, zone.Name, records.Count, true, false, snapshot.Id, sslMode, certExpiry, CloudflareSourceStatus.Ok);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            zone.LastSyncError = ex.Message.Length > 2000 ? ex.Message[..2000] : ex.Message;
            zone.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            _logger.LogWarning(ex, "Cloudflare sync failed for zone '{ZoneName}' ({ZoneId}).", zone.Name, zone.ZoneId);
            return new CloudflareSyncResultDto(
                zone.ZoneId, zone.Name, 0, false, false, null, zone.SslMode, zone.CertExpiresAt, CloudflareSourceStatus.Unavailable, ex.Message);
        }
    }

    public async Task<CloudflareDnsRecordDto> CreateDnsRecordAsync(string zoneId, UpsertCloudflareDnsRecordRequest request, string initiatedBy, CancellationToken ct = default)
    {
        ValidateDnsRequest(request);
        await RequireZoneAsync(zoneId, ct);
        var token = await RequireDecryptedTokenAsync(ct);
        await CapturePreChangeSnapshotAsync(token, zoneId, initiatedBy, ct);

        var created = await _client.CreateDnsRecordAsync(token, zoneId, request, ct);
        _logger.LogInformation("Cloudflare DNS record created ({Type} {Name} -> {Content}) in zone {ZoneId} by {InitiatedBy}.",
            created.Type, created.Name, created.Content, zoneId, initiatedBy);

        await SyncZoneAsync(zoneId, "manual", initiatedBy, ct);
        return created;
    }

    public async Task<CloudflareDnsRecordDto> UpdateDnsRecordAsync(string zoneId, string recordId, UpsertCloudflareDnsRecordRequest request, string initiatedBy, CancellationToken ct = default)
    {
        ValidateDnsRequest(request);
        await RequireZoneAsync(zoneId, ct);
        var token = await RequireDecryptedTokenAsync(ct);
        await CapturePreChangeSnapshotAsync(token, zoneId, initiatedBy, ct);

        var updated = await _client.UpdateDnsRecordAsync(token, zoneId, recordId, request, ct);
        _logger.LogInformation("Cloudflare DNS record {RecordId} updated ({Type} {Name} -> {Content}, proxied={Proxied}) in zone {ZoneId} by {InitiatedBy}.",
            recordId, updated.Type, updated.Name, updated.Content, updated.Proxied, zoneId, initiatedBy);

        await SyncZoneAsync(zoneId, "manual", initiatedBy, ct);
        return updated;
    }

    public async Task<bool> DeleteDnsRecordAsync(string zoneId, string recordId, string initiatedBy, CancellationToken ct = default)
    {
        await RequireZoneAsync(zoneId, ct);
        var token = await RequireDecryptedTokenAsync(ct);
        await CapturePreChangeSnapshotAsync(token, zoneId, initiatedBy, ct);

        var deleted = await _client.DeleteDnsRecordAsync(token, zoneId, recordId, ct);
        if (deleted)
        {
            _logger.LogInformation("Cloudflare DNS record {RecordId} deleted in zone {ZoneId} by {InitiatedBy}.",
                recordId, zoneId, initiatedBy);
            await SyncZoneAsync(zoneId, "manual", initiatedBy, ct);
        }
        return deleted;
    }

    public async Task<CloudflarePurgeCacheResultDto> PurgeCacheAsync(string zoneId, CloudflarePurgeCacheRequest request, string initiatedBy, CancellationToken ct = default)
    {
        await RequireZoneAsync(zoneId, ct);
        var token = await RequireDecryptedTokenAsync(ct);
        var result = await _client.PurgeCacheAsync(token, zoneId, request, ct);
        _logger.LogInformation("Cloudflare cache purge ({Scope}, items={Count}, success={Success}) in zone {ZoneId} by {InitiatedBy}.",
            result.Scope, result.ItemCount, result.Success, zoneId, initiatedBy);
        return result;
    }

    public async Task<List<CloudflareSnapshotSummaryDto>> ListSnapshotsAsync(string zoneId, CancellationToken ct = default)
    {
        var snaps = await _db.CloudflareSnapshots
            .AsNoTracking()
            .Where(s => s.ZoneId == zoneId)
            .OrderByDescending(s => s.CapturedAt)
            .Take(CloudflareConstants.MaxSnapshotsPerZone)
            .ToListAsync(ct);

        return snaps.Select(s =>
        {
            var state = DeserializeZoneState(s.ZoneStateJson);
            return new CloudflareSnapshotSummaryDto(
                s.Id, s.ZoneId, s.Trigger, s.InitiatedBy, s.CapturedAt, s.RecordCount, s.ContentHash, state?.SslMode);
        }).ToList();
    }

    public async Task<CloudflareSnapshotDiffDto> DiffSnapshotsAsync(string zoneId, Guid fromSnapshotId, Guid? toSnapshotId, CancellationToken ct = default)
    {
        var fromSnap = await _db.CloudflareSnapshots.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == fromSnapshotId && s.ZoneId == zoneId, ct)
            ?? throw new KeyNotFoundException($"Snapshot '{fromSnapshotId}' not found for zone '{zoneId}'.");

        var fromRecords = DeserializeRecords(fromSnap.RecordsJson);
        var fromState = DeserializeZoneState(fromSnap.ZoneStateJson);

        List<CloudflareDnsRecordDto> toRecords;
        CloudflareZoneStateDto? toState;
        string toLabel;

        if (toSnapshotId.HasValue)
        {
            var toSnap = await _db.CloudflareSnapshots.AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == toSnapshotId.Value && s.ZoneId == zoneId, ct)
                ?? throw new KeyNotFoundException($"Snapshot '{toSnapshotId.Value}' not found for zone '{zoneId}'.");

            toRecords = DeserializeRecords(toSnap.RecordsJson);
            toState = DeserializeZoneState(toSnap.ZoneStateJson);
            toLabel = $"{toSnap.Trigger} ({toSnap.CapturedAt:u})";
        }
        else
        {
            var token = await RequireDecryptedTokenAsync(ct);
            toRecords = await _client.ListDnsRecordsAsync(token, zoneId, ct);
            var liveSsl = await _client.GetSslModeAsync(token, zoneId, ct);
            toState = new CloudflareZoneStateDto(liveSsl, null, null, null);
            toLabel = "live";
        }

        return ComputeSnapshotDiff(zoneId, $"{fromSnap.Trigger} ({fromSnap.CapturedAt:u})", toLabel, fromRecords, toRecords, fromState, toState);
    }

    public async Task<CloudflareRestorePreviewDto> PreviewRestoreAsync(string zoneId, Guid snapshotId, CancellationToken ct = default)
    {
        var targetSnap = await _db.CloudflareSnapshots.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == snapshotId && s.ZoneId == zoneId, ct)
            ?? throw new KeyNotFoundException($"Snapshot '{snapshotId}' not found for zone '{zoneId}'.");

        var token = await RequireDecryptedTokenAsync(ct);
        var liveRecords = await _client.ListDnsRecordsAsync(token, zoneId, ct);
        var liveSsl = await _client.GetSslModeAsync(token, zoneId, ct);

        var targetRecords = DeserializeRecords(targetSnap.RecordsJson);
        var targetState = DeserializeZoneState(targetSnap.ZoneStateJson);

        // Diff FROM live TO target snapshot so Added = create, Removed = delete, Modified = update.
        var diff = ComputeSnapshotDiff(
            zoneId,
            "live",
            $"snapshot ({targetSnap.CapturedAt:u})",
            liveRecords,
            targetRecords,
            new CloudflareZoneStateDto(liveSsl, null, null, null),
            targetState);

        return new CloudflareRestorePreviewDto(
            ZoneId: zoneId,
            SnapshotId: snapshotId,
            SnapshotCapturedAt: targetSnap.CapturedAt,
            Diff: diff,
            TotalOperations: diff.Added.Count + diff.Removed.Count + diff.Modified.Count
        );
    }

    public async Task<CloudflareRestoreResultDto> RestoreSnapshotAsync(string zoneId, Guid snapshotId, CloudflareRestoreRequest request, string initiatedBy, CancellationToken ct = default)
    {
        var targetSnap = await _db.CloudflareSnapshots.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == snapshotId && s.ZoneId == zoneId, ct)
            ?? throw new KeyNotFoundException($"Snapshot '{snapshotId}' not found for zone '{zoneId}'.");

        var token = await RequireDecryptedTokenAsync(ct);
        var preChangeSnap = await CapturePreChangeSnapshotAsync(token, zoneId, initiatedBy, ct);
        var liveRecords = await _client.ListDnsRecordsAsync(token, zoneId, ct);
        var targetRecords = DeserializeRecords(targetSnap.RecordsJson);

        var diff = ComputeSnapshotDiff(zoneId, "live", "snapshot", liveRecords, targetRecords, null, null);
        var includeFilter = request.IncludeRecordKeys is { Count: > 0 }
            ? new HashSet<string>(request.IncludeRecordKeys, StringComparer.OrdinalIgnoreCase)
            : null;

        int created = 0, updated = 0, deleted = 0;
        var errors = new List<string>();

        foreach (var item in diff.Added)
        {
            if (includeFilter != null && !includeFilter.Contains(item.RecordKey)) continue;
            if (item.After == null) continue;
            try
            {
                await _client.CreateDnsRecordAsync(token, zoneId, ToUpsertRequest(item.After), ct);
                created++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"Create {item.Type} {item.Name}: {ex.Message}");
            }
        }

        foreach (var item in diff.Modified)
        {
            if (includeFilter != null && !includeFilter.Contains(item.RecordKey)) continue;
            if (item.Before == null || item.After == null) continue;
            try
            {
                await _client.UpdateDnsRecordAsync(token, zoneId, item.Before.Id, ToUpsertRequest(item.After), ct);
                updated++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"Update {item.Type} {item.Name}: {ex.Message}");
            }
        }

        if (request.DeleteAdditions)
        {
            foreach (var item in diff.Removed)
            {
                if (includeFilter != null && !includeFilter.Contains(item.RecordKey)) continue;
                if (item.Before == null) continue;
                try
                {
                    await _client.DeleteDnsRecordAsync(token, zoneId, item.Before.Id, ct);
                    deleted++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors.Add($"Delete {item.Type} {item.Name}: {ex.Message}");
                }
            }
        }

        _logger.LogInformation("Cloudflare DNS-only restore of snapshot {SnapshotId} in zone {ZoneId} by {InitiatedBy}: +{Created} ~{Updated} -{Deleted} ({ErrorCount} errors).",
            snapshotId, zoneId, initiatedBy, created, updated, deleted, errors.Count);

        await SyncZoneAsync(zoneId, "manual", initiatedBy, ct);

        return new CloudflareRestoreResultDto(zoneId, snapshotId, preChangeSnap?.Id, created, updated, deleted, errors, initiatedBy);
    }

    public static string ComputeContentHash(IEnumerable<CloudflareDnsRecordDto> records, string? sslMode)
    {
        var canonical = records
            .OrderBy(r => r.Type, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Content, StringComparer.Ordinal)
            .ThenBy(r => r.Priority ?? -1)
            .Select(r => $"{r.Type.ToUpperInvariant()}|{r.Name.ToLowerInvariant()}|{r.Content}|{r.Ttl}|{r.Proxied}|{r.Priority?.ToString() ?? ""}|{r.Comment ?? ""}");

        var payload = $"ssl={sslMode ?? ""}\n{string.Join('\n', canonical)}";
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    public static CloudflareSnapshotDiffDto ComputeSnapshotDiff(
        string zoneId,
        string fromLabel,
        string toLabel,
        List<CloudflareDnsRecordDto> fromRecords,
        List<CloudflareDnsRecordDto> toRecords,
        CloudflareZoneStateDto? fromState,
        CloudflareZoneStateDto? toState)
    {
        var added = new List<CloudflareRecordDiffItem>();
        var removed = new List<CloudflareRecordDiffItem>();
        var modified = new List<CloudflareRecordDiffItem>();

        var fromGroups = fromRecords
            .GroupBy(r => BuildGroupKey(r), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var toGroups = toRecords
            .GroupBy(r => BuildGroupKey(r), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var allGroupKeys = fromGroups.Keys
            .Union(toGroups.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase);

        foreach (var groupKey in allGroupKeys)
        {
            var remainingFrom = fromGroups.TryGetValue(groupKey, out var fList)
                ? OrderRecordsDeterministically(fList)
                : [];
            var remainingTo = toGroups.TryGetValue(groupKey, out var tList)
                ? OrderRecordsDeterministically(tList)
                : [];

            var pairs = new List<(CloudflareDnsRecordDto From, CloudflareDnsRecordDto To)>();

            // Pass 1: Match by Cloudflare record ID so edits/proxy flips track the same live record.
            var toById = remainingTo
                .Where(r => !string.IsNullOrWhiteSpace(r.Id))
                .GroupBy(r => r.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            for (int i = remainingFrom.Count - 1; i >= 0; i--)
            {
                var fromRec = remainingFrom[i];
                if (!string.IsNullOrWhiteSpace(fromRec.Id) && toById.Remove(fromRec.Id, out var matchedTo))
                {
                    pairs.Add((fromRec, matchedTo));
                    remainingFrom.RemoveAt(i);
                    remainingTo.Remove(matchedTo);
                }
            }

            // Pass 2: Match remaining records by exact (content, priority) so unchanged records
            // are never deleted/recreated when transitioning between 1 and 2+ records or when IDs change.
            for (int i = remainingFrom.Count - 1; i >= 0; i--)
            {
                var fromRec = remainingFrom[i];
                var exactIdx = remainingTo.FindIndex(t =>
                    string.Equals(t.Content, fromRec.Content, StringComparison.Ordinal) &&
                    t.Priority == fromRec.Priority &&
                    CompareRecordFields(fromRec, t).Count == 0);

                if (exactIdx < 0)
                {
                    exactIdx = remainingTo.FindIndex(t =>
                        string.Equals(t.Content, fromRec.Content, StringComparison.Ordinal) &&
                        t.Priority == fromRec.Priority);
                }

                if (exactIdx >= 0)
                {
                    pairs.Add((fromRec, remainingTo[exactIdx]));
                    remainingFrom.RemoveAt(i);
                    remainingTo.RemoveAt(exactIdx);
                }
            }

            // Pass 3: If a singleton record remains on both sides (content and ID both changed), pair as Modified.
            if (remainingFrom.Count == 1 && remainingTo.Count == 1)
            {
                pairs.Add((remainingFrom[0], remainingTo[0]));
                remainingFrom.Clear();
                remainingTo.Clear();
            }

            foreach (var (fromRec, toRec) in pairs)
            {
                var changes = CompareRecordFields(fromRec, toRec);
                if (changes.Count > 0)
                {
                    var key = BuildStableRecordKey(groupKey, fromRec);
                    modified.Add(new CloudflareRecordDiffItem(key, fromRec.Id, fromRec.Name, fromRec.Type, fromRec, toRec, changes));
                }
            }

            foreach (var toRec in remainingTo)
            {
                var key = BuildStableRecordKey(groupKey, toRec);
                added.Add(new CloudflareRecordDiffItem(key, toRec.Id, toRec.Name, toRec.Type, null, toRec, []));
            }

            foreach (var fromRec in remainingFrom)
            {
                var key = BuildStableRecordKey(groupKey, fromRec);
                removed.Add(new CloudflareRecordDiffItem(key, fromRec.Id, fromRec.Name, fromRec.Type, fromRec, null, []));
            }
        }

        CloudflareZoneStateDiff? stateDiff = null;
        if (fromState != null || toState != null)
        {
            stateDiff = new CloudflareZoneStateDiff(
                fromState?.SslMode,
                toState?.SslMode,
                fromState?.CertExpiresAt,
                toState?.CertExpiresAt);
        }

        return new CloudflareSnapshotDiffDto(
            zoneId,
            fromLabel,
            toLabel,
            added.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Type, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.RecordKey, StringComparer.OrdinalIgnoreCase).ToList(),
            removed.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Type, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.RecordKey, StringComparer.OrdinalIgnoreCase).ToList(),
            modified.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Type, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.RecordKey, StringComparer.OrdinalIgnoreCase).ToList(),
            stateDiff);
    }

    private static string BuildGroupKey(CloudflareDnsRecordDto record) =>
        $"{record.Type.ToUpperInvariant()}|{record.Name.ToLowerInvariant()}";

    private static string BuildStableRecordKey(string groupKey, CloudflareDnsRecordDto record)
    {
        if (!string.IsNullOrWhiteSpace(record.Id))
        {
            return $"{groupKey}|{record.Id}";
        }

        var contentHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{record.Content}|{record.Priority?.ToString() ?? ""}")))[..12].ToLowerInvariant();
        return $"{groupKey}|h:{contentHash}";
    }

    private static List<CloudflareDnsRecordDto> OrderRecordsDeterministically(List<CloudflareDnsRecordDto> records) =>
        records
            .OrderBy(r => r.Content, StringComparer.Ordinal)
            .ThenBy(r => r.Priority ?? -1)
            .ThenBy(r => r.Id, StringComparer.Ordinal)
            .ToList();

    private static List<CloudflareRecordFieldChange> CompareRecordFields(CloudflareDnsRecordDto a, CloudflareDnsRecordDto b)
    {
        var changes = new List<CloudflareRecordFieldChange>();
        if (!string.Equals(a.Content, b.Content, StringComparison.Ordinal))
            changes.Add(new CloudflareRecordFieldChange("content", a.Content, b.Content));
        if (a.Ttl != b.Ttl)
            changes.Add(new CloudflareRecordFieldChange("ttl", a.Ttl.ToString(), b.Ttl.ToString()));
        if (a.Proxied != b.Proxied)
            changes.Add(new CloudflareRecordFieldChange("proxied", a.Proxied.ToString().ToLowerInvariant(), b.Proxied.ToString().ToLowerInvariant()));
        if (a.Priority != b.Priority)
            changes.Add(new CloudflareRecordFieldChange("priority", a.Priority?.ToString(), b.Priority?.ToString()));
        if (!string.Equals(a.Comment ?? string.Empty, b.Comment ?? string.Empty, StringComparison.Ordinal))
            changes.Add(new CloudflareRecordFieldChange("comment", a.Comment, b.Comment));
        return changes;
    }

    private async Task<CloudflareSnapshot?> CapturePreChangeSnapshotAsync(string apiToken, string zoneId, string initiatedBy, CancellationToken ct)
    {
        try
        {
            var records = await _client.ListDnsRecordsAsync(apiToken, zoneId, ct);
            var sslMode = await _client.GetSslModeAsync(apiToken, zoneId, ct);
            var certExpiry = await _client.GetEarliestCertExpiryAsync(apiToken, zoneId, ct);
            var zone = await _db.CloudflareZones.AsNoTracking().FirstOrDefaultAsync(z => z.ZoneId == zoneId, ct);
            if (zone == null) return null;

            var snap = new CloudflareSnapshot
            {
                Id = Guid.NewGuid(),
                ZoneId = zoneId,
                Trigger = "pre_change",
                InitiatedBy = initiatedBy,
                CapturedAt = DateTimeOffset.UtcNow,
                RecordsJson = JsonSerializer.Serialize(records, JsonOptions),
                ZoneStateJson = JsonSerializer.Serialize(new CloudflareZoneStateDto(sslMode, certExpiry, zone.PlanName, zone.Status), JsonOptions),
                EdgeMetricsJson = zone.EdgeMetricsJson,
                RecordCount = records.Count,
                ContentHash = ComputeContentHash(records, sslMode)
            };

            _db.CloudflareSnapshots.Add(snap);
            await _db.SaveChangesAsync(ct);
            await PruneSnapshotsAsync(zoneId, ct);
            return snap;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not capture pre_change snapshot for zone {ZoneId} prior to mutation.", zoneId);
            return null;
        }
    }

    private async Task PruneSnapshotsAsync(string zoneId, CancellationToken ct)
    {
        var toDelete = await _db.CloudflareSnapshots
            .Where(s => s.ZoneId == zoneId)
            .OrderByDescending(s => s.CapturedAt)
            .Skip(CloudflareConstants.MaxSnapshotsPerZone)
            .ToListAsync(ct);

        if (toDelete.Count > 0)
        {
            _db.CloudflareSnapshots.RemoveRange(toDelete);
            await _db.SaveChangesAsync(ct);
        }
    }

    private async Task<string?> ResolveTokenOrOverrideAsync(string? overrideToken, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(overrideToken) && overrideToken != CloudflareConstants.MaskedPlaceholder)
        {
            return overrideToken.Trim();
        }
        var cfg = await _db.CloudflareConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.Id == SingletonConfigId, ct);
        return cfg != null && !string.IsNullOrWhiteSpace(cfg.EncryptedApiToken)
            ? _encryption.Decrypt(cfg.EncryptedApiToken)
            : null;
    }

    private async Task<CloudflareZone> RequireZoneAsync(string zoneId, CancellationToken ct) =>
        await _db.CloudflareZones.AsNoTracking().FirstOrDefaultAsync(z => z.ZoneId == zoneId, ct)
            ?? throw new KeyNotFoundException($"Cloudflare zone '{zoneId}' not found.");

    private async Task<string> RequireDecryptedTokenAsync(CancellationToken ct)
    {
        var token = await ResolveTokenOrOverrideAsync(null, ct);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("Cloudflare API token is not configured.");
        }
        return token;
    }

    private static void ValidateDnsRequest(UpsertCloudflareDnsRecordRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new ArgumentException("DNS record name is required.");
        if (string.IsNullOrWhiteSpace(request.Type))
            throw new ArgumentException("DNS record type is required.");
        if (!CloudflareConstants.SupportedRecordTypes.Contains(request.Type.Trim(), StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"Unsupported DNS record type '{request.Type}'. Supported types: {string.Join(", ", CloudflareConstants.SupportedRecordTypes)}.");
        if (string.IsNullOrWhiteSpace(request.Content))
            throw new ArgumentException("DNS record content is required.");
    }

    private static UpsertCloudflareDnsRecordRequest ToUpsertRequest(CloudflareDnsRecordDto r) =>
        new(r.Name, r.Type, r.Content, r.Ttl, r.Proxied, r.Priority, r.Comment);

    private static List<CloudflareDnsRecordDto> DeserializeRecords(string json)
    {
        try { return JsonSerializer.Deserialize<List<CloudflareDnsRecordDto>>(json, JsonOptions) ?? []; }
        catch { return []; }
    }

    private static CloudflareZoneStateDto? DeserializeZoneState(string json)
    {
        try { return JsonSerializer.Deserialize<CloudflareZoneStateDto>(json, JsonOptions); }
        catch { return null; }
    }

    private static CloudflareEdgeMetricsDto? DeserializeEdgeMetrics(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<CloudflareEdgeMetricsDto>(json, JsonOptions); }
        catch { return null; }
    }

    private static List<string> DeserializeStringList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json, JsonOptions) ?? []; }
        catch { return []; }
    }

    private static Dictionary<string, string> DeserializeStringMap(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions) ?? new();
            return new Dictionary<string, string>(dict, StringComparer.OrdinalIgnoreCase);
        }
        catch { return new(StringComparer.OrdinalIgnoreCase); }
    }
}
