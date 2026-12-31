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
export type ScanScope = 'all' | 'hosts' | 'kubernetes' | 'appliances' | 'sbom' | 'misconfigs'
export type SecurityFindingType = 'vulnerability' | 'misconfiguration'
export type SuppressionMatchType = 'fingerprint' | 'cve' | 'advisory' | 'package'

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

export const SECURITY_FINDING_TYPES: readonly SecurityFindingType[] = [
  'vulnerability',
  'misconfiguration',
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
  // --- Trivy Security Scanning Enhancements (optional for backward compat) ---
  findingType?: SecurityFindingType
  isKev?: boolean
  kevDueDate?: string | null
  epssScore?: number | null
  epssPercentile?: number | null
  riskScore?: number
  cvssSource?: string | null
  enrichedAt?: string | null
  isInternetFacing?: boolean
  exposedHostnames?: string[] | null
  suppressedByRuleId?: string | null
  suppressionReason?: string | null
  /** Serialized scanner metadata (trivy k8s resolution/message, OSV references, pkgPath). */
  metadataJson?: string | null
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
  kevCount?: number
  internetFacingCount?: number
  misconfigCount?: number
  suppressedCount?: number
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
  enableSbomScanning?: boolean
  enableK8sMisconfigScanning?: boolean
  enableNvdEnrichment?: boolean
  enableMsrcEnrichment?: boolean
  autoResurfaceSuppressedOnKev?: boolean
  /** Per-host syft SBOM scan limit in minutes (1–120). Optional for backward compatibility with older API responses. */
  sbomScanTimeoutMinutes?: number
  /**
   * Operator-configured syft --exclude patterns applied to EVERY host on the
   * next SBOM collection (merged with the agent's built-in OS/mount excludes
   * and each host's own patterns). Scan-root relative globs; each must start
   * with the './', single-star, or double-star slash prefix (see
   * validateExcludePatternsClient).
   */
  sbomExtraExcludes?: string[]
}

export interface SecurityFindingsQuery {
  assetType?: SecurityAssetType
  /** Comma-separated list allowed by the API, e.g. 'Critical,High'. */
  severity?: SecuritySeverity[] | string
  status?: FindingStatus
  search?: string
  fixAvailable?: boolean
  findingType?: SecurityFindingType
  isKev?: boolean
  isInternetFacing?: boolean
  includeSuppressed?: boolean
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

// ---------------------------------------------------------------------------
// Suppression rules
// ---------------------------------------------------------------------------

export interface SecuritySuppressionRuleDto {
  id: string
  matchType: SuppressionMatchType
  matchValue: string
  assetId: string | null
  reason: string
  createdBy: string
  createdAt: string
  expiresAt: string | null
  isActive: boolean
}

export interface CreateSuppressionRuleRequest {
  matchType: SuppressionMatchType
  matchValue: string
  assetId?: string | null
  reason: string
  expiresAt?: string | null
}

export interface UpdateSuppressionRuleRequest {
  reason?: string
  expiresAt?: string | null
  isActive?: boolean
  /** Set true to clear an existing expiry (a JSON null expiresAt alone cannot express it). */
  clearExpiresAt?: boolean
}

export interface SuppressionRuleApplyResult {
  rule: SecuritySuppressionRuleDto
  suppressedFindings: number
}

// ---------------------------------------------------------------------------
// Host SBOMs
// ---------------------------------------------------------------------------

export interface HostSbomStatusDto {
  hostId: string
  hostname: string
  friendlyName: string | null
  sbomScanEnabled: boolean
  syftVersion: string | null
  hasSbom: boolean
  packageCount: number
  compressedBytes: number
  uncompressedBytes: number
  uploadedAt: string | null
  lastScannedAt: string | null
  sha256: string | null
  /** Timestamp of the most recent collection attempt dispatched to this host. */
  lastCollectAttemptAt?: string | null
  /** Lifecycle state of the most recent attempt: 'Collecting' | 'Succeeded' | 'Failed' | 'Cancelled'. */
  lastCollectStatus?: 'Collecting' | 'Succeeded' | 'Failed' | 'Cancelled' | string | null
  /** Truncated diagnostic for the most recent failed attempt. */
  lastCollectError?: string | null
  /**
   * Operator-configured per-host syft --exclude patterns (empty/undefined when
   * unset); merged with the global extra excludes and the agent's built-in
   * OS/mount excludes at collection time.
   */
  sbomExcludePatterns?: string[]
  /** OS family used to match the compiled-in exclude defaults. */
  osFamily?: string | null
  /** Compiled-in OS default exclude patterns matching this host's platform. */
  defaultExcludePatterns?: string[]
  /** Dynamic /proc/mounts excludes reported on the last successful SBOM upload. */
  dynamicExcludePatterns?: string[]
  /** True when the last collection failed with an HTTP 401 stale-token error. */
  hasAuthError?: boolean
}

export interface SbomDefaultExcludesDto {
  linux: string[]
  windows: string[]
  dynamicMountsNote: string
}

export interface HostSbomListResponse {
  hosts: HostSbomStatusDto[]
}

export interface CollectSbomResponse {
  dispatched: boolean
  message: string
}

export interface CollectSbomSkipDto {
  hostId: string
  hostname: string
  reason: string
}

export interface CollectSbomAllResponse {
  dispatched: number
  skipped: number
  skippedHosts: CollectSbomSkipDto[]
  message: string
}

export interface CancelSbomResponse {
  cancelled: boolean
  message: string
}

export interface CancelSbomAllResponse {
  cancelled: number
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
  if (params?.findingType) query.set('findingType', params.findingType)
  if (params?.isKev !== undefined) query.set('isKev', String(params.isKev))
  if (params?.isInternetFacing !== undefined) {
    query.set('isInternetFacing', String(params.isInternetFacing))
  }
  if (params?.includeSuppressed) query.set('includeSuppressed', 'true')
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
  status: FindingStatus,
  reason?: string
): Promise<SecurityFindingDto> {
  return apiClient<SecurityFindingDto>(`/api/v1/security/findings/${encodeURIComponent(id)}`, {
    method: 'PATCH',
    body: JSON.stringify(reason ? { status, reason } : { status }),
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

// ---------------------------------------------------------------------------
// Suppression rules client
// ---------------------------------------------------------------------------

export async function fetchSuppressionRules(
  includeInactive = false
): Promise<SecuritySuppressionRuleDto[]> {
  return apiClient<SecuritySuppressionRuleDto[]>(
    `/api/v1/security/suppression-rules?includeInactive=${includeInactive}`
  )
}

export async function createSuppressionRule(
  payload: CreateSuppressionRuleRequest
): Promise<SuppressionRuleApplyResult> {
  return apiClient<SuppressionRuleApplyResult>('/api/v1/security/suppression-rules', {
    method: 'POST',
    body: JSON.stringify(payload),
  })
}

export async function updateSuppressionRule(
  id: string,
  payload: UpdateSuppressionRuleRequest
): Promise<SecuritySuppressionRuleDto> {
  return apiClient<SecuritySuppressionRuleDto>(
    `/api/v1/security/suppression-rules/${encodeURIComponent(id)}`,
    { method: 'PATCH', body: JSON.stringify(payload) }
  )
}

export async function deleteSuppressionRule(
  id: string
): Promise<{ id: string; deleted: boolean; reopenedFindings: number }> {
  return apiClient<{ id: string; deleted: boolean; reopenedFindings: number }>(
    `/api/v1/security/suppression-rules/${encodeURIComponent(id)}`,
    { method: 'DELETE' }
  )
}

// ---------------------------------------------------------------------------
// Host SBOM client
// ---------------------------------------------------------------------------

export async function fetchHostSboms(): Promise<HostSbomListResponse> {
  return apiClient<HostSbomListResponse>('/api/v1/security/sboms')
}

export async function fetchSbomDefaultExcludes(): Promise<SbomDefaultExcludesDto> {
  return apiClient<SbomDefaultExcludesDto>('/api/v1/security/sboms/defaults')
}

export async function collectHostSbom(hostId: string): Promise<CollectSbomResponse> {
  return apiClient<CollectSbomResponse>(
    `/api/v1/security/sboms/${encodeURIComponent(hostId)}/collect`,
    { method: 'POST' }
  )
}

export async function collectAllHostSboms(): Promise<CollectSbomAllResponse> {
  return apiClient<CollectSbomAllResponse>('/api/v1/security/sboms/collect-all', { method: 'POST' })
}

/** Cancels the in-progress/queued SBOM collection for a single host (Operator). */
export async function cancelHostSbom(hostId: string): Promise<CancelSbomResponse> {
  return apiClient<CancelSbomResponse>(
    `/api/v1/security/sboms/${encodeURIComponent(hostId)}/cancel`,
    { method: 'POST' }
  )
}

/** Cancels every in-progress/queued SBOM collection fleet-wide (Operator). */
export async function cancelAllHostSboms(): Promise<CancelSbomAllResponse> {
  return apiClient<CancelSbomAllResponse>('/api/v1/security/sboms/cancel-all', { method: 'POST' })
}

export interface UpdateHostSbomSettingsPayload {
  hostId: string
  /** Omitted -> the per-host scan toggle is left untouched server-side. */
  sbomScanEnabled?: boolean
  /** Omitted -> custom excludes untouched; an EMPTY array explicitly clears them. */
  sbomExcludePatterns?: string[]
}

export interface UpdateHostSbomSettingsResponse {
  hostId: string
  sbomScanEnabled: boolean
  sbomExcludePatterns?: string[]
}

/**
 * Partial per-host SBOM settings update (Admin). Only DEFINED fields are sent
 * in the PATCH body, so toggling scanning never clobbers the custom excludes
 * and vice versa.
 */
export async function updateHostSbomSettings(
  payload: UpdateHostSbomSettingsPayload
): Promise<UpdateHostSbomSettingsResponse> {
  const { hostId, sbomScanEnabled, sbomExcludePatterns } = payload
  const body: Record<string, unknown> = {}
  if (sbomScanEnabled !== undefined) body.sbomScanEnabled = sbomScanEnabled
  if (sbomExcludePatterns !== undefined) body.sbomExcludePatterns = sbomExcludePatterns

  return apiClient<UpdateHostSbomSettingsResponse>(
    `/api/v1/hosts/${encodeURIComponent(hostId)}/sbom-settings`,
    { method: 'PATCH', body: JSON.stringify(body) }
  )
}

// ---------------------------------------------------------------------------
// Exclude pattern helpers (shared by the global + per-host editors)
// ---------------------------------------------------------------------------

/** Splits a multi-line exclude textarea into trimmed, non-empty patterns. */
export function parseExcludeLines(text: string): string[] {
  return text
    .split('\n')
    .map((line) => line.trim())
    .filter((line) => line.length > 0)
}

/**
 * Client-side mirror of the API's SbomExcludePatternValidator for immediate
 * inline feedback (the server remains authoritative). Returns the NORMALIZED
 * offending patterns (matching the server's error listing); an empty result
 * means everything is valid. Blank lines are dropped, never rejected.
 */
export function validateExcludePatternsClient(patterns: string[]): string[] {
  const invalid: string[] = []
  for (const raw of patterns) {
    const pattern = raw.trim().replace(/\\/g, '/')
    if (pattern.length === 0) continue // blank lines are dropped by the parser
    if (
      pattern.length > 256 ||
      pattern.includes(':') || // drive letters are not scan-root relative
      // eslint-disable-next-line no-control-regex
      /[\u0000-\u001f\u007f]/.test(pattern) ||
      !(pattern.startsWith('./') || pattern.startsWith('*/') || pattern.startsWith('**/'))
    ) {
      invalid.push(pattern)
    }
  }
  return invalid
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