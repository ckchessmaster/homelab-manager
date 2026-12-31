import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import {
  fetchSecuritySummary,
  fetchSecurityFindings,
  fetchSecurityAssetSummaries,
  fetchSecurityScans,
  triggerSecurityScan,
  updateSecurityFindingStatus,
  fetchSecurityAuditSettings,
  updateSecurityAuditSettings,
  fetchSuppressionRules,
  createSuppressionRule,
  updateSuppressionRule,
  deleteSuppressionRule,
  fetchHostSboms,
  fetchSbomDefaultExcludes,
  fetchHostSbomChunks,
  collectHostSbom,
  collectAllHostSboms,
  cancelHostSbom,
  cancelAllHostSboms,
  updateHostSbomSettings,
  fetchOsInventory,
  fetchHostOsInventory,
  collectHostOsInventory,
  buildSecurityAssetIndex,
  type SecurityAssetType,
  type SecurityFindingDto,
  type SecurityFindingsQuery,
  type FindingStatus,
  type ScanScope,
  type SecurityAuditSettingsDto,
  type SecurityScanRunDto,
  type SecuritySummaryDto,
  type CreateSuppressionRuleRequest,
  type UpdateSuppressionRuleRequest,
  type UpdateHostSbomSettingsPayload,
  type HostOsInventoryQuery,
} from '../../api/security'
import { fetchAgentsAuthHealth } from '../../api/agents'
import {
  fetchHostAuthHealth,
  rotateHostAuthToken,
  revokeHostAuthToken,
  reAdoptHost,
  type ReAdoptHostRequest,
} from '../../api/hosts'

export const SECURITY_QUERY_KEY = ['security']
export const SECURITY_ASSET_SUMMARIES_QUERY_KEY = [...SECURITY_QUERY_KEY, 'asset-summaries']
export const SECURITY_SUMMARY_QUERY_KEY = [...SECURITY_QUERY_KEY, 'summary']
export const SECURITY_SCANS_QUERY_KEY = [...SECURITY_QUERY_KEY, 'scans']
export const SECURITY_SUPPRESSION_RULES_QUERY_KEY = [...SECURITY_QUERY_KEY, 'suppression-rules']
export const SECURITY_SBOMS_QUERY_KEY = [...SECURITY_QUERY_KEY, 'sboms']
export const SECURITY_SBOM_DEFAULTS_QUERY_KEY = [...SECURITY_QUERY_KEY, 'sbom-defaults']
export const SECURITY_OS_INVENTORY_QUERY_KEY = [...SECURITY_QUERY_KEY, 'os-inventory']
export const AGENTS_AUTH_HEALTH_QUERY_KEY = [...SECURITY_QUERY_KEY, 'agents-auth-health']

/** Per-host chunk rollup query key (latest run unless a runId is pinned). */
export function sbomChunksQueryKey(hostId: string, runId?: string) {
  return [...SECURITY_SBOMS_QUERY_KEY, hostId, 'chunks', runId ?? 'latest']
}

/** Per-host auth health query key. */
export function hostAuthHealthQueryKey(hostId: string) {
  return ['hosts', hostId, 'auth-health']
}

export function useSbomDefaultExcludes() {
  return useQuery({
    queryKey: SECURITY_SBOM_DEFAULTS_QUERY_KEY,
    queryFn: fetchSbomDefaultExcludes,
    staleTime: 10 * 60_000,
    retry: false,
  })
}

export function useSecuritySummary(options?: {
  refetchInterval?: number | false | ((data: SecuritySummaryDto | undefined) => number | false)
}) {
  const interval = options?.refetchInterval
  return useQuery({
    queryKey: SECURITY_SUMMARY_QUERY_KEY,
    queryFn: fetchSecuritySummary,
    refetchInterval:
      typeof interval === 'function'
        ? (query) => interval(query.state.data)
        : (interval ?? false),
    retry: false,
  })
}

export function useSecurityFindings(filters?: SecurityFindingsQuery) {
  return useQuery({
    queryKey: [...SECURITY_QUERY_KEY, 'findings', filters],
    queryFn: () => fetchSecurityFindings(filters),
    retry: false,
    placeholderData: (previousData) => previousData,
  })
}

/**
 * Shared asset-summaries cache used for inline Critical/High badges across the
 * Hosts, Workloads, and Helm views. Fetched once per view with a short
 * staleTime so row components never trigger their own requests.
 */
export function useSecurityAssetSummaries(assetType?: SecurityAssetType) {
  return useQuery({
    queryKey: [...SECURITY_ASSET_SUMMARIES_QUERY_KEY, assetType || 'all'],
    queryFn: () => fetchSecurityAssetSummaries(assetType),
    staleTime: 60_000,
    retry: false,
  })
}

export function useSecurityScans(
  take = 10,
  options?: {
    refetchInterval?: number | false | ((data: SecurityScanRunDto[] | undefined) => number | false)
  }
) {
  const interval = options?.refetchInterval
  return useQuery({
    queryKey: [...SECURITY_SCANS_QUERY_KEY, take],
    queryFn: () => fetchSecurityScans(take),
    refetchInterval:
      typeof interval === 'function'
        ? (query) => interval(query.state.data)
        : (interval ?? false),
    retry: false,
  })
}

export function useTriggerSecurityScan() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (scope?: ScanScope) => triggerSecurityScan(scope ?? 'all'),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: SECURITY_QUERY_KEY })
    },
  })
}

export function useUpdateFindingStatus() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, status, reason }: { id: string; status: FindingStatus; reason?: string }) =>
      updateSecurityFindingStatus(id, status, reason),
    onSuccess: (updated: SecurityFindingDto) => {
      queryClient.setQueryData(
        [...SECURITY_QUERY_KEY, 'finding', updated.id],
        updated
      )
      queryClient.invalidateQueries({ queryKey: [...SECURITY_QUERY_KEY, 'findings'] })
      queryClient.invalidateQueries({ queryKey: SECURITY_SUMMARY_QUERY_KEY })
      queryClient.invalidateQueries({ queryKey: SECURITY_ASSET_SUMMARIES_QUERY_KEY })
    },
  })
}

// ---------------------------------------------------------------------------
// Suppression rules
// ---------------------------------------------------------------------------

export function useSuppressionRules(includeInactive = false) {
  return useQuery({
    queryKey: [...SECURITY_SUPPRESSION_RULES_QUERY_KEY, includeInactive],
    queryFn: () => fetchSuppressionRules(includeInactive),
    retry: false,
  })
}

export function useCreateSuppressionRule() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (payload: CreateSuppressionRuleRequest) => createSuppressionRule(payload),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: SECURITY_SUPPRESSION_RULES_QUERY_KEY })
      queryClient.invalidateQueries({ queryKey: [...SECURITY_QUERY_KEY, 'findings'] })
      queryClient.invalidateQueries({ queryKey: SECURITY_SUMMARY_QUERY_KEY })
      // Rule changes alter finding statuses server-side: drop per-finding mutation
      // snapshots so the inspector can never show a stale pre-rule state.
      queryClient.removeQueries({ queryKey: [...SECURITY_QUERY_KEY, 'finding'] })
    },
  })
}

export function useUpdateSuppressionRule() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, payload }: { id: string; payload: UpdateSuppressionRuleRequest }) =>
      updateSuppressionRule(id, payload),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: SECURITY_SUPPRESSION_RULES_QUERY_KEY })
      queryClient.invalidateQueries({ queryKey: [...SECURITY_QUERY_KEY, 'findings'] })
      queryClient.invalidateQueries({ queryKey: SECURITY_SUMMARY_QUERY_KEY })
      // Rule changes alter finding statuses server-side: drop per-finding mutation
      // snapshots so the inspector can never show a stale pre-rule state.
      queryClient.removeQueries({ queryKey: [...SECURITY_QUERY_KEY, 'finding'] })
    },
  })
}

export function useDeleteSuppressionRule() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: string) => deleteSuppressionRule(id),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: SECURITY_SUPPRESSION_RULES_QUERY_KEY })
      queryClient.invalidateQueries({ queryKey: [...SECURITY_QUERY_KEY, 'findings'] })
      queryClient.invalidateQueries({ queryKey: SECURITY_SUMMARY_QUERY_KEY })
      // Rule changes alter finding statuses server-side: drop per-finding mutation
      // snapshots so the inspector can never show a stale pre-rule state.
      queryClient.removeQueries({ queryKey: [...SECURITY_QUERY_KEY, 'finding'] })
    },
  })
}

// ---------------------------------------------------------------------------
// Host SBOMs
// ---------------------------------------------------------------------------

export function useHostSboms() {
  return useQuery({
    queryKey: SECURITY_SBOMS_QUERY_KEY,
    queryFn: fetchHostSboms,
    // Poll every 5s ONLY while at least one host is mid-collection so the panel
    // flips to Collected/Failed without a manual refresh; idle panels stay quiet.
    refetchInterval: (query) => {
      const hosts = query.state.data?.hosts
      const collecting = hosts?.some((h) => h.lastCollectStatus === 'Collecting') ?? false
      return collecting ? 5000 : false
    },
    retry: false,
  })
}

/**
 * Invalidates the SBOM status query twice: immediately, and once more after a
 * short delay. The server records the 'Collecting' status asynchronously (the
 * dispatcher writes it from a background task, and bulk dispatches beyond the
 * concurrency gate queue first), so an instant refetch can race the write and
 * miss the Collecting state — which would keep the 5s polling interval off.
 */
function invalidateSbomsWithRetry(queryClient: ReturnType<typeof useQueryClient>) {
  queryClient.invalidateQueries({ queryKey: SECURITY_SBOMS_QUERY_KEY })
  setTimeout(() => {
    queryClient.invalidateQueries({ queryKey: SECURITY_SBOMS_QUERY_KEY })
  }, 1200)
}

export function useCollectHostSbom() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (hostId: string) => collectHostSbom(hostId),
    onSuccess: () => {
      invalidateSbomsWithRetry(queryClient)
    },
  })
}

/** Fleet-wide on-demand SBOM collection (server decides per-host eligibility). */
export function useCollectAllHostSboms() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => collectAllHostSboms(),
    onSuccess: () => {
      invalidateSbomsWithRetry(queryClient)
    },
  })
}

/** Cancels the in-progress/queued SBOM collection for one host (Operator). */
export function useCancelHostSbom() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (hostId: string) => cancelHostSbom(hostId),
    onSuccess: () => {
      invalidateSbomsWithRetry(queryClient)
    },
  })
}

/** Cancels every in-progress/queued SBOM collection fleet-wide (Operator). */
export function useCancelAllHostSboms() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => cancelAllHostSboms(),
    onSuccess: () => {
      invalidateSbomsWithRetry(queryClient)
    },
  })
}

export function useUpdateHostSbomSettings() {
  const queryClient = useQueryClient()
  return useMutation({
    // Partial payload: only DEFINED fields are sent, so the scan toggle and
    // the custom exclude patterns can be updated independently.
    mutationFn: (payload: UpdateHostSbomSettingsPayload) => updateHostSbomSettings(payload),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: SECURITY_SBOMS_QUERY_KEY })
    },
  })
}

/**
 * Chunk-level rollup + per-chunk detail for one host's most recent SBOM
 * collection run (optionally pinned to a specific runId). Polls every 5s while
 * any chunk is still Pending/Running so the sheet flips without a manual
 * refresh; idle sheets stay quiet.
 */
export function useHostSbomChunks(hostId: string | null, runId?: string) {
  return useQuery({
    queryKey: sbomChunksQueryKey(hostId ?? 'none', runId),
    queryFn: () => fetchHostSbomChunks(hostId as string, runId),
    enabled: Boolean(hostId),
    refetchInterval: (query) => {
      const chunks = query.state.data?.chunks
      const active = chunks?.some((c) => c.status === 'Running' || c.status === 'Pending') ?? false
      return active ? 5000 : false
    },
    retry: false,
  })
}

/**
 * Retries a single SBOM chunk by POSTing `{ chunkIds: [chunkId], roots:
 * [rootPath] }` to the per-host collect endpoint (Operator). Invalidates both
 * the chunk rollup and the fleet SBOM status list.
 */
export function useCollectHostSbomChunk() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (payload: { hostId: string; chunkId: string; rootPath: string }) =>
      collectHostSbom(payload.hostId, {
        chunkIds: [payload.chunkId],
        roots: [payload.rootPath],
      }),
    onSuccess: (_result, payload) => {
      invalidateSbomsWithRetry(queryClient)
      queryClient.invalidateQueries({
        queryKey: [...SECURITY_SBOMS_QUERY_KEY, payload.hostId, 'chunks'],
      })
    },
  })
}

// ---------------------------------------------------------------------------
// Tier 1 OS package inventory
// ---------------------------------------------------------------------------

/** Fleet-wide Tier 1 inventory summary (host list). */
export function useOsInventory() {
  return useQuery({
    queryKey: SECURITY_OS_INVENTORY_QUERY_KEY,
    queryFn: fetchOsInventory,
    retry: false,
  })
}

/** Per-host Tier 1 inventory with optional package search/source filters. */
export function useHostOsInventory(hostId: string | null, filters?: HostOsInventoryQuery) {
  return useQuery({
    queryKey: [...SECURITY_OS_INVENTORY_QUERY_KEY, hostId, filters],
    queryFn: () => fetchHostOsInventory(hostId as string, filters),
    enabled: Boolean(hostId),
    retry: false,
    placeholderData: (previousData) => previousData,
  })
}

/** Dispatches a Tier 1 inventory collection for one host (Operator). */
export function useCollectHostOsInventory() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (hostId: string) => collectHostOsInventory(hostId),
    onSuccess: () => {
      // The agent uploads asynchronously; refetch immediately and once more
      // after a short delay so the fresh inventory lands without a manual
      // refresh (mirrors the SBOM collect invalidation pattern).
      queryClient.invalidateQueries({ queryKey: SECURITY_OS_INVENTORY_QUERY_KEY })
      queryClient.invalidateQueries({ queryKey: SECURITY_SBOMS_QUERY_KEY })
      setTimeout(() => {
        queryClient.invalidateQueries({ queryKey: SECURITY_OS_INVENTORY_QUERY_KEY })
      }, 1200)
    },
  })
}

// ---------------------------------------------------------------------------
// Agent auth health + token lifecycle
// ---------------------------------------------------------------------------

/** Fleet-wide agent auth health snapshot (WS vs HTTP identity + token state). */
export function useAgentsAuthHealth() {
  return useQuery({
    queryKey: AGENTS_AUTH_HEALTH_QUERY_KEY,
    queryFn: fetchAgentsAuthHealth,
    retry: false,
  })
}

/** Single-host auth health (includes the remediation hint). */
export function useHostAuthHealth(hostId: string | null, enabled = true) {
  return useQuery({
    queryKey: hostAuthHealthQueryKey(hostId ?? 'none'),
    queryFn: () => fetchHostAuthHealth(hostId as string),
    enabled: Boolean(hostId) && enabled,
    retry: false,
  })
}

/** Rotates the host token (Admin). Invalidates every auth-health surface. */
export function useRotateHostAuthToken() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ hostId, revokeExisting }: { hostId: string; revokeExisting: boolean }) =>
      rotateHostAuthToken(hostId, revokeExisting),
    onSuccess: (_result, variables) => {
      queryClient.invalidateQueries({ queryKey: hostAuthHealthQueryKey(variables.hostId) })
      queryClient.invalidateQueries({ queryKey: AGENTS_AUTH_HEALTH_QUERY_KEY })
      queryClient.invalidateQueries({ queryKey: SECURITY_SBOMS_QUERY_KEY })
    },
  })
}

/** Revokes the host token (Admin); the agent must re-adopt afterwards. */
export function useRevokeHostAuthToken() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (hostId: string) => revokeHostAuthToken(hostId),
    onSuccess: (_result, hostId) => {
      queryClient.invalidateQueries({ queryKey: hostAuthHealthQueryKey(hostId) })
      queryClient.invalidateQueries({ queryKey: AGENTS_AUTH_HEALTH_QUERY_KEY })
      queryClient.invalidateQueries({ queryKey: SECURITY_SBOMS_QUERY_KEY })
    },
  })
}

/**
 * Re-runs host adoption to repair a stale/revoked agent identity (Admin).
 * The backend requires the full AdoptNodeRequest-shaped body (reachable
 * target host + SSH/WinRM credentials) — a bodyless call is rejected 400.
 */
export function useReAdoptHost() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (vars: { hostId: string; request: ReAdoptHostRequest }) =>
      reAdoptHost(vars.hostId, vars.request),
    onSuccess: (_result, vars) => {
      queryClient.invalidateQueries({ queryKey: hostAuthHealthQueryKey(vars.hostId) })
      queryClient.invalidateQueries({ queryKey: AGENTS_AUTH_HEALTH_QUERY_KEY })
      queryClient.invalidateQueries({ queryKey: SECURITY_SBOMS_QUERY_KEY })
    },
  })
}

export function useSecurityAuditSettings() {
  return useQuery({
    queryKey: [...SECURITY_QUERY_KEY, 'settings'],
    queryFn: fetchSecurityAuditSettings,
    retry: false,
  })
}

export function useUpdateSecurityAuditSettings() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (payload: Partial<SecurityAuditSettingsDto>) =>
      updateSecurityAuditSettings(payload),
    onSuccess: (updated: SecurityAuditSettingsDto) => {
      queryClient.setQueryData([...SECURITY_QUERY_KEY, 'settings'], updated)
      queryClient.invalidateQueries({ queryKey: [...SECURITY_QUERY_KEY, 'settings'] })
    },
  })
}

/** Convenience: index asset summaries by assetId for inline badge joins. */
export function useSecurityAssetIndex() {
  const { data } = useSecurityAssetSummaries()
  return buildSecurityAssetIndex(data?.assets)
}