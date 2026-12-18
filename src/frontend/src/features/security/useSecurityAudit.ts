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
  buildSecurityAssetIndex,
  type SecurityAssetType,
  type SecurityFindingDto,
  type SecurityFindingsQuery,
  type FindingStatus,
  type ScanScope,
  type SecurityAuditSettingsDto,
  type SecurityScanRunDto,
  type SecuritySummaryDto,
} from '../../api/security'

export const SECURITY_QUERY_KEY = ['security']
export const SECURITY_ASSET_SUMMARIES_QUERY_KEY = [...SECURITY_QUERY_KEY, 'asset-summaries']
export const SECURITY_SUMMARY_QUERY_KEY = [...SECURITY_QUERY_KEY, 'summary']
export const SECURITY_SCANS_QUERY_KEY = [...SECURITY_QUERY_KEY, 'scans']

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
    mutationFn: ({ id, status }: { id: string; status: FindingStatus }) =>
      updateSecurityFindingStatus(id, status),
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