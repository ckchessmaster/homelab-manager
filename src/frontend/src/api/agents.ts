import { apiClient } from './client'
import type { DefenderTempExclusionStatus } from './security'

export interface OutdatedHostSummary {
  hostId: string
  hostname: string
  currentVersion: string
  isOnline: boolean
}

export interface AgentVersionInfo {
  serverVersion: string | null
  binariesAvailable?: boolean
  supportedArchitectures: string[]
  totalInstalledAgents: number
  outdatedAgentsCount: number
  onlineOutdatedCount: number
  outdatedHosts: OutdatedHostSummary[]
}

export interface HostUpdateStatus {
  hostId: string
  hostname: string
  currentVersion: string
  targetVersion: string
  status: 'Dispatched' | 'SkippedOffline' | 'SkippedMissingBinary' | 'SkippedNotNewer' | 'Failed' | string
  message?: string
}

export interface MassUpdateBatchResult {
  batchId: string
  totalTargeted: number
  dispatchedCount: number
  skippedOfflineCount: number
  details: HostUpdateStatus[]
}

export interface MassUpdateRequest {
  hostIds?: string[]
  allOutdated: boolean
}

export async function fetchAgentVersionInfo(): Promise<AgentVersionInfo> {
  return apiClient<AgentVersionInfo>('/api/v1/agents/version-info')
}

export async function triggerMassAgentUpdate(request: MassUpdateRequest): Promise<MassUpdateBatchResult> {
  return apiClient<MassUpdateBatchResult>('/api/v1/agents/mass-update', {
    method: 'POST',
    body: JSON.stringify(request),
  })
}

export async function fetchMassUpdateStatus(batchId: string): Promise<MassUpdateBatchResult> {
  return apiClient<MassUpdateBatchResult>(`/api/v1/agents/mass-update/${batchId}`)
}

// ---------------------------------------------------------------------------
// Agent auth health (WS vs HTTP channel identity + token lifecycle)
// ---------------------------------------------------------------------------

/** Auth mode the agent's WebSocket connection authenticated with. */
export type HostWsAuthMode = 'HostToken' | 'ApiKey' | 'HostGuidLegacy' | 'Bypass'

/** Auth mode the agent's HTTP upload channel authenticated with ('Rejected' on 401). */
export type HostHttpAuthMode = 'HostToken' | 'ApiKey' | 'HostGuidLegacy' | 'Rejected'

export interface HostAuthHealthDto {
  hostId: string
  hostname: string
  friendlyName: string | null
  wsAuthMode: HostWsAuthMode | null
  httpAuthMode: HostHttpAuthMode | null
  /** True when the WS and HTTP channels disagree on the agent's identity. */
  authMismatchDetected: boolean
  /** Prefix of the currently-issued host token (safe to display). */
  tokenPrefix: string | null
  tokenIssuedAt: string | null
  tokenRevokedAt: string | null
  /** HTTP status of the agent's last SBOM upload attempt (401 => stale token). */
  lastHttpUploadStatus: number | null
  lastHttpUploadAt: string | null
  lastHttpUploadError: string | null
  defenderTempExclusionStatus: DefenderTempExclusionStatus | null
  /** Live fields populated from AgentConnectionManager (no DB migration). */
  agentOnline?: boolean
  supportsRemoteEnroll?: boolean
  ipAddress?: string | null
  osFamily?: string | null
  agentVersion?: string | null
}

export interface AgentAuthHealthResponse {
  hosts: HostAuthHealthDto[]
}

/** Fleet-wide agent auth health snapshot (Viewer). */
export async function fetchAgentsAuthHealth(): Promise<AgentAuthHealthResponse> {
  return apiClient<AgentAuthHealthResponse>('/api/v1/agents/auth-health')
}
