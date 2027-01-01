import { useRef } from 'react'
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query'
import {
  getHelmCatalog,
  getHelmReleases,
  getHelmReleaseDetail,
  getHelmReleaseHistory,
  getHelmUpdates,
  checkHelmUpdates,
  installOrUpgradeHelmRelease,
  rollbackHelmRelease,
  uninstallHelmRelease,
  setHelmReleaseRepository,
  setHelmReleaseAuth,
  getChartVersions,
  type InstallHelmReleasePayload,
  type HelmReleaseSummary,
  type HelmReleaseDetail,
  type HelmReleaseRevision,
  type HelmCatalogItem,
  type HelmChartUpdateInfo,
  type SetHelmReleaseAuthPayload,
} from '../../../api/helm'

export function useHelmCatalog() {
  return useQuery<HelmCatalogItem[]>({
    queryKey: ['helm-catalog'],
    queryFn: async () => {
      const data = await getHelmCatalog()
      return Array.isArray(data) ? data : []
    },
    staleTime: 1000 * 60 * 30, // 30 minutes
  })
}

const MAX_MISSING_UPDATE_INFO_FAST_POLLS = 5

export function useHelmReleases(
  clusterId: string,
  namespaceName?: string,
  options?: { enabled?: boolean; refetchInterval?: number | false }
) {
  const fastPollCountRef = useRef(0)
  const isEnabled = Boolean(clusterId) && (options?.enabled ?? true)

  return useQuery<HelmReleaseSummary[]>({
    queryKey: ['helm-releases', clusterId, namespaceName || 'all'],
    queryFn: async () => {
      const data = await getHelmReleases(clusterId, namespaceName)
      return Array.isArray(data) ? data : []
    },
    enabled: isEnabled,
    refetchInterval: (query) => {
      if (!isEnabled) return false
      if (options?.refetchInterval !== undefined) return options.refetchInterval
      const data = query.state.data
      if (Array.isArray(data) && data.some((r) => !r.updateInfo)) {
        if (fastPollCountRef.current < MAX_MISSING_UPDATE_INFO_FAST_POLLS) {
          fastPollCountRef.current += 1
          return 3000
        }
        return 30000
      }
      fastPollCountRef.current = 0
      return 15000
    },
  })
}

export function useHelmReleaseDetail(
  clusterId: string,
  namespaceName: string,
  name: string,
  revision?: number
) {
  return useQuery<HelmReleaseDetail>({
    queryKey: ['helm-release-detail', clusterId, namespaceName, name, revision ?? 'latest'],
    queryFn: () => getHelmReleaseDetail(clusterId, namespaceName, name, revision),
    enabled: Boolean(clusterId && namespaceName && name),
  })
}

export function useHelmReleaseHistory(clusterId: string, namespaceName: string, name: string) {
  return useQuery<HelmReleaseRevision[]>({
    queryKey: ['helm-release-history', clusterId, namespaceName, name],
    queryFn: () => getHelmReleaseHistory(clusterId, namespaceName, name),
    enabled: Boolean(clusterId && namespaceName && name),
  })
}

export function useInstallHelmRelease(clusterId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (payload: InstallHelmReleasePayload) =>
      installOrUpgradeHelmRelease(clusterId, payload),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['helm-releases', clusterId] })
      queryClient.invalidateQueries({ queryKey: ['helm-release-detail'] })
      queryClient.invalidateQueries({ queryKey: ['helm-release-history'] })
      queryClient.invalidateQueries({ queryKey: ['workloads'] })
    },
  })
}

export function useRollbackHelmRelease(clusterId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({
      namespaceName,
      name,
      revision,
    }: {
      namespaceName: string
      name: string
      revision: number
    }) => rollbackHelmRelease(clusterId, namespaceName, name, revision),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['helm-releases', clusterId] })
      queryClient.invalidateQueries({ queryKey: ['helm-release-detail'] })
      queryClient.invalidateQueries({ queryKey: ['helm-release-history'] })
      queryClient.invalidateQueries({ queryKey: ['workloads'] })
    },
  })
}

export function useUninstallHelmRelease(clusterId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ namespaceName, name }: { namespaceName: string; name: string }) =>
      uninstallHelmRelease(clusterId, namespaceName, name),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['helm-releases', clusterId] })
      queryClient.invalidateQueries({ queryKey: ['helm-release-detail'] })
      queryClient.invalidateQueries({ queryKey: ['helm-release-history'] })
      queryClient.invalidateQueries({ queryKey: ['workloads'] })
    },
  })
}

export function useCheckHelmUpdates(clusterId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ force = true, releaseNames }: { force?: boolean; releaseNames?: string[] } = {}) =>
      checkHelmUpdates(clusterId, force, releaseNames),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['helm-releases', clusterId] })
      queryClient.invalidateQueries({ queryKey: ['helm-release-detail'] })
    },
  })
}

export function useCachedHelmUpdates(clusterId: string) {
  return useQuery<Record<string, HelmChartUpdateInfo>>({
    queryKey: ['helm-updates', clusterId],
    queryFn: () => getHelmUpdates(clusterId),
    enabled: Boolean(clusterId),
    staleTime: 1000 * 60 * 5, // 5 minutes
  })
}

export function useSetHelmReleaseRepository(clusterId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({
      namespaceName,
      name,
      repoUrl,
    }: {
      namespaceName: string
      name: string
      repoUrl?: string | null
    }) => setHelmReleaseRepository(clusterId, namespaceName, name, repoUrl),
    onSuccess: (_data, variables) => {
      queryClient.invalidateQueries({ queryKey: ['helm-releases', clusterId] })
      queryClient.invalidateQueries({
        queryKey: ['helm-release-detail', clusterId, variables.namespaceName, variables.name],
      })
    },
  })
}

export function useSetHelmReleaseAuth(clusterId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({
      namespaceName,
      name,
      payload,
    }: {
      namespaceName: string
      name: string
      payload: SetHelmReleaseAuthPayload
    }) => setHelmReleaseAuth(clusterId, namespaceName, name, payload),
    onSuccess: (_data, variables) => {
      queryClient.invalidateQueries({ queryKey: ['helm-releases', clusterId] })
      queryClient.invalidateQueries({
        queryKey: ['helm-release-detail', clusterId, variables.namespaceName, variables.name],
      })
    },
  })
}

export function useChartVersions(chartName?: string, repoUrl?: string, enabled = true) {
  return useQuery<string[]>({
    queryKey: ['helm-chart-versions', chartName, repoUrl],
    queryFn: () => getChartVersions(chartName!, repoUrl),
    enabled: Boolean(enabled && chartName && chartName.trim()),
    staleTime: 1000 * 60 * 10,
  })
}

