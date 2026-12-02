import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query'
import {
  getRollingUpgradeStatus,
  sendRollingUpgradeSignal,
  terminateRollingBatch,
  type RollingUpgradeStatusResponse,
} from '../../../api/temporal'

const TERMINAL_STATUSES = new Set([
  'completed',
  'failed',
  'partiallyfailed',
  'terminated',
  'timedout',
  'canceled',
  'cancelled',
  'expired',
])

export function useRollingUpgrade(batchId?: string | null) {
  const queryClient = useQueryClient()

  const query = useQuery<RollingUpgradeStatusResponse>({
    queryKey: ['rollingUpgrade', batchId],
    queryFn: () => {
      if (!batchId) throw new Error('No batchId provided')
      return getRollingUpgradeStatus(batchId)
    },
    enabled: Boolean(batchId),
    refetchInterval: (q) => {
      const data = q.state.data
      if (!data) return 1500
      const exec = data.executionStatus?.toLowerCase() ?? ''
      const stateStatus = data.state?.status?.toLowerCase() ?? ''
      if (TERMINAL_STATUSES.has(exec) || TERMINAL_STATUSES.has(stateStatus)) {
        return false
      }
      return 1500
    },
  })

  const pauseMutation = useMutation({
    mutationFn: async () => {
      if (!batchId) throw new Error('No batchId provided')
      return sendRollingUpgradeSignal(batchId, 'pause')
    },
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['rollingUpgrade', batchId] })
    },
  })

  const resumeMutation = useMutation({
    mutationFn: async () => {
      if (!batchId) throw new Error('No batchId provided')
      return sendRollingUpgradeSignal(batchId, 'resume')
    },
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['rollingUpgrade', batchId] })
    },
  })

  const abortMutation = useMutation({
    mutationFn: async (reason?: string) => {
      if (!batchId) throw new Error('No batchId provided')
      return sendRollingUpgradeSignal(batchId, 'cancel', reason || 'Operator aborted rolling upgrade')
    },
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['rollingUpgrade', batchId] })
      queryClient.invalidateQueries({ queryKey: ['rollingBatches'] })
      queryClient.invalidateQueries({ queryKey: ['jobs'] })
    },
  })

  const terminateMutation = useMutation({
    mutationFn: async (reason?: string) => {
      if (!batchId) throw new Error('No batchId provided')
      return terminateRollingBatch(batchId, reason || 'Force-terminated by operator')
    },
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['rollingUpgrade', batchId] })
      queryClient.invalidateQueries({ queryKey: ['rollingBatches'] })
      queryClient.invalidateQueries({ queryKey: ['jobs'] })
    },
  })

  return {
    ...query,
    pauseFleet: pauseMutation.mutate,
    isPausing: pauseMutation.isPending,
    resumeFleet: resumeMutation.mutate,
    isResuming: resumeMutation.isPending,
    abortFleet: abortMutation.mutate,
    isAborting: abortMutation.isPending,
    terminateFleet: terminateMutation.mutate,
    isTerminating: terminateMutation.isPending,
  }
}
