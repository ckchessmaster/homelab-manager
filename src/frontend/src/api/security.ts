import { apiClient } from './client'

// ---------------------------------------------------------------------------
// Security Audit Engine — typed REST client (contract: /api/v1/security)
// RBAC: GET endpoints require Viewer; POST/PATCH/PUT require Operator+.
// ---------------------------------------------------------------------------

export type SecurityAssetType = 'host' | 'workload' | 'helm_release' | 'appliance'
export type SecuritySeverity = 'Critical' | 'High' | 'Medium' | 'Low' | 'Unknown'
export type FindingStatus = 'Open' | 'Resolved' | 'Ignored'
export type ScanStatus = 'Running' | 'Completed' | 'Failed'
export type ScanTrigger = 'Scheduled' | 'Manual' | 'Demo'
export type ScanScope = 'all' | 'hosts' | 'kubernetes' | 'appliances'

export const SECURITY_SEVERITIES: readonly SecuritySeverity[] = [
  'Critical',
  'High',
  'Medium',
  'Low',
  'Unknown',
]

export const SECURITY_ASSET_TYPES: readonly SecurityAssetType[] = [
  'host',
  'workload',
  'helm_release',
  'appliance',
]

export interface SecurityFindingDto {
  id: string
  scanRunId: string | null
  assetType: SecurityAssetType
  assetId: string
  assetName: string
  severity: SecuritySeverity
  cvssScore: number | null
  cveId: string | null
  advisoryId: string | null
  title: string
  packageName: string
  installedVersion: string | null
  fixedVersion: string | null
  fixAvailable: boolean
  status: FindingStatus
  source: string
  firstDetectedAt: string
  lastSeenAt: string
  resolvedAt: string | null
  isNew: boolean
}

export interface SecurityScanRunDto {
  id: string
  startedAt: string
  completedAt: string | null
  status: ScanStatus
  triggeredBy: ScanTrigger
  scope: string
  hostsScanned: number
  workloadsScanned: number
  appliancesScanned: number
  findingsNew: number
  findingsTotal: number
  durationSeconds: number | null
  error: string | null
}

export interface SecuritySummaryDto {
  criticalCount: number
  highCount: number
  mediumCount: number
  lowCount: number
  unknownCount: number
  totalOpen: number
  newSinceLastScan: number
  affectedAssets: number
  fixAvailableCount: number
  lastScan: SecurityScanRunDto | null
}

export interface SecurityAssetSummaryDto {
  assetType: SecurityAssetType
  assetId: string
  assetName: string
  criticalCount: number
  highCount: number
  mediumCount: number
  lowCount: number
  totalOpen: number
  fixAvailableCount: number
  lastScanAt: string | null
}

export interface SecurityAuditSettingsDto {
  enabled: boolean
  intervalHours: number
  notifyCriticalHigh: boolean
  minSeverityToReport: SecuritySeverity
}

export interface SecurityFindingsQuery {
  assetType?: SecurityAssetType
  /** Comma-separated list allowed by the API, e.g. 'Critical,High'. */
  severity?: SecuritySeverity[] | string
  status?: FindingStatus
  search?: string
  fixAvailable?: boolean
  page?: number
  pageSize?: number
}

export interface SecurityFindingsPage {
  items: SecurityFindingDto[]
  totalCount: number
  page: number
  pageSize: number
}

export interface SecurityAssetSummariesResponse {
  assets: SecurityAssetSummaryDto[]
}

export interface TriggerScanResponse {
  run: SecurityScanRunDto
  message: string
}

function buildFindingsQuery(params?: SecurityFindingsQuery): string {
  const query = new URLSearchParams()
  if (params?.assetType) query.set('assetType', params.assetType)
  if (params?.severity) {
    const severity = Array.isArray(params.severity)
      ? params.severity.join(',')
      : params.severity
    if (severity) query.set('severity', severity)
  }
  if (params?.status) query.set('status', params.status)
  if (params?.search) query.set('search', params.search)
  if (params?.fixAvailable !== undefined) {
    query.set('fixAvailable', String(params.fixAvailable))
  }
  if (params?.page !== undefined) query.set('page', String(params.page))
  if (params?.pageSize !== undefined) query.set('pageSize', String(params.pageSize))
  return query.toString()
}

export async function fetchSecuritySummary(): Promise<SecuritySummaryDto> {
  return apiClient<SecuritySummaryDto>('/api/v1/security/summary')
}

export async function fetchSecurityFindings(
  params?: SecurityFindingsQuery
): Promise<SecurityFindingsPage> {
  const queryString = buildFindingsQuery(params)
  const endpoint = `/api/v1/security/findings${queryString ? `?${queryString}` : ''}`
  return apiClient<SecurityFindingsPage>(endpoint)
}

export async function fetchSecurityAssetSummaries(
  assetType?: SecurityAssetType
): Promise<SecurityAssetSummariesResponse> {
  const endpoint = assetType
    ? `/api/v1/security/asset-summaries?assetType=${encodeURIComponent(assetType)}`
    : '/api/v1/security/asset-summaries'
  return apiClient<SecurityAssetSummariesResponse>(endpoint)
}

export async function fetchSecurityScans(take = 10): Promise<SecurityScanRunDto[]> {
  return apiClient<SecurityScanRunDto[]>(`/api/v1/security/scans?take=${take}`)
}

export async function triggerSecurityScan(scope: ScanScope = 'all'): Promise<TriggerScanResponse> {
  return apiClient<TriggerScanResponse>('/api/v1/security/scan', {
    method: 'POST',
    body: JSON.stringify({ scope }),
  })
}

export async function updateSecurityFindingStatus(
  id: string,
  status: FindingStatus
): Promise<SecurityFindingDto> {
  return apiClient<SecurityFindingDto>(`/api/v1/security/findings/${encodeURIComponent(id)}`, {
    method: 'PATCH',
    body: JSON.stringify({ status }),
  })
}

export async function fetchSecurityAuditSettings(): Promise<SecurityAuditSettingsDto> {
  return apiClient<SecurityAuditSettingsDto>('/api/v1/security/settings')
}

export async function updateSecurityAuditSettings(
  payload: Partial<SecurityAuditSettingsDto>
): Promise<SecurityAuditSettingsDto> {
  return apiClient<SecurityAuditSettingsDto>('/api/v1/security/settings', {
    method: 'PUT',
    body: JSON.stringify(payload),
  })
}

/**
 * Builds a lookup index of asset summaries keyed by assetId for O(1) inline
 * badge joins in the Hosts / Workloads / Helm views.
 */
export function buildSecurityAssetIndex(
  assets?: SecurityAssetSummaryDto[] | null
): Map<string, SecurityAssetSummaryDto> {
  const index = new Map<string, SecurityAssetSummaryDto>()
  for (const asset of assets || []) {
    index.set(asset.assetId, asset)
  }
  return index
}

/**
 * Resolves a security asset summary for a Kubernetes-style composite asset id.
 * The backend may key workloads/helm releases as `clusterId/namespace/name`;
 * we also accept `namespace/name` so integrations stay resilient.
 */
export function lookupK8sAssetSummary(
  index: Map<string, SecurityAssetSummaryDto>,
  assetType: SecurityAssetType,
  parts: { clusterId?: string; namespace: string; name: string }
): SecurityAssetSummaryDto | undefined {
  const candidates = [
    parts.clusterId ? `${parts.clusterId}/${parts.namespace}/${parts.name}` : null,
    `${parts.namespace}/${parts.name}`,
    parts.name,
  ].filter((c): c is string => Boolean(c))

  for (const candidate of candidates) {
    const summary = index.get(candidate)
    if (summary && summary.assetType === assetType) return summary
  }
  return undefined
}