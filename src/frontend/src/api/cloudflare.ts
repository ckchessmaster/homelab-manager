import { apiClient } from './client'

export interface CloudflareConfigDto {
  hasApiToken: boolean
  apiTokenMasked: string
  syncIntervalMinutes: number
  lastTokenCheckAt?: string | null
  tokenScopes: string[]
  updatedAt?: string | null
}

export interface SaveCloudflareConfigRequest {
  apiToken?: string
  syncIntervalMinutes: number
}

export interface CloudflareTestTokenResultDto {
  success: boolean
  tokenStatus?: string | null
  discoveredZonesCount: number
  zoneNames: string[]
  tokenScopes: string[]
  message?: string | null
}

export interface CloudflareEdgeMetricsDto {
  sourceStatus: 'ok' | 'unavailable' | 'unsupported'
  requests24h?: number | null
  cachedRequests24h?: number | null
  cacheHitPercent?: number | null
  bandwidthBytes24h?: number | null
  cachedBytes24h?: number | null
  threats24h?: number | null
  uniqueVisitors24h?: number | null
  windowLabel?: string | null
  message?: string | null
}

export interface CloudflareZoneDto {
  id: string
  zoneId: string
  name: string
  status: string
  planName?: string | null
  enabled: boolean
  expectedTargetIps: string[]
  expectedExposureOverrides: Record<string, string>
  sslMode?: string | null
  certExpiresAt?: string | null
  edgeMetrics?: CloudflareEdgeMetricsDto | null
  lastSyncedAt?: string | null
  lastSyncError?: string | null
  recordCount?: number | null
  proxiedCount?: number | null
}

export interface UpdateCloudflareZoneRequest {
  enabled?: boolean
  expectedTargetIps?: string[]
  expectedExposureOverrides?: Record<string, string>
}

export interface CloudflareDnsRecordDto {
  id: string
  name: string
  type: string
  content: string
  ttl: number
  proxied: boolean
  proxiable: boolean
  priority?: number | null
  comment?: string | null
  modifiedOn?: string | null
}

export interface UpsertCloudflareDnsRecordRequest {
  name: string
  type: string
  content: string
  ttl: number
  proxied: boolean
  priority?: number | null
  comment?: string | null
}

export interface CloudflareZoneStatusDto {
  zoneId: string
  name: string
  status: string
  planName?: string | null
  enabled: boolean
  sslMode?: string | null
  certExpiresAt?: string | null
  certDaysRemaining?: number | null
  edgeMetrics?: CloudflareEdgeMetricsDto | null
  totalRecords: number
  proxiedRecords: number
  dnsOnlyRecords: number
  lastSyncedAt?: string | null
  lastSyncError?: string | null
}

export interface CloudflareSyncResultDto {
  zoneId: string
  zoneName: string
  recordCount: number
  snapshotCreated: boolean
  deduplicated: boolean
  snapshotId?: string | null
  sslMode?: string | null
  certExpiresAt?: string | null
  sourceStatus: string
  message?: string | null
}

export interface CloudflareSnapshotSummaryDto {
  id: string
  zoneId: string
  trigger: 'scheduled' | 'manual' | 'pre_change' | string
  initiatedBy?: string | null
  capturedAt: string
  recordCount: number
  contentHash: string
  sslMode?: string | null
}

export interface CloudflareRecordFieldChange {
  field: string
  before?: string | null
  after?: string | null
}

export interface CloudflareRecordDiffItem {
  recordKey: string
  recordId?: string | null
  name: string
  type: string
  before?: CloudflareDnsRecordDto | null
  after?: CloudflareDnsRecordDto | null
  changes: CloudflareRecordFieldChange[]
}

export interface CloudflareZoneStateDiff {
  sslModeBefore?: string | null
  sslModeAfter?: string | null
  certExpiresBefore?: string | null
  certExpiresAfter?: string | null
}

export interface CloudflareSnapshotDiffDto {
  zoneId: string
  fromLabel: string
  toLabel: string
  added: CloudflareRecordDiffItem[]
  removed: CloudflareRecordDiffItem[]
  modified: CloudflareRecordDiffItem[]
  zoneStateDiff?: CloudflareZoneStateDiff | null
}

export interface CloudflareRestorePreviewDto {
  zoneId: string
  snapshotId: string
  snapshotCapturedAt: string
  diff: CloudflareSnapshotDiffDto
  totalOperations: number
}

export interface CloudflareRestoreRequest {
  includeRecordKeys?: string[]
  deleteAdditions?: boolean
}

export interface CloudflareRestoreResultDto {
  zoneId: string
  snapshotId: string
  preChangeSnapshotId?: string | null
  createdCount: number
  updatedCount: number
  deletedCount: number
  errors: string[]
  initiatedBy: string
}

export interface CloudflarePurgeCacheRequest {
  purgeEverything: boolean
  files?: string[]
  hosts?: string[]
}

export interface CloudflarePurgeCacheResultDto {
  success: boolean
  scope: string
  itemCount: number
  message?: string | null
}

export interface DriftSourceStatusDto {
  status: 'ok' | 'unavailable' | 'unsupported' | string
  message?: string | null
}

export interface DriftSourceStatusesDto {
  cloudflare: DriftSourceStatusDto
  opnsenseWan: DriftSourceStatusDto
  opnsenseFilterRules: DriftSourceStatusDto
  opnsenseNat: DriftSourceStatusDto
  opnsenseWireGuard: DriftSourceStatusDto
  kubernetes: DriftSourceStatusDto
}

export interface DriftFindingDto {
  id: string
  zoneId: string
  zoneName: string
  category: 'target_mismatch' | 'unexpected_exposure' | 'proxy_warning' | string
  severity: 'critical' | 'warning' | 'info' | string
  hostname: string
  recordType?: string | null
  currentTarget?: string | null
  expectedTarget?: string | null
  proxied?: boolean | null
  evidence: string
  recommendation: string
}

export interface CloudflareDriftAuditResultDto {
  generatedAt: string
  detectedWanIp?: string | null
  sourceStatuses: DriftSourceStatusesDto
  findings: DriftFindingDto[]
}

export interface NetworkOverviewLayerCardDto {
  layer: string
  status: 'ok' | 'unavailable' | 'unsupported' | string
  headline: string
  metrics: Record<string, string>
}

export interface NetworkOverviewDto {
  cloudflare: NetworkOverviewLayerCardDto
  opnsense: NetworkOverviewLayerCardDto
  clusterAndUniFi: NetworkOverviewLayerCardDto
  driftAudit: CloudflareDriftAuditResultDto
}

export const CLOUDFLARE_RECORD_TYPES = ['A', 'AAAA', 'CNAME', 'TXT', 'MX', 'SRV', 'CAA', 'NS'] as const
export const PROXIABLE_RECORD_TYPES = ['A', 'AAAA', 'CNAME'] as const

export const CLOUDFLARE_EXPOSURE_MODES = [
  { value: 'public_proxied', label: 'Public (Proxied)' },
  { value: 'public_dns_only_vpn', label: 'Public DNS-only (VPN / UDP)' },
  { value: 'internal_only', label: 'Internal Only' },
  { value: 'external', label: 'External / Third-party' },
  { value: 'ignored', label: 'Ignored' },
] as const

export type CloudflareExposureMode = (typeof CLOUDFLARE_EXPOSURE_MODES)[number]['value']

export const fetchNetworkOverview = () =>
  apiClient<NetworkOverviewDto>('/api/v1/network/overview')

export const fetchCloudflareConfig = () =>
  apiClient<CloudflareConfigDto>('/api/v1/network/cloudflare/config')

export const testCloudflareToken = (apiToken?: string) =>
  apiClient<CloudflareTestTokenResultDto>('/api/v1/network/cloudflare/config/test', {
    method: 'POST',
    body: JSON.stringify({ apiToken }),
  })

export const saveCloudflareConfig = (request: SaveCloudflareConfigRequest) =>
  apiClient<CloudflareConfigDto>('/api/v1/network/cloudflare/config', {
    method: 'POST',
    body: JSON.stringify(request),
  })

export const deleteCloudflareConfig = () =>
  apiClient<void>('/api/v1/network/cloudflare/config', { method: 'DELETE' })

export const fetchCloudflareZones = () =>
  apiClient<CloudflareZoneDto[]>('/api/v1/network/cloudflare/zones')

export const updateCloudflareZone = (zoneId: string, request: UpdateCloudflareZoneRequest) =>
  apiClient<CloudflareZoneDto>(`/api/v1/network/cloudflare/zones/${encodeURIComponent(zoneId)}`, {
    method: 'PATCH',
    body: JSON.stringify(request),
  })

export const fetchCloudflareZoneStatus = (zoneId: string) =>
  apiClient<CloudflareZoneStatusDto>(`/api/v1/network/cloudflare/zones/${encodeURIComponent(zoneId)}/status`)

export const syncCloudflareZone = (zoneId: string) =>
  apiClient<CloudflareSyncResultDto>(`/api/v1/network/cloudflare/zones/${encodeURIComponent(zoneId)}/sync`, {
    method: 'POST',
  })

export const fetchCloudflareDnsRecords = (
  zoneId: string,
  params?: { source?: 'cache' | 'live'; search?: string; type?: string; proxied?: boolean }
) => {
  const qs = new URLSearchParams()
  if (params?.source) qs.set('source', params.source)
  if (params?.search) qs.set('search', params.search)
  if (params?.type) qs.set('type', params.type)
  if (params?.proxied !== undefined) qs.set('proxied', String(params.proxied))
  const suffix = qs.toString() ? `?${qs.toString()}` : ''
  return apiClient<CloudflareDnsRecordDto[]>(
    `/api/v1/network/cloudflare/zones/${encodeURIComponent(zoneId)}/records${suffix}`
  )
}

export const createCloudflareDnsRecord = (zoneId: string, request: UpsertCloudflareDnsRecordRequest) =>
  apiClient<CloudflareDnsRecordDto>(
    `/api/v1/network/cloudflare/zones/${encodeURIComponent(zoneId)}/records`,
    {
      method: 'POST',
      body: JSON.stringify(request),
    }
  )

export const updateCloudflareDnsRecord = (
  zoneId: string,
  recordId: string,
  request: UpsertCloudflareDnsRecordRequest
) =>
  apiClient<CloudflareDnsRecordDto>(
    `/api/v1/network/cloudflare/zones/${encodeURIComponent(zoneId)}/records/${encodeURIComponent(recordId)}`,
    {
      method: 'PUT',
      body: JSON.stringify(request),
    }
  )

export const deleteCloudflareDnsRecord = (zoneId: string, recordId: string) =>
  apiClient<void>(
    `/api/v1/network/cloudflare/zones/${encodeURIComponent(zoneId)}/records/${encodeURIComponent(recordId)}`,
    { method: 'DELETE' }
  )

export const purgeCloudflareCache = (zoneId: string, request: CloudflarePurgeCacheRequest) =>
  apiClient<CloudflarePurgeCacheResultDto>(
    `/api/v1/network/cloudflare/zones/${encodeURIComponent(zoneId)}/purge-cache`,
    {
      method: 'POST',
      body: JSON.stringify(request),
    }
  )

export const fetchCloudflareSnapshots = (zoneId: string) =>
  apiClient<CloudflareSnapshotSummaryDto[]>(
    `/api/v1/network/cloudflare/zones/${encodeURIComponent(zoneId)}/snapshots`
  )

export const diffCloudflareSnapshots = (zoneId: string, fromId: string, toId?: string) => {
  const qs = new URLSearchParams({ from: fromId })
  if (toId) qs.set('to', toId)
  return apiClient<CloudflareSnapshotDiffDto>(
    `/api/v1/network/cloudflare/zones/${encodeURIComponent(zoneId)}/snapshots/diff?${qs.toString()}`
  )
}

export const previewCloudflareRestore = (zoneId: string, snapshotId: string) =>
  apiClient<CloudflareRestorePreviewDto>(
    `/api/v1/network/cloudflare/zones/${encodeURIComponent(zoneId)}/snapshots/${encodeURIComponent(snapshotId)}/preview-restore`,
    { method: 'POST' }
  )

export const restoreCloudflareSnapshot = (
  zoneId: string,
  snapshotId: string,
  request: CloudflareRestoreRequest
) =>
  apiClient<CloudflareRestoreResultDto>(
    `/api/v1/network/cloudflare/zones/${encodeURIComponent(zoneId)}/snapshots/${encodeURIComponent(snapshotId)}/restore`,
    {
      method: 'POST',
      body: JSON.stringify(request),
    }
  )

export const fetchCloudflareDriftAudit = (zoneId?: string) => {
  const suffix = zoneId ? `?zoneId=${encodeURIComponent(zoneId)}` : ''
  return apiClient<CloudflareDriftAuditResultDto>(`/api/v1/network/cloudflare/drift-audit${suffix}`)
}
