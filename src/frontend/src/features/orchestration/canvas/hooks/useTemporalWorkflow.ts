import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query'
import {
  getTemporalWorkflowStatus,
  sendTemporalWorkflowSignal,
  type TemporalWorkflowStatusResponse,
} from '../../../../api/temporal'

export function useTemporalWorkflow(workflowId?: string | null) {
  const queryClient = useQueryClient()

  const query = useQuery<TemporalWorkflowStatusResponse>({
    queryKey: ['temporalWorkflow', workflowId],
    queryFn: () => {
      if (!workflowId) throw new Error('No workflowId provided')
      return getTemporalWorkflowStatus(workflowId)
    },
    enabled: Boolean(workflowId),
    retry: 1,
    refetchInterval: (query) => {
      if (query.state.status === 'error') return false
      const data = query.state.data
      if (!data) return false
      const status = data.executionStatus?.toLowerCase()
      // 'notfound'/'expired': the workflow no longer exists in Temporal (retention or reset)
      // and the backend reconciles the orphaned DB job — stop polling instead of 500-looping.
      if (
        status === 'completed' ||
        status === 'failed' ||
        status === 'terminated' ||
        status === 'timedout' ||
        status === 'canceled' ||
        status === 'cancelled' ||
        status === 'notfound' ||
        status === 'expired'
      ) {
        return false
      }
      return 2000
    },
  })

  const approveRebootMutation = useMutation({
    mutationFn: async () => {
      if (!workflowId) throw new Error('No workflowId provided')
      return sendTemporalWorkflowSignal(workflowId, 'approve-reboot')
    },
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['temporalWorkflow', workflowId] })
      queryClient.invalidateQueries({ queryKey: ['jobs'] })
    },
  })

  const rejectWorkflowMutation = useMutation({
    mutationFn: async (reason?: string) => {
      if (!workflowId) throw new Error('No workflowId provided')
      return sendTemporalWorkflowSignal(workflowId, 'cancel', reason || 'Operator rejected from UI')
    },
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['temporalWorkflow', workflowId] })
      queryClient.invalidateQueries({ queryKey: ['jobs'] })
    },
  })

  return {
    ...query,
    approveReboot: approveRebootMutation.mutate,
    isApproving: approveRebootMutation.isPending,
    rejectWorkflow: rejectWorkflowMutation.mutate,
    cancelWorkflow: rejectWorkflowMutation.mutateAsync,
    isRejecting: rejectWorkflowMutation.isPending,
  }
}
