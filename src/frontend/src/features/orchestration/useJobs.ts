import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query'
import { useMemo } from 'react'
import { fetchJobs, fetchJob, createJob, type JobSummary } from '../../api/jobs'

export const JOBS_QUERY_KEY = ['jobs']

const ACTIVE_JOB_STATUSES = new Set([
  'running',
  'pending',
  'verifying',
  'awaitingreconnect',
  'awaitingapproval',
])

export interface UseJobsOptions {
  enabled?: boolean
  refetchInterval?: number | false | ((data: JobSummary[] | undefined) => number | false)
}

export function hasActiveJob(jobs: JobSummary[] | undefined): boolean {
  if (!jobs || jobs.length === 0) return false
  return jobs.some((job) => {
    if (job.pipelineId === 'adhoc-command' || job.pipelineId === 'command') {
      return false
    }
    const status = job.status?.toLowerCase() ?? ''
    if (ACTIVE_JOB_STATUSES.has(status)) return true
    const step = job.activeStep?.toLowerCase() ?? ''
    return step.includes('approval') || step.includes('awaiting operator')
  })
}

export function useJobs(hostId?: string, options?: UseJobsOptions) {
  const customInterval = options?.refetchInterval
  return useQuery({
    queryKey: [...JOBS_QUERY_KEY, hostId],
    queryFn: () => fetchJobs(hostId),
    enabled: options?.enabled ?? true,
    refetchInterval:
      typeof customInterval === 'function'
        ? (query) => customInterval(query.state.data)
        : customInterval !== undefined
        ? customInterval
        : (query) => (hasActiveJob(query.state.data) ? 3000 : 15000),
  })
}

export function useActiveJobsByHost() {
  const { data: jobs } = useJobs()
  return useMemo(() => {
    const map = new Map<string, JobSummary>()
    if (!jobs) return map
    for (const job of jobs) {
      // Exclude ad-hoc shell commands from active host maintenance workflows
      if (job.pipelineId === 'adhoc-command' || job.pipelineId === 'command') {
        continue
      }
      const s = job.status?.toLowerCase()
      if (
        s === 'running' ||
        s === 'pending' ||
        s === 'verifying' ||
        s === 'awaitingreconnect' ||
        s === 'awaitingapproval'
      ) {
        map.set(job.targetHostId, job)
      }
    }
    return map
  }, [jobs])
}

export function useJob(jobId: string | null) {
  return useQuery({
    queryKey: ['job', jobId],
    queryFn: () => (jobId ? fetchJob(jobId) : null),
    enabled: Boolean(jobId),
    refetchInterval: (query) => {
      const data = query.state.data
      if (!data) return 2000
      if (data.status === 'Completed' || data.status === 'Failed' || data.status === 'RolledBack') {
        return false
      }
      return 1500
    },
  })
}

export function useCreateJob() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (targetHostId: string) => createJob(targetHostId),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['jobs'] })
      queryClient.invalidateQueries({ queryKey: ['hosts'] })
    },
  })
}
