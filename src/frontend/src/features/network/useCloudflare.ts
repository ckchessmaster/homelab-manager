import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import {
  createCloudflareDnsRecord,
  deleteCloudflareConfig,
  deleteCloudflareDnsRecord,
  diffCloudflareSnapshots,
  fetchCloudflareConfig,
  fetchCloudflareDnsRecords,
  fetchCloudflareDriftAudit,
  fetchCloudflareSnapshots,
  fetchCloudflareZones,
  fetchCloudflareZoneStatus,
  fetchNetworkOverview,
  previewCloudflareRestore,
  purgeCloudflareCache,
  restoreCloudflareSnapshot,
  saveCloudflareConfig,
  syncCloudflareZone,
  testCloudflareToken,
  updateCloudflareDnsRecord,
  updateCloudflareZone,
  type CloudflarePurgeCacheRequest,
  type CloudflareRestoreRequest,
  type CloudflareZoneDto,
  type SaveCloudflareConfigRequest,
  type UpdateCloudflareZoneRequest,
  type UpsertCloudflareDnsRecordRequest,
} from '../../api/cloudflare'

export const networkKeys = {
  overview: ['network', 'overview'] as const,
  config: ['cloudflare', 'config'] as const,
  zones: ['cloudflare', 'zones'] as const,
  zoneStatus: (zoneId: string) => ['cloudflare', 'zone-status', zoneId] as const,
  records: (zoneId: string) => ['cloudflare', 'records', zoneId] as const,
  snapshots: (zoneId: string) => ['cloudflare', 'snapshots', zoneId] as const,
  drift: (zoneId?: string) => ['cloudflare', 'drift', zoneId ?? 'all'] as const,
}

export function useNetworkOverview() {
  return useQuery({
    queryKey: networkKeys.overview,
    queryFn: fetchNetworkOverview,
    staleTime: 30000,
  })
}

export function useCloudflareConfig() {
  return useQuery({
    queryKey: networkKeys.config,
    queryFn: fetchCloudflareConfig,
  })
}

export function useCloudflareZones() {
  return useQuery({
    queryKey: networkKeys.zones,
    queryFn: fetchCloudflareZones,
  })
}

export function useCloudflareZoneStatus(zoneId: string | null) {
  return useQuery({
    queryKey: networkKeys.zoneStatus(zoneId || ''),
    queryFn: () => fetchCloudflareZoneStatus(zoneId!),
    enabled: Boolean(zoneId),
  })
}

export function useCloudflareDnsRecords(zoneId: string | null) {
  return useQuery({
    queryKey: networkKeys.records(zoneId || ''),
    queryFn: () => fetchCloudflareDnsRecords(zoneId!, { source: 'cache' }),
    enabled: Boolean(zoneId),
  })
}

export function useCloudflareSnapshots(zoneId: string | null) {
  return useQuery({
    queryKey: networkKeys.snapshots(zoneId || ''),
    queryFn: () => fetchCloudflareSnapshots(zoneId!),
    enabled: Boolean(zoneId),
  })
}

export function useCloudflareDriftAudit(zoneId?: string) {
  return useQuery({
    queryKey: networkKeys.drift(zoneId),
    queryFn: () => fetchCloudflareDriftAudit(zoneId),
  })
}

export function useTestCloudflareToken() {
  return useMutation({
    mutationFn: (apiToken?: string) => testCloudflareToken(apiToken),
  })
}

export function useSaveCloudflareConfig() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (req: SaveCloudflareConfigRequest) => saveCloudflareConfig(req),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: networkKeys.config })
      qc.invalidateQueries({ queryKey: networkKeys.zones })
      qc.invalidateQueries({ queryKey: networkKeys.overview })
    },
  })
}

export function useDeleteCloudflareConfig() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: () => deleteCloudflareConfig(),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['cloudflare'] })
      qc.invalidateQueries({ queryKey: networkKeys.overview })
    },
  })
}

export function useUpdateCloudflareZone() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ zoneId, request }: { zoneId: string; request: UpdateCloudflareZoneRequest }) =>
      updateCloudflareZone(zoneId, request),
    onSuccess: async (updatedZone, vars) => {
      // The PATCH endpoint replaces the entire expectedExposureOverrides map server-side,
      // so apply the authoritative zone response to the zones cache synchronously. Without
      // this, back-to-back triage actions on different findings in the same zone could merge
      // from a stale cache entry and silently drop the previously applied override.
      if (updatedZone) {
        qc.setQueryData<CloudflareZoneDto[]>(networkKeys.zones, (old) =>
          old?.map((z) => (z.zoneId === updatedZone.zoneId ? updatedZone : z)) ?? old
        )
      }
      // Await reconciliation before the mutation settles: TanStack Query clears isPending only
      // after onSuccess resolves, so triage buttons stay disabled until the refreshed cache is
      // visible to the next merge. invalidateQueries swallows refetch errors, so this can never
      // mark a successfully applied update as failed.
      await Promise.all([
        qc.invalidateQueries({ queryKey: networkKeys.zones }),
        qc.invalidateQueries({ queryKey: networkKeys.zoneStatus(vars.zoneId) }),
        qc.invalidateQueries({ queryKey: ['cloudflare', 'drift'] }),
        qc.invalidateQueries({ queryKey: networkKeys.overview }),
      ])
    },
  })
}

export function useSyncCloudflareZone() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (zoneId: string) => syncCloudflareZone(zoneId),
    onSuccess: (_, zoneId) => {
      qc.invalidateQueries({ queryKey: networkKeys.zones })
      qc.invalidateQueries({ queryKey: networkKeys.zoneStatus(zoneId) })
      qc.invalidateQueries({ queryKey: networkKeys.records(zoneId) })
      qc.invalidateQueries({ queryKey: networkKeys.snapshots(zoneId) })
      qc.invalidateQueries({ queryKey: ['cloudflare', 'drift'] })
      qc.invalidateQueries({ queryKey: networkKeys.overview })
    },
  })
}

export function useCreateCloudflareDnsRecord() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ zoneId, request }: { zoneId: string; request: UpsertCloudflareDnsRecordRequest }) =>
      createCloudflareDnsRecord(zoneId, request),
    onSuccess: (_, vars) => {
      qc.invalidateQueries({ queryKey: networkKeys.records(vars.zoneId) })
      qc.invalidateQueries({ queryKey: networkKeys.zoneStatus(vars.zoneId) })
      qc.invalidateQueries({ queryKey: networkKeys.snapshots(vars.zoneId) })
      qc.invalidateQueries({ queryKey: networkKeys.zones })
      qc.invalidateQueries({ queryKey: ['cloudflare', 'drift'] })
      qc.invalidateQueries({ queryKey: networkKeys.overview })
    },
  })
}

export function useUpdateCloudflareDnsRecord() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({
      zoneId,
      recordId,
      request,
    }: {
      zoneId: string
      recordId: string
      request: UpsertCloudflareDnsRecordRequest
    }) => updateCloudflareDnsRecord(zoneId, recordId, request),
    onSuccess: (_, vars) => {
      qc.invalidateQueries({ queryKey: networkKeys.records(vars.zoneId) })
      qc.invalidateQueries({ queryKey: networkKeys.zoneStatus(vars.zoneId) })
      qc.invalidateQueries({ queryKey: networkKeys.snapshots(vars.zoneId) })
      qc.invalidateQueries({ queryKey: networkKeys.zones })
      qc.invalidateQueries({ queryKey: ['cloudflare', 'drift'] })
      qc.invalidateQueries({ queryKey: networkKeys.overview })
    },
  })
}

export function useDeleteCloudflareDnsRecord() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ zoneId, recordId }: { zoneId: string; recordId: string }) =>
      deleteCloudflareDnsRecord(zoneId, recordId),
    onSuccess: (_, vars) => {
      qc.invalidateQueries({ queryKey: networkKeys.records(vars.zoneId) })
      qc.invalidateQueries({ queryKey: networkKeys.zoneStatus(vars.zoneId) })
      qc.invalidateQueries({ queryKey: networkKeys.snapshots(vars.zoneId) })
      qc.invalidateQueries({ queryKey: networkKeys.zones })
      qc.invalidateQueries({ queryKey: ['cloudflare', 'drift'] })
      qc.invalidateQueries({ queryKey: networkKeys.overview })
    },
  })
}

export function usePurgeCloudflareCache() {
  return useMutation({
    mutationFn: ({ zoneId, request }: { zoneId: string; request: CloudflarePurgeCacheRequest }) =>
      purgeCloudflareCache(zoneId, request),
  })
}

export function useDiffCloudflareSnapshots() {
  return useMutation({
    mutationFn: ({ zoneId, fromId, toId }: { zoneId: string; fromId: string; toId?: string }) =>
      diffCloudflareSnapshots(zoneId, fromId, toId),
  })
}

export function usePreviewCloudflareRestore() {
  return useMutation({
    mutationFn: ({ zoneId, snapshotId }: { zoneId: string; snapshotId: string }) =>
      previewCloudflareRestore(zoneId, snapshotId),
  })
}

export function useRestoreCloudflareSnapshot() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({
      zoneId,
      snapshotId,
      request,
    }: {
      zoneId: string
      snapshotId: string
      request: CloudflareRestoreRequest
    }) => restoreCloudflareSnapshot(zoneId, snapshotId, request),
    onSuccess: (_, vars) => {
      qc.invalidateQueries({ queryKey: networkKeys.records(vars.zoneId) })
      qc.invalidateQueries({ queryKey: networkKeys.zoneStatus(vars.zoneId) })
      qc.invalidateQueries({ queryKey: networkKeys.snapshots(vars.zoneId) })
      qc.invalidateQueries({ queryKey: networkKeys.zones })
      qc.invalidateQueries({ queryKey: ['cloudflare', 'drift'] })
      qc.invalidateQueries({ queryKey: networkKeys.overview })
    },
  })
}
