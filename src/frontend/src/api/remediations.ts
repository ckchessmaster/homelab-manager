import { apiClient, apiFetchRaw } from './client'

// ---------------------------------------------------------------------------
// Multi-host remediation script runs — typed REST client
// (contract: /api/v1/security/remediations + agent log archive endpoints).
// RBAC: GET requires Viewer; stage/approve/cancel/retry require Operator+
// (approve additionally requires Admin when the run is elevated).
// ---------------------------------------------------------------------------

export type ScriptRunStatus =
  | 'PendingApproval'
  | 'Approved'
  | 'Running'
  | 'Completed'
  | 'CompletedWithErrors'
  | 'Failed'
  | 'Cancelled'

export type ScriptRunHostStatus =
  | 'Pending'
  | 'Skipped'
  | 'Offline'
  | 'AuthFailed'
  | 'Running'
  | 'Succeeded'
  | 'Failed'
  | 'TimedOut'
  | 'Cancelled'

export type ScriptOsType = 'windows' | 'linux'
export type ScriptShell = 'powershell' | 'pwsh' | 'bash' | 'sh'
export type ScriptLogArchiveStatus = 'Pending' | 'Uploaded' | 'LocalOnly' | 'Empty' | 'Failed'

export interface ScriptRunSummaryDto {
  id: string
  title: string
  description: string | null
  osType: ScriptOsType
  shell: ScriptShell
  scriptSha256: string
  runElevated: boolean
  status: ScriptRunStatus
  totalHosts: number
  succeededHosts: number
  failedHosts: number
  pendingHosts: number
  runningHosts: number
  offlineHosts: number
  authFailedHosts: number
  timedOutHosts: number
  cancelledHosts: number
  timeoutSeconds: number
  maxConcurrency: number
  canaryFirst: boolean
  canaryHostId: string | null
  stopOnFailureThreshold: number
  triggerPostScan: boolean
  parentRunId: string | null
  createdBy: string
  approvedBy: string | null
  approvedAt: string | null
  cancelledBy: string | null
  cancelledAt: string | null
  cancelReason: string | null
  linkedFindingIds: string[]
  linkedCveIds: string[]
  createdAt: string
  startedAt: string | null
  completedAt: string | null
}

export interface ScriptRunHostDto {
  id: string
  hostId: string
  hostnameSnapshot: string
  osTypeSnapshot: string
  isCanary: boolean
  executionOrder: number
  status: ScriptRunHostStatus
  exitCode: number | null
  durationMs: number | null
  agentJobId: string
  stdout: string | null
  stderr: string | null
  stdoutTruncated: boolean
  stderrTruncated: boolean
  stdoutTotalBytes: number
  stderrTotalBytes: number
  logArchiveStatus: ScriptLogArchiveStatus
  logArchiveProvider: string | null
  stdoutArchiveKey: string | null
  stderrArchiveKey: string | null
  stdoutArchiveSha256: string | null
  stderrArchiveSha256: string | null
  stdoutArchiveBytes: number
  stderrArchiveBytes: number
  logArchiveError: string | null
  postScanTriggered: boolean
  postScanRunId: string | null
  errorMessage: string | null
  lastHeartbeatAt: string | null
  startedAt: string | null
  completedAt: string | null
}

export interface ScriptRunDetailDto {
  run: ScriptRunSummaryDto
  scriptBody: string
  hosts: ScriptRunHostDto[]
}

export interface PagedScriptRunsDto {
  items: ScriptRunSummaryDto[]
  totalCount: number
  page: number
  pageSize: number
  pendingApprovalCount: number
}

export interface StageScriptRunRequest {
  title: string
  description?: string | null
  osType: ScriptOsType
  shell: ScriptShell
  scriptBody: string
  hostIds?: string[] | null
  findingIds?: string[] | null
  cveIds?: string[] | null
  runElevated?: boolean
  timeoutSeconds?: number
  maxConcurrency?: number
  canaryFirst?: boolean
  canaryHostId?: string | null
  stopOnFailureThreshold?: number
  triggerPostScan?: boolean
}

export interface StageScriptRunResponse {
  run: ScriptRunDetailDto
  secretWarnings: string[]
  approvalNotice: string
  serviceIdentityNotice: string
}

export interface ScriptRunsQuery {
  status?: ScriptRunStatus | ''
  osType?: ScriptOsType | ''
  hostId?: string
  cveId?: string
  findingId?: string
  page?: number
  pageSize?: number
}

function buildRunsQuery(params?: ScriptRunsQuery): string {
  const search = new URLSearchParams()
  if (params?.status) search.set('status', params.status)
  if (params?.osType) search.set('osType', params.osType)
  if (params?.hostId) search.set('hostId', params.hostId)
  if (params?.cveId) search.set('cveId', params.cveId)
  if (params?.findingId) search.set('findingId', params.findingId)
  if (params?.page && params.page > 1) search.set('page', String(params.page))
  if (params?.pageSize) search.set('pageSize', String(params.pageSize))
  const qs = search.toString()
  return qs ? `?${qs}` : ''
}

export async function fetchScriptRuns(
  params?: ScriptRunsQuery,
  signal?: AbortSignal
): Promise<PagedScriptRunsDto> {
  const endpoint = `/api/v1/security/remediations${buildRunsQuery(params)}`
  return apiClient<PagedScriptRunsDto>(endpoint, { signal })
}

export async function fetchScriptRun(
  runId: string,
  signal?: AbortSignal
): Promise<ScriptRunDetailDto> {
  return apiClient<ScriptRunDetailDto>(`/api/v1/security/remediations/${runId}`, { signal })
}

export async function fetchPendingRemediationApprovalCount(
  signal?: AbortSignal
): Promise<number> {
  const result = await apiClient<{ pendingApprovalCount: number }>(
    '/api/v1/security/remediations/pending-count',
    { signal }
  )
  return result.pendingApprovalCount
}

export async function stageScriptRun(request: StageScriptRunRequest): Promise<StageScriptRunResponse> {
  return apiClient<StageScriptRunResponse>('/api/v1/security/remediations', {
    method: 'POST',
    body: JSON.stringify(request),
  })
}

/**
 * Approves a staged run. The backend verifies the presented digest against the
 * immutable staged SHA-256 (409 on mismatch) and requires Admin when the run is
 * elevated (403 otherwise). Errors surface as ApiError with the exact status.
 */
export async function approveScriptRun(runId: string, expectedSha256: string): Promise<ScriptRunDetailDto> {
  return apiClient<ScriptRunDetailDto>(`/api/v1/security/remediations/${runId}/approve`, {
    method: 'POST',
    body: JSON.stringify({ expectedSha256 }),
  })
}

export async function cancelScriptRun(runId: string, reason?: string): Promise<ScriptRunDetailDto> {
  return apiClient<ScriptRunDetailDto>(`/api/v1/security/remediations/${runId}/cancel`, {
    method: 'POST',
    body: JSON.stringify({ reason: reason ?? null }),
  })
}

export async function retryFailedScriptHosts(
  runId: string,
  title?: string
): Promise<StageScriptRunResponse> {
  return apiClient<StageScriptRunResponse>(`/api/v1/security/remediations/${runId}/retry-failed`, {
    method: 'POST',
    body: JSON.stringify({ title: title ?? null }),
  })
}

/** Builds the full-log stream/download URL for one host stream. */
export function buildScriptLogUrl(
  runId: string,
  hostId: string,
  stream: 'stdout' | 'stderr',
  download = false
): string {
  const base = `/api/v1/security/remediations/${runId}/hosts/${hostId}/logs/${stream}`
  return download ? `${base}?download=true` : base
}

/**
 * Fetches the FULL decompressed log text for one host stream through the
 * authenticated API client. Plain `<a href>` navigations to this Viewer-gated
 * endpoint carry no auth headers and 401 whenever AUTH_BYPASS=false — frontend
 * auth is strictly header-based (OIDC Bearer / X-ControlPlane-Key).
 */
export async function fetchScriptHostFullLog(
  runId: string,
  hostId: string,
  stream: 'stdout' | 'stderr',
  signal?: AbortSignal
): Promise<string> {
  const response = await apiFetchRaw(buildScriptLogUrl(runId, hostId, stream), { signal })
  return response.text()
}

/**
 * Downloads the gzipped full-log archive as a browser file download (object
 * URL + programmatic anchor click), again through the authenticated client.
 */
export async function downloadScriptHostFullLog(
  runId: string,
  hostId: string,
  stream: 'stdout' | 'stderr',
  filename: string
): Promise<void> {
  const response = await apiFetchRaw(buildScriptLogUrl(runId, hostId, stream, true))
  const blob = await response.blob()
  const objectUrl = URL.createObjectURL(blob)
  const anchor = document.createElement('a')
  anchor.href = objectUrl
  anchor.download = filename
  document.body.appendChild(anchor)
  anchor.click()
  anchor.remove()
  URL.revokeObjectURL(objectUrl)
}

export const SCRIPT_RUN_STATUSES: readonly ScriptRunStatus[] = [
  'PendingApproval',
  'Approved',
  'Running',
  'Completed',
  'CompletedWithErrors',
  'Failed',
  'Cancelled',
]

export const SCRIPT_RUN_HOST_STATUSES: readonly ScriptRunHostStatus[] = [
  'Pending',
  'Skipped',
  'Offline',
  'AuthFailed',
  'Running',
  'Succeeded',
  'Failed',
  'TimedOut',
  'Cancelled',
]